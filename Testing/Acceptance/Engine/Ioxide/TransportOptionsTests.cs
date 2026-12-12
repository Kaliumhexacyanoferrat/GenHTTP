using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

using GenHTTP.Api.Infrastructure;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;
using GenHTTP.Modules.Layouting.Provider;

using ioxide;

using Host = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// The transport tuning in <see cref="EngineOptions"/>: what it changes where a client can see it, and that the reactors
/// are given it where no client can.
/// </summary>
[TestClass]
public sealed class TransportOptionsTests
{

    [IoxideTestMethod]
    public async Task TestTuningNoClientCanSeeReachesTheReactor()
    {
        // Incremental too, whose effect only a kernel that has it shows (TestIncrementalReceiveShedsConnectionsPastItsCap).
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var incremental = new IncrementalOptions { MaxConnections = 64 };

        var options = new EngineOptions
        {
            Reactor = new ReactorOptions { ReactorCount = 1, Incremental = incremental },
            Tcp = new TcpTransportOptions { ListenBacklog = 77, PoolMax = 7 },
            Quic = new QuicTransportOptions { Routing = QuicRouting.KernelFilter, PinMigratedPeers = false, SocketBufferBytes = 256 * 1024 },
        };

        Reactor? reactor = null;

        var port = (ushort)TestHost.NextPort();

        var server = Host.Create(r => reactor = r, options)
                         .Handler(Ok())
                         .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), httpProtocols: HttpProtocols.All);

        await server.StartAsync();

        try
        {
            Assert.IsNotNull(reactor);

            var config = IoxideReactorConfig.Of(reactor);

            Assert.AreEqual(77, config.Tcp?.ListenBacklog);
            Assert.AreEqual(7, config.Tcp?.PoolMax);
            Assert.AreEqual(incremental, config.Incremental);

            Assert.AreEqual(QuicRouting.KernelFilter, config.Quic?.Routing);
            Assert.IsFalse(config.Quic?.PinMigratedPeers);
            Assert.AreEqual(256 * 1024, config.Udp?.SocketBufferBytes);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestLargeResponsesGoOutWholeWithZeroCopyAndSegmentedOverflow()
    {
        // A response many times the write slab spills into segments, and one that fits the slab goes out zero-copy, over
        // TLS in userspace as well, whose records are sent the same way.
        var large = string.Concat(Enumerable.Range(0, 100_000).Select(i => i.ToString("D7")));

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var options = new EngineOptions
        {
            Reactor = new ReactorOptions { ReactorCount = 1 },
            Tcp = new TcpTransportOptions { ZeroCopySend = true, WriteOverflow = WriteOverflowStrategy.Segmented },
        };

        Reactor? reactor = null;

        var plain = (ushort)TestHost.NextPort();
        var secure = (ushort)TestHost.NextPort();

        var server = Host.Create(r => reactor = r, options)
                         .Handler(Ok().Add("large", Content.From(Resource.FromString(large))))
                         .Bind(IPAddress.Loopback, plain)
                         .Bind(IPAddress.Loopback, secure, new FileCertificateProvider(certificate, key));

        await server.StartAsync();

        try
        {
            Assert.IsNotNull(reactor);

            var config = IoxideReactorConfig.Of(reactor);

            Assert.IsTrue(config.Tcp?.ZeroCopySend);
            Assert.AreEqual(WriteOverflowStrategy.Segmented, config.Tcp?.WriteOverflow);

            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            };

            using var client = new HttpClient(handler);

            foreach (var origin in new[] { $"http://127.0.0.1:{plain}", $"https://localhost:{secure}" })
            {
                Assert.AreEqual("ok", await client.GetStringAsync($"{origin}/ok"));
                Assert.AreEqual(large, await client.GetStringAsync($"{origin}/large"));
            }
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestIncrementalReceiveShedsConnectionsPastItsCap()
    {
        // A buffer ring per connection takes IOU_PBUF_RING_INC, which Linux has had since 6.12.
        if (Environment.OSVersion.Version < new Version(6, 12))
        {
            Assert.Inconclusive("Incremental receive needs Linux 6.12 or later.");
        }

        var options = new EngineOptions
        {
            Reactor = new ReactorOptions { ReactorCount = 1, Incremental = new IncrementalOptions { MaxConnections = 1 } },
        };

        var port = (ushort)TestHost.NextPort();

        var server = Host.Create(options: options).Handler(Ok()).Bind(IPAddress.Loopback, port);

        await server.StartAsync();

        try
        {
            // The first connection takes the one ring there is, and holds it while it stays open.
            using (var first = await ConnectAsync(port))
            {
                Assert.IsTrue(await IsServedAsync(first), "the first connection was not served");

                // So the next one is closed as it is accepted, unanswered.
                using var second = await ConnectAsync(port);

                Assert.IsFalse(await IsServedAsync(second), "a connection past the cap was served");
            }

            // Its ring is given back as the first one closes, for the next to take.
            var served = false;

            for (var attempt = 0; attempt < 50 && !served; attempt++)
            {
                using var next = await ConnectAsync(port);

                served = await IsServedAsync(next);

                if (!served)
                {
                    await Task.Delay(100);
                }
            }

            Assert.IsTrue(served, "the ring of a closed connection was not given back");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    private static LayoutBuilder Ok() => Layout.Create().Add("ok", Content.From(Resource.FromString("ok")));

    private static async Task<TcpClient> ConnectAsync(ushort port)
    {
        var client = new TcpClient();

        await client.ConnectAsync(IPAddress.Loopback, port);

        return client;
    }

    // Asks for /ok and keeps the connection open: true once the answer is in, false if the server closed it instead.
    private static async Task<bool> IsServedAsync(TcpClient client)
    {
        var stream = client.GetStream();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        try
        {
            await stream.WriteAsync("GET /ok HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray(), timeout.Token);

            var buffer = new byte[4096];
            var received = new StringBuilder();

            while (true)
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);

                if (read == 0)
                {
                    return false;
                }

                received.Append(Encoding.ASCII.GetString(buffer, 0, read));

                if (received.ToString().EndsWith("\r\n\r\nok", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch (IOException)
        {
            // reset, having closed with the request unread
            return false;
        }
    }

}
