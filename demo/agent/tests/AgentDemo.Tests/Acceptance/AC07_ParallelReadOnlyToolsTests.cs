using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-07")]
[Trait("Card", "C-05")]
public class AC07_ParallelReadOnlyToolsTests : IDisposable
{
    private readonly RuntimeHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task ThreeReadOnlyCallsInOneTurn_RunAtTheSameTime_AndResultsKeepCallOrder()
    {
        var probe = new ConcurrencyProbeTool("probe", ToolRisk.ReadOnly, releaseWhenRunning: 3);
        _harness.Tools.Register(probe);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(("probe", """{"path":"1"}""", "c1"), ("probe", """{"path":"2"}""", "c2"), ("probe", """{"path":"3"}""", "c3")),
            ScriptedChatModel.Text("好"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(3, probe.MaxConcurrent);
        var toolMessages = model.Requests[1].Messages.Where(message => message.Role == ChatRole.Tool).ToList();
        Assert.Equal(["c1", "c2", "c3"], toolMessages.Select(message => message.ToolCallId).ToList());
        Assert.Equal(["done 1", "done 2", "done 3"], toolMessages.Select(message => message.Content).ToList());
        Assert.Equal(["1", "2", "3"], result.Trajectory.Select(record => JsonNode.Parse(record.ArgumentsJson)!["path"]!.GetValue<string>()).ToList());
    }

    [Fact]
    public async Task TheConfiguredLimit_CapsHowManyRunAtOnce()
    {
        _harness.Options.Runtime.MaxParallelReadOnlyTools = 2;
        var probe = new ConcurrencyProbeTool("probe", ToolRisk.ReadOnly, releaseWhenRunning: 2);
        _harness.Tools.Register(probe);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(("probe", """{"path":"1"}""", "c1"), ("probe", """{"path":"2"}""", "c2"), ("probe", """{"path":"3"}""", "c3")),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Equal(2, probe.MaxConcurrent);
        Assert.Equal(3, probe.CompletedCalls);
    }

    [Fact]
    public async Task AWriteCallBetweenReads_SplitsTheBatch_SoNothingRunsAtTheSameTime()
    {
        var counter = new RunningCounter();
        _harness.Tools.Register(new SlowCountingTool("reader", ToolRisk.ReadOnly, counter));
        _harness.Tools.Register(new SlowCountingTool("writer", ToolRisk.Write, counter));
        _harness.AutoApprove = true;
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(("reader", """{"path":"1"}""", "c1"), ("writer", """{"path":"2"}""", "c2"), ("reader", """{"path":"3"}""", "c3")),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Equal(3, counter.Completed);
        Assert.Equal(1, counter.MaxRunning);
        var toolMessages = model.Requests[1].Messages.Where(message => message.Role == ChatRole.Tool).ToList();
        Assert.Equal(["c1", "c2", "c3"], toolMessages.Select(message => message.ToolCallId).ToList());
    }

    [Fact]
    public async Task InAParallelBatch_AfterToolHooksRunOneAtATime_InCallOrder()
    {
        var probe = new ConcurrencyProbeTool("probe", ToolRisk.ReadOnly, releaseWhenRunning: 3);
        _harness.Tools.Register(probe);
        var hooks = new SlowAfterToolHooks();
        _harness.Hooks = hooks;
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(("probe", """{"path":"1"}""", "c1"), ("probe", """{"path":"2"}""", "c2"), ("probe", """{"path":"3"}""", "c3")),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Equal(3, probe.MaxConcurrent);
        Assert.Equal(1, hooks.Counter.MaxRunning);
        Assert.Equal(["c1", "c2", "c3"], hooks.CallIds.ToList());
    }

    [Fact]
    public async Task OneFailingCallInABatch_DoesNotAffectTheOthers()
    {
        _harness.Tools.Register(new FakeTool("probe", behaviour: arguments =>
            arguments.GetRequiredString("path") == "bad" ? ToolResult.Fail(ToolErrorKind.Failed, "坏") : ToolResult.Ok("fine")));
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(("probe", """{"path":"a"}""", "c1"), ("probe", """{"path":"bad"}""", "c2"), ("probe", """{"path":"c"}""", "c3")),
            ScriptedChatModel.Text("好"));

        var result = await _harness.RunAsync(model);

        Assert.Equal([true, false, true], result.Trajectory.Select(record => record.Success).ToList());
        Assert.Equal(RunStatus.Completed, result.Status);
    }

    /// <summary>
    /// A tool that waits until the expected number of calls are running at the same time (or fails after 5 seconds),
    /// and records the highest number of calls that were running together.
    /// </summary>
    private sealed class ConcurrencyProbeTool(string name, ToolRisk risk, int releaseWhenRunning) : IAgentTool
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running;
        private int _maxConcurrent;
        private int _completedCalls;

        public string Name => name;

        public string Description => "Waits until enough calls run together.";

        public JsonObject ParametersSchema { get; } = JsonNode.Parse(
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""")!.AsObject();

        public ToolRisk Risk => risk;

        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

        public int CompletedCalls => Volatile.Read(ref _completedCalls);

        public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
        {
            var running = Interlocked.Increment(ref _running);
            RaiseMaxConcurrent(running);
            if (running >= releaseWhenRunning)
            {
                _released.TrySetResult();
            }

            var finished = await Task.WhenAny(_released.Task, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
            Interlocked.Decrement(ref _running);
            Interlocked.Increment(ref _completedCalls);

            return finished == _released.Task
                ? ToolResult.Ok($"done {arguments.GetRequiredString("path")}")
                : ToolResult.Fail(ToolErrorKind.Failed, "没有等到足够的并发调用");
        }

        private void RaiseMaxConcurrent(int running)
        {
            int observed;
            do
            {
                observed = Volatile.Read(ref _maxConcurrent);
            }
            while (running > observed && Interlocked.CompareExchange(ref _maxConcurrent, running, observed) != observed);
        }
    }

    /// <summary>Counts how many pieces of work are running right now and the highest number seen.</summary>
    private sealed class RunningCounter
    {
        private readonly object _gate = new();
        private int _running;

        public int MaxRunning { get; private set; }

        public int Completed { get; private set; }

        /// <summary>Counts <paramref name="work"/> as running while it is awaited.</summary>
        public async Task RunCountedAsync(Func<Task> work)
        {
            lock (_gate)
            {
                _running++;
                MaxRunning = Math.Max(MaxRunning, _running);
            }

            try
            {
                await work();
            }
            finally
            {
                lock (_gate)
                {
                    _running--;
                    Completed++;
                }
            }
        }
    }

    /// <summary>A tool that takes 100 ms; tools sharing one counter show whether they ever overlapped.</summary>
    private sealed class SlowCountingTool(string name, ToolRisk risk, RunningCounter counter) : IAgentTool
    {
        public string Name => name;

        public string Description => "Takes a while.";

        public JsonObject ParametersSchema { get; } = JsonNode.Parse(
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""")!.AsObject();

        public ToolRisk Risk => risk;

        public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
        {
            await counter.RunCountedAsync(() => Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken));
            return ToolResult.Ok($"done {arguments.GetRequiredString("path")}");
        }
    }

    /// <summary>Hooks whose after-tool step takes a while and records the call ids in the order it saw them.</summary>
    private sealed class SlowAfterToolHooks : IAgentHooks
    {
        private readonly List<string> _callIds = [];

        public RunningCounter Counter { get; } = new();

        public IReadOnlyList<string> CallIds
        {
            get
            {
                lock (_callIds)
                {
                    return _callIds.ToArray();
                }
            }
        }

        public Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(request);

        public Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult<ToolResult?>(null);

        public async Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken)
        {
            await Counter.RunCountedAsync(async () =>
            {
                lock (_callIds)
                {
                    _callIds.Add(call.Id);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(30), cancellationToken);
            });
            return result;
        }
    }
}
