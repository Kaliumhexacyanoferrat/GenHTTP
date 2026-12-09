using System.Net;
using System.Net.Security;
using System.Net.Sockets;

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

    private static IServerHost Build()
        => Host.Create()
               .Handler(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))));

}
