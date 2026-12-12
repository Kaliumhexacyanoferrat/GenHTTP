using System.Net;
using System.Net.Quic;
using System.Net.Security;

using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.IO;

using GenHTTP.Testing.Acceptance.Utilities;

using Host = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// The Date field of an HTTP/2 or HTTP/3 response, which RFC 9110 6.6.1 has a server with a clock
/// send and which caches compute a response's age from. As over HTTP/1.1, the engine sends the
/// current date, unless the handler set one of its own, which then goes out alone.
/// </summary>
[TestClass]
public sealed class StreamedDateHeaderTests
{
    // RFC 9110's own example, far enough from now that it cannot pass for the engine's.
    private const string HandlerDate = "Sun, 06 Nov 1994 08:49:37 GMT";

    [IoxideTestMethod]
    public async Task TestHttp2SendsTheDate()
        => await AssertCurrentDateAsync(HttpVersion.Version20, secure: false);

    [IoxideTestMethod]
    public async Task TestHttp2OverTlsSendsTheDate()
        => await AssertCurrentDateAsync(HttpVersion.Version20, secure: true);

    [IoxideTestMethod]
    public async Task TestHttp3SendsTheDate()
    {
        if (!QuicConnection.IsSupported)
        {
            Assert.Inconclusive("QUIC is not supported on this machine (msquic missing).");
        }

        await AssertCurrentDateAsync(HttpVersion.Version30, secure: true);
    }

    [IoxideTestMethod]
    public async Task TestHttp2KeepsTheHandlersDate()
        => await AssertHandlerDateAsync(HttpVersion.Version20, secure: false);

    [IoxideTestMethod]
    public async Task TestHttp2OverTlsKeepsTheHandlersDate()
        => await AssertHandlerDateAsync(HttpVersion.Version20, secure: true);

    [IoxideTestMethod]
    public async Task TestHttp3KeepsTheHandlersDate()
    {
        if (!QuicConnection.IsSupported)
        {
            Assert.Inconclusive("QUIC is not supported on this machine (msquic missing).");
        }

        await AssertHandlerDateAsync(HttpVersion.Version30, secure: true);
    }

    private static async Task AssertCurrentDateAsync(Version version, bool secure)
    {
        var before = DateTimeOffset.UtcNow;

        using var response = await GetAsync(version, secure, request => request.Respond().Content("body").Build());

        var after = DateTimeOffset.UtcNow;

        Assert.HasCount(1, Dates(response), "the response carries one Date");

        var date = response.Headers.Date;

        Assert.IsNotNull(date);

        // Whole seconds on the wire, so the date may trail the request by up to one.
        Assert.IsTrue(date.Value >= before.AddSeconds(-2) && date.Value <= after.AddSeconds(2),
                      $"{date.Value:r} is not the time of the request, {before:r} to {after:r}");
    }

    private static async Task AssertHandlerDateAsync(Version version, bool secure)
    {
        // Mixed case: field names are case-insensitive, so this is still the handler's Date.
        using var response = await GetAsync(version, secure, request => request.Respond()
                                                                                .Header("dAtE", HandlerDate)
                                                                                .Content("body")
                                                                                .Build());

        CollectionAssert.AreEqual(new[] { HandlerDate }, Dates(response), "the handler's Date went out, and only that one");
    }

    // The Date values as received, so that a second one shows.
    private static string[] Dates(HttpResponseMessage response)
        => response.Headers.NonValidated.TryGetValues("Date", out var values) ? values.ToArray() : [];

    private static async Task<HttpResponseMessage> GetAsync(Version version, bool secure, Func<IRequest, IResponse?> respond)
    {
        var port = (ushort)TestHost.NextPort();

        var host = Host.Create().Handler(new FunctionalHandler(respond));

        IServerHost server;

        if (secure)
        {
            var (certificate, key) = IoxideCertificates.Create("localhost", IoxideCertificates.Isolated());

            var protocols = version == HttpVersion.Version30 ? HttpProtocols.Http3 : HttpProtocols.Http1AndHttp2;

            server = host.Bind(IPAddress.Loopback, port, new FileCertificateProvider(certificate, key), httpProtocols: protocols);
        }
        else
        {
            server = host.Bind(IPAddress.Loopback, port, HttpProtocols.Http2);
        }

        await server.StartAsync();

        try
        {
            var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            };

            using var client = new HttpClient(handler)
            {
                DefaultRequestVersion = version,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Timeout = TimeSpan.FromSeconds(10),
            };

            var scheme = secure ? "https" : "http";

            var response = await client.GetAsync($"{scheme}://127.0.0.1:{port}/");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(version, response.Version);

            // Read the body now, while the server is still up.
            await response.Content.LoadIntoBufferAsync();

            return response;
        }
        finally
        {
            await server.StopAsync();
        }
    }

}
