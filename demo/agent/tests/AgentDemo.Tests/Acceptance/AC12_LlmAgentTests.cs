using System.Text.Json.Nodes;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-12")]
[Trait("Card", "C-09")]
public class AC12_LlmAgentTests : IDisposable
{
    private readonly RuntimeHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    private LlmAgent Create(ScriptedChatModel model, Action<LlmAgentOptionsBuilder>? configure = null)
    {
        var builder = new LlmAgentOptionsBuilder();
        configure?.Invoke(builder);
        return new LlmAgent(builder.Build(), new AgentRuntime(_harness.CreateDependencies(model)));
    }

    private sealed class LlmAgentOptionsBuilder
    {
        public IReadOnlyList<string>? AllowedTools { get; set; }

        public string? OutputKey { get; set; }

        public IReadOnlyList<string> InputKeys { get; set; } = [];

        public string? ModelTier { get; set; }

        public LlmAgentOptions Build() => new()
        {
            Name = "researcher",
            Description = "查资料",
            RolePrompt = "你是研究员，只根据资料回答。",
            AllowedTools = AllowedTools,
            OutputKey = OutputKey,
            InputKeys = InputKeys,
            ModelTier = ModelTier
        };
    }

    private sealed class StateProbeTool : IAgentTool
    {
        public string? SeenUser { get; private set; }

        public string Name => "probe";

        public string Description => "reads user:id and sets probe:done";

        public JsonObject ParametersSchema { get; } = JsonNode.Parse("""{"type":"object","properties":{}}""")!.AsObject();

        public ToolRisk Risk => ToolRisk.ReadOnly;

        public Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
        {
            SeenUser = context.State.Get("user:id");
            context.State.Set("probe:done", "yes");
            return Task.FromResult(ToolResult.Ok("探测完成"));
        }
    }

    [Fact]
    public async Task ACompletedRun_IsASuccess_AndTheAnswerGoesToTheOutputKey()
    {
        var state = new SharedState();
        var agent = Create(new ScriptedChatModel(ScriptedChatModel.Text("调研结果：A")), builder => builder.OutputKey = "research");

        var outcome = await agent.RunAsync(AgentTestContext.Create("调研 A", state: state), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("调研结果：A", outcome.Output);
        Assert.Equal("调研结果：A", state.Get("research"));
        Assert.False(outcome.Escalate);
    }

    [Fact]
    public async Task WithoutAnOutputKey_NothingIsWrittenToTheState()
    {
        var state = new SharedState();
        var agent = Create(new ScriptedChatModel(ScriptedChatModel.Text("答")));

        await agent.RunAsync(AgentTestContext.Create("问", state: state), CancellationToken.None);

        Assert.Empty(state.Snapshot());
    }

    [Fact]
    public async Task InputKeysWithValues_AreAppendedToTheTask_AndMissingOnesAreLeftOut()
    {
        var state = new SharedState();
        state.Set("research", "资料内容");
        var model = new ScriptedChatModel(ScriptedChatModel.Text("好"));
        var agent = Create(model, builder => builder.InputKeys = ["research", "absent"]);

        await agent.RunAsync(AgentTestContext.Create("写文章", state: state), CancellationToken.None);

        var task = model.Requests[0].Messages.Last(message => message.Role == ChatRole.User).Content;
        Assert.Equal("写文章\n\n参考资料 [research]：\n资料内容", task);
    }

    [Fact]
    public async Task TheRolePrompt_IsInTheSystemMessage()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("好"));

        await Create(model).RunAsync(AgentTestContext.Create("任务"), CancellationToken.None);

        var system = model.Requests[0].Messages.First(message => message.Role == ChatRole.System).Content;
        Assert.Contains("你是研究员，只根据资料回答。", system);
    }

    [Fact]
    public async Task OnlyTheAllowedTools_AreOfferedToTheModel()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("好"));

        await Create(model, builder => builder.AllowedTools = ["read_file"]).RunAsync(AgentTestContext.Create("任务"), CancellationToken.None);

        Assert.Equal(new[] { "read_file" }, model.Requests[0].Tools.Select(tool => tool.Name).ToArray());
    }

    [Fact]
    public async Task TheToolsOfTheRun_ShareTheStateOfTheCaller()
    {
        var probe = new StateProbeTool();
        _harness.Tools.Register(probe);
        var state = new SharedState();
        state.Set("user:id", "u7");
        var model = new ScriptedChatModel(ScriptedChatModel.CallTool("probe", "{}"), ScriptedChatModel.Text("完成"));

        await Create(model).RunAsync(AgentTestContext.Create("任务", state: state), CancellationToken.None);

        Assert.Equal("u7", probe.SeenUser);
        Assert.Equal("yes", state.Get("probe:done"));
    }

    [Fact]
    public async Task AFailedRun_IsAFailure_WithTheStatusAndReason_AndNothingIsStored()
    {
        var state = new SharedState();
        var agent = Create(new ScriptedChatModel(ScriptedChatModel.Fail(400)), builder => builder.OutputKey = "research");

        var outcome = await agent.RunAsync(AgentTestContext.Create("任务", state: state), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.StartsWith("Failed: model_error", outcome.Error);
        Assert.Null(state.Get("research"));
    }

    [Fact]
    public async Task TheUsageOfTheRun_IsReported()
    {
        var agent = Create(new ScriptedChatModel(ScriptedChatModel.Text("好", new TokenUsage(10, 5))));

        var outcome = await agent.RunAsync(AgentTestContext.Create("任务"), CancellationToken.None);

        Assert.Equal(15, outcome.Usage.TotalTokens);
    }

    [Fact]
    public async Task TheModelTier_IsPassedToTheRuntime()
    {
        var strong = new ScriptedChatModel(ScriptedChatModel.Text("来自强模型"));
        _harness.ModelForTier = tier => tier == "strong" ? strong : throw new InvalidOperationException(tier);
        var agent = Create(new ScriptedChatModel(), builder => builder.ModelTier = "strong");

        var outcome = await agent.RunAsync(AgentTestContext.Create("任务"), CancellationToken.None);

        Assert.Equal("来自强模型", outcome.Output);
    }

    [Fact]
    public void NameAndDescription_ComeFromTheOptions()
    {
        var agent = Create(new ScriptedChatModel());

        Assert.Equal(("researcher", "查资料"), (agent.Name, agent.Description));
    }

    [Fact]
    public void NullArguments_Throw()
    {
        var runtime = new AgentRuntime(_harness.CreateDependencies(new ScriptedChatModel()));

        Assert.Throws<ArgumentNullException>(() => new LlmAgent(null!, runtime));
        Assert.Throws<ArgumentNullException>(() => new LlmAgent(new LlmAgentOptions { Name = "a", Description = "b", RolePrompt = "c" }, null!));
    }
}
