using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using GenHTTP.Api.Content;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;

using Host = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// How a TLS connection ends, read off the wire: a clean end sends a close_notify before the FIN, one that broke sends the
/// FIN alone, or BoringSSL's alert after a record that failed to decrypt. The client speaks TLS 1.2, whose record types are
/// in the clear, so an alert shows as one.
/// </summary>
[TestClass]
public sealed class ConnectionEndTests
{
    private const byte Alert = 21;

    private const byte ApplicationData = 23;

    [IoxideTestMethod]
    public async Task TestACleanEndSendsACloseNotify()
    {
        await using var server = await ServerAsync(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))).Build());

        using var connection = await TlsConnection.OpenAsync(server.Port);

        await connection.SendAsync("GET /ok HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

        var records = await connection.ReadRecordsAsync();

        CollectionAssert.Contains(records, ApplicationData, "The response did not arrive");
        Assert.AreEqual(Alert, records[^1], "The connection ended without a close_notify");
    }

    [IoxideTestMethod]
    public async Task TestAResponseThatFailsEndsWithoutACloseNotify()
    {
        await using var server = await ServerAsync(new FailingMidBodyHandler());

        using var connection = await TlsConnection.OpenAsync(server.Port);

        await connection.SendAsync("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n");

        var records = await connection.ReadRecordsAsync();

        CollectionAssert.Contains(records, ApplicationData, "The head did not arrive");
        CollectionAssert.DoesNotContain(records, Alert, "The cut response ended with a close_notify, as if it were whole");
    }

    [IoxideTestMethod]
    public async Task TestAResponseThatFailsIsReportedByIoxide()
    {
        // The server stops inside the capture, so whatever its reactor reports is in.
        var server = await ServerAsync(new FailingMidBodyHandler());

        var stderr = await IoxideStandardError.CaptureAsync(async () =>
        {
            await using (server)
            {
                using var connection = await TlsConnection.OpenAsync(server.Port);

                await connection.SendAsync("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n");

                await connection.ReadRecordsAsync();
            }
        });

        Assert.Contains("IOX-TCP-002", stderr, "The fault was not reported");
        Assert.Contains(FailingMidBodyContent.Failure, stderr, "The fault reported was not the content's");
    }

    [IoxideTestMethod]
    [DataRow("PRI * HTTP/2.0\r\n", false)] // a start of the preface keeps the engine reading for it, and that read fails
    [DataRow("GET / HTTP/1.1\r\n", true)] // HTTP/1.1 from its first byte, so the read that fails is Http1Driver's
    public async Task TestARecordThatFailsToDecryptBeforeTheFirstRequestIsAnsweredWithAnAlert(string start, bool reported)
    {
        // No ALPN, so the engine reads the first bytes to tell HTTP/2's preface from HTTP/1.1. The server stops inside the
        // capture, so whatever its reactor reports is in.
        var server = await ServerAsync(Layout.Create().Build(), HttpProtocols.Http1AndHttp2);

        var stderr = await IoxideStandardError.CaptureAsync(async () =>
        {
            await using (server)
            {
                using var connection = await TlsConnection.OpenAsync(server.Port);

                await connection.SendAsync(start);

                await connection.SendRawAsync(UndecryptableRecord());

                var records = await connection.ReadRecordsAsync();

                CollectionAssert.AreEqual(new[] { Alert }, records, "BoringSSL's alert did not go out: the TLS pipe was never ended");
            }
        });

        if (reported)
        {
            // An HTTP/1.1-only port, which never reads for the preface, already reported it this way.
            Assert.Contains("IOX-TCP-002", stderr, "Http1Driver's failed read was not reported");
        }
        else
        {
            Assert.DoesNotContain("IOX-TCP-002", stderr);
        }
    }

    [IoxideTestMethod]
    public async Task TestAPeerTheValidatorRefusesGetsTheFinAlone()
    {
        var stderr = await AssertRefusedAsync(new RefusingValidator(throws: false));

        Assert.DoesNotContain("IOX-TCP-002", stderr, "A refusal is no fault to report");
    }

    [IoxideTestMethod]
    public async Task TestAValidatorThatThrowsEndsTheConnectionAndIsReported()
    {
        var stderr = await AssertRefusedAsync(new RefusingValidator(throws: true));

        Assert.Contains(RefusingValidator.Failure, stderr, "The validator's fault was not reported");
    }

    #region Infrastructure

    // The handshake completes, then the engine turns the peer away: with no close_notify, so the client can tell. Returns
    // the server's stderr.
    private static async Task<string> AssertRefusedAsync(ICertificateValidator validator)
    {
        var server = await ServerAsync(Layout.Create().Build(), validator: validator);

        return await IoxideStandardError.CaptureAsync(async () =>
        {
            await using (server)
            {
                using var connection = await TlsConnection.OpenAsync(server.Port);

                await connection.SendAsync("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n");

                CollectionAssert.AreEqual(Array.Empty<byte>(), await connection.ReadRecordsAsync(), "The refused peer was answered");
            }
        });
    }

    // An application data record of the right shape whose tag cannot match.
    private static byte[] UndecryptableRecord()
    {
        var record = new byte[5 + 40];

        record[0] = ApplicationData;
        record[1] = 3;
        record[2] = 3;
        record[4] = 40;

        new Random(42).NextBytes(record.AsSpan(5));

        return record;
    }

    private static async Task<RunningServer> ServerAsync(IHandler handler, HttpProtocols protocols = HttpProtocols.Http1,
        ICertificateValidator? validator = null)
    {
        var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

        var port = (ushort)TestHost.NextPort();

        var host = Host.Create(options: new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 1 } })
                       .Handler(handler)
                       .Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), certificateValidator: validator,
                             httpProtocols: protocols);

        await host.StartAsync();

        return new RunningServer(host, port);
    }

    private sealed class RunningServer(IServerHost host, ushort port) : IAsyncDisposable
    {
        public ushort Port => port;

        public async ValueTask DisposeAsync() => await host.StopAsync();
    }

    /// <summary>A TLS 1.2 client without ALPN, which can also write past its TLS layer and read the server's records as they are.</summary>
    private sealed class TlsConnection(TcpClient client, NetworkStream raw, SslStream tls) : IDisposable
    {
        public static async Task<TlsConnection> OpenAsync(ushort port)
        {
            var client = new TcpClient();

            await client.ConnectAsync(IPAddress.Loopback, port);

            var raw = client.GetStream();

            var tls = new SslStream(raw, leaveInnerStreamOpen: true, (_, _, _, _) => true);

            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls12,
            });

            return new TlsConnection(client, raw, tls);
        }

        public async Task SendAsync(string text)
        {
            await tls.WriteAsync(Encoding.ASCII.GetBytes(text));
            await tls.FlushAsync();
        }

        public async Task SendRawAsync(byte[] bytes) => await raw.WriteAsync(bytes);

        // The content type of every record the server sends until its FIN.
        public async Task<List<byte>> ReadRecordsAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var received = new MemoryStream();
            var buffer = new byte[16 * 1024];

            int read;

            while ((read = await raw.ReadAsync(buffer, timeout.Token)) > 0)
            {
                received.Write(buffer, 0, read);
            }

            var bytes = received.ToArray();
            var types = new List<byte>();

            for (var at = 0; at + 5 <= bytes.Length; at += 5 + ((bytes[at + 3] << 8) | bytes[at + 4]))
            {
                types.Add(bytes[at]);
            }

            return types;
        }

        public void Dispose()
        {
            tls.Dispose();
            client.Dispose();
        }
    }

    /// <summary>Answers with a body that fails once its first kilobyte is on the wire.</summary>
    private sealed class FailingMidBodyHandler : IHandler
    {
        public ValueTask PrepareAsync(IServer server) => ValueTask.CompletedTask;

        public ValueTask<IResponse?> HandleAsync(IRequest request)
            => new(request.Respond()
                          .Status(ResponseStatus.Ok)
                          .Content(new FailingMidBodyContent())
                          .Build());
    }

    /// <summary>Writes and flushes part of an unknown-length body, then fails.</summary>
    private sealed class FailingMidBodyContent : IResponseContent
    {
        public const string Failure = "The HTTP/1.1 content failed after its headers were sent";

        public ulong? Length => null;

        public ContentType? Type => ContentType.ApplicationOctetStream;

        public ReadOnlyMemory<byte>? Encoding => null;

        public ValueTask<ulong?> CalculateChecksumAsync() => new((ulong?)null);

        public async ValueTask WriteAsync(IResponseSink sink)
        {
            await sink.Stream.WriteAsync(new byte[1024]);
            await sink.Stream.FlushAsync();

            throw new InvalidOperationException(Failure);
        }
    }

    /// <summary>Asks for no client certificate, and refuses every peer, or throws.</summary>
    private sealed class RefusingValidator(bool throws) : ICertificateValidator
    {
        public const string Failure = "The validator failed";

        public bool RequireCertificate => false;

        public X509RevocationMode RevocationCheck => X509RevocationMode.NoCheck;

        public bool Validate(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors policyErrors)
            => throws ? throw new InvalidOperationException(Failure) : false;
    }

    #endregion

}
