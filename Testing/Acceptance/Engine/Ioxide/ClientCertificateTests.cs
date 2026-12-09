using System.Net;
using System.Net.Security;
using System.Net.Sockets;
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

    [IoxideTestMethod]
    public async Task TestTheCertificateOfARefusedClientIsDisposed()
    {
        using var clientKey = RSA.Create(2048);

        var request = new CertificateRequest("CN=genhttp-client", clientKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        using var clientCertificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var validator = new RefusingValidator(clientCertificate.ExportCertificatePem());

        var server = Host.Create()
                         .Handler(Inline.Create().Get(() => "admitted"))
                         .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), certificateValidator: validator);

        await server.StartAsync();

        try
        {
            await AssertRefusedAsync(port, clientCertificate);

            Assert.IsNotNull(validator.Given, "The validator was not asked");
            Assert.AreEqual(IntPtr.Zero, validator.Given.Handle, "The refused client's certificate was not disposed");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TestRefusedClientsLeaveNoSessionBehind(bool throws)
    {
        // A session left undisposed stays rooted, with about 16 KB of managed heap.
        const int refusals = 400;

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var server = Host.Create(options: new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 1 } })
                         .Handler(Inline.Create().Get(() => "admitted"))
                         .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                               certificateValidator: new RefusingValidator(null, throws));

        await server.StartAsync();

        // ioxide reports each throw (IOX-TCP-002); kept off the output, and off the heap a capture would grow.
        var stderr = Console.Error;

        if (throws)
        {
            Console.SetError(TextWriter.Null);
        }

        try
        {
            for (var i = 0; i < 50; i++)
            {
                await AssertRefusedAsync(port);
            }

            var before = HeapAfterCollection();

            for (var i = 0; i < refusals; i++)
            {
                await AssertRefusedAsync(port);
            }

            var retained = HeapAfterCollection() - before;

            Assert.IsLessThan(refusals * 4096L, retained, $"{retained / refusals} bytes stayed behind for each refused client");
        }
        finally
        {
            await server.StopAsync();

            Console.SetError(stderr);
        }
    }

    // Completes a handshake, and expects the connection to end without an answer.
    private static async Task AssertRefusedAsync(ushort port, X509Certificate2? clientCertificate = null)
    {
        using var client = new TcpClient();

        await client.ConnectAsync(IPAddress.Loopback, port);

        await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);

        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ClientCertificates = clientCertificate != null ? [clientCertificate] : null,
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var buffer = new byte[256];
        var answered = 0;

        try
        {
            int read;

            while ((read = await tls.ReadAsync(buffer, timeout.Token)) > 0)
            {
                answered += read;
            }
        }
        catch (IOException)
        {
            // reset rather than closed: ended either way
        }

        Assert.AreEqual(0, answered, "The refused client was answered");
    }

    // The managed heap once everything that can be collected is.
    private static long HeapAfterCollection()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        return GC.GetTotalMemory(forceFullCollection: true);
    }

    /// <summary>Refuses whatever it is given, or throws; with an anchor, asks for a certificate checked against it.</summary>
    private sealed class RefusingValidator(string? clientCaPem, bool throws = false) : IMutualTlsValidator
    {
        public X509Certificate? Given { get; private set; }

        public bool RequireCertificate => clientCaPem != null;

        public X509RevocationMode RevocationCheck => X509RevocationMode.NoCheck;

        public string? ClientCaPem => clientCaPem;

        public bool Validate(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors policyErrors)
        {
            Given = certificate;
            return throws ? throw new InvalidOperationException("The validator failed") : false;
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
