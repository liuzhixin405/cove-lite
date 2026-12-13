using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-02")]
[Trait("Card", "C-05")]
public class AC02_JsonActionRuntimeTests : IDisposable
{
    private readonly RuntimeHarness _harness = new();

    public AC02_JsonActionRuntimeTests()
    {
        _harness.Options.Runtime.ActionProtocol = ActionProtocolKind.JsonAction;
    }

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task FencedJsonWithText_IsExecutedAndObservationComesBackAsUserMessage()
    {
        _harness.Workspace.WriteFile("a.txt", "hello");
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("好的\n```json\n{\"action\":\"read\",\"path\":\"a.txt\"}\n```"),
            ScriptedChatModel.Text("""{"action":"done","summary":"完成"}"""));

        var result = await _harness.RunAsync(model, "读 a.txt");

        var observation = model.Requests[1].Messages[^1];
        Assert.Equal(ChatRole.User, observation.Role);
        Assert.StartsWith("观察：", observation.Content);
        Assert.Contains("hello", observation.Content);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("完成", result.FinalAnswer);
        Assert.Equal("read_file", Assert.Single(result.Trajectory).Name);
    }

    [Fact]
    public async Task JsonProtocol_PutsTheToolCatalogInThePromptAndSendsNoNativeToolSpecs()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"final_answer":"好"}"""));

        var result = await _harness.RunAsync(model);

        var request = model.Requests[0];
        Assert.Empty(request.Tools);
        Assert.Contains("- read_file:", request.Messages[0].Content);
        Assert.Contains("final_answer", request.Messages[0].Content);
        Assert.Equal("好", result.FinalAnswer);
    }

    [Fact]
    public async Task AssistantMessages_CarryTextOnlyNoNativeToolCalls()
    {
        _harness.Workspace.WriteFile("a.txt", "x");
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"action":"read","path":"a.txt"}"""),
            ScriptedChatModel.Text("""{"final_answer":"好"}"""));

        await _harness.RunAsync(model);

        var assistant = model.Requests[1].Messages.Single(message => message.Role == ChatRole.Assistant);
        Assert.Empty(assistant.ToolCalls);
        Assert.Contains("\"action\":\"read\"", assistant.Content);
    }

    [Fact]
    public async Task SeveralCallsInOneArray_AreAllExecutedInOrder()
    {
        _harness.Workspace.WriteFile("a.txt", "AAA");
        _harness.Workspace.WriteFile("b.txt", "BBB");
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""[{"tool":"read_file","arguments":{"path":"a.txt"}},{"action":"read","path":"b.txt"}]"""),
            ScriptedChatModel.Text("""{"final_answer":"好"}"""));

        var result = await _harness.RunAsync(model);

        var observations = model.Requests[1].Messages.Where(message => message.Content.StartsWith("观察：")).ToList();
        Assert.Equal(2, observations.Count);
        Assert.Contains("AAA", observations[0].Content);
        Assert.Contains("BBB", observations[1].Content);
        Assert.Equal(2, result.Trajectory.Count);
    }

    [Fact]
    public async Task ThreeUnparsableRepliesInARow_FailWithParseFailures()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"action":"""),
            ScriptedChatModel.Text("""{"action":"""),
            ScriptedChatModel.Text("""{"action":"""));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal("parse_failures", result.StopReason);
        Assert.Equal(3, model.Requests.Count);
        Assert.Contains("解析失败", model.Requests[1].Messages[^1].Content);
        Assert.Contains("解析失败", model.Requests[2].Messages[^1].Content);
        Assert.Equal(ChatRole.User, model.Requests[1].Messages[^1].Role);
    }

    [Fact]
    public async Task AGoodReplyInBetween_ResetsTheParseFailureCount()
    {
        _harness.Workspace.WriteFile("a.txt", "x");
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("乱写"),
            ScriptedChatModel.Text("乱写"),
            ScriptedChatModel.Text("""{"action":"read","path":"a.txt"}"""),
            ScriptedChatModel.Text("乱写"),
            ScriptedChatModel.Text("乱写"),
            ScriptedChatModel.Text("""{"final_answer":"好"}"""));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("好", result.FinalAnswer);
    }
}
