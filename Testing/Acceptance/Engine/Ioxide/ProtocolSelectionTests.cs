using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

using GenHTTP.Api.Infrastructure;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;

using Host = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// Which protocol a port speaks: over cleartext the HTTP/2 connection preface decides, over TLS what
/// ALPN settles on.
/// </summary>
[TestClass]
public sealed class ProtocolSelectionTests
{
    private static readonly byte[] Preface = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray();

    // HTTP/2 frame types and flags (RFC 9113 6)
    private const byte Data = 0x0, Headers = 0x1, RstStream = 0x3, Settings = 0x4, GoAway = 0x7;

    private const byte EndStream = 0x1, Ack = 0x1, EndHeaders = 0x4;

    [IoxideTestMethod]
    public async Task TestOneSocketServesBothWhenThePortAsksForBoth()
    {
        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, HttpProtocols.Http1AndHttp2);

        await server.StartAsync();

        try
        {
            Assert.AreEqual(HttpVersion.Version11, await VersionServedAsync(port, HttpVersion.Version11));
            Assert.AreEqual(HttpVersion.Version20, await VersionServedAsync(port, HttpVersion.Version20));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestHttp2OnlyPortTurnsAwayHttp1()
    {
        // Not HTTP/2 on a port that does not serve HTTP/1.1 either: closed, rather than answered
        // with a protocol the endpoint was configured not to speak.
        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, HttpProtocols.Http2);

        await server.StartAsync();

        try
        {
            Assert.AreEqual(HttpVersion.Version20, await VersionServedAsync(port, HttpVersion.Version20));

            await Assert.ThrowsExactlyAsync<HttpRequestException>(async () => await VersionServedAsync(port, HttpVersion.Version11));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestHttp1IsWhatAPortServesByDefault()
    {
        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port);

        await server.StartAsync();

        try
        {
            Assert.AreEqual(HttpVersion.Version11, await VersionServedAsync(port, HttpVersion.Version11));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    [DataRow("OPTIONS / HTTP/1.0\r\n\r\n", 0)] // HAProxy's default health check, which passes only with a Host header added
    [DataRow("GET /ok HTTP/1.1\r\n\r\n", 0)]
    [DataRow("PUT /ok HTTP/1.0\r\n\r\n", 0)] // starts as the preface does
    [DataRow("PUT /ok HTTP/1.0\r\n\r\n", 1)] // "P" first, on its own, so the port has to wait for more
    public async Task TestARequestShorterThanThePrefaceIsAnswered(string request, int split)
    {
        // The client keeps its side open, so the bytes it sent are all the port has to tell HTTP/1.x from HTTP/2 by. None
        // has the Host header GenHTTP requires, on HTTP/1.0 too: a fast 400, rather than silence until the read timeout.
        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, HttpProtocols.Http1AndHttp2);

        await server.StartAsync();

        try
        {
            using var client = new TcpClient { NoDelay = true };

            await client.ConnectAsync(IPAddress.Loopback, port);

            var stream = client.GetStream();

            await SendAsync(stream, request, split);

            StringAssert.StartsWith(await ReadHeadAsync(stream), "HTTP/1.1 400");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    [DataRow(1)] // byte by byte
    [DataRow(14)] // "PRI * HTTP/2.0", then the rest
    [DataRow(18)] // "PRI * HTTP/2.0\r\n\r\n", which reads as a whole HTTP/1.x request, then the rest
    public async Task TestPriorKnowledgeIsServedWhenThePrefaceArrivesInPieces(int piece)
    {
        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, HttpProtocols.Http1AndHttp2);

        await server.StartAsync();

        try
        {
            using var client = new TcpClient { NoDelay = true };

            await client.ConnectAsync(IPAddress.Loopback, port);

            var stream = client.GetStream();

            for (var at = 0; at < Preface.Length; at += piece)
            {
                await stream.WriteAsync(Preface.AsMemory(at, Math.Min(piece, Preface.Length - at)));

                await Task.Delay(20); // so the server reads each piece on its own
            }

            Assert.AreEqual("ok", await GetOverHttp2Async(stream, "/ok"));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    [DataRow("PRI * HTTP/2.0\r\n\r\n")]
    [DataRow("PRI * HTTP/2.0\r\n\r\nSM\r\n")]
    public async Task TestPartOfThePrefaceIsNotAnsweredAsHttp1(string part)
    {
        // The rest may still come, so the port waits for it, until the read timeout ends the connection and frees the one
        // reactor for the next client.
        var port = (ushort)TestHost.NextPort();

        var options = new EngineOptions
        {
            Reactor = new ReactorOptions { ReactorCount = 1 },
            Tcp = new TcpTransportOptions { ReadTimeoutMs = 500 },
        };

        var server = Build(options).Bind(IPAddress.Loopback, port, HttpProtocols.Http1AndHttp2);

        await server.StartAsync();

        try
        {
            using var client = new TcpClient();

            await client.ConnectAsync(IPAddress.Loopback, port);

            var stream = client.GetStream();

            await stream.WriteAsync(Encoding.ASCII.GetBytes(part));

            Assert.AreEqual(string.Empty, await ReadHeadAsync(stream), "Part of the preface was answered");

            Assert.AreEqual(HttpVersion.Version11, await VersionServedAsync(port, HttpVersion.Version11));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    [DataRow("OPTIONS / HTTP/1.0\r\n\r\n", 0)]
    [DataRow("PUT /ok HTTP/1.0\r\n\r\n", 1)] // "P" first, in a record of its own
    public async Task TestARequestShorterThanThePrefaceIsAnsweredOverTlsWithoutAlpn(string request, int split)
    {
        // With no protocol agreed in the handshake, as from HAProxy's TLS health check, the decrypted bytes decide.
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), httpProtocols: HttpProtocols.Http1AndHttp2);

        await server.StartAsync();

        try
        {
            using var client = new TcpClient { NoDelay = true };

            await client.ConnectAsync(IPAddress.Loopback, port);

            await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);

            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" });

            await SendAsync(tls, request, split);

            StringAssert.StartsWith(await ReadHeadAsync(tls), "HTTP/1.1 400");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestSecureHttp2OnlyPortDoesNotAgreeToHttp1()
    {
        // ALPN offers what the port serves: a client that offers HTTP/1.1 alone is told no protocol, rather than
        // http/1.1 agreed and then HTTP/2 spoken to it.
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), httpProtocols: HttpProtocols.Http2);

        await server.StartAsync();

        try
        {
            Assert.AreEqual(SslApplicationProtocol.Http2, await NegotiateAsync(port, SslApplicationProtocol.Http2, SslApplicationProtocol.Http11));

            Assert.AreEqual(default(SslApplicationProtocol), await NegotiateAsync(port, SslApplicationProtocol.Http11),
                            "the port agreed to HTTP/1.1, which it does not serve");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    [DataRow(HttpProtocols.Http1AndHttp2)]
    [DataRow(HttpProtocols.Http1)]
    public async Task TestSecurePortAgreesToWhatItServesWhicheverOrderTheClientOffers(HttpProtocols protocols)
    {
        // Browsers offer both, in either order: ioxide goes by the port's order, not the client's.
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), httpProtocols: protocols);

        await server.StartAsync();

        try
        {
            var expected = protocols.HasFlag(HttpProtocols.Http2) ? SslApplicationProtocol.Http2 : SslApplicationProtocol.Http11;

            Assert.AreEqual(expected, await NegotiateAsync(port, SslApplicationProtocol.Http2, SslApplicationProtocol.Http11));
            Assert.AreEqual(expected, await NegotiateAsync(port, SslApplicationProtocol.Http11, SslApplicationProtocol.Http2));

            if (!protocols.HasFlag(HttpProtocols.Http2))
            {
                Assert.AreEqual(default(SslApplicationProtocol), await NegotiateAsync(port, SslApplicationProtocol.Http2),
                                "the port agreed to HTTP/2, which it does not serve");
            }
        }
        finally
        {
            await server.StopAsync();
        }
    }

    /// <summary>The protocol ALPN settles on for a client that offers these.</summary>
    private static async Task<SslApplicationProtocol> NegotiateAsync(ushort port, params SslApplicationProtocol[] offered)
    {
        using var client = new TcpClient();

        await client.ConnectAsync(IPAddress.Loopback, port);

        await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);

        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ApplicationProtocols = [.. offered],
        });

        return tls.NegotiatedApplicationProtocol;
    }

    /// <summary>Asks for exactly one version over cleartext, so h2 goes out as prior knowledge.</summary>
    private static async Task<Version> VersionServedAsync(ushort port, Version version)
    {
        using var handler = new SocketsHttpHandler();

        using var client = new HttpClient(handler)
        {
            DefaultRequestVersion = version,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(10),
        };

        using var response = await client.GetAsync($"http://localhost:{port}/ok");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("ok", await response.Content.ReadAsStringAsync());

        return response.Version;
    }

    /// <summary>Writes the request whole, or the bytes before the split first and the rest after a pause.</summary>
    private static async Task SendAsync(Stream stream, string request, int split)
    {
        var bytes = Encoding.ASCII.GetBytes(request);

        if (split > 0)
        {
            await stream.WriteAsync(bytes.AsMemory(0, split));

            await Task.Delay(50); // so the server reads them on their own
        }

        await stream.WriteAsync(bytes.AsMemory(split));
    }

    /// <summary>What the server sends, up to the end of its first head: less if it closes first, nothing if it stays quiet.</summary>
    private static async Task<string> ReadHeadAsync(Stream stream)
    {
        var received = new StringBuilder();
        var buffer = new byte[4096];

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        try
        {
            int read;

            while (!received.ToString().Contains("\r\n\r\n") && (read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                received.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
        }
        catch (OperationCanceledException)
        {
            // what came within the wait, if anything
        }

        return received.ToString();
    }

    /// <summary>
    /// After a prior-knowledge client's preface: its SETTINGS and a GET of the path on stream 1, then the body the server
    /// answers it with, read frame by frame.
    /// </summary>
    private static async Task<string> GetOverHttp2Async(NetworkStream stream, string path)
    {
        // :method GET and :scheme http by their static table index, :path and :authority as literals of an indexed name
        byte[] block = [0x82, 0x86, 0x04, (byte)path.Length, .. Encoding.ASCII.GetBytes(path), 0x01, 9, .. "localhost"u8];

        await stream.WriteAsync(Frame(Settings, 0, 0, []));
        await stream.WriteAsync(Frame(Headers, EndStream | EndHeaders, 1, block));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var head = new byte[9];
        var body = new StringBuilder();

        for (var first = true; ; first = false)
        {
            await stream.ReadExactlyAsync(head, timeout.Token);

            var type = head[3];
            var flags = head[4];
            var streamId = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(5)) & 0x7FFFFFFF;

            if (first)
            {
                Assert.AreEqual(Settings, type, $"Not answered as HTTP/2, but with: {Encoding.ASCII.GetString(head)}");
            }

            var payload = new byte[(head[0] << 16) | (head[1] << 8) | head[2]];

            await stream.ReadExactlyAsync(payload, timeout.Token);

            if (type == Settings && (flags & Ack) == 0)
            {
                await stream.WriteAsync(Frame(Settings, Ack, 0, []));
            }
            else if (type is RstStream or GoAway)
            {
                Assert.Fail($"The server ended the request with a frame of type {type}");
            }
            else if (type == Data && streamId == 1)
            {
                body.Append(Encoding.ASCII.GetString(payload));

                if ((flags & EndStream) != 0)
                {
                    return body.ToString();
                }
            }
        }
    }

    private static byte[] Frame(byte type, byte flags, int streamId, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[9 + payload.Length];

        frame[0] = (byte)(payload.Length >> 16);
        frame[1] = (byte)(payload.Length >> 8);
        frame[2] = (byte)payload.Length;
        frame[3] = type;
        frame[4] = flags;

        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(5), streamId);

        payload.CopyTo(frame.AsSpan(9));

        return frame;
    }

    private static IServerHost Build(EngineOptions? options = null)
        => Host.Create(options: options)
               .Handler(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))));

}
