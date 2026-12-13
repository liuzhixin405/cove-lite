using System.Net;
using System.Text.Json.Nodes;
using AgentDemo.Core.A2a;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-25")]
[Trait("Card", "L-72")]
public class AC25_RemoteAgentTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly ManualTimeProvider _clock = new();
    private readonly List<JsonNode> _requests = [];

    public void Dispose() => _workspace.Dispose();

    private static AgentCard Card(string name = "Remote Helper") => new()
    {
        Name = name,
        Description = "做远程的事",
        SupportedInterfaces = [new AgentInterface { Url = "http://agent.test/a2a", ProtocolBinding = "JSONRPC" }]
    };

    private static string TaskOnly(string state, string? artifactText = null, string? statusText = null, string contextId = "c1")
    {
        var artifacts = artifactText == null ? "" : ",\"artifacts\":[{\"artifactId\":\"a\",\"parts\":[{\"text\":\"" + artifactText + "\"}]}]";
        var message = statusText == null ? "" : ",\"message\":{\"messageId\":\"s\",\"role\":\"ROLE_AGENT\",\"parts\":[{\"text\":\"" + statusText + "\"}]}";
        return "{\"id\":\"t1\",\"contextId\":\"" + contextId + "\",\"status\":{\"state\":\"" + state + "\"" + message + "}" + artifacts + "}";
    }

    /// <summary>The result of SendMessage: <c>{"task":…}</c>.</summary>
    private static string TaskResult(string state, string? artifactText = null, string? statusText = null, string contextId = "c1") =>
        "{\"task\":" + TaskOnly(state, artifactText, statusText, contextId) + "}";

    private RemoteAgent CreateAgent(Func<string, HttpResponseMessage> respond, AgentCard? card = null)
    {
        var handler = new StubHttpMessageHandler((_, body, _) =>
        {
            var json = JsonNode.Parse(body!)!;
            _requests.Add(json);
            return Task.FromResult(respond(json["method"]!.GetValue<string>()));
        });
        var client = new A2aClient(new HttpClient(handler), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), new RecordingDelay(_clock).Wait, _clock);
        return new RemoteAgent(client, card ?? Card());
    }

    private static HttpResponseMessage Rpc(string resultJson) =>
        StubHttpMessageHandler.Json("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":" + resultJson + "}");

    private static HttpResponseMessage RpcFailure(int code, string message) =>
        StubHttpMessageHandler.Json("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":" + code + ",\"message\":\"" + message + "\"}}");

    private static AgentContext Context(string input = "hello", SharedState? state = null, int depth = 0) => AgentTestContext.Create(input, state: state, depth: depth);

    [Fact]
    public async Task ACompletedTask_IsASuccess_WithTheArtifactText()
    {
        var agent = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_COMPLETED", "HELLO")));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("HELLO", outcome.Output);
        Assert.Null(outcome.Error);
    }

    [Fact]
    public async Task SeveralArtifactsAndParts_AreJoinedWithLineBreaks_InOrder()
    {
        var agent = CreateAgent(_ => Rpc("""
            {"task":{"id":"t1","contextId":"c1","status":{"state":"TASK_STATE_COMPLETED"},
             "artifacts":[{"artifactId":"a","parts":[{"text":"one"},{"raw":"AAEC"},{"text":"two"}]},{"artifactId":"b","parts":[{"text":"three"}]}]}}
            """));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.Equal("one\ntwo\nthree", outcome.Output);
    }

    [Fact]
    public async Task WithoutArtifacts_TheStatusMessageIsTheText()
    {
        var agent = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_COMPLETED", statusText: "done")));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.Equal("done", outcome.Output);
    }

    [Fact]
    public async Task AWorkingTask_IsPolledUntilItEnds()
    {
        var polls = 0;
        var agent = CreateAgent(method => method == "SendMessage"
            ? Rpc(TaskResult("TASK_STATE_WORKING"))
            : Rpc(TaskOnly(++polls < 2 ? "TASK_STATE_WORKING" : "TASK_STATE_COMPLETED", "late")));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("late", outcome.Output);
        Assert.Equal(2, polls);
    }

    [Theory]
    [InlineData("TASK_STATE_FAILED", "Failed")]
    [InlineData("TASK_STATE_REJECTED", "Rejected")]
    public async Task AFailedOrRejectedTask_IsAFailure_WithTheReason(string state, string name)
    {
        var agent = CreateAgent(_ => Rpc(TaskResult(state, statusText: "出错了")));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal($"远程任务 {name}：出错了", outcome.Error);
        Assert.Equal("出错了", outcome.Output);
    }

    [Fact]
    public async Task ACanceledTask_IsAFailure()
    {
        var agent = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_CANCELED")));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("远程任务已取消", outcome.Error);
    }

    [Fact]
    public async Task InputRequired_ReportsTheNeedForMoreInput()
    {
        var agent = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_INPUT_REQUIRED", statusText: "要哪个文件？")));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("远程智能体需要更多输入：要哪个文件？", outcome.Output);
    }

    [Fact]
    public async Task AuthRequired_ReportsTheNeedForAuthentication()
    {
        var agent = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_AUTH_REQUIRED", statusText: "请登录")));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("远程智能体需要认证：请登录", outcome.Output);
    }

    [Fact]
    public async Task AProtocolError_IsAFailureWithTheCode()
    {
        var agent = CreateAgent(_ => RpcFailure(-32009, "Version not supported"));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("A2A 错误 -32009：Version not supported", outcome.Error);
    }

    [Fact]
    public async Task AnHttpFailure_IsAFailureWithTheNegativeStatus()
    {
        var agent = CreateAgent(_ => StubHttpMessageHandler.Json("denied", HttpStatusCode.Unauthorized));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.StartsWith("A2A 错误 -401：", outcome.Error);
    }

    [Fact]
    public async Task ATimeout_IsAFailureWithTheTimeoutText()
    {
        var agent = CreateAgent(method => method == "CancelTask" ? Rpc(TaskOnly("TASK_STATE_CANCELED")) : Rpc(TaskResult("TASK_STATE_WORKING")));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.StartsWith("远程调用超时：", outcome.Error);
    }

    [Fact]
    public async Task TheContextId_IsRemembered_AndSentAgainInTheNextCall()
    {
        var state = new SharedState();
        var agent = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_COMPLETED", "ok", contextId: "ctx-42")));

        await agent.RunAsync(Context("first", state), CancellationToken.None);
        await agent.RunAsync(Context("second", state), CancellationToken.None);

        Assert.Equal("ctx-42", state.Get("a2a:Remote Helper:contextId"));
        Assert.Null(_requests[0]["params"]!["message"]!["contextId"]);
        Assert.Equal("ctx-42", _requests[1]["params"]!["message"]!["contextId"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheInput_IsTheTextOfTheMessage()
    {
        var agent = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_COMPLETED", "ok")));

        await agent.RunAsync(Context("请总结"), CancellationToken.None);

        Assert.Equal("请总结", _requests[0]["params"]!["message"]!["parts"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Cancellation_IsNotCaught()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();
        var agent = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_COMPLETED", "ok")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.RunAsync(Context(), source.Token));
    }

    [Fact]
    public void NameAndDescription_ComeFromTheCard()
    {
        var agent = CreateAgent(_ => Rpc("{}"));

        Assert.Equal(("Remote Helper", "做远程的事"), (agent.Name, agent.Description));
    }

    [Theory]
    [InlineData("Remote Helper", "a2a__remote_helper")]
    [InlineData("AgentDemo", "a2a__agentdemo")]
    [InlineData("代理-1", "a2a_____1")]
    public void TheToolName_IsPrefixedAndSanitised(string cardName, string expected)
    {
        var tool = CreateAgent(_ => Rpc("{}"), Card(cardName)).ToTool(Context(), 3);

        Assert.Equal(expected, tool.Name);
        Assert.Equal(ToolRisk.External, tool.Risk);
        Assert.Equal("做远程的事", tool.Description);
        Assert.Equal("input", tool.ParametersSchema["required"]![0]!.GetValue<string>());
    }

    private Task<ToolResult> Invoke(RemoteAgentTool tool, string json) =>
        tool.InvokeAsync(ToolArguments.Parse(json), TestToolContext.Create(_workspace), CancellationToken.None);

    [Fact]
    public async Task TheTool_ReturnsTheTextOfACompletedTask()
    {
        var tool = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_COMPLETED", "HELLO"))).ToTool(Context(), 3);

        var result = await Invoke(tool, """{"input":"say hello"}""");

        Assert.True(result.Success);
        Assert.Equal("HELLO", result.Output);
        Assert.Equal("say hello", _requests[0]["params"]!["message"]!["parts"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheTool_SharesTheConversationWithTheParentState()
    {
        var state = new SharedState();
        var tool = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_COMPLETED", "ok", contextId: "ctx-7"))).ToTool(Context(state: state), 3);

        await Invoke(tool, """{"input":"one"}""");
        await Invoke(tool, """{"input":"two"}""");

        Assert.Equal("ctx-7", _requests[1]["params"]!["message"]!["contextId"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheTool_TooDeep_IsBlocked_AndNothingIsSent()
    {
        var tool = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_COMPLETED", "ok"))).ToTool(Context(depth: 3), 3);

        var result = await Invoke(tool, """{"input":"x"}""");

        Assert.Equal(ToolErrorKind.Blocked, result.ErrorKind);
        Assert.Equal("超过最大嵌套深度 3", result.Error);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task TheTool_MapsTheErrors()
    {
        var timeout = CreateAgent(method => method == "CancelTask" ? Rpc(TaskOnly("TASK_STATE_CANCELED")) : Rpc(TaskResult("TASK_STATE_WORKING"))).ToTool(Context(), 3);
        var protocol = CreateAgent(_ => RpcFailure(-32001, "no such task")).ToTool(Context(), 3);
        var failed = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_FAILED", statusText: "kaputt"))).ToTool(Context(), 3);
        var failedWithoutText = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_REJECTED"))).ToTool(Context(), 3);
        var input = CreateAgent(_ => Rpc(TaskResult("TASK_STATE_INPUT_REQUIRED", statusText: "welche Datei?"))).ToTool(Context(), 3);

        var timeoutResult = await Invoke(timeout, """{"input":"x"}""");
        var protocolResult = await Invoke(protocol, """{"input":"x"}""");
        var failedResult = await Invoke(failed, """{"input":"x"}""");
        var failedWithoutTextResult = await Invoke(failedWithoutText, """{"input":"x"}""");
        var inputResult = await Invoke(input, """{"input":"x"}""");

        Assert.Equal(ToolErrorKind.Transient, timeoutResult.ErrorKind);
        Assert.StartsWith("远程调用超时：", timeoutResult.Error);
        Assert.Equal((ToolErrorKind.Failed, "A2A 错误 -32001：no such task"), (protocolResult.ErrorKind, protocolResult.Error));
        Assert.Equal((ToolErrorKind.Failed, "kaputt"), (failedResult.ErrorKind, failedResult.Error));
        Assert.Equal("远程任务 Rejected", failedWithoutTextResult.Error);
        Assert.Equal("远程智能体需要更多输入：welche Datei?", inputResult.Error);
    }

    [Fact]
    public async Task TheTool_AMissingInput_ThrowsToolArgumentException()
    {
        var tool = CreateAgent(_ => Rpc("{}")).ToTool(Context(), 3);

        await Assert.ThrowsAsync<ToolArgumentException>(() => Invoke(tool, "{}"));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var client = new A2aClient(new HttpClient(), null, TimeSpan.Zero, TimeSpan.Zero, (_, _) => Task.CompletedTask, _clock);

        Assert.Throws<ArgumentNullException>(() => new RemoteAgent(null!, Card()));
        Assert.Throws<ArgumentNullException>(() => new RemoteAgent(client, null!));
    }

    [Fact]
    public async Task TheMessage_IsSentWithReturnImmediately_AndTheTaskIsPolled()
    {
        var agent = CreateAgent(method => method == "SendMessage"
            ? Rpc(TaskResult("TASK_STATE_WORKING"))
            : Rpc(TaskOnly("TASK_STATE_COMPLETED", "DONE")));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.True(outcome.Success, outcome.Error);
        Assert.Equal("DONE", outcome.Output);
        Assert.True(_requests[0]["params"]!["configuration"]!["returnImmediately"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AnUnreachableAgent_IsAFailedOutcome_NotAnException()
    {
        var agent = CreateAgent(_ => throw new HttpRequestException("connection refused"));

        var outcome = await agent.RunAsync(Context(), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Contains("连不上远程智能体", outcome.Error);
    }
}
