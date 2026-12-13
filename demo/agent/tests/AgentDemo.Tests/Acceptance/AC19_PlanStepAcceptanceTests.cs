using AgentDemo.Core.Goals;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-19: the acceptance criteria of a plan step are checked by the goal monitor, with one retry, then a re-plan (card C-14).</summary>
[Trait("AC", "AC-19")]
[Trait("Card", "C-14")]
public class AC19_PlanStepAcceptanceTests : IDisposable
{
    private const string OneCheckedStepPlan = """{"steps":[{"id":"1","description":"写摘要","acceptance":["摘要不超过三句话"]}]}""";

    private readonly RuntimeHarness _harness = new();

    public AC19_PlanStepAcceptanceTests()
    {
        _harness.AutoApprove = true;
        _harness.Options.Runtime.MaxReplans = 1;
    }

    public void Dispose()
    {
        _harness.Dispose();
    }

    private Task<RunResult> RunPlanAsync(ScriptedChatModel model, ScriptedChatModel judge)
    {
        var dependencies = _harness.CreateDependencies(model);
        var monitor = new GoalMonitor(
            _harness.Workspace.Root, new WorkspacePathResolver(_harness.Workspace.Root), new ProcessCommandRunner(), judge);
        var runner = new PlanRunner(dependencies, new AgentRuntime(dependencies), new PromptLibrary(RepoPaths.PromptsDirectory, new Dictionary<string, string>()), monitor);
        return runner.RunAsync(new RunRequest { Task = "总结文档" }, CancellationToken.None);
    }

    private IEnumerable<string> PlanEventNames() =>
        _harness.Trace.OfKind(TraceKinds.Plan).Select(planEvent => planEvent.Data["event"]!.GetValue<string>());

    [Fact]
    public async Task AnAcceptedStep_IsDone()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(OneCheckedStepPlan), ScriptedChatModel.Text("一句话摘要"));
        var judge = new ScriptedChatModel(ScriptedChatModel.Text("True 只有一句"));

        var result = await RunPlanAsync(model, judge);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Contains("step_accepted", PlanEventNames());
        Assert.Contains("摘要不超过三句话", judge.Requests[0].Messages[^1].Content);
    }

    [Fact]
    public async Task ARejectedStep_IsDoneOnceMoreWithTheFeedback_AndThenAccepted()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text(OneCheckedStepPlan),
            ScriptedChatModel.Text("第一句。第二句。第三句。第四句。"),
            ScriptedChatModel.Text("短的摘要"));
        var judge = new ScriptedChatModel(ScriptedChatModel.Text("False 有四句"), ScriptedChatModel.Text("True"));

        var result = await RunPlanAsync(model, judge);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Contains("短的摘要", result.FinalAnswer);
        var retryTask = model.Requests[2].Messages.Last(message => message.Role == Core.Llm.ChatRole.User).Content;
        Assert.Contains("没有通过验收", retryTask);
        Assert.Contains("有四句", retryTask);
        Assert.Equal(new[] { "plan_created", "plan_approved", "step_rejected", "step_accepted", "step_done" }, PlanEventNames().ToArray());
    }

    [Fact]
    public async Task AStepRejectedTwice_Fails_AndLeadsToAReplan()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text(OneCheckedStepPlan),
            ScriptedChatModel.Text("太长的摘要一"),
            ScriptedChatModel.Text("太长的摘要二"),
            ScriptedChatModel.Text("""{"steps":[{"id":"1","description":"写更短的摘要"}]}"""),
            ScriptedChatModel.Text("短"));
        var judge = new ScriptedChatModel(ScriptedChatModel.Text("False 太长"), ScriptedChatModel.Text("False 还是太长"));

        var result = await RunPlanAsync(model, judge);

        Assert.Equal(RunStatus.Completed, result.Status);
        var stepFailed = _harness.Trace.OfKind(TraceKinds.Plan).Single(planEvent => planEvent.Data["event"]!.GetValue<string>() == "step_failed");
        Assert.StartsWith("acceptance_failed: ", stepFailed.Data["detail"]!.GetValue<string>());
        Assert.Contains("摘要不超过三句话", stepFailed.Data["detail"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithoutAMonitor_TheCriteriaAreOnlyInThePrompt()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(OneCheckedStepPlan), ScriptedChatModel.Text("任意摘要"));
        var dependencies = _harness.CreateDependencies(model);
        var runner = new PlanRunner(dependencies, new AgentRuntime(dependencies), new PromptLibrary(RepoPaths.PromptsDirectory, new Dictionary<string, string>()));

        var result = await runner.RunAsync(new RunRequest { Task = "总结文档" }, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.DoesNotContain("step_accepted", PlanEventNames());
    }
}
