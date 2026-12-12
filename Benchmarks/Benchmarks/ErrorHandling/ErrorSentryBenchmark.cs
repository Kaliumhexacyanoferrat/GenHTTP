using System.Threading.Tasks.Sources;

using BenchmarkDotNet.Attributes;

using GenHTTP.Api.Content;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;

using GenHTTP.Benchmarks.Infrastructure;

using GenHTTP.Engine.Shared.Infrastructure;

using GenHTTP.Modules.ErrorHandling;
using GenHTTP.Modules.Layouting;

using StringContent = GenHTTP.Modules.IO.Strings.StringContent;

namespace GenHTTP.Benchmarks.Benchmarks.ErrorHandling;

[MemoryDiagnoser]
public class ErrorSentryBenchmark
{
    private static readonly StringContent Body = new("1");

    private readonly Gate _gate = new();

    private BenchmarkContext _answering = default!;

    private BenchmarkContext _waiting = default!;

    [GlobalSetup]
    public async Task Setup()
    {
        _answering = await CreateContext(new AnsweringHandler());

        _waiting = await CreateContext(new WaitingHandler(_gate));
    }

    [Benchmark]
    public ValueTask AnswersAtOnce() => _answering.Execute();

    [Benchmark]
    public async ValueTask Waits()
    {
        var pending = _waiting.Execute();

        _gate.Open();

        await pending;
    }

    // The root the engines install, so ErrorSentry is called and calls on as it does in a server.
    private static async Task<BenchmarkContext> CreateContext(IHandler content)
    {
        var root = new CoreRouter(Layout.Create().Add("content", content).Build(), [ServerCompliance.Create(), ErrorHandler.Default()]);

        var context = new BenchmarkContext("GET /content HTTP/1.1\r\nHost: localhost:8080\r\n\r\n", root);

        await context.PrepareAsync();

        return context;
    }

    private sealed class AnsweringHandler : IHandler
    {

        public ValueTask PrepareAsync(IServer server) => default;

        public ValueTask<IResponse?> HandleAsync(IRequest request) => new(request.Respond().Content(Body).Build());

    }

    private sealed class WaitingHandler(Gate gate) : IHandler
    {

        public ValueTask PrepareAsync(IServer server) => default;

        public async ValueTask<IResponse?> HandleAsync(IRequest request)
        {
            await gate.WaitAsync();

            return request.Respond().Content(Body).Build();
        }

    }

    // Resumes the waiting handler inline when opened, so a request waits without a thread pool hop.
    private sealed class Gate : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core;

        public ValueTask WaitAsync() => new(this, _core.Version);

        public void Open() => _core.SetResult(true);

        public void GetResult(short token)
        {
            _core.GetResult(token);
            _core.Reset();
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

    }

}
