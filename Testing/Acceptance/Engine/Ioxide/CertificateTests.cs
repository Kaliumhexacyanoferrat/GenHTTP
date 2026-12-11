using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using GenHTTP.Api.Infrastructure;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;

using Host = GenHTTP.Engine.Ioxide.Host;
using IoxideServer = GenHTTP.Engine.Ioxide.Infrastructure.Server;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// Which certificate a secure port serves, and what happens when it has none or gets a new one.
/// </summary>
[TestClass]
public sealed class CertificateTests
{

    [IoxideTestMethod]
    public async Task TestCertificateIsChosenByTheNameTheClientAsksFor()
    {
        var dir = IoxideCertificates.Isolated();

        var (defaultCertificate, defaultKey) = IoxideCertificates.Create("localhost", dir);

        var certificates = new HostCertificateProvider(defaultCertificate, defaultKey);

        var (alpha, alphaKey) = IoxideCertificates.Create("alpha.localhost", dir);

        certificates.Add("alpha.localhost", alpha, alphaKey);

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, certificates);

        await server.StartAsync();

        try
        {
            Assert.AreEqual("CN=alpha.localhost", await IoxideCertificates.SubjectAsync(port, "alpha.localhost"));

            // A name the table does not hold is served the default rather than refused: aborting
            // would leave the client with a connection error instead of a certificate to reason about.
            Assert.AreEqual("CN=localhost", await IoxideCertificates.SubjectAsync(port, "unknown.localhost"));
            Assert.AreEqual("CN=localhost", await IoxideCertificates.SubjectAsync(port, "localhost"));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestSecurePortWithoutACertificateClosesRatherThanHangs()
    {
        // The port stays advertised as secure so upgrade redirects still work, but it cannot
        // handshake - so the connection is FINed and the client fails fast.
        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new NoCertificateProvider());

        await server.StartAsync();

        try
        {
            using var probe = new TcpClient();

            await probe.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(5));

            var read = probe.GetStream().ReadAsync(new byte[1]).AsTask();

            Assert.AreSame(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(5))),
                           "the connection was left open instead of being closed");

            Assert.AreEqual(0, await read, "the port answered instead of closing");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestCertificatesRotateOnARunningServer()
    {
        var dir = IoxideCertificates.Isolated();

        var (certificate, key) = IoxideCertificates.Create("localhost", dir);

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key));

        await server.StartAsync();

        try
        {
            var before = await IoxideCertificates.SerialAsync(port);

            // What an ACME hook does: rewrite the PEM the provider already names, then install it.
            IoxideCertificates.Create("localhost", dir);

            (server.Instance as IoxideServer)?.ReloadCertificates();

            var after = await IoxideCertificates.SerialAsync(port);

            Assert.AreNotEqual(before, after, "the port still serves the certificate it started with");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestCertificatesRotateOnEveryReactor()
    {
        // The reactors of a port share its contexts, so the server rotates them through one of its
        // services: a connection has to see the new certificate whichever reactor takes it.
        var dir = IoxideCertificates.Isolated();

        var (certificate, key) = IoxideCertificates.Create("localhost", dir);

        var port = (ushort)TestHost.NextPort();

        var options = new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 4 } };

        var server = Host.Create(options: options)
                         .Handler(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))))
                         .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key));

        await server.StartAsync();

        try
        {
            var before = await IoxideCertificates.SerialAsync(port);

            IoxideCertificates.Create("localhost", dir);

            (server.Instance as IoxideServer)!.ReloadCertificates();

            // Twenty connections over four reactors: the kernel spreads them by hashing each one.
            for (var i = 0; i < 20; i++)
            {
                Assert.AreNotEqual(before, await IoxideCertificates.SerialAsync(port),
                                   $"connection {i} was still served the certificate the server started with");
            }
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestHostCertificatesRotateOnARunningServer()
    {
        var dir = IoxideCertificates.Isolated();

        var (defaultCertificate, defaultKey) = IoxideCertificates.Create("localhost", dir);
        var (alpha, alphaKey) = IoxideCertificates.Create("alpha.localhost", dir);

        var certificates = new HostCertificateProvider(defaultCertificate, defaultKey).Add("alpha.localhost", alpha, alphaKey);

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, certificates);

        await server.StartAsync();

        try
        {
            var before = await IoxideCertificates.SerialAsync(port, "alpha.localhost");

            // One name renewed, in the files the provider already names for it.
            IoxideCertificates.Create("alpha.localhost", dir);

            // And one added, which only a reload that asks the provider again can know of.
            var (beta, betaKey) = IoxideCertificates.Create("beta.localhost", dir);

            certificates.Add("beta.localhost", beta, betaKey);

            (server.Instance as IoxideServer)!.ReloadCertificates();

            Assert.AreEqual("CN=alpha.localhost", await IoxideCertificates.SubjectAsync(port, "alpha.localhost"), "the name lost its own certificate");
            Assert.AreNotEqual(before, await IoxideCertificates.SerialAsync(port, "alpha.localhost"), "the name is still served the certificate it started with");

            Assert.AreEqual("CN=beta.localhost", await IoxideCertificates.SubjectAsync(port, "beta.localhost"), "the name added after startup is not served");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestAnInMemoryCertificateRotatesOnARunningServer()
    {
        using var first = InMemory("localhost");
        using var second = InMemory("localhost");

        using var alphaFirst = InMemory("alpha.localhost");
        using var alphaSecond = InMemory("alpha.localhost");

        var provider = new RotatingProvider { Certificate = first, Alpha = alphaFirst };

        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port, provider);

        await server.StartAsync();

        try
        {
            Assert.AreEqual(first.SerialNumber, await IoxideCertificates.SerialAsync(port));
            Assert.AreEqual(alphaFirst.SerialNumber, await IoxideCertificates.SerialAsync(port, "alpha.localhost"), "the name was not served its own certificate");

            // The provider answers with another certificate from now on, which a reload has to ask it for again.
            provider.Certificate = second;

            (server.Instance as IoxideServer)!.ReloadCertificates();

            Assert.AreEqual(second.SerialNumber, await IoxideCertificates.SerialAsync(port), "the port still serves the certificate it started with");

            // Then one name alone, which a reload asks for again too, rather than reuse what startup was told.
            provider.Alpha = alphaSecond;

            (server.Instance as IoxideServer)!.ReloadCertificates();

            Assert.AreEqual(alphaSecond.SerialNumber, await IoxideCertificates.SerialAsync(port, "alpha.localhost"), "the name is still served the certificate it started with");
            Assert.AreEqual(second.SerialNumber, await IoxideCertificates.SerialAsync(port), "renewing one name changed the default");
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestRotationNeedsASecureEndpoint()
    {
        var port = (ushort)TestHost.NextPort();

        var server = Build().Bind(IPAddress.Loopback, port);

        await server.StartAsync();

        try
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => (server.Instance as IoxideServer)!.ReloadCertificates());
        }
        finally
        {
            await server.StopAsync();
        }
    }

    private static IServerHost Build()
        => Host.Create().Handler(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))));

    // A self-signed certificate that exists in memory only, with a key the engine can export.
    private static X509Certificate2 InMemory(string dnsName)
    {
        using var key = RSA.Create(2048);

        var request = new CertificateRequest($"CN={dnsName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    /// <summary>Answers with nothing, which is how a port ends up secure but unable to handshake.</summary>
    private sealed class NoCertificateProvider : ICertificateProvider
    {
        public System.Security.Cryptography.X509Certificates.X509Certificate2? Provide(string? host) => null;
    }

    /// <summary>Answers with whichever certificates it was given last, by name, as a provider that renews in memory does.</summary>
    private sealed class RotatingProvider : IHostCertificateProvider
    {
        public X509Certificate2? Certificate { get; set; }

        public X509Certificate2? Alpha { get; set; }

        public IEnumerable<string> Hosts => ["alpha.localhost"];

        public X509Certificate2? Provide(string? host)
            => string.Equals(host, "alpha.localhost", StringComparison.OrdinalIgnoreCase) ? Alpha : Certificate;
    }

}
