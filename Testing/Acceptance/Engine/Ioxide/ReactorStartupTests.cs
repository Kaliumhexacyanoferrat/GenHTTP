using System.Net;
using System.Net.Sockets;

using GenHTTP.Api.Infrastructure;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.IO;
using GenHTTP.Modules.Layouting;

using ioxide;

using Host = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// A start that cannot go through fails with its reason: a port another server holds, before any
/// reactor runs, and a reactor that cannot start, instead of ending the process from the reactor's
/// thread or leaving a server that listens one reactor short.
/// </summary>
[TestClass]
public sealed class ReactorStartupTests
{

    [IoxideTestMethod]
    public async Task TestARingTheKernelRefusesFailsTheStart()
    {
        // Every kernel refuses a ring this large, so this fails the same way an old kernel does.
        var options = new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 2, RingEntries = 65_536 } };

        var server = Build(options: options);

        var e = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await server.StartAsync());

        // ioxide names the cause, and the start passes it on
        StringAssert.Contains(e.Message, "32768");
        Assert.IsNotNull(e.InnerException);

        await server.StopAsync();
    }

    [IoxideTestMethod]
    public async Task TestAThrowFromOnReactorStartFailsTheStart()
    {
        var options = new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 2 } };

        var server = Build(_ => throw new InvalidOperationException("The reactor callback failed"), options);

        var e = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await server.StartAsync());

        StringAssert.Contains(e.Message, "The reactor callback failed");

        await server.StopAsync();
    }

    [IoxideTestMethod]
    public async Task TestAPortTakenAlreadyFailsTheStart()
    {
        var port = (ushort)TestHost.NextPort();

        // a listener without SO_REUSEPORT, which the check of the ports finds before any reactor runs
        using var taken = new TcpListener(IPAddress.Any, port);

        taken.Start();

        var options = new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 2 } };

        var server = Build(options: options, port: port);

        var e = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await server.StartAsync());

        Assert.AreEqual(SocketError.AddressAlreadyInUse, (e.InnerException as SocketException)?.SocketErrorCode);

        await server.StopAsync();
    }

    [IoxideTestMethod]
    public async Task TestAServerStartsOnAnotherAddressOfAServedPort()
    {
        var port = (ushort)TestHost.NextPort();

        var first = Build(port: port);

        await first.StartAsync();

        try
        {
            // loopback as well, but not the address the first serves
            var second = Create().Bind(IPAddress.Parse("127.0.0.2"), port);

            await second.StartAsync();

            await second.StopAsync();
        }
        finally
        {
            await first.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestAPortServedOverIpv4FailsADualStackStart()
    {
        var port = (ushort)TestHost.NextPort();

        // 0.0.0.0 alone, which the [::] of a dual-stack server overlaps, as it takes IPv4 clients too
        var first = Create().Bind(IPAddress.Any, port, dualStack: false);

        await first.StartAsync();

        try
        {
            var second = Create().Port(port);

            var e = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await second.StartAsync());

            Assert.AreEqual(SocketError.AddressAlreadyInUse, (e.InnerException as SocketException)?.SocketErrorCode);

            await second.StopAsync();
        }
        finally
        {
            await first.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestTheReactorsServeOnceStarted()
    {
        var options = new EngineOptions { Reactor = new ReactorOptions { ReactorCount = 2 } };

        var port = (ushort)TestHost.NextPort();

        var server = Build(options: options, port: port);

        await server.StartAsync();

        try
        {
            using var client = new HttpClient();

            Assert.AreEqual("ok", await client.GetStringAsync($"http://localhost:{port}/ok"));
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [IoxideTestMethod]
    public async Task TestASizeTheReactorCannotRunWithIsRefusedBeforeItRuns()
    {
        // ioxide refuses this in the reactor's constructor, which the engine reaches before starting
        // any thread - so nothing is left half started to stop afterwards.
        var options = new EngineOptions { Tcp = new TcpTransportOptions { RecvQueueEntries = 100 } };

        var server = Build(options: options);

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await server.StartAsync());

        await server.StopAsync();
    }

    [IoxideTestMethod]
    public async Task TestReceiveQueueThresholdsTheReactorCannotRunWithAreRefused()
    {
        // ioxide wants 0 < RecvQueueResumeAt < RecvQueuePauseAt < RecvQueueEntries, so each of these fails the start
        // only if the engine passes it on: a pause at the 128 entries of the default queue, and a resume at the
        // default pause of 32.
        await AssertStartRefusedAsync(new TcpTransportOptions { RecvQueuePauseAt = 128 });
        await AssertStartRefusedAsync(new TcpTransportOptions { RecvQueueResumeAt = 32 });
    }

    [IoxideTestMethod]
    public void TestTheReceiveQueueDefaultsAreIoxides()
    {
        var engine = new TcpTransportOptions();
        var ioxideDefaults = new TcpOptions();

        Assert.AreEqual(ioxideDefaults.RecvQueueEntries, engine.RecvQueueEntries);
        Assert.AreEqual(ioxideDefaults.RecvQueuePauseAt, engine.RecvQueuePauseAt);
        Assert.AreEqual(ioxideDefaults.RecvQueueResumeAt, engine.RecvQueueResumeAt);
    }

    [IoxideTestMethod]
    public void TestTheRebalanceDefaultsAreIoxides()
    {
        var engine = new TcpTransportOptions();
        var ioxideDefaults = new TcpOptions();

        Assert.AreEqual(ioxideDefaults.Rebalance, engine.Rebalance);
        Assert.AreEqual(ioxideDefaults.RebalanceIntervalMs, engine.RebalanceIntervalMs);
    }

    private static async Task AssertStartRefusedAsync(TcpTransportOptions tcp)
    {
        var server = Build(options: new EngineOptions { Tcp = tcp });

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await server.StartAsync());

        await server.StopAsync();
    }

    private static IServerHost Build(Action<Reactor>? onReactorStart = null, EngineOptions? options = null, ushort? port = null)
        => Create(onReactorStart, options).Bind(IPAddress.Loopback, port ?? (ushort)TestHost.NextPort());

    private static IServerHost Create(Action<Reactor>? onReactorStart = null, EngineOptions? options = null)
        => Host.Create(onReactorStart, options)
               .Handler(Layout.Create().Add("ok", Content.From(Resource.FromString("ok"))));

}
