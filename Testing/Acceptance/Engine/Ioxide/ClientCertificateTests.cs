using System.Collections.Concurrent;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using GenHTTP.Api.Content;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.Functional;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Host = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// The certificate a client authenticated with, as the request sees it once the validator has let the client in, over TCP
/// and QUIC alike, and for as long as a request that was given it still runs; and the warning a client turned away gets.
/// </summary>
[TestClass]
[SupportedOSPlatform("linux")]
public sealed class ClientCertificateTests
{

    [IoxideTestMethod]
    [DataRow("1.1")]
    [DataRow("2.0")]
    [DataRow("3.0")]
    public async Task TestTheClientCertificateReachesTheRequest(string version)
    {
        var httpVersion = Version.Parse(version);

        if (httpVersion == HttpVersion.Version30)
        {
            RequireQuic();
        }

        using var clientCertificate = CreateClientCertificate();

        var app = Inline.Create().Get((IRequest r) => r.Client.Certificate?.Subject ?? "none");

        // the client's own certificate is the anchor it is checked against
        await using var server = await ServerAsync(app, new AnchoredValidator(clientCertificate.ExportCertificatePem()), httpVersion);

        using var client = CreateClient(httpVersion, clientCertificate);

        Assert.AreEqual("CN=genhttp-client", await client.GetStringAsync(server.Url));
    }

    [IoxideTestMethod]
    public async Task TestTheCertificateOfARefusedClientIsDisposed()
    {
        using var clientCertificate = CreateClientCertificate();

        var validator = new RefusingValidator(clientCertificate.ExportCertificatePem());

        await using var server = await ServerAsync(Inline.Create().Get(() => "admitted"), validator, HttpVersion.Version11);

        await AssertRefusedAsync(server.Port, clientCertificate);

        Assert.IsNotNull(validator.Given, "The validator was not asked");
        Assert.AreEqual(IntPtr.Zero, validator.Given.Handle, "The refused client's certificate was not disposed");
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

        // Each refusal is logged; kept off the console, whose writes trail behind and would land in the next row's heap.
        var server = Host.Create(options: new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 1 } })
                         .Handler(Inline.Create().Get(() => "admitted"))
                         .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key),
                               certificateValidator: new RefusingValidator(null, throws))
                         .Logging(NullLoggerFactory.Instance);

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

    [IoxideTestMethod]
    public async Task TestAClientTheValidatorRefusesOverHttp3IsClosedUnserved()
    {
        RequireQuic();

        using var clientCertificate = CreateClientCertificate();

        var served = 0;

        var app = Inline.Create().Get(() => Interlocked.Increment(ref served));

        // the chain check lets the client through, so it is the validator that turns it away
        var validator = new RefusingValidator(clientCertificate.ExportCertificatePem());

        await using var server = await ServerAsync(app, validator, HttpVersion.Version30);

        Assert.AreEqual(0x10bL, await AssertRefusedOverHttp3Async(server.Port, clientCertificate), "Not closed with H3_REQUEST_REJECTED");

        Assert.IsNotNull(validator.Given, "The validator was not asked");
        Assert.AreEqual(IntPtr.Zero, validator.Given.Handle, "The refused client's certificate was not disposed");
        Assert.AreEqual(0, served, "The refused client was served");
    }

    [IoxideTestMethod]
    public async Task TestAValidatorThatThrowsOverHttp3EndsTheConnectionAndIsReported()
    {
        RequireQuic();

        using var clientCertificate = CreateClientCertificate();

        var served = 0;

        var app = Inline.Create().Get(() => Interlocked.Increment(ref served));

        var server = await ServerAsync(app, new RefusingValidator(clientCertificate.ExportCertificatePem(), throws: true), HttpVersion.Version30);

        // The server stops inside the capture, so whatever its reactor reports is in.
        var stderr = await IoxideStandardError.CaptureAsync(async () =>
        {
            await using (server)
            {
                using var client = CreateClient(HttpVersion.Version30, clientCertificate);

                // a connection left open would keep the client waiting until its timeout, which is no HttpRequestException
                await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(server.Url));
            }
        });

        Assert.Contains(RefusingValidator.Failure, stderr, "The validator's fault was not reported");
        Assert.AreEqual(0, served, "A client whose validation failed was served");
    }

    [IoxideTestMethod]
    [DataRow("1.1")]
    [DataRow("2.0")]
    [DataRow("3.0")]
    public async Task TestTheClientCertificateIsDisposedWithItsConnection(string version)
    {
        var httpVersion = Version.Parse(version);

        if (httpVersion == HttpVersion.Version30)
        {
            RequireQuic();
        }

        using var clientCertificate = CreateClientCertificate();

        X509Certificate? seen = null;

        var app = Inline.Create().Get((IRequest r) =>
        {
            seen = r.Client.Certificate;
            return "seen";
        });

        await using var server = await ServerAsync(app, new AnchoredValidator(clientCertificate.ExportCertificatePem()), httpVersion);

        using (var client = CreateClient(httpVersion, clientCertificate))
        {
            Assert.AreEqual("seen", await client.GetStringAsync(server.Url));
        }

        Assert.IsNotNull(seen, "The request was given no certificate");

        // disposing the client closed the connection, which the server notices a moment later
        await AssertDisposedAsync(seen, "The certificate outlived its connection");
    }

    [IoxideTestMethod]
    [DataRow("2.0")]
    [DataRow("3.0")]
    public async Task TestARequestThatOutlivesItsConnectionKeepsTheCertificate(string version)
    {
        var httpVersion = Version.Parse(version);

        if (httpVersion == HttpVersion.Version30)
        {
            RequireQuic();
        }

        using var clientCertificate = CreateClientCertificate();

        var started = new TaskCompletionSource<X509Certificate?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subject = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var app = Inline.Create().Get(async (IRequest r) =>
        {
            var certificate = r.Client.Certificate;

            started.SetResult(certificate);

            await release.Task;

            try
            {
                subject.SetResult(certificate?.Subject ?? "none");
            }
            catch (Exception e)
            {
                subject.SetException(e);
            }

            return "late";
        });

        await using var server = await ServerAsync(app, new AnchoredValidator(clientCertificate.ExportCertificatePem()), httpVersion);

        var client = CreateClient(httpVersion, clientCertificate);

        var pending = client.GetStringAsync(server.Url);

        var seen = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsNotNull(seen, "The request was given no certificate");

        // the connection ends under the running handler
        client.Dispose();

        await Assert.ThrowsAsync<Exception>(() => pending);

        await Task.Delay(1000);

        release.SetResult();

        Assert.AreEqual("CN=genhttp-client", await subject.Task.WaitAsync(TimeSpan.FromSeconds(10)), "The handler could not read its certificate");

        await AssertDisposedAsync(seen, "The certificate outlived the last request that held it");
    }

    [IoxideTestMethod]
    [DataRow("1.1", false, LogLevel.Warning)]
    [DataRow("1.1", true, LogLevel.Warning)]
    [DataRow("3.0", false, LogLevel.Debug)]
    [DataRow("3.0", true, LogLevel.Warning)]
    public async Task TestATurnedAwayClientIsLogged(string version, bool presentsCertificate, LogLevel level)
    {
        var httpVersion = Version.Parse(version);

        if (httpVersion == HttpVersion.Version30)
        {
            RequireQuic();
        }

        using var clientCertificate = CreateClientCertificate();

        var log = new FailureLog();

        // without a certificate the handshake fails, as one is required; with it the chain check passes and the validator refuses.
        // A QUIC handshake that fails is only a debug entry, as ioxide does not say why, and a single datagram starts one.
        var server = await ServerAsync(Inline.Create().Get(() => "served"), new RefusingValidator(clientCertificate.ExportCertificatePem()),
                                       httpVersion, log);

        await using (server)
        {
            var certificate = presentsCertificate ? clientCertificate : null;

            // one connection, where HttpClient would retry the request on new ones
            if (httpVersion == HttpVersion.Version30)
            {
                await AssertRefusedOverHttp3Async(server.Port, certificate);
            }
            else
            {
                await AssertRefusedAsync(server.Port, certificate);
            }

            await log.Logged.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.HasCount(1, log.Entries, "The client was not logged once");

        var (logged, reason) = log.Entries.Single();

        Assert.AreEqual(level, logged, "The client was logged at another level");
        Assert.IsNotNull(reason, "The entry does not say why");
    }

    [IoxideTestMethod]
    [DataRow("1.1")]
    [DataRow("3.0")]
    public async Task TestARefusedClientIsClosedWhenTheLogSinkThrows(string version)
    {
        var httpVersion = Version.Parse(version);

        if (httpVersion == HttpVersion.Version30)
        {
            RequireQuic();
        }

        using var clientCertificate = CreateClientCertificate();

        var server = await ServerAsync(Inline.Create().Get(() => "served"), new RefusingValidator(clientCertificate.ExportCertificatePem()),
                                       httpVersion, new FailureLog(refuses: true));

        // the sink's failure goes on to ioxide, which reports it
        var stderr = await IoxideStandardError.CaptureAsync(async () =>
        {
            await using (server)
            {
                if (httpVersion == HttpVersion.Version30)
                {
                    using var client = CreateClient(httpVersion, clientCertificate);

                    // a connection left open would keep the client waiting until its timeout, which is no HttpRequestException
                    await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(server.Url));
                }
                else
                {
                    await AssertRefusedAsync(server.Port, clientCertificate);
                }
            }
        });

        Assert.Contains(FailureLog.Refusal, stderr, "The sink's failure was not reported");
    }

    [IoxideTestMethod]
    public async Task TestATcpHandshakeEndedByAStopIsNotLogged()
    {
        var log = new FailureLog();

        var server = await ServerAsync(Inline.Create().Get(() => "served"), null, HttpVersion.Version11, log);

        // connects and says nothing, so its handshake waits
        using var silent = new TcpClient();

        await using (server)
        {
            await silent.ConnectAsync(IPAddress.Loopback, server.Port);

            // the one reactor takes connections in turn: once the next one is served, the silent one's handshake has begun
            using var client = CreateClient(HttpVersion.Version11, null);

            Assert.AreEqual("served", await client.GetStringAsync(server.Url));
        }

        Assert.IsEmpty(log.Entries, "A handshake the stop ended was logged as a failure");
    }

    [IoxideTestMethod]
    public async Task TestAQuicHandshakeEndedByAStopIsNotLogged()
    {
        RequireQuic();

        var log = new FailureLog();

        var server = await ServerAsync(Inline.Create().Get(() => "served"), null, HttpVersion.Version30, log);

        // the client reaches the server through it, but the answers never reach the client, so the handshake waits for the stop
        using var relay = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        var answered = RelayOneWayAsync(relay, server.Port);

        var client = CreateClient(HttpVersion.Version30, null);

        var pending = client.GetStringAsync($"https://127.0.0.1:{((IPEndPoint)relay.Client.LocalEndPoint!).Port}/");

        await using (server)
        {
            await answered.WaitAsync(TimeSpan.FromSeconds(10));
        }

        client.Dispose();

        await Assert.ThrowsAsync<Exception>(() => pending);

        Assert.IsEmpty(log.Entries, "A handshake the stop ended was logged as a failure");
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

    // Sends a request as the client's first and only stream, so the server has it in hand before the validator rules, and
    // expects the connection to end without an answer; returns the HTTP/3 error code it was closed with, if it got that far.
    private static async Task<long?> AssertRefusedOverHttp3Async(ushort port, X509Certificate2? clientCertificate)
    {
        var options = new QuicClientConnectionOptions
        {
            RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, port),
            // what the client ends its stream and connection with itself: H3_REQUEST_CANCELLED and H3_NO_ERROR
            DefaultStreamErrorCode = 0x10c,
            DefaultCloseErrorCode = 0x100,
            // room for the server's control and QPACK streams, without which its HTTP/3 stack would end the connection itself
            MaxInboundUnidirectionalStreams = 3,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = [SslApplicationProtocol.Http3],
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
                ClientCertificates = clientCertificate != null ? [clientCertificate] : null,
            },
        };

        // HEADERS for GET https://localhost/, in QPACK from the static table alone
        var authority = "localhost"u8.ToArray();

        byte[] fields = [0x00, 0x00, 0xD1, 0xD7, 0xC1, 0x50, (byte)authority.Length, .. authority];
        byte[] headers = [0x01, (byte)fields.Length, .. fields];

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var buffer = new byte[256];
        var answered = 0;

        long? code = null;

        try
        {
            await using var connection = await QuicConnection.ConnectAsync(options, timeout.Token);

            await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, timeout.Token);

            await stream.WriteAsync(headers, completeWrites: true, timeout.Token);

            int read;

            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                answered += read;
            }
        }
        catch (QuicException e)
        {
            code = e.ApplicationErrorCode;
        }
        catch (AuthenticationException)
        {
            // the server failed the handshake
        }

        Assert.AreEqual(0, answered, "The refused client was answered");

        return code;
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

    private static void RequireQuic()
    {
        if (!QuicConnection.IsSupported)
        {
            Assert.Inconclusive("QUIC is not supported on this machine (msquic missing).");
        }
    }

    // A self-signed client certificate, which the validators here name as their own anchor.
    private static X509Certificate2 CreateClientCertificate()
    {
        using var key = RSA.Create(2048);

        var request = new CertificateRequest("CN=genhttp-client", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    // HTTP/3 alone, or the TCP transports, behind the validator given, on one reactor, which takes connections in turn.
    private static async Task<RunningServer> ServerAsync(IHandlerBuilder handler, ICertificateValidator? validator, Version version,
        ILoggerFactory? logging = null)
    {
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var http3 = version == HttpVersion.Version30;

        var host = Host.Create(options: new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 1 } })
                       .Handler(handler)
                       .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), certificateValidator: validator,
                             httpProtocols: http3 ? HttpProtocols.Http3 : HttpProtocols.Http1AndHttp2);

        if (logging is not null)
        {
            host = host.Logging(logging);
        }

        await host.StartAsync();

        // 127.0.0.1 for HTTP/3, which a loopback binding is not reachable through ::1 by (see Http3Tests).
        return new RunningServer(host, port, http3 ? $"https://127.0.0.1:{port}/" : $"https://localhost:{port}/");
    }

    // Asks for exactly the version given, with the certificate given.
    private static HttpClient CreateClient(Version version, X509Certificate2? clientCertificate)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
                ClientCertificates = clientCertificate is not null ? [clientCertificate] : null,
            },
        };

        return new HttpClient(handler)
        {
            DefaultRequestVersion = version,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    // A disposed certificate has no handle left.
    private static async Task AssertDisposedAsync(X509Certificate certificate, string message)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (certificate.Handle != IntPtr.Zero)
        {
            if (timeout.IsCancellationRequested)
            {
                Assert.Fail(message);
            }

            await Task.Delay(50);
        }
    }

    // Passes the client's datagrams on to the server and drops the server's, so no handshake through it completes. Done once
    // the server has answered, by when the connection and the handler serving it exist.
    private static Task RelayOneWayAsync(UdpClient relay, ushort port)
    {
        var server = new IPEndPoint(IPAddress.Loopback, port);

        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var datagram = await relay.ReceiveAsync();

                    if (datagram.RemoteEndPoint.Equals(server))
                    {
                        answered.TrySetResult();
                    }
                    else
                    {
                        await relay.SendAsync(datagram.Buffer, server);
                    }
                }
            }
            catch (Exception e) when (e is ObjectDisposedException or SocketException)
            {
                // the test is over
            }
        });

        return answered.Task;
    }

    private sealed class RunningServer(IServerHost host, ushort port, string url) : IAsyncDisposable
    {
        public ushort Port => port;

        public string Url => url;

        public async ValueTask DisposeAsync() => await host.StopAsync();
    }

    /// <summary>
    /// The entries the server logs for clients turned away at the handshake, with their level and the reason they carry; or a
    /// sink that refuses them.
    /// </summary>
    private sealed class FailureLog(bool refuses = false) : ILoggerFactory, ILogger
    {
        public const string Refusal = "The log sink refused the entry";

        private const string Failure = "Failed to authenticate client connection";

        private readonly ConcurrentQueue<(LogLevel Level, string? Reason)> _entries = new();

        private readonly TaskCompletionSource _logged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyCollection<(LogLevel Level, string? Reason)> Entries => _entries;

        public Task Logged => _logged.Task;

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
            // not needed for testing purposes
        }

        public void Dispose()
        {
            // not needed for testing purposes
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception) == Failure)
            {
                _entries.Enqueue((logLevel, exception?.Message));
                _logged.TrySetResult();

                if (refuses)
                {
                    throw new IOException(Refusal);
                }
            }
        }
    }

    /// <summary>Refuses whatever it is given, or throws; with an anchor, asks for a certificate checked against it.</summary>
    private sealed class RefusingValidator(string? clientCaPem, bool throws = false) : IMutualTlsValidator
    {
        public const string Failure = "The validator failed";

        public X509Certificate? Given { get; private set; }

        public bool RequireCertificate => clientCaPem != null;

        public X509RevocationMode RevocationCheck => X509RevocationMode.NoCheck;

        public string? ClientCaPem => clientCaPem;

        public bool Validate(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors policyErrors)
        {
            Given = certificate;
            return throws ? throw new InvalidOperationException(Failure) : false;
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
