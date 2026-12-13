using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-01")]
[Trait("Card", "C-05")]
public class AC01_ReactObservationTests : IDisposable
{
    private readonly RuntimeHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task ToolResult_IsSentBackToTheModelAsToolMessage()
    {
        _harness.Workspace.WriteFile("a.txt", "hello");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}""", "call_a"),
            ScriptedChatModel.Text("文件内容是 hello"));

        var result = await _harness.RunAsync(model, "读 a.txt");

        var lastMessage = model.Requests[1].Messages[^1];
        Assert.Equal(ChatRole.Tool, lastMessage.Role);
        Assert.Equal("call_a", lastMessage.ToolCallId);
        Assert.Contains("hello", lastMessage.Content);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("文件内容是 hello", result.FinalAnswer);
        var record = Assert.Single(result.Trajectory);
        Assert.Equal("read_file", record.Name);
        Assert.True(record.Success);
        Assert.Equal(2, result.Turns);
    }

    [Fact]
    public async Task ToolError_IsSentBackAsObservationAndTheRunContinues()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("read_file", """{"path":"b.txt"}"""),
            ScriptedChatModel.Text("没有这个文件"));

        var result = await _harness.RunAsync(model);

        Assert.StartsWith("ERROR(NotFound)", model.Requests[1].Messages[^1].Content);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.False(Assert.Single(result.Trajectory).Success);
    }

    [Fact]
    public async Task FirstRequest_HasSystemPromptToolSpecsAndTheTask()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("好的"));

        await _harness.RunAsync(model, "做点事");

        var request = model.Requests[0];
        Assert.Equal(ChatRole.System, request.Messages[0].Role);
        Assert.Contains("# 角色与目标", request.Messages[0].Content);
        Assert.Equal(ChatRole.User, request.Messages[^1].Role);
        Assert.Equal("做点事", request.Messages[^1].Content);
        Assert.Contains(request.Tools, tool => tool.Name == "read_file");
        Assert.Contains(request.Tools, tool => tool.Name == "calculator");
    }

    [Fact]
    public async Task AssistantMessageWithToolCalls_PrecedesItsToolMessages()
    {
        _harness.Workspace.WriteFile("a.txt", "x");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(("read_file", """{"path":"a.txt"}""", "c1"), ("list_dir", """{"path":"."}""", "c2")),
            ScriptedChatModel.Text("完成"));

        await _harness.RunAsync(model);

        var messages = model.Requests[1].Messages;
        var assistant = messages[^3];
        Assert.Equal(ChatRole.Assistant, assistant.Role);
        Assert.Equal(["c1", "c2"], assistant.ToolCalls.Select(call => call.Id).ToList());
        Assert.Equal(new[] { "c1", "c2" }, new[] { messages[^2].ToolCallId, messages[^1].ToolCallId });
    }

    [Fact]
    public async Task UnknownTool_IsNotFoundObservation()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.CallTool("fly_to_moon", "{}"), ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        var observation = model.Requests[1].Messages[^1].Content;
        Assert.StartsWith("ERROR(NotFound)", observation);
        Assert.Contains("fly_to_moon", observation);
    }

    [Theory]
    [InlineData("""{}""", "'path'")]
    [InlineData("""{"path":5}""", "'path'")]
    [InlineData("not json", "JSON")]
    public async Task InvalidArguments_AreReportedWithoutRunningTheTool(string argumentsJson, string expectedFragment)
    {
        var probe = new FakeTool("probe");
        _harness.Tools.Register(probe);
        var model = new ScriptedChatModel(ScriptedChatModel.CallTool("probe", argumentsJson), ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        var observation = model.Requests[1].Messages[^1].Content;
        Assert.StartsWith("ERROR(InvalidArguments)", observation);
        Assert.Contains(expectedFragment, observation);
        Assert.Equal(0, probe.InvocationCount);
    }

    [Fact]
    public async Task ToolThatThrows_BecomesFailedObservationAndTheRunContinues()
    {
        _harness.Tools.Register(new FakeTool("boom", behaviour: _ => throw new InvalidOperationException("坏了")));
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("boom", """{"path":"x"}"""),
            ScriptedChatModel.Text("好"));

        var result = await _harness.RunAsync(model);

        var observation = model.Requests[1].Messages[^1].Content;
        Assert.StartsWith("ERROR(Failed)", observation);
        Assert.Contains("坏了", observation);
        Assert.Equal(RunStatus.Completed, result.Status);
    }

    [Fact]
    public async Task AllowedTools_LimitBothTheSpecsAndWhatMayRun()
    {
        _harness.Workspace.WriteFile("a.txt", "secret");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}"""),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model, new RunRequest { Task = "t", AllowedTools = ["list_dir"] });

        Assert.Equal(["list_dir"], model.Requests[0].Tools.Select(tool => tool.Name).ToList());
        Assert.StartsWith("ERROR(NotFound)", model.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task PriorMessagesAndRoleOverride_AreUsed()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("好"));
        var request = new RunRequest
        {
            Task = "新问题",
            SystemPromptOverride = "你是审查员。",
            PriorMessages = [ChatMessage.User("之前的问题"), ChatMessage.Assistant("之前的回答")]
        };

        await _harness.RunAsync(model, request);

        var messages = model.Requests[0].Messages;
        Assert.Contains("你是审查员。", messages[0].Content);
        Assert.DoesNotContain("编码助手", messages[0].Content);
        Assert.Equal(["之前的问题", "之前的回答", "新问题"], messages.Skip(1).Select(message => message.Content).ToList());
    }

    [Fact]
    public async Task RequestsAreSnapshots_LaterMessagesDoNotChangeEarlierRequests()
    {
        _harness.Workspace.WriteFile("a.txt", "x");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}"""),
            ScriptedChatModel.Text("完成"));

        await _harness.RunAsync(model);

        Assert.Equal(2, model.Requests[0].Messages.Count);
        Assert.Equal(4, model.Requests[1].Messages.Count);
    }

    [Fact]
    public async Task UsageOfAllModelCalls_IsAddedUp()
    {
        _harness.Workspace.WriteFile("a.txt", "x");
        var model = new ScriptedChatModel(
            req => new ChatResponse
            {
                ToolCalls = [new ToolCall("c1", "read_file", """{"path":"a.txt"}""")],
                Usage = new TokenUsage(10, 5)
            },
            ScriptedChatModel.Text("完成", new TokenUsage(20, 7)));

        var result = await _harness.RunAsync(model);

        Assert.Equal(new TokenUsage(30, 12), result.Usage);
    }

    [Fact]
    public async Task TooManyTurns_FailsWithMaxTurns()
    {
        _harness.Options.Runtime.MaxTurns = 2;
        _harness.Workspace.WriteFile("a.txt", "x");
        _harness.Workspace.WriteFile("b.txt", "y");
        _harness.Workspace.WriteFile("c.txt", "z");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}"""),
            ScriptedChatModel.CallTool("read_file", """{"path":"b.txt"}"""),
            ScriptedChatModel.CallTool("read_file", """{"path":"c.txt"}"""));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal("max_turns", result.StopReason);
        Assert.Equal(2, result.Turns);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task ModelError_ReturnsFailedResultInsteadOfThrowing()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Fail(400));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.StartsWith("model_error", result.StopReason);
        Assert.Single(_harness.Trace.OfKind(TraceKinds.Error));
    }

    [Fact]
    public async Task CancelledToken_ReturnsCancelledResult()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var model = new ScriptedChatModel(ScriptedChatModel.Text("不会被调用"));

        var result = await _harness.RunAsync(model, "t", cancellation.Token);

        Assert.Equal(RunStatus.Cancelled, result.Status);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task BudgetExceeded_StopsBeforeTheNextModelCall()
    {
        _harness.CreateBudget = () => new ExceededAfterFirstModelCallBudget();
        _harness.Workspace.WriteFile("a.txt", "x");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}"""),
            ScriptedChatModel.Text("不会被调用"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.BudgetExceeded, result.Status);
        Assert.Equal("max_tokens", result.StopReason);
        Assert.Single(model.Requests);
        Assert.Single(result.Trajectory);
        Assert.Single(_harness.Trace.OfKind(TraceKinds.Budget));
    }

    [Fact]
    public async Task Trace_HasOneEventPerStep()
    {
        _harness.Workspace.WriteFile("a.txt", "x");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}"""),
            ScriptedChatModel.Text("完成"));

        await _harness.RunAsync(model, "读文件");

        Assert.Equal(
            [TraceKinds.RunStart, TraceKinds.ModelCall, TraceKinds.ToolCall, TraceKinds.ToolResult, TraceKinds.ModelCall, TraceKinds.RunEnd],
            _harness.Trace.Events.Select(traceEvent => traceEvent.Kind).ToList());
        Assert.Equal("读文件", _harness.Trace.OfKind(TraceKinds.RunStart)[0].Data["task"]!.GetValue<string>());
        Assert.Equal("Completed", _harness.Trace.OfKind(TraceKinds.RunEnd)[0].Data["status"]!.GetValue<string>());
        Assert.Single(_harness.Trace.Events.Select(traceEvent => traceEvent.RunId).Distinct());
    }

    [Fact]
    public async Task Hooks_CanInterceptAToolCallAndRewriteResults()
    {
        _harness.Hooks = new RewritingHooks();
        _harness.Workspace.WriteFile("a.txt", "password=123");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(("read_file", """{"path":"a.txt"}""", "c1"), ("list_dir", """{"path":"."}""", "c2")),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        var messages = model.Requests[1].Messages;
        Assert.Equal("[已脱敏]", messages[^2].Content);
        Assert.StartsWith("ERROR(Blocked)", messages[^1].Content);
        Assert.Contains("拦截", messages[^1].Content);
    }

    [Fact]
    public async Task MissingOrRepeatedToolCallIds_AreReplaced_SoEachToolMessageMatchesExactlyOneCall()
    {
        _harness.Tools.Register(new FakeTool("probe"));
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(
                ("probe", """{"path":"1"}""", ""),
                ("probe", """{"path":"2"}""", "dup"),
                ("probe", """{"path":"3"}""", "dup")),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        var expectedIds = new[] { "call_1_1", "dup", "call_1_3" };
        var messages = model.Requests[1].Messages;
        var assistantMessage = messages.Single(message => message.Role == ChatRole.Assistant);
        Assert.Equal(expectedIds, assistantMessage.ToolCalls.Select(call => call.Id).ToArray());
        Assert.Equal(expectedIds, messages.Where(message => message.Role == ChatRole.Tool).Select(message => message.ToolCallId).ToArray());
    }

    private sealed class ExceededAfterFirstModelCallBudget : IRunBudget
    {
        private int _modelCalls;

        public void RecordModelCall(TokenUsage usage) => _modelCalls++;

        public void RecordToolCall()
        {
        }

        public BudgetStatus Check() => _modelCalls >= 1 ? new BudgetStatus(true, "max_tokens") : new BudgetStatus(false, null);
    }

    private sealed class RewritingHooks : IAgentHooks
    {
        public Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(request);

        public Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult<ToolResult?>(call.Name == "list_dir" ? ToolResult.Fail(ToolErrorKind.Blocked, "被护栏拦截") : null);

        public Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken) =>
            Task.FromResult(result.Success && result.Output.Contains("password") ? ToolResult.Ok("[已脱敏]") : result);
    }
}
