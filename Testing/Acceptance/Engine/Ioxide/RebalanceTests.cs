using System.Diagnostics;
using System.Net;

using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Ioxide;

using GenHTTP.Engine.Ioxide;

using GenHTTP.Modules.Functional;

using Host = GenHTTP.Engine.Ioxide.Host;

namespace GenHTTP.Testing.Acceptance.Engine.Ioxide;

/// <summary>
/// With <see cref="TcpTransportOptions.Rebalance"/>, a busy reactor gives connections to an idle one, which serves them on.
/// </summary>
[TestClass]
public sealed class RebalanceTests
{

    [IoxideTestMethod]
    public async Task TestBusyConnectionsAreGivenToAnIdleReactorAndServedThere()
    {
        var port = (ushort)TestHost.NextPort();

        var server = Host.Create(options: new EngineOptions
                         {
                             Reactor = new ReactorOptions { ReactorCount = 2 },
                             Tcp = new TcpTransportOptions { Rebalance = true, RebalanceIntervalMs = 750 },
                         })
                         .Handler(Inline.Create()
                                        .Get("/shard", () => Shard())
                                        .Get("/spin", () => Spin()))
                         .Bind(IPAddress.Loopback, port);

        await server.StartAsync();

        // One client per connection, each keeping its own alive.
        var clients = Enumerable.Range(0, 12).Select(_ => Client()).ToList();

        try
        {
            var shards = new List<string>();

            foreach (var client in clients)
            {
                shards.Add(await client.GetStringAsync($"http://127.0.0.1:{port}/shard"));
            }

            // The busy ones on the reactor most connections landed on, the other one idle.
            var busyShard = shards.GroupBy(s => s).MaxBy(g => g.Count())!.Key;
            var busy = clients.Where((_, i) => shards[i] == busyShard).Take(6).ToList();

            Assert.IsGreaterThan(1, busy.Count, "one busy connection alone is never moved");

            var moved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            var loads = busy.Select(client => Task.Run(async () =>
            {
                var after = 0;

                while (!deadline.IsCancellationRequested && after < 3)
                {
                    var shard = await client.GetStringAsync($"http://127.0.0.1:{port}/spin");

                    if (shard != busyShard)
                    {
                        moved.TrySetResult(shard);
                    }

                    // A few more requests on every connection once one has moved: they are still answered.
                    if (moved.Task.IsCompleted)
                    {
                        after++;
                    }
                }
            })).ToList();

            await Task.WhenAll(loads);

            Assert.IsTrue(moved.Task.IsCompleted, "no connection was given to the idle reactor");
            Assert.AreNotEqual(busyShard, moved.Task.Result);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());

            await server.StopAsync();
        }
    }

    private static HttpClient Client() => new(new SocketsHttpHandler { MaxConnectionsPerServer = 1 }) { Timeout = TimeSpan.FromSeconds(10) };

    private static string Shard() => IoxideReactor.Current.ShardIndex.ToString();

    // 4 ms on the reactor's thread, which counts towards the connection's weight.
    private static string Spin()
    {
        var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 250;

        while (Stopwatch.GetTimestamp() < until)
        {
        }

        return Shard();
    }

}
