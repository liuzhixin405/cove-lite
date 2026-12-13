using System.Text.Json.Nodes;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Routing;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>
/// The fixes of the deferred issues D-20 and D-21 in the runtime: one budget per task, retried planner calls, traces that link the
/// runs of one task, configurable model retries, and <c>exit_loop</c>.
/// </summary>
[Trait("AC", "AC-11")]
[Trait("Card", "C-26")]
public class AC11_TaskBudgetAndTraceTests : IDisposable
{
    private const string TwoStepPlan = """{"steps":[{"id":"1","description":"读需求"},{"id":"2","description":"写代码","depends_on":["1"]}]}""";

    private static readonly TokenUsage CallUsage = new(10, 5);

    private readonly RuntimeHarness _harness = new() { AutoApprove = true };

    public void Dispose() => _harness.Dispose();

    /// <summary>Counts how often it was created and what was recorded in it; exceeded after <see cref="LimitOfModelCalls"/> calls.</summary>
    private sealed class CountingBudget : IRunBudget
    {
        public int LimitOfModelCalls { get; init; } = int.MaxValue;

        public int ModelCalls { get; private set; }

        public int Tokens { get; private set; }

        public void RecordModelCall(TokenUsage usage)
        {
            ModelCalls++;
            Tokens += usage.TotalTokens;
        }

        public void RecordToolCall()
        {
        }

        public BudgetStatus Check() => ModelCalls >= LimitOfModelCalls ? new(true, "max_model_calls") : new(false, null);
    }

    private static Func<ChatRequest, ChatResponse> TextWithUsage(string text) =>
        _ => new ChatResponse { Content = text, Usage = CallUsage };

    private static Func<ChatRequest, ChatResponse> Transient503() =>
        _ => throw new ModelCallException("HTTP 503", 503);

    private PlanRunner CreatePlanRunner(IChatModel model)
    {
        var dependencies = _harness.CreateDependencies(model);
        var prompts = new PromptLibrary(RepoPaths.PromptsDirectory, new Dictionary<string, string>());
        return new PlanRunner(dependencies, new AgentRuntime(dependencies), prompts);
    }

    /// <summary>Makes the runs use counting budgets; every budget that is created is added to <paramref name="created"/>.</summary>
    private void UseCountingBudgets(List<CountingBudget> created)
    {
        _harness.CreateBudget = () =>
        {
            var budget = new CountingBudget();
            created.Add(budget);
            return budget;
        };
    }

    [Fact]
    public async Task APlan_HasOneBudget_ForThePlannerAndEveryStep_AndItsUsageIncludesThePlanner()
    {
        var created = new List<CountingBudget>();
        UseCountingBudgets(created);
        var model = new ScriptedChatModel(TextWithUsage(TwoStepPlan), TextWithUsage("读完了"), TextWithUsage("写完了"));

        var result = await CreatePlanRunner(model).RunAsync(new RunRequest { Task = "做计算器" }, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        var budget = Assert.Single(created);
        Assert.Equal(3, budget.ModelCalls);
        Assert.Equal(3 * CallUsage.TotalTokens, budget.Tokens);
        Assert.Equal(3 * CallUsage.TotalTokens, result.Usage.TotalTokens);
    }

    [Fact]
    public async Task WhenThePlanBudgetRunsOut_TheLaterStepsDoNotRun()
    {
        _harness.CreateBudget = () => new CountingBudget { LimitOfModelCalls = 2 };
        var model = new ScriptedChatModel(TextWithUsage(TwoStepPlan), TextWithUsage("读完了"), TextWithUsage("不该被调用"));

        var result = await CreatePlanRunner(model).RunAsync(new RunRequest { Task = "做计算器" }, CancellationToken.None);

        Assert.NotEqual(RunStatus.Completed, result.Status);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task ATransientPlannerFailure_IsRetried()
    {
        var model = new ScriptedChatModel(Transient503(), TextWithUsage(TwoStepPlan), TextWithUsage("读完了"), TextWithUsage("写完了"));

        var result = await CreatePlanRunner(model).RunAsync(new RunRequest { Task = "做计算器" }, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Single(_harness.Delay.Delays);
    }

    [Fact]
    public async Task EveryStepRun_PointsToThePlanRun_InTheTrace()
    {
        var model = new ScriptedChatModel(TextWithUsage(TwoStepPlan), TextWithUsage("读完了"), TextWithUsage("写完了"));

        await CreatePlanRunner(model).RunAsync(new RunRequest { Task = "做计算器" }, CancellationToken.None);

        var starts = _harness.Trace.OfKind(TraceKinds.RunStart).ToList();
        var planStart = starts.Single(start => (string?)start.Data["mode"] == "plan");
        var stepStarts = starts.Where(start => start != planStart).ToList();
        Assert.Equal(2, stepStarts.Count);
        Assert.All(stepStarts, start => Assert.Equal(planStart.RunId, (string?)start.Data["parent_run_id"]));
        Assert.Null((string?)planStart.Data["parent_run_id"]);
    }

    [Fact]
    public async Task TheRunARouteStarts_PointsToTheRouteEvent_AndCountsTheRoutingCall()
    {
        var created = new List<CountingBudget>();
        UseCountingBudgets(created);
        var routerModel = new ScriptedChatModel(TextWithUsage("read"));
        var router = new LlmRouter(routerModel, new Dictionary<string, string> { ["read"] = "读", ["write"] = "写" }, "read");
        var model = new ScriptedChatModel(TextWithUsage("答案"));
        var dependencies = _harness.CreateDependencies(model);
        var runtime = new AgentRuntime(dependencies);
        var prompts = new PromptLibrary(RepoPaths.PromptsDirectory, new Dictionary<string, string>());
        var agent = new RoutedAgent(dependencies, router, runtime, new PlanRunner(dependencies, runtime, prompts));

        var result = await agent.RunAsync(new RunRequest { Task = "看看 a.txt" }, CancellationToken.None);

        var route = _harness.Trace.OfKind(TraceKinds.Route).Single();
        var start = _harness.Trace.OfKind(TraceKinds.RunStart).Single();
        Assert.Equal(route.RunId, (string?)start.Data["parent_run_id"]);
        var budget = Assert.Single(created);
        Assert.Equal(2, budget.ModelCalls);
        Assert.Equal(2 * CallUsage.TotalTokens, result.Usage.TotalTokens);
    }

    [Fact]
    public async Task ModelRetryMaxAttemptsOfOne_MeansNoRetry()
    {
        _harness.Options.Runtime.ModelRetry.MaxAttempts = 1;
        var model = new ScriptedChatModel(Transient503(), TextWithUsage("不该被调用"));

        var result = await _harness.RunAsync(model, "你好");

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Single(model.Requests);
        Assert.Empty(_harness.Delay.Delays);
    }

    [Theory]
    [InlineData(0, 1, 0.2, "MaxAttempts")]
    [InlineData(3, -1, 0.2, "BaseDelaySeconds")]
    [InlineData(3, 1, 1.5, "JitterRatio")]
    [InlineData(3, 1, -0.1, "JitterRatio")]
    public void AModelRetrySettingOutOfRange_IsRejected_NamingIt(int maxAttempts, double baseDelaySeconds, double jitterRatio, string setting)
    {
        var options = new ModelRetryOptions { MaxAttempts = maxAttempts, BaseDelaySeconds = baseDelaySeconds, JitterRatio = jitterRatio };

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => options.CreatePolicy((_, _) => Task.CompletedTask, new Random(1)));

        Assert.Contains(setting, exception.ParamName);
    }

    [Fact]
    public async Task RetryingChatModel_RetriesATransientFailure_AndKeepsTheName()
    {
        var inner = new ScriptedChatModel(Transient503(), TextWithUsage("好")) { Name = "inner" };
        var delays = new List<TimeSpan>();
        var policy = new ModelRetryOptions().CreatePolicy((delay, _) => { delays.Add(delay); return Task.CompletedTask; }, new Random(1));
        var model = new RetryingChatModel(inner, policy);

        var response = await model.CompleteAsync(new ChatRequest { Messages = [ChatMessage.User("问")] }, CancellationToken.None);

        Assert.Equal("好", response.Content);
        Assert.Equal("inner", model.Name);
        Assert.Single(delays);
    }
}

/// <summary>
/// <c>exit_loop</c> ends a write-and-review loop without involving a person; a run ends only through its own escalate or exit_loop
/// call, never through a flag that another run left in the shared state (D-21, final review).
/// </summary>
[Trait("AC", "AC-12")]
[Trait("Card", "C-26")]
public class AC12_ExitLoopTests : IDisposable
{
    private readonly RuntimeHarness _harness = new();

    public AC12_ExitLoopTests()
    {
        _harness.Tools.Register(new ExitLoopTool());
        _harness.Tools.Register(new EscalateTool(TimeProvider.System));
    }

    public void Dispose() => _harness.Dispose();

    private LlmAgent Agent(string name, ScriptedChatModel model) =>
        new(new LlmAgentOptions { Name = name, Description = name, RolePrompt = "你是" + name }, new AgentRuntime(_harness.CreateDependencies(model)));

    private static Func<ChatRequest, ChatResponse> CallExitLoop(string summary) =>
        _ => new ChatResponse { ToolCalls = [new ToolCall("c1", "exit_loop", new JsonObject { ["summary"] = summary }.ToJsonString())] };

    [Fact]
    public async Task ACriticCallingExitLoop_EndsTheLoopSuccessfully_WithoutAnEscalation()
    {
        var writerModel = new ScriptedChatModel(ScriptedChatModel.Text("初稿"), ScriptedChatModel.Text("不该有第二稿"));
        var writer = Agent("writer", writerModel);
        var critic = Agent("critic", new ScriptedChatModel(CallExitLoop("初稿可以了")));

        var outcome = await new LoopAgent("loop", "写和审", [writer, critic], 3).RunAsync(AgentTestContext.Create("写一段话"), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("初稿可以了", outcome.Output);
        Assert.Single(writerModel.Requests);
    }

    [Fact]
    public async Task ExitLoop_EndsTheRunAsCompleted_WithTheSummaryAsAnswer_AndLlmAgentAsksTheLoopToStop()
    {
        var critic = Agent("critic", new ScriptedChatModel(CallExitLoop("可以结束了")));

        var outcome = await critic.RunAsync(AgentTestContext.Create("审稿"), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.True(outcome.Escalate);
        Assert.Equal("可以结束了", outcome.Output);
    }

    [Fact]
    public async Task ALeftOverEscalationFlag_DoesNotEndTheNextRun()
    {
        File.WriteAllText(Path.Combine(_harness.Workspace.Root, "a.txt"), "内容");
        var state = new SharedState();
        state.Set(EscalateTool.EscalatedStateKey, "true");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}"""),
            ScriptedChatModel.Text("读完了"));

        var result = await _harness.RunAsync(model, new RunRequest { Task = "读 a.txt", State = state });

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("读完了", result.FinalAnswer);
    }

    [Fact]
    public async Task AParallelSiblingsEscalation_DoesNotEndThisRun()
    {
        File.WriteAllText(Path.Combine(_harness.Workspace.Root, "a.txt"), "内容");
        var state = new SharedState();
        var siblingHasEscalated = new ManualResetEventSlim(false);
        var sibling = new ScriptedChatModel(_ => new ChatResponse { ToolCalls = [new ToolCall("c1", "escalate", """{"reason":"要权限"}""")] });
        // This run reads the file only after the sibling has escalated, so its check after the call sees the sibling's flag.
        var reader = new ScriptedChatModel(
            request =>
            {
                siblingHasEscalated.Wait(TimeSpan.FromSeconds(10));
                return ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}""")(request);
            },
            ScriptedChatModel.Text("读完了"));

        var siblingRun = Task.Run(async () =>
        {
            var siblingResult = await _harness.RunAsync(sibling, new RunRequest { Task = "删库", State = state });
            siblingHasEscalated.Set();
            return siblingResult;
        });
        var readerResult = await _harness.RunAsync(reader, new RunRequest { Task = "读 a.txt", State = state });

        Assert.Equal(RunStatus.Escalated, (await siblingRun).Status);
        Assert.Equal("true", state.Get(EscalateTool.EscalatedStateKey));
        Assert.Equal(RunStatus.Completed, readerResult.Status);
        Assert.Equal("读完了", readerResult.FinalAnswer);
    }

    [Fact]
    public async Task ExitLoopWithoutASummary_AnswersWithTheFixedText()
    {
        var model = new ScriptedChatModel(_ => new ChatResponse { ToolCalls = [new ToolCall("c1", "exit_loop", "{}")] });

        var result = await _harness.RunAsync(model, "审稿");

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(ExitLoopTool.StopReason, result.StopReason);
        Assert.Equal(ExitLoopTool.AnswerWithoutSummary, result.FinalAnswer);
    }
}
