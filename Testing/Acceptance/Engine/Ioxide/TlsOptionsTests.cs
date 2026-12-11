using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Authentication;

using GenHTTP.Api.Infrastructure;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;

using Host = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// What the TLS settings in <see cref="TcpTransportOptions"/> change about a handshake.
/// </summary>
[TestClass]
[SupportedOSPlatform("linux")]
public sealed class TlsOptionsTests
{

    [IoxideTestMethod]
    public async Task TestAClientThatNeverHandshakesIsDropped()
    {
        var port = (ushort)TestHost.NextPort();

        var server = Build(new TcpTransportOptions { HandshakeTimeoutMs = 500 }, port);

        await server.StartAsync();

        try
        {
            // The port handshakes, so the close below is the timeout's and not a port that drops every connection.
            await IoxideCertificates.SerialAsync(port);

            using var client = new TcpClient();

            // Started before the connect, so the server's deadline cannot have started earlier.
            var elapsed = Stopwatch.StartNew();

            await client.ConnectAsync(IPAddress.Loopback, port);

            // No ClientHello ever comes, so only the timeout ends the connection, well before the default of 10 s.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Assert.AreEqual(0, await client.GetStream().ReadAsync(new byte[1], timeout.Token), "the server answered a client that said nothing");

            Assert.IsGreaterThanOrEqualTo(400L, elapsed.ElapsedMilliseconds, "the connection was closed before its handshake could time out");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestTheCipherOptionsDecideTheNegotiatedSuite()
    {
        // The clients put AES-128 first, which BoringSSL also prefers by default, so only the options make it AES-256.
        var port = (ushort)TestHost.NextPort();

        var tcp = new TcpTransportOptions
        {
            CipherSuites = "TLS_AES_256_GCM_SHA384",
            CipherList = "ECDHE-RSA-AES256-GCM-SHA384",
        };

        var server = Build(tcp, port);

        await server.StartAsync();

        try
        {
            Assert.AreEqual(TlsCipherSuite.TLS_AES_256_GCM_SHA384,
                            await NegotiateAsync(port, SslProtocols.Tls13, [TlsCipherSuite.TLS_AES_128_GCM_SHA256, TlsCipherSuite.TLS_AES_256_GCM_SHA384]));

            Assert.AreEqual(TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
                            await NegotiateAsync(port, SslProtocols.Tls12, [TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256, TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384]));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    private static IServerHost Build(TcpTransportOptions tcp, ushort port)
    {
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        return Host.Create(options: new EngineOptions { Tcp = tcp })
                   .Handler(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))))
                   .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), SslProtocols.Tls12 | SslProtocols.Tls13,
                         httpProtocols: HttpProtocols.Http1);
    }

    // The suite a client offering these, in this order, ends up with.
    private static async Task<TlsCipherSuite> NegotiateAsync(ushort port, SslProtocols protocol, TlsCipherSuite[] offered)
    {
        using var client = new TcpClient();

        await client.ConnectAsync(IPAddress.Loopback, port);

        await using var stream = new SslStream(client.GetStream(), false, (_, _, _, _) => true);

        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = protocol,
            CipherSuitesPolicy = new CipherSuitesPolicy(offered),
        });

        return stream.NegotiatedCipherSuite;
    }

}
