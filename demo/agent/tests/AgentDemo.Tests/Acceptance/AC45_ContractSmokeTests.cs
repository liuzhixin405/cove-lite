using AgentDemo.Core.Agents;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Models;
using AgentDemo.Core.Tools;
using Microsoft.Extensions.Configuration;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-45")]
[Trait("Card", "C-02")]
public class AC45_ContractSmokeTests
{
    [Fact]
    public void SharedState_StoresAndRemovesValues_ConcurrentlySafe()
    {
        var state = new SharedState();

        Parallel.For(0, 200, index => state.Set($"key{index}", index.ToString()));

        Assert.Equal(200, state.Snapshot().Count);
        Assert.Equal("7", state.Get("key7"));
        Assert.True(state.Remove("key7"));
        Assert.Null(state.Get("key7"));
        Assert.False(state.Remove("key7"));
    }

    [Fact]
    public void TokenUsage_Add_SumsBothCounters()
    {
        var total = new TokenUsage(10, 5).Add(new TokenUsage(1, 2));

        Assert.Equal(new TokenUsage(11, 7), total);
        Assert.Equal(18, total.TotalTokens);
        Assert.Equal(0, TokenUsage.Zero.TotalTokens);
    }

    [Fact]
    public void ToolResult_ToObservation_ShowsOutputOrErrorKind()
    {
        Assert.Equal("hello", ToolResult.Ok("hello").ToObservation());
        Assert.Equal(
            "ERROR(NotFound): no such file",
            ToolResult.Fail(ToolErrorKind.NotFound, "no such file").ToObservation());
    }

    [Fact]
    public void ChatMessage_Factories_SetRoleAndToolCallId()
    {
        var call = new ToolCall("c1", "read_file", "{}");

        Assert.Equal(ChatRole.Assistant, ChatMessage.Assistant("", [call]).Role);
        Assert.Single(ChatMessage.Assistant("", [call]).ToolCalls);
        Assert.Equal("c1", ChatMessage.ToolResult("c1", "ok").ToolCallId);
        Assert.Equal(ChatRole.Tool, ChatMessage.ToolResult("c1", "ok").Role);
    }

    [Fact]
    public void AgentContext_WithInput_KeepsStateAndIncreasesDepth()
    {
        var context = new AgentContext
        {
            Input = "a",
            State = new SharedState(),
            Trace = AgentDemo.Core.Observability.NullTraceSink.Instance
        };

        var nested = context.WithInput("b");

        Assert.Equal("b", nested.Input);
        Assert.Same(context.State, nested.State);
        Assert.Equal(1, nested.Depth);
    }

    [Fact]
    public void ModelCallException_CarriesClassificationData()
    {
        var exception = new ModelCallException("boom", statusCode: 503, isTimeout: true);

        Assert.Equal(503, exception.StatusCode);
        Assert.True(exception.IsTimeout);
        Assert.False(exception.IsConnectionFailure);
    }

    [Fact]
    public void Options_Defaults_MatchTheDesign()
    {
        var options = new AgentDemoOptions();

        Assert.Equal(ActionProtocolKind.NativeToolCalls, options.Runtime.ActionProtocol);
        Assert.Equal(30, options.Runtime.MaxTurns);
        Assert.Equal(["dotnet", "git"], options.Safety.AllowedCommands);
        Assert.Equal(8765, new Uri(options.A2a.ListenPrefix).Port);
        Assert.Equal(0.05, options.Eval.RegressionThreshold);
    }

    [Fact]
    public void ResolveProfiles_WithoutProfiles_BuildsOneFromLegacyAgentSection()
    {
        var legacy = new AgentConfig { BaseUrl = "http://example/v1", ModelName = "m", ApiKey = "k", ModelTimeoutSeconds = 77 };

        var profiles = new ModelsOptions().ResolveProfiles(legacy);

        var profile = Assert.Single(profiles);
        Assert.Equal("strong", profile.Name);
        Assert.Equal("http://example/v1", profile.BaseUrl);
        Assert.Equal("m", profile.Model);
        Assert.Equal("k", profile.ApiKey);
        Assert.Equal(77, profile.TimeoutSeconds);
    }

    [Fact]
    public void ShippedAppSettings_BindToOptions()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .Build();

        var options = configuration.Get<AgentDemoOptions>()!;

        Assert.Equal(2, options.Models.Profiles.Count);
        Assert.Equal("fast", options.Models.Profiles[1].Name);
        Assert.Equal(AgentDemo.Core.Safety.ApprovalDecision.Allow, options.Approval.Rules[0].Decision);
        Assert.Equal("write", options.Routing.Rules[0].Route);
        Assert.Equal("qwen4-35b-a3b", options.Agent.ModelName);
    }
}
