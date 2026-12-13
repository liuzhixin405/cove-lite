using AgentDemo.Core.Hitl;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Runtime;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-11: the plan is approved by the user, run step by step, and rewritten when a step fails.</summary>
[Trait("AC", "AC-11")]
[Trait("Card", "C-06")]
public class AC11_PlanRunnerTests : IDisposable
{
    private const string TwoStepPlan = """
        {"steps":[
          {"id":"1","description":"读需求"},
          {"id":"2","description":"写代码","depends_on":["1"],"acceptance":["文件已创建"]}]}
        """;

    private const string OneStepPlan = """{"steps":[{"id":"1","description":"做事"}]}""";

    private readonly RuntimeHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    private static PromptLibrary RealPrompts() => new(RepoPaths.PromptsDirectory, new Dictionary<string, string>());

    private Task<RunResult> RunPlanAsync(ScriptedChatModel model, string task = "做一个计算器", CancellationToken cancellationToken = default)
    {
        var dependencies = _harness.CreateDependencies(model);
        var runner = new PlanRunner(dependencies, new AgentRuntime(dependencies), RealPrompts());
        return runner.RunAsync(new RunRequest { Task = task }, cancellationToken);
    }

    /// <summary>A step run that ends <c>Failed</c> with <c>max_turns</c>: it calls a tool and has no turn left.</summary>
    private static Func<ChatRequest, ChatResponse> FailingStep() =>
        ScriptedChatModel.CallTool("read_file", """{"path":"missing.txt"}""");

    private static IEnumerable<string> PlanEventNames(RecordingTraceSink trace) =>
        trace.OfKind(TraceKinds.Plan).Select(planEvent => planEvent.Data["event"]!.GetValue<string>());

    [Fact]
    public void ShippedPromptFiles_RenderWithTheVariablesThePlannerPasses()
    {
        var prompts = RealPrompts();

        var planner = prompts.Get("planner").Render(new Dictionary<string, string> { ["goal"] = "G", ["constraints"] = "C" })
            .ReplaceLineEndings("\n");
        var replanner = prompts.Get("replanner").Render(new Dictionary<string, string>
        {
            ["goal"] = "G", ["constraints"] = "C", ["plan"] = "P", ["failure"] = "F"
        }).ReplaceLineEndings("\n");

        Assert.Contains("目标：\nG", planner);
        Assert.Contains("\"depends_on\":[]", planner);
        Assert.Contains("当前计划", replanner);
        Assert.Contains("这次的失败：\nF", replanner);
    }

    [Fact]
    public async Task ApprovedPlan_RunsEveryStep_EachSeeingThePlanAndTheEarlierResults()
    {
        _harness.Options.Runtime.MaxTurns = 5;
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text(TwoStepPlan),
            ScriptedChatModel.Text("需求读完了"),
            ScriptedChatModel.Text("代码写完了"));

        var result = await RunPlanAsync(model);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("1. 读需求：需求读完了\n2. 写代码：代码写完了", result.FinalAnswer);
        Assert.Equal(2, result.Turns);
        Assert.Equal(3, model.Requests.Count);
        var firstStepTask = model.Requests[1].Messages[^1].Content;
        Assert.Contains("总目标：做一个计算器", firstStepTask);
        Assert.Contains("现在只做步骤 1：读需求", firstStepTask);
        Assert.DoesNotContain("已完成步骤的结果", firstStepTask);
        var secondStepTask = model.Requests[2].Messages[^1].Content;
        Assert.Contains("[x] 1. 读需求", secondStepTask);
        Assert.Contains("已完成步骤的结果：\n- 1. 读需求：需求读完了", secondStepTask);
        Assert.Contains("现在只做步骤 2：写代码\n验收标准：\n- 文件已创建", secondStepTask);
    }

    [Fact]
    public async Task Plan_IsShownToTheUserForApproval_BeforeAnyStepRuns()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(TwoStepPlan), ScriptedChatModel.Text("好"), ScriptedChatModel.Text("好"));

        await RunPlanAsync(model);

        var approval = Assert.Single(_harness.User.ApprovalRequests);
        Assert.Equal("plan", approval.ToolName);
        Assert.Contains("[ ] 2. 写代码（依赖：1）", approval.Summary);
        Assert.Equal(new[] { "plan_created", "plan_approved", "step_done", "step_done" }, PlanEventNames(_harness.Trace).ToArray());
    }

    [Fact]
    public async Task UserDenyingThePlan_CancelsTheRun_WithoutRunningAnyStep()
    {
        _harness.User.WillApprove(ApprovalAnswer.Deny);
        var model = new ScriptedChatModel(ScriptedChatModel.Text(TwoStepPlan));

        var result = await RunPlanAsync(model);

        Assert.Equal(RunStatus.Cancelled, result.Status);
        Assert.Equal("plan_denied", result.StopReason);
        Assert.Single(model.Requests);
        Assert.Contains("plan_denied", PlanEventNames(_harness.Trace));
    }

    [Fact]
    public async Task AutoApprove_SkipsTheQuestion()
    {
        _harness.AutoApprove = true;
        var model = new ScriptedChatModel(ScriptedChatModel.Text(OneStepPlan), ScriptedChatModel.Text("做完"));

        var result = await RunPlanAsync(model);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Empty(_harness.User.ApprovalRequests);
        var approved = _harness.Trace.OfKind(TraceKinds.Plan).Single(planEvent => planEvent.Data["event"]!.GetValue<string>() == "plan_approved");
        Assert.Equal("auto_approve", approved.Data["detail"]!.GetValue<string>());
    }

    [Fact]
    public async Task FailedStep_IsReplannedWithTheFailureAsConstraint_AndTheNewStepsRun()
    {
        _harness.Options.Runtime.MaxTurns = 1;
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text(TwoStepPlan),
            ScriptedChatModel.Text("需求读完了"),
            FailingStep(),
            ScriptedChatModel.Text("""{"steps":[{"id":"2b","description":"换一种写法","depends_on":["1"]}]}"""),
            ScriptedChatModel.Text("换了写法，完成"));

        var result = await RunPlanAsync(model);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("1. 读需求：需求读完了\n2b. 换一种写法：换了写法，完成", result.FinalAnswer);
        var replanRequest = model.Requests[3].Messages[0].Content;
        Assert.Contains("步骤 2 失败：Failed: max_turns", replanRequest);
        Assert.Contains("[x] 1. 读需求", replanRequest);
        Assert.Contains("[!] 2. 写代码", replanRequest);
        Assert.Contains("现在只做步骤 2b：换一种写法", model.Requests[4].Messages[^1].Content);
        Assert.Contains(_harness.User.Notifications, message => message.StartsWith("计划已调整：") && message.Contains("2b. 换一种写法"));
        Assert.Equal(
            new[] { "plan_created", "plan_approved", "step_done", "step_failed", "replanned", "step_done" },
            PlanEventNames(_harness.Trace).ToArray());
    }

    [Fact]
    public async Task StepKeepsFailing_AfterMaxReplans_TheRunFails()
    {
        _harness.Options.Runtime.MaxTurns = 1;
        _harness.Options.Runtime.MaxReplans = 2;
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text(OneStepPlan),
            FailingStep(),
            ScriptedChatModel.Text("""{"steps":[{"id":"2","description":"再试"}]}"""),
            FailingStep(),
            ScriptedChatModel.Text("""{"steps":[{"id":"3","description":"又试"}]}"""),
            FailingStep());

        var result = await RunPlanAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal("replans_exhausted: step 3 failed: Failed: max_turns", result.StopReason);
        Assert.Equal(6, model.Requests.Count);
        Assert.Equal(2, _harness.Trace.OfKind(TraceKinds.Plan).Count(planEvent => planEvent.Data["event"]!.GetValue<string>() == "replanned"));
    }

    [Fact]
    public async Task MaxReplansZero_FailsAtTheFirstFailedStep()
    {
        _harness.Options.Runtime.MaxTurns = 1;
        _harness.Options.Runtime.MaxReplans = 0;
        var model = new ScriptedChatModel(ScriptedChatModel.Text(OneStepPlan), FailingStep());

        var result = await RunPlanAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.StartsWith("replans_exhausted: step 1 failed", result.StopReason);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task PlannerReplyingNonsenseTwice_FallsBackToOneStepWithTheTask()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("我不会"),
            ScriptedChatModel.Text("还是不会"),
            ScriptedChatModel.Text("直接做完了"));

        var result = await RunPlanAsync(model, "写一个 hello.txt");

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("1. 写一个 hello.txt：直接做完了", result.FinalAnswer);
        Assert.Contains("现在只做步骤 1：写一个 hello.txt", model.Requests[2].Messages[^1].Content);
        var fallback = _harness.Trace.OfKind(TraceKinds.Plan).Single(planEvent => planEvent.Data["event"]!.GetValue<string>() == "plan_fallback");
        Assert.False(string.IsNullOrWhiteSpace(fallback.Data["error"]!.GetValue<string>()));
    }

    [Fact]
    public async Task StepEndingOverBudget_StopsThePlan_WithoutReplanning()
    {
        _harness.CreateBudget = () => new ExhaustedBudget();
        var model = new ScriptedChatModel(ScriptedChatModel.Text(OneStepPlan));

        var result = await RunPlanAsync(model);

        Assert.Equal(RunStatus.BudgetExceeded, result.Status);
        Assert.StartsWith("step_1:", result.StopReason);
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task AMissingPromptFile_FailsTheRunCleanly_WithRunEndWritten()
    {
        var dependencies = _harness.CreateDependencies(new ScriptedChatModel());
        var emptyPrompts = new PromptLibrary(null, new Dictionary<string, string>());
        var runner = new PlanRunner(dependencies, new AgentRuntime(dependencies), emptyPrompts);

        var result = await runner.RunAsync(new RunRequest { Task = "做点事" }, CancellationToken.None);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.StartsWith("internal_error: KeyNotFoundException", result.StopReason);
        Assert.Single(_harness.Trace.OfKind(TraceKinds.RunEnd));
        Assert.Equal("internal_error", Assert.Single(_harness.Trace.OfKind(TraceKinds.Error)).Data["event"]!.GetValue<string>());
    }

    [Fact]
    public async Task EveryStep_KeepsTheSessionAndTheEarlierChatMessagesOfTheRequest()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(OneStepPlan), ScriptedChatModel.Text("好"));
        var dependencies = _harness.CreateDependencies(model);
        var runner = new PlanRunner(dependencies, new AgentRuntime(dependencies), RealPrompts());
        var request = new RunRequest
        {
            Task = "接着做",
            PriorMessages = [ChatMessage.User("上一轮的问题"), ChatMessage.Assistant("上一轮的回答")]
        };

        await runner.RunAsync(request, CancellationToken.None);

        var stepMessages = model.Requests[1].Messages;
        Assert.Contains(stepMessages, message => message.Role == ChatRole.User && message.Content == "上一轮的问题");
        Assert.Contains(stepMessages, message => message.Role == ChatRole.Assistant && message.Content == "上一轮的回答");
    }

    [Fact]
    public async Task StepRunsAddUpTheirRolledBackFilesAndToolCalls()
    {
        _harness.Options.Runtime.MaxTurns = 1;
        _harness.Options.Runtime.MaxReplans = 0;
        _harness.Options.Runtime.RollbackOnFailure = true;
        _harness.AutoApprove = true;
        _harness.Workspace.WriteFile("a.txt", "original");
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text(OneStepPlan),
            ScriptedChatModel.CallTool("write_file", """{"path":"a.txt","content":"changed"}"""));

        var result = await RunPlanAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal("original", _harness.Workspace.ReadFile("a.txt"));
        Assert.Single(result.RolledBackFiles);
        Assert.Equal("write_file", Assert.Single(result.Trajectory).Name);
    }

    [Fact]
    public async Task ModelFailingWhilePlanning_FailsTheRun()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Fail(400));

        var result = await RunPlanAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.StartsWith("model_error:", result.StopReason);
        Assert.Single(_harness.Trace.OfKind(TraceKinds.RunEnd));
    }

    [Fact]
    public async Task Cancelled_ReturnsCancelled_AndWritesRunEnd()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await RunPlanAsync(new ScriptedChatModel(ScriptedChatModel.Text(OneStepPlan)), cancellationToken: cancellation.Token);

        Assert.Equal(RunStatus.Cancelled, result.Status);
        Assert.Single(_harness.Trace.OfKind(TraceKinds.RunEnd));
    }

    /// <summary>A budget that is over its limit before anything has happened.</summary>
    private sealed class ExhaustedBudget : IRunBudget
    {
        public void RecordModelCall(TokenUsage usage)
        {
        }

        public void RecordToolCall()
        {
        }

        public BudgetStatus Check() => new(true, "max_tokens");
    }
}
