using System.Net;
using System.Net.Sockets;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Modules.Layouting;

namespace GenHTTP.Testing.Acceptance.Engine;

[TestClass]
public class BindingTests
{

    #region Tests

    [TestMethod]
    [MultiEngineTest]
    public async Task TestAnyIPv4NoDualStack(ServerEngine engine)
    {
        await using var runner = await RunWith(IPAddress.Any, false, engine);

        Assert.IsTrue(await CanConnectAsync(IPAddress.Loopback, runner.Port));
        Assert.IsFalse(await CanConnectAsync(IPAddress.IPv6Loopback, runner.Port));
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task TestAnyIPv4WithDualStack(ServerEngine engine)
    {
        await using var runner = await RunWith(IPAddress.Any, true, engine);

        Assert.IsTrue(await CanConnectAsync(IPAddress.Loopback, runner.Port));
        Assert.IsTrue(await CanConnectAsync(IPAddress.IPv6Loopback, runner.Port));
    }

    // Not on Kestrel: Kestrel's socket transport binds IPv6Any without forcing IPV6_V6ONLY,
    // so a request against the IPv4 loopback still connects even with dualStack = false.
    [TestMethod]
    [MultiEngineTest]
    public async Task TestAnyIPv6NoDualStack(ServerEngine engine)
    {
        if (engine == ServerEngine.Kestrel) return;

        await using var runner = await RunWith(IPAddress.IPv6Any, false, engine);

        Assert.IsFalse(await CanConnectAsync(IPAddress.Loopback, runner.Port));
        Assert.IsTrue(await CanConnectAsync(IPAddress.IPv6Loopback, runner.Port));
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task TestAnyIPv6WithDualStack(ServerEngine engine)
    {
        await using var runner = await RunWith(IPAddress.IPv6Any, true, engine);

        Assert.IsTrue(await CanConnectAsync(IPAddress.Loopback, runner.Port));
        Assert.IsTrue(await CanConnectAsync(IPAddress.IPv6Loopback, runner.Port));
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task TestLoopbackBindingIsNotReachableOnOtherAddresses(ServerEngine engine)
    {
        await using var runner = await RunWith(IPAddress.Loopback, true, engine);

        Assert.IsTrue(await CanConnectAsync(IPAddress.Loopback, runner.Port));

        // another address of this machine (all of 127.0.0.0/8 is loopback on Linux), which a listener
        // bound to 127.0.0.1 does not accept on - unlike one bound to every interface
        Assert.IsFalse(await CanConnectAsync(IPAddress.Parse("127.0.0.2"), runner.Port), "the port is open on more than the bound address");
    }

    [TestMethod]
    [MultiEngineTest]
    public async Task TestDualStackByDefault(ServerEngine engine)
    {
        await using var runner = await TestHost.RunAsync(Layout.Create(), engine: engine);

        Assert.IsTrue(await CanConnectAsync(IPAddress.Loopback, runner.Port));
        Assert.IsTrue(await CanConnectAsync(IPAddress.IPv6Loopback, runner.Port));
    }

    #endregion

    #region Helpers

    private static async Task<TestHost> RunWith(IPAddress? ip, bool dualStack, ServerEngine engine)
    {
        var runner = new TestHost(Layout.Create().Build(), serverEngine: engine);

        runner.Host.Bind(ip, (ushort)runner.Port, HttpProtocols.All, dualStack);

        await runner.StartAsync();

        return runner;
    }

    private static async Task<bool> CanConnectAsync(IPAddress address, int port, int timeoutMs = 500)
    {
        try
        {
            using var client = new TcpClient(address.AddressFamily);

            var connectTask = client.ConnectAsync(address, port);

            if (await Task.WhenAny(connectTask, Task.Delay(timeoutMs)) == connectTask)
            {
                return client.Connected;
            }
        }
        catch
        {
            // nop
        }

        return false;
    }

    #endregion

}
