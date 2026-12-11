using System.Buffers;
using System.IO.Pipelines;
using System.Text;

using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;
using GenHTTP.Engine.Shared.Types;
using GenHTTP.Modules.Functional;
using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;

using NSubstitute;

namespace GenHTTP.Testing.Acceptance.Engine;

[TestClass]
public class WireTests : WireTest
{

    #region Tests
    
    [TestMethod]
    public async Task TestNoHost()
    {
        await TestAsync("GET / HTTP/1.0\r\n", "Host");
    }

    [TestMethod]
    public async Task TestUnsupportedProtocolVersion()
    {
        await TestAsync("GET / HTTP/2.0\r\n", "Unsupported HTTP version");
    }

    [TestMethod]
    public async Task TestUnexpectedProtocol()
    {
        await TestAsync("GET / GENHTTP/1.0\r\n", "Invalid HTTP version");
    }

    [TestMethod]
    public async Task TestNoKeepAliveForHttp10()
    {
        await using var host = await TestHost.RunAsync(Layout.Create());

        var result = await SendAsync(host, w =>
        {
            w.Write($"GET / HTTP/1.0{NL}");
            w.Write($"Host: 127.0.0.1{NL}");
            w.Write($"{NL}");
        });

        AssertX.DoesNotContain("Keep-Alive", result);
    }

    /// <summary>
    /// A client spells the Connection header in whatever case it likes - browsers and curl both
    /// send "keep-alive" - so the value has to be compared case-insensitively. Two requests are
    /// pipelined onto one connection, the first asking to keep it alive in lowercase and the second
    /// to close it: honouring the first is exactly what lets the second be answered at all, so a
    /// case-sensitive comparison closes after the first and only one response comes back.
    /// </summary>
    [TestMethod]
    [MultiEngineTest]
    public async Task TestKeepAliveIsCaseInsensitive(ServerEngine engine)
    {
        await using var host = await TestHost.RunAsync(Layout.Create(), engine: engine);

        var result = await SendAsync(host, w =>
        {
            w.Write($"GET / HTTP/1.1{NL}");
            w.Write($"Host: 127.0.0.1{NL}");
            w.Write($"Connection: keep-alive{NL}");
            w.Write($"{NL}");

            w.Write($"GET / HTTP/1.1{NL}");
            w.Write($"Host: 127.0.0.1{NL}");
            w.Write($"Connection: close{NL}");
            w.Write($"{NL}");
        });

        var responses = result.Split("HTTP/1.1 ").Length - 1;

        Assert.AreEqual(2, responses, "The lowercase keep-alive was not honoured, so the connection closed before the second request could be answered.");
    }

    [TestMethod]
    public async Task TestNoKeepAliveForConnectionClose()
    {
        await using var host = await TestHost.RunAsync(Layout.Create());

        var result = await SendAsync(host, w =>
        {
            w.Write($"GET / HTTP/1.1{NL}");
            w.Write($"Host: 127.0.0.1{NL}");
            w.Write($"Connection: close{NL}");
            w.Write($"{NL}");
        });

        AssertX.DoesNotContain("Keep-Alive", result);
    }

    /// <summary>
    /// An HTTP/1.0 client takes its connection to close after the response, unless it asked to keep
    /// it and the response says it was kept. Two requests are pipelined, the first asking to keep the
    /// connection and the second not: the first answer has to announce it, the second must not.
    /// </summary>
    [TestMethod]
    [MultiEngineTest]
    public async Task TestKeepAliveForHttp10(ServerEngine engine)
    {
        if (engine == ServerEngine.Internal)
        {
            Assert.Inconclusive("Internal answers an HTTP/1.0 request as it would an HTTP/1.1 one (#1001).");
        }

        await using var host = await TestHost.RunAsync(Content.From(Resource.FromString("Hello World!")), engine: engine);

        var result = await SendAsync(host, w =>
        {
            w.Write($"GET / HTTP/1.0{NL}");
            w.Write($"Host: 127.0.0.1{NL}");
            w.Write($"Connection: Keep-Alive{NL}");
            w.Write($"{NL}");

            w.Write($"GET / HTTP/1.0{NL}");
            w.Write($"Host: 127.0.0.1{NL}");
            w.Write($"{NL}");
        });

        var responses = result.Split("HTTP/1.1 ")[1..];

        Assert.AreEqual(2, responses.Length, result);

        Assert.IsTrue(responses[0].Contains("Connection: Keep-Alive", StringComparison.OrdinalIgnoreCase), result);
        Assert.IsFalse(responses[1].Contains("Keep-Alive", StringComparison.OrdinalIgnoreCase), result);
    }

    /// <summary>
    /// HTTP/1.0 has no chunked coding, so a body whose length is not known up front goes out as it is,
    /// and only the end of the connection can end it, also when the client asked to keep the connection.
    /// </summary>
    [TestMethod]
    [MultiEngineTest]
    public async Task TestNoChunkedBodyForHttp10(ServerEngine engine)
    {
        if (engine == ServerEngine.Internal)
        {
            Assert.Inconclusive("Internal answers an HTTP/1.0 request as it would an HTTP/1.1 one (#1001).");
        }

        var handler = Inline.Create().Get((IRequest request) => request.Respond().Content(new UnknownLengthContent()).Build());

        await using var host = await TestHost.RunAsync(handler, defaults: false, engine: engine);

        var result = await SendAsync(host, w =>
        {
            w.Write($"GET / HTTP/1.0{NL}");
            w.Write($"Host: 127.0.0.1{NL}");
            w.Write($"Connection: Keep-Alive{NL}");
            w.Write($"{NL}");
        });

        var headEnd = result.IndexOf($"{NL}{NL}", StringComparison.Ordinal);

        var head = result[..headEnd];

        Assert.IsFalse(head.Contains("Transfer-Encoding", StringComparison.OrdinalIgnoreCase), head);
        Assert.IsFalse(head.Contains("Keep-Alive", StringComparison.OrdinalIgnoreCase), head);

        Assert.AreEqual("Hello World", result[(headEnd + 4)..]);
    }

    /// <summary>
    /// A HEAD response has no body that only the end of the connection could end, so an HTTP/1.0 client
    /// that asked to keep its connection keeps it, also for content whose length is not known up front.
    /// </summary>
    [TestMethod]
    [MultiEngineTest]
    public async Task TestKeepAliveForHttp10Head(ServerEngine engine)
    {
        if (engine == ServerEngine.Internal)
        {
            Assert.Inconclusive("Internal answers an HTTP/1.0 request as it would an HTTP/1.1 one (#1001).");
        }

        var handler = Inline.Create().Get((IRequest request) => request.Respond().Content(new UnknownLengthContent()).Build());

        await using var host = await TestHost.RunAsync(handler, defaults: false, engine: engine);

        var result = await SendAsync(host, w =>
        {
            w.Write($"HEAD / HTTP/1.0{NL}");
            w.Write($"Host: 127.0.0.1{NL}");
            w.Write($"Connection: Keep-Alive{NL}");
            w.Write($"{NL}");

            w.Write($"GET / HTTP/1.0{NL}");
            w.Write($"Host: 127.0.0.1{NL}");
            w.Write($"{NL}");
        });

        var responses = result.Split("HTTP/1.1 ")[1..];

        Assert.AreEqual(2, responses.Length, result);

        Assert.IsTrue(responses[0].Contains("Connection: Keep-Alive", StringComparison.OrdinalIgnoreCase), result);
        Assert.IsFalse(responses[0].Contains("Transfer-Encoding", StringComparison.OrdinalIgnoreCase), result);
    }

    /// <summary>
    /// The shared response handler announces no chunked coding to an HTTP/1.0 client, so a body of
    /// unknown length must not come in chunks either. No engine gives it such a response yet, so the
    /// handler is driven directly.
    /// </summary>
    [TestMethod]
    public async Task TestNoChunkedBodyForHttp10FromSharedHandler()
    {
        var output = new MemoryStream();

        var writer = PipeWriter.Create(output);

        var server = Substitute.For<IServer>();

        // The Server header is cached for the whole process, so it gets the version Internal gives it.
        server.Version.Returns(typeof(GenHTTP.Engine.Internal.Host).Assembly.GetName().Version?.ToString() ?? "(n/a)");

        var handler = new ResponseHandler(new PipeContext(server, writer));

        var response = new ResponseBuilder().Content(new UnknownLengthContent()).Build();

        Assert.IsTrue(await handler.HandleAsync(null, response, HttpProtocol.Http10, keepAlive: false, headRequest: false));

        await writer.FlushAsync();

        var result = Encoding.ASCII.GetString(output.ToArray());

        var headEnd = result.IndexOf($"{NL}{NL}", StringComparison.Ordinal);

        Assert.IsFalse(result[..headEnd].Contains("Transfer-Encoding", StringComparison.OrdinalIgnoreCase), result);

        Assert.AreEqual("Hello World", result[(headEnd + 4)..]);
    }

    #endregion

    #region Helpers

    // A body whose length is only known once it has been written.
    private sealed class UnknownLengthContent : IResponseContent
    {

        public ulong? Length => null;

        public ContentType? Type => null;

        public ReadOnlyMemory<byte>? Encoding => null;

        public ValueTask<ulong?> CalculateChecksumAsync() => new((ulong?)null);

        public ValueTask WriteAsync(IResponseSink sink)
        {
            sink.Writer.Write("Hello World"u8);
            return ValueTask.CompletedTask;
        }

    }

    // A connection that is only its writer, to see the bytes the shared response handler writes.
    private sealed class PipeContext(IServer server, PipeWriter writer) : IClientContext
    {

        public IServer Server => server;

        public Stream Stream => Stream.Null;

        public PipeWriter Writer => writer;

    }

    #endregion

}
