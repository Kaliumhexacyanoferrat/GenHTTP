using System.Net;
using System.Net.Security;
using System.Net.Quic;
using System.Net.Sockets;
using System.Runtime.Versioning;

using GenHTTP.Api.Infrastructure;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.Functional;
using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;

using Host = GenHTTP.Engine.Ioxide.Host;
using IoxideServer = GenHTTP.Engine.Ioxide.Infrastructure.Server;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// HTTP/3 over QUIC, which shares a port number with the TCP transports but not a socket.
/// </summary>
[TestClass]
public sealed class Http3Tests
{

    [IoxideTestMethod]
    public async Task TestHttp3ServesRequests()
    {
        if (!QuicConnection.IsSupported)
        {
            Assert.Inconclusive("QUIC is not supported on this machine (msquic missing).");
        }

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                                  httpProtocols: HttpProtocols.Http3);

        await server.StartAsync();

        try
        {
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            };

            using var client = new HttpClient(handler)
            {
                DefaultRequestVersion = HttpVersion.Version30,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };

            using var response = await client.GetAsync($"https://127.0.0.1:{port}/ok");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(HttpVersion.Version30, response.Version);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestHttp3OnlyBindsNoTcpListener()
    {
        // Naming Http3 alone for a port is taken literally: ResolveTcpPorts leaves it out, so no
        // TCP listener is bound and no TLS service is built for it on any reactor.
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                                  httpProtocols: HttpProtocols.Http3);

        await server.StartAsync();

        try
        {
            using var probe = new TcpClient();

            var connect = await Assert.ThrowsExactlyAsync<SocketException>(
                async () => await probe.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.AreEqual(SocketError.ConnectionRefused, connect.SocketErrorCode);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestHttp3OnlyStillRotatesItsCertificate()
    {
        // Rotation must not depend on a TCP TLS registry, which an HTTP/3-only server never builds.
        var dir = IoxideCertificates.Isolated();

        var (certificate, key) = IoxideCertificates.Create("localhost", dir);

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                                  httpProtocols: HttpProtocols.Http3);

        await server.StartAsync();

        try
        {
            IoxideCertificates.Create("localhost", dir);

            (server.Instance as IoxideServer)!.ReloadCertificates();
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestHttp3HostCertificatesRotateOnARunningServer()
    {
        if (!QuicConnection.IsSupported)
        {
            Assert.Inconclusive("QUIC is not supported on this machine (msquic missing).");
        }

        var dir = IoxideCertificates.Isolated();

        var (defaultCertificate, defaultKey) = IoxideCertificates.Create("localhost", dir);
        var (alpha, alphaKey) = IoxideCertificates.Create("alpha.localhost", dir);

        var certificates = new HostCertificateProvider(defaultCertificate, defaultKey).Add("alpha.localhost", alpha, alphaKey);

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, certificates, httpProtocols: HttpProtocols.Http3);

        await server.StartAsync();

        try
        {
            var before = await CertificateAsync(port, "alpha.localhost");

            Assert.AreEqual("CN=alpha.localhost", before.Subject, "the name was not served its own certificate");

            IoxideCertificates.Create("alpha.localhost", dir);

            // A name added too, which only a reload that asks the provider again can know of.
            var (beta, betaKey) = IoxideCertificates.Create("beta.localhost", dir);

            certificates.Add("beta.localhost", beta, betaKey);

            (server.Instance as IoxideServer)!.ReloadCertificates();

            var after = await CertificateAsync(port, "alpha.localhost");

            Assert.AreEqual("CN=alpha.localhost", after.Subject, "the name lost its own certificate");
            Assert.AreNotEqual(before.Serial, after.Serial, "the name is still served the certificate it started with");

            Assert.AreEqual("CN=beta.localhost", (await CertificateAsync(port, "beta.localhost")).Subject, "the name added after startup is not served");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestHttp3SharesItsPortNumberWithTcp()
    {
        // The arrangement a browser can actually reach: TCP and QUIC on the same port number, since
        // browsers connect over TCP and move to QUIC only once Alt-Svc points them there.
        if (!QuicConnection.IsSupported)
        {
            Assert.Inconclusive("QUIC is not supported on this machine (msquic missing).");
        }

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                                  httpProtocols: HttpProtocols.All);

        await server.StartAsync();

        try
        {
            foreach (var version in new[] { HttpVersion.Version11, HttpVersion.Version20, HttpVersion.Version30 })
            {
                using var handler = new SocketsHttpHandler
                {
                    SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
                };

                using var client = new HttpClient(handler)
                {
                    DefaultRequestVersion = version,
                    DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
                };

                using var response = await client.GetAsync($"https://127.0.0.1:{port}/ok");

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"HTTP/{version} was not served");
                Assert.AreEqual(version, response.Version);
            }
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestHttp3StreamsTheRequestBody()
    {
        // Large enough to arrive in many chunks, which the handler reads through the body reader
        // ioxide hands the driver - an echo that comes back whole proves none went missing. Sent
        // without a content-length, as a client streams an upload, so the handler must still see it.
        if (!QuicConnection.IsSupported)
        {
            Assert.Inconclusive("QUIC is not supported on this machine (msquic missing).");
        }

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var echo = Inline.Create().Post(async (Stream body) =>
        {
            var copy = new MemoryStream();
            var buffer = new byte[8192];

            // not CopyToAsync: its ConfigureAwait(false) resumes off the reactor, where the body
            // reader must not be called
            int read;

            while ((read = await body.ReadAsync(buffer)) > 0)
            {
                copy.Write(buffer, 0, read);
            }

            copy.Seek(0, SeekOrigin.Begin);

            return copy;
        });

        var server = Host.Create()
                         .Handler(echo)
                         .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                               httpProtocols: HttpProtocols.Http3);

        await server.StartAsync();

        try
        {
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            };

            using var client = new HttpClient(handler)
            {
                DefaultRequestVersion = HttpVersion.Version30,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };

            var payload = new byte[256 * 1024];
            new Random(42).NextBytes(payload);

            using var content = new UnknownLengthContent(payload);

            using var response = await client.PostAsync($"https://127.0.0.1:{port}/", content);

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(HttpVersion.Version30, response.Version);

            CollectionAssert.AreEqual(payload, await response.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestHttp3DropsAHandshakeThatOutlastsItsTimeout()
    {
        if (!QuicConnection.IsSupported)
        {
            Assert.Inconclusive("QUIC is not supported on this machine (msquic missing).");
        }

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var options = new EngineOptions { Quic = new QuicTransportOptions { HandshakeTimeoutMs = 200 } };

        var server = Host.Create(options: options)
                         .Handler(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))))
                         .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                               httpProtocols: HttpProtocols.Http3);

        await server.StartAsync();

        try
        {
            // A client that takes a second over the server's certificate holds its handshake open that long, which the
            // default of 10 s would wait out. Short, as the client retries a failed connection and holds each one again.
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, _, _, _) =>
                    {
                        Thread.Sleep(TimeSpan.FromSeconds(1));
                        return true;
                    },
                },
            };

            using var client = new HttpClient(handler)
            {
                DefaultRequestVersion = HttpVersion.Version30,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };

            // Any failure to connect fails the request, so the server has to say it was its timeout.
            var stderr = await IoxideStandardError.CaptureAsync(async () =>
                await Assert.ThrowsAsync<HttpRequestException>(async () => await client.GetAsync($"https://127.0.0.1:{port}/ok")));

            Assert.Contains("ERR_HANDSHAKE_TIMEOUT", stderr, "the request failed, but not on the server's handshake timeout");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    [SupportedOSPlatform("linux")]
    public async Task TestHttp3AdvertisesTheQpackOptions()
    {
        if (!QuicConnection.IsSupported)
        {
            Assert.Inconclusive("QUIC is not supported on this machine (msquic missing).");
        }

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var options = new EngineOptions { Http3 = new Http3Options { QpackDynamicTableCapacity = 4096, QpackBlockedStreams = 100 } };

        var server = Host.Create(options: options)
                         .Handler(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))))
                         .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                               httpProtocols: HttpProtocols.Http3);

        await server.StartAsync();

        try
        {
            await using var connection = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, port),
                DefaultStreamErrorCode = 0x100, // H3_NO_ERROR
                DefaultCloseErrorCode = 0x100,
                MaxInboundUnidirectionalStreams = 3,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions
                {
                    ApplicationProtocols = [SslApplicationProtocol.Http3],
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                },
            });

            // The client's control stream, with SETTINGS of its own and none in them: the server opens its streams once
            // the client has sent something.
            await using var control = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional);

            await control.WriteAsync(new byte[] { 0x00, 0x04, 0x00 });

            var settings = await ReadSettingsAsync(connection);

            Assert.AreEqual(4096, settings.GetValueOrDefault(0x01), "SETTINGS_QPACK_MAX_TABLE_CAPACITY");
            Assert.AreEqual(100, settings.GetValueOrDefault(0x07), "SETTINGS_QPACK_BLOCKED_STREAMS");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestHttp3LoopbackBindingLeavesOtherAddressesFree()
    {
        // As BindingTests checks for TCP: the QUIC listener of a loopback binding holds its port on 127.0.0.1 alone, so
        // another address of this machine (all of 127.0.0.0/8 is loopback on Linux) can still bind it, which it can't
        // once a listener holds every address. Checked with a bind: a QUIC client can't tell, as a listener on every
        // address answers a datagram to 127.0.0.2 from 127.0.0.1.
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                                  httpProtocols: HttpProtocols.Http3);

        await server.StartAsync();

        try
        {
            Assert.IsFalse(CanBindUdp(IPAddress.Loopback, port), "the listener does not hold its own address");

            Assert.IsTrue(CanBindUdp(IPAddress.Parse("127.0.0.2"), port), "the port is held on more than the bound address");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestAnHttp3PortServedAlreadyFailsTheStart()
    {
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var first = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                                 httpProtocols: HttpProtocols.Http3);

        await first.StartAsync();

        try
        {
            // only the UDP port is served, by sockets the second's could share it with through SO_REUSEPORT
            var second = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                                      httpProtocols: HttpProtocols.Http3);

            var e = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await second.StartAsync());

            Assert.AreEqual(SocketError.AddressAlreadyInUse, (e.InnerException as SocketException)?.SocketErrorCode);

            await second.StopAsync();
        }
        finally
        {
            await first.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestAnHttp3PortTakenAlreadyFailsTheStart()
    {
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        // a UDP socket with SO_REUSEADDR and SO_REUSEPORT shares its port with any socket that sets either: only a check
        // that sets neither finds it
        using var taken = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

        taken.SetRawSocketOption(1, 2, BitConverter.GetBytes(1)); // SOL_SOCKET, SO_REUSEADDR
        taken.SetRawSocketOption(1, 15, BitConverter.GetBytes(1)); // SOL_SOCKET, SO_REUSEPORT
        taken.Bind(new IPEndPoint(IPAddress.Loopback, port));

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                                  httpProtocols: HttpProtocols.Http3);

        var e = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await server.StartAsync());

        Assert.AreEqual(SocketError.AddressAlreadyInUse, (e.InnerException as SocketException)?.SocketErrorCode);

        await server.StopAsync();
    }

    [IoxideTestMethod]
    public async Task TestHttp3RestartsOnItsPort()
    {
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                                  httpProtocols: HttpProtocols.Http3);

        await server.StartAsync();

        try
        {
            // the stopped reactors' UDP sockets stay bound until the kernel tears their rings down, about 50 ms later
            await server.RestartAsync();

            Assert.IsFalse(CanBindUdp(IPAddress.Loopback, port), "the restarted server does not hold its port");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    private static bool CanBindUdp(IPAddress address, ushort port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

        try
        {
            socket.Bind(new IPEndPoint(address, port));
            return true;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return false;
        }
    }

    // The certificate an HTTP/3 client is served for a name, which it sends as SNI: the Host header's, over QUIC too.
    private static async Task<(string Subject, string Serial)> CertificateAsync(ushort port, string host)
    {
        (string Subject, string Serial)? served = null;

        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    served = certificate is not null ? (certificate.Subject, certificate.GetSerialNumberString()) : null;
                    return true;
                },
            },
        };

        using var client = new HttpClient(handler);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{port}/ok")
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        request.Headers.Host = host;

        using var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        return served ?? throw new InvalidOperationException($"Port {port} served no certificate for {host}.");
    }

    // The SETTINGS frame the server's control stream opens with, one of the unidirectional streams it opens itself
    // (RFC 9114 6.2.1, 7.2.4). Closes the connection once read.
    [SupportedOSPlatform("linux")]
    private static async Task<Dictionary<long, long>> ReadSettingsAsync(QuicConnection connection)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Kept open until the settings are read: a QPACK stream the client stops reading is a connection error.
        var streams = new List<QuicStream>();

        try
        {
            while (true)
            {
                var stream = await connection.AcceptInboundStreamAsync(timeout.Token);

                streams.Add(stream);

                if (await ReadVarIntAsync(stream, timeout.Token) != 0x00)
                {
                    continue;
                }

                Assert.AreEqual(0x04, await ReadVarIntAsync(stream, timeout.Token), "the control stream does not open with SETTINGS");

                var payload = new byte[await ReadVarIntAsync(stream, timeout.Token)];

                await stream.ReadExactlyAsync(payload, timeout.Token);

                var settings = new Dictionary<long, long>();

                for (var offset = 0; offset < payload.Length;)
                {
                    var id = ReadVarInt(payload, ref offset);

                    settings[id] = ReadVarInt(payload, ref offset);
                }

                return settings;
            }
        }
        finally
        {
            // With H3_NO_ERROR, before any stream goes: a critical stream closed on an open connection is an error the
            // server reports.
            await connection.CloseAsync(0x100);

            foreach (var stream in streams)
            {
                await stream.DisposeAsync();
            }
        }
    }

    // A QUIC variable-length integer: the top two bits of the first byte give its length (RFC 9000 16).
    private static async Task<long> ReadVarIntAsync(Stream stream, CancellationToken token)
    {
        var bytes = new byte[8];

        await stream.ReadExactlyAsync(bytes.AsMemory(0, 1), token);

        var length = 1 << (bytes[0] >> 6);

        await stream.ReadExactlyAsync(bytes.AsMemory(1, length - 1), token);

        var offset = 0;

        return ReadVarInt(bytes, ref offset);
    }

    private static long ReadVarInt(byte[] bytes, ref int offset)
    {
        var length = 1 << (bytes[offset] >> 6);

        long value = bytes[offset] & 0x3f;

        for (var i = 1; i < length; i++)
        {
            value = (value << 8) | bytes[offset + i];
        }

        offset += length;

        return value;
    }

    private static IServerHost Build()
        => Host.Create()
               .Handler(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))));

}
