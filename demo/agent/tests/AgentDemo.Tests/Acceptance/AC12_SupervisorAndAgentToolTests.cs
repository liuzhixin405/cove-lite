using AgentDemo.Core.Agents;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-12")]
[Trait("Card", "L-33")]
public class AC12_SupervisorAgentTests
{
    private static ScriptedChatModel Model(params string[] replies) =>
        new(replies.Select(reply => ScriptedChatModel.Text(reply)).ToArray());

    private static (SupervisorAgent Supervisor, FakeAgent Writer, FakeAgent Researcher) Create(ScriptedChatModel model, int maxDelegations = 5)
    {
        var writer = FakeAgent.Returning("writer", "总结草稿", "负责写作");
        var researcher = FakeAgent.Returning("researcher", "三条资料", "负责查资料");
        return (new SupervisorAgent("boss", "分派任务", model, [writer, researcher], maxDelegations), writer, researcher);
    }

    [Fact]
    public async Task DelegatesToTheNamedWorker_ReturnsItsResultToTheModel_AndFinishes()
    {
        var model = Model("""{"agent":"writer","input":"写总结"}""", """{"final":"完成"}""");
        var (supervisor, writer, _) = Create(model);

        var outcome = await supervisor.RunAsync(AgentTestContext.Create("帮我写总结"), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("完成", outcome.Output);
        Assert.Equal(new[] { "写总结" }, writer.Inputs.ToArray());
        var secondRequest = model.Requests[1].Messages;
        Assert.Equal(
            new[] { ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.User },
            secondRequest.Select(message => message.Role).ToArray());
        Assert.Equal("""{"agent":"writer","input":"写总结"}""", secondRequest[2].Content);
        Assert.Equal("writer 的结果：总结草稿", secondRequest[3].Content);
    }

    [Fact]
    public async Task TheFirstRequest_HasTheSystemPromptWithTheWorkers_AndTheInput()
    {
        var model = Model("""{"final":"好"}""");
        var (supervisor, _, _) = Create(model);

        await supervisor.RunAsync(AgentTestContext.Create("帮我写总结"), CancellationToken.None);

        var request = Assert.Single(model.Requests);
        Assert.True(request.JsonMode);
        Assert.Equal(0, request.Temperature);
        Assert.Equal(2, request.Messages.Count);
        Assert.Equal(ChatRole.System, request.Messages[0].Role);
        Assert.Contains("- writer：负责写作", request.Messages[0].Content);
        Assert.Contains("- researcher：负责查资料", request.Messages[0].Content);
        Assert.Contains("{\"final\":", request.Messages[0].Content);
        Assert.Equal((ChatRole.User, "帮我写总结"), (request.Messages[1].Role, request.Messages[1].Content));
    }

    [Fact]
    public void BuildSystemPrompt_ListsTheWorkersOnePerLine()
    {
        var prompt = SupervisorAgent.BuildSystemPrompt([FakeAgent.Returning("a", "x", "甲"), FakeAgent.Returning("b", "x", "乙")]);

        var lines = prompt.Split('\n');
        Assert.Equal("你是监督者，负责把任务分派给下面的工作者，并在完成后给出最终回答。", lines[0]);
        Assert.Equal("工作者：", lines[1]);
        Assert.Equal("- a：甲", lines[2]);
        Assert.Equal("- b：乙", lines[3]);
        Assert.StartsWith("每次只输出一个 JSON 对象", lines[4]);
    }

    [Fact]
    public async Task AnUnknownWorkerName_IsReportedBackAsAnError_AndTheNextReplyMayBeRight()
    {
        var model = Model("""{"agent":"painter","input":"画画"}""", """{"agent":"writer","input":"写"}""", """{"final":"好"}""");
        var (supervisor, writer, _) = Create(model);

        var outcome = await supervisor.RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.True(outcome.Success);
        var errorMessage = model.Requests[1].Messages[^1].Content;
        Assert.Contains("painter", errorMessage);
        Assert.Contains("writer, researcher", errorMessage);
        Assert.Equal(1, writer.Calls);
    }

    [Fact]
    public async Task WorkerNamesAreMatchedIgnoringCase()
    {
        var model = Model("""{"agent":"WRITER","input":"写"}""", """{"final":"好"}""");
        var (supervisor, writer, _) = Create(model);

        await supervisor.RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.Equal(1, writer.Calls);
    }

    [Fact]
    public async Task NotJson_IsAnErrorToo_AndThreeInARowFailTheRun()
    {
        var model = Model("我不知道", "还是不知道", "仍然不知道", """{"final":"来不及了"}""");
        var (supervisor, _, _) = Create(model);

        var outcome = await supervisor.RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("监督者连续 3 次给出无效回复", outcome.Error);
        Assert.Equal(3, model.Requests.Count);
    }

    [Fact]
    public async Task AValidReplyResetsTheErrorCount()
    {
        var model = Model("乱说", "乱说", """{"agent":"writer","input":"写"}""", "乱说", "乱说", """{"final":"好"}""");
        var (supervisor, _, _) = Create(model);

        var outcome = await supervisor.RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("好", outcome.Output);
    }

    [Fact]
    public async Task MoreDelegationsThanTheLimit_FailTheRun()
    {
        var delegate_ = """{"agent":"writer","input":"再写"}""";
        var model = Model(delegate_, delegate_, delegate_, delegate_);
        var (supervisor, writer, _) = Create(model, maxDelegations: 2);

        var outcome = await supervisor.RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("超过最大委托次数 2", outcome.Error);
        Assert.Equal(2, writer.Calls);
        Assert.Equal(3, model.Requests.Count);
    }

    [Fact]
    public async Task AFailedWorker_IsReportedToTheModel_NotTheEndOfTheRun()
    {
        var model = Model("""{"agent":"flaky","input":"试"}""", """{"final":"换个办法"}""");
        var flaky = FakeAgent.Failing("flaky", "连接被重置");
        var supervisor = new SupervisorAgent("boss", "d", model, [flaky], 3);

        var outcome = await supervisor.RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("flaky 的结果：失败：连接被重置", model.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task WorkersRunOneLevelDeeper_AndFollowUpWorkersSeeEarlierStateChanges()
    {
        var model = Model("""{"agent":"writer","input":"写"}""", """{"final":"好"}""");
        var (supervisor, writer, _) = Create(model);

        await supervisor.RunAsync(AgentTestContext.Create("x", depth: 1), CancellationToken.None);

        Assert.Equal(new[] { 2 }, writer.Depths.ToArray());
    }

    [Fact]
    public async Task UsageOfTheModelAndTheWorkersIsAddedUp()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"agent":"writer","input":"写"}""", new TokenUsage(100, 10)),
            ScriptedChatModel.Text("""{"final":"好"}""", new TokenUsage(150, 5)));
        var writer = new FakeAgent("writer", (_, _) => FakeAgent.WithUsage(new AgentOutcome(true, "稿"), 7, 3));
        var supervisor = new SupervisorAgent("boss", "d", model, [writer], 3);

        var outcome = await supervisor.RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.Equal(new TokenUsage(257, 18), outcome.Usage);
    }

    [Fact]
    public async Task AFailingModelCall_FailsTheRun_WithTheMessage()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Fail(503));
        var (supervisor, _, _) = Create(model);

        var outcome = await supervisor.RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.StartsWith("模型调用失败：", outcome.Error);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var model = Model();
        var worker = FakeAgent.Returning("w", "x");
        Assert.Throws<ArgumentException>(() => new SupervisorAgent("b", "d", model, [], 3));
        Assert.Throws<ArgumentException>(() => new SupervisorAgent("b", "d", model, [worker, FakeAgent.Returning("W", "y")], 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SupervisorAgent("b", "d", model, [worker], 0));
        Assert.Throws<ArgumentNullException>(() => new SupervisorAgent("b", "d", null!, [worker], 3));
    }
}

[Trait("AC", "AC-12")]
[Trait("Card", "L-34")]
public class AC12_AgentAsToolTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private Task<ToolResult> Invoke(AgentAsTool tool, string argumentsJson) =>
        tool.InvokeAsync(ToolArguments.Parse(argumentsJson), TestToolContext.Create(_workspace, new FakeUserInteraction()), CancellationToken.None);

    [Fact]
    public async Task TheSubAgentGetsTheInput_AndItsOutputIsTheToolResult()
    {
        var agent = FakeAgent.Echoing("Research Helper");
        var tool = new AgentAsTool(agent, AgentTestContext.Create("父任务"), maxDepth: 3);

        var result = await Invoke(tool, """{"input":"查资料"}""");

        Assert.True(result.Success);
        Assert.Equal("Research Helper:查资料", result.Output);
        Assert.Equal(new[] { "查资料" }, agent.Inputs.ToArray());
        Assert.Equal(new[] { 1 }, agent.Depths.ToArray());
    }

    [Theory]
    [InlineData("Research Helper", "research_helper")]
    [InlineData("写作-助手", "_____")]
    [InlineData("Planner2", "planner2")]
    public void Name_IsLowerCaseWithUnderscores(string agentName, string expected)
    {
        var tool = new AgentAsTool(FakeAgent.Returning(agentName, "x"), AgentTestContext.Create("p"), 3);

        Assert.Equal(expected, tool.Name);
    }

    [Fact]
    public void DescriptionRiskAndSchema_AreSet()
    {
        var agent = FakeAgent.Returning("helper", "x", "帮忙查资料");
        var tool = new AgentAsTool(agent, AgentTestContext.Create("p"), 3);

        Assert.Equal("帮忙查资料", tool.Description);
        Assert.Equal(ToolRisk.External, tool.Risk);
        Assert.Empty(ToolArguments.Parse("""{"input":"a"}""").Validate(tool.ParametersSchema));
        Assert.NotEmpty(ToolArguments.Parse("""{}""").Validate(tool.ParametersSchema));
    }

    [Fact]
    public async Task ASubAgentThatFails_GivesAFailedResult_WithItsError()
    {
        var tool = new AgentAsTool(FakeAgent.Failing("helper", "配额用完"), AgentTestContext.Create("p"), 3);

        var result = await Invoke(tool, """{"input":"x"}""");

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.Failed, result.ErrorKind);
        Assert.Contains("配额用完", result.Output);
    }

    [Fact]
    public async Task TooDeepNesting_IsBlocked_AndTheSubAgentDoesNotRun()
    {
        var agent = FakeAgent.Returning("helper", "x");
        var tool = new AgentAsTool(agent, AgentTestContext.Create("p", depth: 2), maxDepth: 2);

        var result = await Invoke(tool, """{"input":"x"}""");

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.Blocked, result.ErrorKind);
        Assert.Contains("超过最大嵌套深度 2", result.Output);
        Assert.Equal(0, agent.Calls);
    }

    [Fact]
    public async Task DepthExactlyAtTheLimit_IsAllowed()
    {
        var agent = FakeAgent.Returning("helper", "x");
        var tool = new AgentAsTool(agent, AgentTestContext.Create("p", depth: 1), maxDepth: 2);

        var result = await Invoke(tool, """{"input":"x"}""");

        Assert.True(result.Success);
    }

    [Fact]
    public async Task AnAgentThatUsesAnAgentTool_CanCallAnotherAgent_UntilTheLimit()
    {
        var innermost = FakeAgent.Returning("innermost", "底层结果");
        var parentContext = AgentTestContext.Create("p");
        var innerTool = new AgentAsTool(innermost, parentContext.WithInput("中层"), maxDepth: 1);
        var middle = new FunctionAgent("middle", "中层", async (context, token) =>
            new AgentOutcome(true, (await innerTool.InvokeAsync(ToolArguments.Parse("""{"input":"向下"}"""), TestToolContext.Create(_workspace, new FakeUserInteraction()), token)).Output));
        var outerTool = new AgentAsTool(middle, parentContext, maxDepth: 1);

        var result = await Invoke(outerTool, """{"input":"开始"}""");

        Assert.Contains("超过最大嵌套深度 1", result.Output);
        Assert.Equal(0, innermost.Calls);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var agent = FakeAgent.Returning("a", "x");
        Assert.Throws<ArgumentNullException>(() => new AgentAsTool(null!, AgentTestContext.Create("p"), 3));
        Assert.Throws<ArgumentNullException>(() => new AgentAsTool(agent, null!, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentAsTool(agent, AgentTestContext.Create("p"), 0));
    }
}
