using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Planning;
using AgentDemo.Core.Prompts;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-11")]
[Trait("Card", "L-21")]
public class AC11_LlmPlannerTests
{
    private const string Goal = "做一个计算器";

    private const string ValidPlanJson = """
        {"goal":"做一个计算器","steps":[
          {"id":"1","description":"读需求"},
          {"id":"2","description":"写代码","depends_on":["1"]},
          {"id":"3","description":"跑测试","depends_on":["2"]}]}
        """;

    private const string UnknownDependencyJson = """{"steps":[{"id":"1","description":"a"},{"id":"2","description":"b","depends_on":["9"]}]}""";

    private readonly RecordingTraceSink _trace = new();

    private static PromptLibrary Prompts() => new(null, new Dictionary<string, string>
    {
        [LlmPlanner.PlannerTemplateName] = "目标：{{goal}}\n约束：\n{{constraints}}",
        [LlmPlanner.ReplannerTemplateName] = "目标：{{goal}}\n约束：\n{{constraints}}\n当前计划：\n{{plan}}\n失败：{{failure}}"
    });

    private LlmPlanner Planner(IChatModel model) => new(model, Prompts(), _trace, "run-1");

    private JsonObject SinglePlanEvent()
    {
        var planEvent = Assert.Single(_trace.OfKind(TraceKinds.Plan));
        Assert.Equal("run-1", planEvent.RunId);
        Assert.Equal(LlmPlanner.TraceAgentName, planEvent.Agent);
        return planEvent.Data;
    }

    private static Plan PartlyDonePlan()
    {
        var plan = new Plan(Goal,
        [
            new PlanStep { Id = "1", Description = "读需求" },
            new PlanStep { Id = "2", Description = "写代码", DependsOn = ["1"] },
            new PlanStep { Id = "3", Description = "跑测试", DependsOn = ["2"] }
        ]);
        plan.MarkDone("1", "需求已读");
        plan.MarkFailed("2", "编译错误");
        return plan;
    }

    [Fact]
    public async Task CreatePlan_ValidReply_IsTheParsedPlan()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(ValidPlanJson));

        var plan = await Planner(model).CreatePlanAsync(Goal, ["只用 C#", "不联网"], CancellationToken.None);

        Assert.Equal(Goal, plan.Goal);
        Assert.Equal(new[] { "1", "2", "3" }, plan.Steps.Select(step => step.Id).ToArray());
        var request = Assert.Single(model.Requests);
        Assert.True(request.JsonMode);
        var message = Assert.Single(request.Messages);
        Assert.Equal(ChatRole.User, message.Role);
        Assert.Equal("目标：做一个计算器\n约束：\n- 只用 C#\n- 不联网", message.Content);
        var data = SinglePlanEvent();
        Assert.Equal("plan_created", data["event"]!.GetValue<string>());
        Assert.Equal(3, data["steps"]!.GetValue<int>());
    }

    [Fact]
    public async Task CreatePlan_NoConstraints_AreShownAsNone()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(ValidPlanJson));

        await Planner(model).CreatePlanAsync(Goal, [], CancellationToken.None);

        Assert.Equal("目标：做一个计算器\n约束：\n（无）", model.Requests[0].Messages[0].Content);
    }

    [Fact]
    public async Task CreatePlan_InvalidThenValid_IsRetriedOnceWithTheParserError()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(UnknownDependencyJson), ScriptedChatModel.Text(ValidPlanJson));

        var plan = await Planner(model).CreatePlanAsync(Goal, [], CancellationToken.None);

        Assert.Equal(3, plan.Steps.Count);
        Assert.Equal(2, model.Requests.Count);
        Assert.Contains("步骤 2 依赖了不存在的步骤 9", model.Requests[1].Messages[^1].Content);
        Assert.Equal("plan_created", SinglePlanEvent()["event"]!.GetValue<string>());
    }

    [Fact]
    public async Task CreatePlan_InvalidTwice_FallsBackToOneStepWithTheGoal_AndTracesTheError()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("我不会写计划"), ScriptedChatModel.Text(UnknownDependencyJson));

        var plan = await Planner(model).CreatePlanAsync(Goal, [], CancellationToken.None);

        var step = Assert.Single(plan.Steps);
        Assert.Equal("1", step.Id);
        Assert.Equal(Goal, step.Description);
        Assert.Equal(Goal, plan.Goal);
        Assert.Equal(2, model.Requests.Count);
        var data = SinglePlanEvent();
        Assert.Equal("plan_fallback", data["event"]!.GetValue<string>());
        Assert.Equal("步骤 2 依赖了不存在的步骤 9", data["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Replan_KeepsDoneSteps_AddsTheFailureAsConstraint_AndShowsTheCurrentPlan()
    {
        var current = PartlyDonePlan();
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text(ValidPlanJson),
            ScriptedChatModel.Text("""{"steps":[{"id":"2b","description":"换一种写法","depends_on":["1"]},{"id":"3","description":"跑测试","depends_on":["2b"]}]}"""));
        var planner = Planner(model);
        await planner.CreatePlanAsync(Goal, ["只用 C#"], CancellationToken.None);

        var replanned = await planner.ReplanAsync(current, "2", "编译错误", CancellationToken.None);

        Assert.Equal(new[] { "1", "2b", "3" }, replanned.Steps.Select(step => step.Id).ToArray());
        Assert.Equal(PlanStepStatus.Done, replanned.Steps[0].Status);
        Assert.Equal(
            "目标：做一个计算器\n约束：\n- 只用 C#\n- 步骤 2 失败：编译错误\n当前计划：\n" + current.Render() + "\n失败：步骤 2 失败：编译错误",
            model.Requests[1].Messages[0].Content);
        Assert.True(model.Requests[1].JsonMode);
        var replanEvent = _trace.OfKind(TraceKinds.Plan)[^1].Data;
        Assert.Equal("replanned", replanEvent["event"]!.GetValue<string>());
        Assert.Equal("2", replanEvent["failed_step"]!.GetValue<string>());
        Assert.Equal(3, replanEvent["steps"]!.GetValue<int>());
    }

    [Fact]
    public async Task ReplanTwice_KeepsEveryEarlierFailureInTheConstraints()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"steps":[{"id":"2b","description":"再试","depends_on":["1"]}]}"""),
            ScriptedChatModel.Text("""{"steps":[{"id":"2c","description":"又试","depends_on":["1"]}]}"""));
        var planner = Planner(model);

        var first = await planner.ReplanAsync(PartlyDonePlan(), "2", "编译错误", CancellationToken.None);
        first.MarkFailed("2b", "超时");
        await planner.ReplanAsync(first, "2b", "超时", CancellationToken.None);

        Assert.StartsWith("目标：做一个计算器\n约束：\n- 步骤 2 失败：编译错误\n- 步骤 2b 失败：超时\n当前计划：", model.Requests[1].Messages[0].Content);
    }

    [Fact]
    public async Task Replan_ReusingADoneStepId_IsAnErrorAndIsRetried()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"steps":[{"id":"1","description":"重读需求"}]}"""),
            ScriptedChatModel.Text("""{"steps":[{"id":"2b","description":"再试","depends_on":["1"]}]}"""));

        var replanned = await Planner(model).ReplanAsync(PartlyDonePlan(), "2", "编译错误", CancellationToken.None);

        Assert.Equal(new[] { "1", "2b" }, replanned.Steps.Select(step => step.Id).ToArray());
        Assert.Contains("步骤 id 与已完成的步骤重复：1", model.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task Replan_InvalidTwice_KeepsDoneSteps_AndAddsOneFallbackStep()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("不知道"), ScriptedChatModel.Text("还是不知道"));

        var replanned = await Planner(model).ReplanAsync(PartlyDonePlan(), "2", "编译错误", CancellationToken.None);

        Assert.Equal(new[] { "1", "fallback" }, replanned.Steps.Select(step => step.Id).ToArray());
        Assert.Equal("完成剩余工作：做一个计算器", replanned.Steps[1].Description);
        Assert.Equal(PlanStepStatus.Pending, replanned.Steps[1].Status);
        var data = SinglePlanEvent();
        Assert.Equal("plan_fallback", data["event"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(data["error"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Replan_FallbackIdAlreadyDone_UsesTheNextFreeId()
    {
        var current = new Plan(Goal,
        [
            new PlanStep { Id = "fallback", Description = "上次的兜底" },
            new PlanStep { Id = "fallback-2", Description = "又一次" },
            new PlanStep { Id = "x", Description = "失败的步骤" }
        ]);
        current.MarkDone("fallback", "r");
        current.MarkDone("fallback-2", "r");
        current.MarkFailed("x", "坏了");
        var model = new ScriptedChatModel(ScriptedChatModel.Text("不知道"), ScriptedChatModel.Text("不知道"));

        var replanned = await Planner(model).ReplanAsync(current, "x", "坏了", CancellationToken.None);

        Assert.Equal(new[] { "fallback", "fallback-2", "fallback-3" }, replanned.Steps.Select(step => step.Id).ToArray());
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var model = new ScriptedChatModel();
        Assert.Throws<ArgumentNullException>(() => new LlmPlanner(null!, Prompts(), _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new LlmPlanner(model, null!, _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new LlmPlanner(model, Prompts(), null!, "r"));
        Assert.ThrowsAny<ArgumentException>(() => new LlmPlanner(model, Prompts(), _trace, " "));
    }

    [Fact]
    public async Task NullArguments_Throw_BeforeTheModelIsAsked()
    {
        var model = new ScriptedChatModel();
        var planner = Planner(model);

        await Assert.ThrowsAsync<ArgumentNullException>(() => planner.CreatePlanAsync(null!, [], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => planner.CreatePlanAsync(Goal, null!, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => planner.ReplanAsync(null!, "2", "坏了", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => planner.ReplanAsync(PartlyDonePlan(), null!, "坏了", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => planner.ReplanAsync(PartlyDonePlan(), "2", null!, CancellationToken.None));
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task Cancelled_Throws()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var model = new ScriptedChatModel(ScriptedChatModel.Text(ValidPlanJson));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Planner(model).CreatePlanAsync(Goal, [], cancellation.Token));
    }
}
