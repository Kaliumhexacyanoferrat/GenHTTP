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
