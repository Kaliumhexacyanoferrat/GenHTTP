using System.Net;
using System.Net.Http.Headers;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

using GenHTTP.Api.Content;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Ioxide;
using GenHTTP.Api.Protocol;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.Compression;
using GenHTTP.Modules.Compression.Algorithms;
using GenHTTP.Modules.Files;
using GenHTTP.Modules.Functional;
using GenHTTP.Modules.IO;

using GenHTTP.Testing.Acceptance.Engine;
using GenHTTP.Testing.Acceptance.Engine.Ioxide;
using GenHTTP.Testing.Acceptance.Utilities;

using IoxideHost = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Modules.Files;

[TestClass]
public sealed class IoxideFilesTests
{

    [TestMethod]
    public async Task TestRegular()
    {
        if (!Engines.IoxideEnabled()) return;

        await RunAsync(async host =>
        {
            using var response = await host.GetResponseAsync("/file.txt");

            await response.AssertStatusAsync(HttpStatusCode.OK);

            Assert.AreEqual("This is root", await response.GetContentAsync());
            Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
        });
    }

    [TestMethod]
    public async Task TestSubFile()
    {
        if (!Engines.IoxideEnabled()) return;

        await RunAsync(async host =>
        {
            using var response = await host.GetResponseAsync("/SubDir/subfile.txt");

            await response.AssertStatusAsync(HttpStatusCode.OK);

            Assert.AreEqual("This is sub", await response.GetContentAsync());
        });
    }

    [TestMethod]
    public async Task TestNotFound()
    {
        if (!Engines.IoxideEnabled()) return;

        await RunAsync(async host =>
        {
            using var response = await host.GetResponseAsync("/does-not-exist.txt");

            await response.AssertStatusAsync(HttpStatusCode.NotFound);
        });
    }

    [TestMethod]
    public async Task TestDirectory()
    {
        if (!Engines.IoxideEnabled()) return;

        await RunAsync(async host =>
        {
            using var response = await host.GetResponseAsync("/SubDir/");

            await response.AssertStatusAsync(HttpStatusCode.NotFound);
        });
    }

    [TestMethod]
    public async Task TestMethodNotAllowed()
    {
        if (!Engines.IoxideEnabled()) return;

        await RunAsync(async host =>
        {
            var request = host.GetRequest("/file.txt", HttpMethod.Post);

            using var response = await host.GetResponseAsync(request);

            await response.AssertStatusAsync(HttpStatusCode.MethodNotAllowed);

            // "Allow" is comma-separated and gets split into tokens by HttpHeaders, so
            // GetContentHeader's FirstOrDefault() would only see "GET" - check the full set instead.
            CollectionAssert.AreEquivalent(new[] { "GET", "HEAD" }, response.Content.Headers.Allow.ToList());
        });
    }

    [TestMethod]
    public async Task TestHead()
    {
        if (!Engines.IoxideEnabled()) return;

        await RunAsync(async host =>
        {
            var request = host.GetRequest("/file.txt", HttpMethod.Head);

            using var response = await host.GetResponseAsync(request);

            await response.AssertStatusAsync(HttpStatusCode.OK);

            Assert.AreEqual("", await response.GetContentAsync());
            Assert.AreEqual("This is root".Length, response.Content.Headers.ContentLength);
        });
    }

    [TestMethod]
    public async Task TestPrecompressedBrotli()
    {
        if (!Engines.IoxideEnabled()) return;

        await RunAsync(async host =>
        {
            var request = host.GetRequest("/SubDir/subfile.txt");

            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("br"));

            using var response = await host.GetResponseAsync(request);

            await response.AssertStatusAsync(HttpStatusCode.OK);

            Assert.AreEqual("This is sub, compressed with brotli", await response.GetContentAsync());
            Assert.AreEqual("br", response.GetContentHeader("Content-Encoding"));
            Assert.AreEqual("Accept-Encoding", response.GetHeader("Vary"));
        });
    }

    [TestMethod]
    public async Task TestPrecompressedGzip()
    {
        if (!Engines.IoxideEnabled()) return;

        await RunAsync(async host =>
        {
            var request = host.GetRequest("/SubDir/subfile.txt");

            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));

            using var response = await host.GetResponseAsync(request);

            await response.AssertStatusAsync(HttpStatusCode.OK);

            Assert.AreEqual("This is sub, compressed with gzip", await response.GetContentAsync());
            Assert.AreEqual("gzip", response.GetContentHeader("Content-Encoding"));
        });
    }

    [TestMethod]
    public async Task TestPrecompressedPrefersBrotliOverGzip()
    {
        if (!Engines.IoxideEnabled()) return;

        await RunAsync(async host =>
        {
            var request = host.GetRequest("/SubDir/subfile.txt");

            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("br"));
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));

            using var response = await host.GetResponseAsync(request);

            await response.AssertStatusAsync(HttpStatusCode.OK);

            Assert.AreEqual("br", response.GetContentHeader("Content-Encoding"));
        });
    }

    [TestMethod]
    public async Task TestNoAcceptEncodingServesIdentity()
    {
        if (!Engines.IoxideEnabled()) return;

        await RunAsync(async host =>
        {
            using var response = await host.GetResponseAsync("/SubDir/subfile.txt");

            await response.AssertStatusAsync(HttpStatusCode.OK);

            Assert.AreEqual("This is sub", await response.GetContentAsync());
            Assert.IsNull(response.GetContentHeader("Content-Encoding"));
        });
    }

    [TestMethod]
    public async Task TestLargeFileIsServedFromDisk()
    {
        if (!Engines.IoxideEnabled()) return;

        var dir = Directory.CreateTempSubdirectory();

        // AssetCache.DefaultMaxCachedFileBytes is 256 KB - go over it so the asset is read off the ring
        // instead of being served from the baked in-memory response.
        var content = string.Concat(Enumerable.Repeat("0123456789", 30_000));

        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "large.txt"), content);

        var handler = Assets.From(dir.FullName);

        await using var host = await TestHost.RunAsync(handler, engine: ServerEngine.Ioxide);

        for (var i = 0; i < 3; i++)
        {
            using var response = await host.GetResponseAsync("/large.txt");

            await response.AssertStatusAsync(HttpStatusCode.OK);

            Assert.AreEqual(content, await response.GetContentAsync());
        }
    }

    [TestMethod]
    public async Task TestLargeFileIsServedWithASmallWriteSlab()
    {
        if (!Engines.IoxideEnabled()) return;

        // A file goes out in pieces of the write slab less room for the headers, so a slab smaller than that room
        // leaves the pieces at their minimum.
        var dir = Directory.CreateTempSubdirectory();

        var content = string.Concat(Enumerable.Repeat("0123456789", 30_000));

        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "large.txt"), content);

        var port = (ushort)TestHost.NextPort();

        var options = new EngineOptions { Tcp = new TcpTransportOptions { WriteSlabSize = 1024 } };

        var server = IoxideHost.Create(options: options)
                               .Handler(Assets.From(dir.FullName))
                               .Bind(IPAddress.Loopback, port);

        await server.StartAsync();

        try
        {
            using var client = new HttpClient();

            Assert.AreEqual(content, await client.GetStringAsync($"http://127.0.0.1:{port}/large.txt"));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [TestMethod]
    public async Task TestEveryDownloadOverTlsGivesItsReaderBack()
    {
        if (!Engines.IoxideEnabled()) return;

        // Over TLS in BoringSSL each download rents one of the reactor's asset readers. More downloads than the pool
        // has readers, on one reactor, get through only if each gives its reader back.
        var dir = Directory.CreateTempSubdirectory();

        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "small.txt"), "small");

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var options = new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 1 } };

        var server = IoxideHost.Create(options: options)
                               .Handler(Assets.From(dir.FullName))
                               .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key));

        await server.StartAsync();

        try
        {
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true }
            };

            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(5)
            };

            for (var i = 0; i < 40; i++)
            {
                Assert.AreEqual("small", await client.GetStringAsync($"https://localhost:{port}/small.txt"), $"download {i}");
            }
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [TestMethod]
    public async Task TestSlowDownloadsOverTlsDoNotHoldUpOtherFiles()
    {
        if (!Engines.IoxideEnabled()) return;

        // Over TLS in BoringSSL a file is read through the reactor's pool of asset readers, and a download holds its
        // reader until its last flush (MDA2AV/ioxide#720). One reactor, so the stalled downloads share its pool with
        // the request that has to get through.
        var dir = Directory.CreateTempSubdirectory();

        await File.WriteAllBytesAsync(Path.Combine(dir.FullName, "large.bin"), new byte[8 * 1024 * 1024]);
        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "small.txt"), "small");

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var options = new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 1 } };

        var server = IoxideHost.Create(options: options)
                               .Handler(Assets.From(dir.FullName))
                               .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key));

        await server.StartAsync();

        var stalled = new List<IDisposable>();

        try
        {
            for (var i = 0; i < 4; i++)
            {
                stalled.Add(await StartStalledDownloadAsync(port, "/large.bin"));
            }

            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true }
            };

            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(5)
            };

            Assert.AreEqual("small", await client.GetStringAsync($"https://localhost:{port}/small.txt"));
        }
        finally
        {
            foreach (var download in stalled)
            {
                download.Dispose();
            }

            await server.StopAsync();
        }
    }

    [TestMethod]
    public async Task TestChangedFileServesUpdatedContent()
    {
        if (!Engines.IoxideEnabled()) return;

        var dir = Directory.CreateTempSubdirectory();

        var file = Path.Combine(dir.FullName, "file.txt");

        await File.WriteAllTextAsync(file, "This is root");

        var handler = Assets.From(dir.FullName);

        // Edited after the cache snapshot was taken, with a different length so IsFresh's size check fails.
        await File.WriteAllTextAsync(file, "This is the updated content");

        await using var host = await TestHost.RunAsync(handler, engine: ServerEngine.Ioxide);

        using var response = await host.GetResponseAsync("/file.txt");

        await response.AssertStatusAsync(HttpStatusCode.OK);

        Assert.AreEqual("This is the updated content", await response.GetContentAsync());
    }

    [TestMethod]
    public async Task TestPinnedSnapshotIgnoresFilesAddedLater()
    {
        if (!Engines.IoxideEnabled()) return;

        var dir = Directory.CreateTempSubdirectory();

        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "file.txt"), "This is root");

        // Timeout.InfiniteTimeSpan pins the snapshot taken at startup: the tree is never walked
        // again, so a file that appears afterward is not part of the mount.
        var handler = Assets.From(dir.FullName).RefreshInterval(Timeout.InfiniteTimeSpan);

        await using var host = await TestHost.RunAsync(handler, engine: ServerEngine.Ioxide);

        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "added.txt"), "Added after the snapshot");

        using var added = await host.GetResponseAsync("/added.txt");
        await added.AssertStatusAsync(HttpStatusCode.NotFound);

        // The file that was there at startup still serves, so this is a pinned snapshot and not a
        // broken mount.
        using var original = await host.GetResponseAsync("/file.txt");
        await original.AssertStatusAsync(HttpStatusCode.OK);
        Assert.AreEqual("This is root", await original.GetContentAsync());
    }

    [TestMethod]
    public async Task TestZeroIntervalPicksUpFilesAddedLater()
    {
        if (!Engines.IoxideEnabled()) return;

        var dir = Directory.CreateTempSubdirectory();

        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "file.txt"), "This is root");

        // Zero scans on every request, so a file that appears is served by the next one - no wait
        // for an interval to elapse, which is what makes this assertion safe to make immediately.
        var handler = Assets.From(dir.FullName).RefreshInterval(TimeSpan.Zero);

        await using var host = await TestHost.RunAsync(handler, engine: ServerEngine.Ioxide);

        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "added.txt"), "Added after the snapshot");

        using var response = await host.GetResponseAsync("/added.txt");

        await response.AssertStatusAsync(HttpStatusCode.OK);

        Assert.AreEqual("Added after the snapshot", await response.GetContentAsync());
    }

    [TestMethod]
    public void TestNegativeRefreshIntervalIsRejected()
    {
        if (!Engines.IoxideEnabled()) return;

        var dir = Directory.CreateTempSubdirectory();

        // Not -1 milliseconds: that value IS Timeout.InfiniteTimeSpan, and means "never rescan".
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => Assets.From(dir.FullName).RefreshInterval(TimeSpan.FromSeconds(-1)));
    }

    [TestMethod]
    public void TestChaining()
    {
        if (!Engines.IoxideEnabled()) return;

        var dir = Directory.CreateTempSubdirectory();

        Chain.Works(Assets.From(dir.FullName));
    }

    [TestMethod]
    public async Task TestLargeFileIsServedWithASmallSegmentedWriteSlab()
    {
        if (!Engines.IoxideEnabled()) return;

        // Segmented: a piece that does not fit the slab after the head goes to a segment, which has to go out after it.
        var dir = Directory.CreateTempSubdirectory();

        var content = string.Concat(Enumerable.Repeat("0123456789", 30_000));

        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "large.txt"), content);

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var plain = (ushort)TestHost.NextPort();
        var secure = (ushort)TestHost.NextPort();

        var options = new EngineOptions { Tcp = new TcpTransportOptions { WriteSlabSize = 1024, WriteOverflow = ioxide.WriteOverflowStrategy.Segmented } };

        var server = IoxideHost.Create(options: options)
                               .Handler(Assets.From(dir.FullName))
                               .Bind(IPAddress.Loopback, plain)
                               .Bind(IPAddress.Loopback, secure, new FileCertificateProvider(certificate, key));

        await server.StartAsync();

        try
        {
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true }
            };

            using var client = new HttpClient(handler);

            for (var i = 0; i < 3; i++)
            {
                Assert.AreEqual(content, await client.GetStringAsync($"http://127.0.0.1:{plain}/large.txt"));
                Assert.AreEqual(content, await client.GetStringAsync($"https://localhost:{secure}/large.txt"));
            }
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [TestMethod]
    public async Task TestFilePieceFollowsTheWriteSlab()
    {
        if (!Engines.IoxideEnabled()) return;

        // The slab less room for the head, and 4 KiB at least, registered on the reactor for content that writes a file.
        Assert.AreEqual(12 * 1024, await FilePieceAsync(null));
        Assert.AreEqual(60 * 1024, await FilePieceAsync(64 * 1024));
        Assert.AreEqual(4 * 1024, await FilePieceAsync(1024));
    }

    private static async Task<int> FilePieceAsync(int? writeSlabSize)
    {
        var options = writeSlabSize != null ? new EngineOptions { Tcp = new TcpTransportOptions { WriteSlabSize = writeSlabSize.Value } } : null;

        var piece = Inline.Create().Get(() => IoxideReactor.Current.GetService<IoxideFilePiece>().Size);

        var port = (ushort)TestHost.NextPort();

        var server = IoxideHost.Create(options: options).Handler(piece).Bind(IPAddress.Loopback, port);

        await server.StartAsync();

        try
        {
            using var client = new HttpClient();

            return int.Parse(await client.GetStringAsync($"http://127.0.0.1:{port}/"));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [TestMethod]
    public async Task TestFileCutShortEndsTheConnection()
    {
        await RunCutShortAsync(tls: false, kernelTls: false);
    }

    [TestMethod]
    public async Task TestFileCutShortEndsTheConnectionOverTls()
    {
        await RunCutShortAsync(tls: true, kernelTls: false);
    }

    [TestMethod]
    public async Task TestFileCutShortEndsTheConnectionOverKernelTls()
    {
        await RunCutShortAsync(tls: true, kernelTls: true);
    }

    [TestMethod]
    public async Task TestFileGoneBeforeItsBodyEndsTheConnection()
    {
        await RunCutShortAsync(tls: false, kernelTls: false, gone: true);
    }

    // A file cut short in place, as an editor or a copy over it does, under the descriptor the snapshot holds: the head
    // still declares the length the snapshot read, and a body that can't reach it must end the connection, rather than
    // leave the client waiting for bytes that never come. With gone, the file leaves the snapshot after the head.
    private static async Task RunCutShortAsync(bool tls, bool kernelTls, bool gone = false)
    {
        if (!Engines.IoxideEnabled()) return;

        if (kernelTls && !IoxideKernelTls.Available())
        {
            Assert.Inconclusive("The kernel's tls module is not loaded.");
        }

        var dir = Directory.CreateTempSubdirectory();

        var file = Path.Combine(dir.FullName, "large.bin");

        await File.WriteAllBytesAsync(file, new byte[300_000]);

        // Pinned, so the snapshot keeps the length it read at the start; with gone, checked on every request.
        IHandlerBuilder handler = gone
            ? new RemovingHandler(Assets.From(dir.FullName).RefreshInterval(TimeSpan.Zero).Build(), file).Wrap()
            : Assets.From(dir.FullName).RefreshInterval(Timeout.InfiniteTimeSpan);

        var port = (ushort)TestHost.NextPort();

        var options = new EngineOptions { Tcp = new TcpTransportOptions { TxKernelTls = kernelTls } };

        var server = IoxideHost.Create(options: options).Handler(handler);

        if (tls)
        {
            var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

            // kTLS pins TLS 1.3.
            var protocols = kernelTls ? SslProtocols.Tls13 : SslProtocols.Tls12 | SslProtocols.Tls13;

            server.Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), protocols, httpProtocols: HttpProtocols.Http1);
        }
        else
        {
            server.Bind(IPAddress.Loopback, port);
        }

        await server.StartAsync();

        // The server stops inside the capture, so whatever its reactor reports is in.
        var stderr = await IoxideStandardError.CaptureAsync(async () =>
        {
            try
            {
                if (!gone)
                {
                    await using var cut = new FileStream(file, FileMode.Open, FileAccess.Write);

                    cut.SetLength(100_000);
                }

                using var client = new TcpClient();

                await client.ConnectAsync(IPAddress.Loopback, port);

                Stream stream = client.GetStream();

                if (tls)
                {
                    var secure = new SslStream(stream, false, (_, _, _, _) => true);

                    await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" });

                    stream = secure;
                }

                await stream.WriteAsync("GET /large.bin HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray());
                await stream.FlushAsync();

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

                var buffer = new byte[16 * 1024];
                var received = 0L;

                try
                {
                    int read;

                    while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                    {
                        received += read;
                    }
                }
                catch (IOException)
                {
                    // reset rather than closed: ended either way
                }
                catch (OperationCanceledException)
                {
                    Assert.Fail($"The connection was left open after {received} bytes, short of the 300,000 its head declared");
                }

                Assert.IsLessThan(300_000L, received);
            }
            finally
            {
                await server.StopAsync();
            }
        });

        // A fault of the server's, which ioxide reports, rather than a client that left.
        Assert.Contains("System.IO.IOException: The file", stderr, "The short file was not reported");
    }

    /// <summary>Removes the file once the files handler has framed its head, and has the handler see the tree change.</summary>
    private sealed class RemovingHandler(IHandler files, string file) : IHandler
    {
        public ValueTask PrepareAsync(IServer server) => files.PrepareAsync(server);

        public async ValueTask<IResponse?> HandleAsync(IRequest request)
        {
            var response = await files.HandleAsync(request);

            File.Delete(file);

            // asked again, the handler finds the tree changed and rebuilds its snapshot without the file
            await files.HandleAsync(request);

            return response;
        }
    }

    [TestMethod]
    public async Task TestFileCutShortResetsItsHttp2Stream()
    {
        await RunCutShortThroughTheReadersAsync(HttpVersion.Version20);
    }

    [TestMethod]
    public async Task TestFileCutShortResetsItsHttp3Stream()
    {
        await RunCutShortThroughTheReadersAsync(HttpVersion.Version30);
    }

    [TestMethod]
    public async Task TestFileCutShortFailsItsCompressedResponse()
    {
        // Compressed, the body is chunked and declares no length, so one cut short would pass for a whole, shorter file.
        await RunCutShortThroughTheReadersAsync(HttpVersion.Version11, compressed: true);
    }

    [TestMethod]
    public async Task TestFileCutShortFailsItsRangeResponse()
    {
        // A range the file no longer reaches: the ranged content reads it from its start, and finds its end first.
        await RunCutShortThroughTheReadersAsync(HttpVersion.Version11, range: new RangeHeaderValue(200_000, 299_999));
    }

    [TestMethod]
    public async Task TestARangeGoesOutPieceByPiece()
    {
        if (!Engines.IoxideEnabled()) return;

        // Flushed as it is read, a range of a file cut short reaches its client up to the cut; staged whole, none of it does.
        var dir = Directory.CreateTempSubdirectory();

        var file = Path.Combine(dir.FullName, "large.bin");

        await File.WriteAllBytesAsync(file, new byte[300_000]);

        var port = (ushort)TestHost.NextPort();

        var server = IoxideHost.Create()
                               .Handler(Assets.From(dir.FullName).RefreshInterval(Timeout.InfiniteTimeSpan))
                               .RangeSupport()
                               .Bind(IPAddress.Loopback, port);

        await server.StartAsync();

        try
        {
            await using (var cut = new FileStream(file, FileMode.Open, FileAccess.Write))
            {
                cut.SetLength(100_000);
            }

            using var client = new TcpClient();

            await client.ConnectAsync(IPAddress.Loopback, port);

            var stream = client.GetStream();

            await stream.WriteAsync("GET /large.bin HTTP/1.1\r\nHost: localhost\r\nRange: bytes=0-299999\r\n\r\n"u8.ToArray());

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var buffer = new byte[16 * 1024];
            var received = 0L;

            try
            {
                int read;

                while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    received += read;
                }
            }
            catch (IOException)
            {
                // reset rather than closed: ended either way
            }

            Assert.IsGreaterThan(100_000L, received, "The range was not sent as it was read");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    // The same cut through the asset readers: HTTP/2 and HTTP/3 reset the stream, and HTTP/1.1 fails the response.
    private static async Task RunCutShortThroughTheReadersAsync(Version version, bool compressed = false, RangeHeaderValue? range = null)
    {
        if (!Engines.IoxideEnabled()) return;

        var http3 = version == HttpVersion.Version30;

        if (http3 && !QuicConnection.IsSupported)
        {
            Assert.Inconclusive("QUIC is not supported on this machine (msquic missing).");
        }

        var dir = Directory.CreateTempSubdirectory();

        var file = Path.Combine(dir.FullName, "large.txt");

        await File.WriteAllBytesAsync(file, new byte[300_000]);

        var port = (ushort)TestHost.NextPort();

        var server = IoxideHost.Create().Handler(Assets.From(dir.FullName).RefreshInterval(Timeout.InfiniteTimeSpan));

        if (compressed)
        {
            server.Compression(CompressedContent.Empty().Add(new GzipAlgorithm()));
        }

        if (range != null)
        {
            server.RangeSupport();
        }

        if (http3)
        {
            var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

            server.Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), httpProtocols: HttpProtocols.Http3);
        }
        else
        {
            server.Bind(IPAddress.Loopback, port, HttpProtocols.Http1AndHttp2);
        }

        await server.StartAsync();

        try
        {
            await using (var cut = new FileStream(file, FileMode.Open, FileAccess.Write))
            {
                cut.SetLength(100_000);
            }

            using var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip,
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            };

            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

            // 127.0.0.1: a loopback binding isn't reachable through ::1 over HTTP/3 (see Http3Tests).
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{(http3 ? "https" : "http")}://127.0.0.1:{port}/large.txt")
            {
                Version = version,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };

            request.Headers.Range = range;

            var failure = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                using var response = await client.SendAsync(request);
            }, "The answer cut short passed for whole, or left the client waiting");

            if (version != HttpVersion.Version11)
            {
                var reset = failure.InnerException as HttpProtocolException;

                Assert.IsNotNull(reset, $"The stream was not reset: {failure}");

                // INTERNAL_ERROR, H3_INTERNAL_ERROR
                Assert.AreEqual(http3 ? 0x102L : 0x2L, reset.ErrorCode);
            }
        }
        finally
        {
            await server.StopAsync();
        }
    }

    private static async ValueTask RunAsync(Func<TestHost, ValueTask> logic)
    {
        var dir = Directory.CreateTempSubdirectory();

        var rootFile = Path.Combine(dir.FullName, "file.txt");

        await File.WriteAllTextAsync(rootFile, "This is root");

        var subDir = dir.CreateSubdirectory("SubDir");

        var subFile = Path.Combine(subDir.FullName, "subfile.txt");

        await File.WriteAllTextAsync(subFile, "This is sub");

        var subFileBrotli = Path.Combine(subDir.FullName, "subfile.txt.br");

        await File.WriteAllTextAsync(subFileBrotli, "This is sub, compressed with brotli");

        // The sibling extension follows the algorithm's FileExtension ("gz"), matching the regular handler.
        var subFileGzip = Path.Combine(subDir.FullName, "subfile.txt.gz");

        await File.WriteAllTextAsync(subFileGzip, "This is sub, compressed with gzip");

        var handler = Assets.From(dir.FullName)
                            .AllowPrecompressed([new BrotliAlgorithm(), new GzipAlgorithm()], '.');

        await using var host = await TestHost.RunAsync(handler, engine: ServerEngine.Ioxide);

        await logic(host);
    }

    // Asks for the file over TLS with a small receive window, reads until the head is in - so the body is on its
    // way - and stops reading.
    private static async Task<IDisposable> StartStalledDownloadAsync(ushort port, string path)
    {
        var client = new TcpClient
        {
            ReceiveBufferSize = 4096
        };

        await client.ConnectAsync(IPAddress.Loopback, port);

        var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);

        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" });

        await tls.WriteAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost\r\n\r\n"));
        await tls.FlushAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var buffer = new byte[1024];
        var head = new StringBuilder();

        while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await tls.ReadAsync(buffer, timeout.Token);

            Assert.AreNotEqual(0, read, "The download ended before its head was in");

            head.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        Assert.IsTrue(head.ToString().StartsWith("HTTP/1.1 200", StringComparison.Ordinal), head.ToString());

        return new StalledDownload(client, tls);
    }

    private sealed class StalledDownload(TcpClient client, SslStream tls) : IDisposable
    {
        public void Dispose()
        {
            tls.Dispose();
            client.Dispose();
        }
    }

}
