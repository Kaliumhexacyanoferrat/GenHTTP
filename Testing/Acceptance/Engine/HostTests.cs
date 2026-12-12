using System.Net;
using System.Net.Sockets;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Engine.Internal;
using GenHTTP.Modules.Layouting;

namespace GenHTTP.Testing.Acceptance.Engine;

[TestClass]
public sealed class HostTests
{

    [TestMethod]
    public void TestPortZeroThrows()
    {
        var host = Host.Create();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => host.Port(0));
    }

    [TestMethod]
    public async Task TestRunAsyncReturnsErrorCodeWithoutHandler()
    {
        var host = Host.Create();

        var exitCode = await host.RunAsync();

        Assert.AreEqual(-1, exitCode);
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task TestStart(ServerEngine engine)
    {
        await using var runner = new TestHost(Layout.Create().Build(), serverEngine: engine);

        await runner.Host.StartAsync();

        using var response = await runner.GetResponseAsync();

        await response.AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task TestRestart(ServerEngine engine)
    {
        await using var runner = new TestHost(Layout.Create().Build(), serverEngine: engine);

        await runner.Host.RestartAsync();

        using var response = await runner.GetResponseAsync();

        await response.AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task TestRestartWithConnectionsInTimeWait(ServerEngine engine)
    {
        await using var runner = await TestHost.RunAsync(Layout.Create(), engine: engine);

        // the server closes this connection first, which leaves it in TIME_WAIT on the server's port
        using (var client = new TcpClient("127.0.0.1", runner.Port))
        {
            var stream = client.GetStream();

            await stream.WriteAsync("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"u8.ToArray());

            await stream.CopyToAsync(Stream.Null);
        }

        await runner.Host.RestartAsync();

        using var response = await runner.GetResponseAsync();

        await response.AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task TestAPortServedAlreadyFailsTheStart(ServerEngine engine)
    {
        await using var first = await TestHost.RunAsync(Layout.Create(), engine: engine);

        await using var second = new TestHost(Layout.Create().Build(), serverEngine: engine);

        second.Host.Port((ushort)first.Port);

        var e = await Assert.ThrowsAsync<Exception>(async () => await second.StartAsync());

        // each engine throws an exception of its own, with the socket error in it
        Assert.AreEqual(SocketError.AddressAlreadyInUse, SocketErrorOf(e));

        using var response = await first.GetResponseAsync();

        await response.AssertStatusAsync(HttpStatusCode.NotFound);
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task TestAnExtraPortServedAlreadyFailsTheStart(ServerEngine engine)
    {
        await using var first = await TestHost.RunAsync(Layout.Create(), engine: engine);

        await using var second = new TestHost(Layout.Create().Build(), serverEngine: engine);

        // a port nobody serves first, so the one served already is an extra binding
        second.Host.Bind(null, (ushort)second.Port).Bind(null, (ushort)first.Port);

        var e = await Assert.ThrowsAsync<Exception>(async () => await second.StartAsync());

        Assert.AreEqual(SocketError.AddressAlreadyInUse, SocketErrorOf(e));
    }

    private static SocketError? SocketErrorOf(Exception? e) => e switch
    {
        null => null,
        SocketException socketException => socketException.SocketErrorCode,
        _ => SocketErrorOf(e.InnerException)
    };

}
