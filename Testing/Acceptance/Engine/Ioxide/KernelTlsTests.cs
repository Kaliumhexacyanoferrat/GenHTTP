using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

using GenHTTP.Api.Content;
using GenHTTP.Api.Infrastructure;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.Files;
using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;

using GenHTTP.Testing.Acceptance.Engine.Body;

using Microsoft.Extensions.Logging;

using Host = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// TLS whose records the kernel makes (kTLS): sending only, or both ways. Over HTTP/1.1 the response is then written to the
/// connection's own buffer, a static file read straight into it. Needs the kernel's tls module.
/// </summary>
[TestClass]
public sealed class KernelTlsTests
{

    [IoxideTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TestRequestsAndBodiesAreServed(bool kernelRx)
    {
        await using var server = await ServerAsync(Layout.Create()
                                                         .Add("ok", Content.From(Resource.FromString("ok")))
                                                         .Add("echo", new StreamingEchoHandler().Wrap()), kernelTx: true, kernelRx);

        using var client = server.CreateClient();

        Assert.AreEqual("ok", await client.GetStringAsync($"https://localhost:{server.Port}/ok"));

        var payload = new byte[256 * 1024];
        new Random(42).NextBytes(payload);

        using var response = await client.PostAsync($"https://localhost:{server.Port}/echo", new ByteArrayContent(payload));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        CollectionAssert.AreEqual(payload, await response.Content.ReadAsByteArrayAsync());
    }

    [IoxideTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TestALargeFileIsReadIntoTheConnection(bool kernelRx)
    {
        var dir = Directory.CreateTempSubdirectory();

        var content = new byte[4 * 1024 * 1024 + 123];
        new Random(7).NextBytes(content);

        await File.WriteAllBytesAsync(Path.Combine(dir.FullName, "large.bin"), content);

        await using var server = await ServerAsync(Assets.From(dir.FullName), kernelTx: true, kernelRx);

        using var client = server.CreateClient();

        CollectionAssert.AreEqual(content, await client.GetByteArrayAsync($"https://localhost:{server.Port}/large.bin"));
    }

    [IoxideTestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task TestAClientThatEndsItsTlsWithItsRequestIsAnswered(bool kernelTx, bool kernelRx)
    {
        // The close_notify ends only what the client sends: the request that came with it is answered, then the server
        // ends its side too. A first request is answered before, so the second and the close_notify come in after the
        // handshake, where the kernel decrypts with kTLS receive.
        await using var server = await ServerAsync(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))), kernelTx, kernelRx);

        using var client = new TcpClient { NoDelay = true };

        await client.ConnectAsync(IPAddress.Loopback, server.Port);

        await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);

        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var received = new MemoryStream();
        var buffer = new byte[4096];

        await tls.WriteAsync("GET /ok HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray());

        while (!Encoding.ASCII.GetString(received.ToArray()).EndsWith("\r\n\r\nok"))
        {
            var read = await tls.ReadAsync(buffer, timeout.Token);

            Assert.AreNotEqual(0, read, "The first request was not answered");

            received.Write(buffer, 0, read);
        }

        received.SetLength(0);

        await tls.WriteAsync("GET /ok HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray());

        await tls.ShutdownAsync();

        int last;

        while ((last = await tls.ReadAsync(buffer, timeout.Token)) > 0)
        {
            received.Write(buffer, 0, last);
        }

        var response = Encoding.ASCII.GetString(received.ToArray());

        StringAssert.StartsWith(response, "HTTP/1.1 200");
        StringAssert.EndsWith(response, "\r\n\r\nok");
    }

    [IoxideTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TestKernelTlsServesAPortBoundWithTheDefaults(bool kernelRx)
    {
        await using var server = await DefaultBindingServerAsync(kernelRx);

        using var client = server.CreateClient();

        foreach (var version in new[] { HttpVersion.Version11, HttpVersion.Version20 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://localhost:{server.Port}/ok")
            {
                Version = version,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };

            using var response = await client.SendAsync(request);

            Assert.AreEqual(version, response.Version);
            Assert.AreEqual("ok", await response.Content.ReadAsStringAsync());
        }
    }

    [IoxideTestMethod]
    public async Task TestATls12ClientIsRefusedOnAPortBoundWithTheDefaults()
    {
        await using var server = await DefaultBindingServerAsync(kernelRx: false);

        Assert.AreEqual(SslProtocols.Tls13, await HandshakeAsync(server.Port, SslProtocols.None));

        await Assert.ThrowsExactlyAsync<AuthenticationException>(() => HandshakeAsync(server.Port, SslProtocols.Tls12));
    }

    [IoxideTestMethod]
    public async Task TestEachPortThatRefusesTls12IsNamedOnceAtStart()
    {
        RequireKernelTls();

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var defaults = (ushort)TestHost.NextPort();
        var systemDefault = (ushort)TestHost.NextPort();
        var tls12 = (ushort)TestHost.NextPort();
        var tls11 = (ushort)TestHost.NextPort();
        var tls11And12 = (ushort)TestHost.NextPort();
        var tls13 = (ushort)TestHost.NextPort();

        var logging = new WarningLoggerFactory();

#pragma warning disable SYSLIB0039 // TLS 1.1 is the point of those bindings
        var host = Host.Create(options: KernelTlsOptions(kernelTx: true, kernelRx: false))
                       .Handler(Layout.Create())
                       .Logging(logging, logRequests: false)
                       .Bind(IPAddress.Loopback, defaults, new FileCertificateProvider(certificate, key))
                       .Bind(IPAddress.Loopback, systemDefault, new FileCertificateProvider(certificate, key), SslProtocols.None)
                       .Bind(IPAddress.Loopback, tls12, new FileCertificateProvider(certificate, key), SslProtocols.Tls12)
                       .Bind(IPAddress.Loopback, tls11, new FileCertificateProvider(certificate, key), SslProtocols.Tls11)
                       .Bind(IPAddress.Loopback, tls11And12, new FileCertificateProvider(certificate, key), SslProtocols.Tls11 | SslProtocols.Tls12)
                       .Bind(IPAddress.Loopback, tls13, new FileCertificateProvider(certificate, key), SslProtocols.Tls13);
#pragma warning restore SYSLIB0039

        try
        {
            await host.StartAsync();
        }
        finally
        {
            await host.StopAsync();
        }

        // Every binding but the TLS 1.3 one would serve TLS 1.2 without kTLS, and is named once for it.
        foreach (var port in new[] { defaults, systemDefault, tls12 })
        {
            var warnings = logging.About(port);

            Assert.HasCount(1, warnings, $"Port {port}");

            StringAssert.Contains(warnings[0], "refuses TLS 1.2 clients");
            StringAssert.Contains(warnings[0], nameof(TcpTransportOptions.TxKernelTls));
        }

        // The TLS 1.1 bindings are also warned about versions below 1.2, and both warnings hold under kTLS, even for the
        // binding that never allowed TLS 1.2.
        foreach (var port in new[] { tls11, tls11And12 })
        {
            var warnings = logging.About(port);

            Assert.HasCount(2, warnings, $"Port {port}");

            StringAssert.Contains(warnings[0], "the endpoint serves TLS 1.3.");
            StringAssert.Contains(warnings[1], "would serve TLS 1.2 without TxKernelTls");
            StringAssert.Contains(warnings[1], "refuses TLS 1.2 clients");
        }

        Assert.IsEmpty(logging.About(tls13));
    }

    #region Infrastructure

    private static async Task<RunningServer> ServerAsync(IHandlerBuilder handler, bool kernelTx, bool kernelRx)
    {
        if (kernelTx && !IoxideKernelTls.Available())
        {
            Assert.Inconclusive("The kernel's tls module is not loaded (modprobe tls).");
        }

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var options = new EngineOptions
        {
            Reactor = new ReactorOptions { ReactorCount = 2 },
            Tcp = new TcpTransportOptions { TxKernelTls = kernelTx, RxKernelTls = kernelRx },
        };

        // kTLS is TLS 1.3 only
        var host = Host.Create(options: options)
                       .Handler(handler)
                       .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), SslProtocols.Tls13,
                             httpProtocols: HttpProtocols.Http1);

        await host.StartAsync();

        return new RunningServer(host, port);
    }

    // A port bound as an application binds one: Bind's default protocols are TLS 1.2 and 1.3, and HTTP/1.1 and HTTP/2.
    private static async Task<RunningServer> DefaultBindingServerAsync(bool kernelRx)
    {
        RequireKernelTls();

        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var host = Host.Create(options: KernelTlsOptions(kernelTx: true, kernelRx))
                       .Handler(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))))
                       .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key));

        await host.StartAsync();

        return new RunningServer(host, port);
    }

    private static void RequireKernelTls()
    {
        if (!IoxideKernelTls.Available())
        {
            Assert.Inconclusive("The kernel's tls module is not loaded (modprobe tls).");
        }
    }

    private static EngineOptions KernelTlsOptions(bool kernelTx, bool kernelRx) => new()
    {
        Reactor = new ReactorOptions { ReactorCount = 2 },
        Tcp = new TcpTransportOptions { TxKernelTls = kernelTx, RxKernelTls = kernelRx },
    };

    // The version a client allowed only these settles on with the server; None leaves the choice to the system.
    private static async Task<SslProtocols> HandshakeAsync(ushort port, SslProtocols versions)
    {
        using var client = new TcpClient();

        await client.ConnectAsync(IPAddress.Loopback, port);

        await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);

        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", EnabledSslProtocols = versions });

        return tls.SslProtocol;
    }

    // The warnings the server logs, by the port they open with.
    private sealed class WarningLoggerFactory : ILoggerFactory
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public List<string> About(ushort port) => _warnings.Where(w => w.StartsWith($"Port {port} ", StringComparison.Ordinal)).ToList();

        public ILogger CreateLogger(string categoryName) => new Logger(_warnings);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        private sealed class Logger(ConcurrentQueue<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    warnings.Enqueue(formatter(state, exception));
                }
            }
        }
    }

    private sealed class RunningServer(IServerHost host, ushort port) : IAsyncDisposable
    {
        public ushort Port => port;

        public HttpClient CreateClient()
        {
            var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            };

            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        }

        public async ValueTask DisposeAsync() => await host.StopAsync();
    }

    #endregion

}
