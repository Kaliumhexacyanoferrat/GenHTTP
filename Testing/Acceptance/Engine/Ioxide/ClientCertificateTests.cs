using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.Functional;

using Host = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// The certificate a client authenticated with, as the request sees it once the validator has let the client in.
/// </summary>
[TestClass]
public sealed class ClientCertificateTests
{

    [IoxideTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TestTheClientCertificateReachesTheRequest(bool http2)
    {
        using var clientKey = RSA.Create(2048);

        var request = new CertificateRequest("CN=genhttp-client", clientKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        using var clientCertificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var app = Inline.Create().Get((IRequest r) => r.Client.Certificate?.Subject ?? "none");

        // the client's own certificate is the anchor it is checked against
        var server = Host.Create()
                         .Handler(app)
                         .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                               certificateValidator: new AnchoredValidator(clientCertificate.ExportCertificatePem()));

        await server.StartAsync();

        try
        {
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                    ClientCertificates = [clientCertificate],
                },
            };

            using var client = new HttpClient(handler)
            {
                DefaultRequestVersion = http2 ? HttpVersion.Version20 : HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };

            Assert.AreEqual("CN=genhttp-client", await client.GetStringAsync($"https://localhost:{port}/"));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    /// <summary>Requires a client certificate, checked against the anchor it names.</summary>
    private sealed class AnchoredValidator(string clientCaPem) : IMutualTlsValidator
    {
        public bool RequireCertificate => true;

        public X509RevocationMode RevocationCheck => X509RevocationMode.NoCheck;

        public string? ClientCaPem => clientCaPem;

        public bool Validate(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors policyErrors) => certificate is not null;
    }

}
