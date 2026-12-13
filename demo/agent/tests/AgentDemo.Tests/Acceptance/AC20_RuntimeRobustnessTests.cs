using AgentDemo.Core.Hitl;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>
/// Failures outside the model call still end with a result (rollback done, run_end written),
/// and with rollback on only a tool that ran and failed ends the run.
/// </summary>
[Trait("AC", "AC-20")]
[Trait("Card", "C-05")]
public class AC20_RuntimeRobustnessTests : IDisposable
{
    private const string UnansweredToolCallText = "运行已提前结束，没有这个调用的结果。";

    private readonly RuntimeHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task HookThrowing_EndsTheRunAsFailed_RollsBack_AndWritesRunEnd()
    {
        _harness.Options.Runtime.RollbackOnFailure = true;
        _harness.Workspace.WriteFile("a.txt", "original");
        _harness.Hooks = new ThrowingBeforeToolHooks(toolThatThrows: "read_file");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":"a.txt","content":"changed"}""", "c1"),
            ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}""", "c2"),
            ScriptedChatModel.Text("不该被调用"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal("internal_error: InvalidOperationException: 钩子坏了", result.StopReason);
        Assert.Equal("original", _harness.Workspace.ReadFile("a.txt"));
        Assert.Single(result.RolledBackFiles);
        Assert.Single(_harness.Trace.OfKind(TraceKinds.RunEnd));
        var errorEvent = Assert.Single(_harness.Trace.OfKind(TraceKinds.Error));
        Assert.Equal("internal_error", errorEvent.Data["event"]!.GetValue<string>());
    }

    [Fact]
    public async Task HookThrowing_LeavesNoToolCallWithoutAnAnswer_InTheReturnedMessages()
    {
        _harness.Hooks = new ThrowingBeforeToolHooks(toolThatThrows: "read_file");
        var model = new ScriptedChatModel(ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}""", "c1"));

        var result = await _harness.RunAsync(model);

        var lastMessage = result.Messages[^1];
        Assert.Equal(ChatRole.Tool, lastMessage.Role);
        Assert.Equal("c1", lastMessage.ToolCallId);
        Assert.Equal(UnansweredToolCallText, lastMessage.Content);
    }

    [Fact]
    public async Task UserDenyingAWrite_WithRollbackOn_GoesBackToTheModel_AndKeepsTheApprovedChanges()
    {
        _harness.Options.Runtime.RollbackOnFailure = true;
        _harness.Workspace.WriteFile("a.txt", "original");
        _harness.User.WillApprove(ApprovalAnswer.Allow).WillApprove(ApprovalAnswer.Deny);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":"a.txt","content":"changed"}""", "c1"),
            ScriptedChatModel.CallTool("write_file", """{"path":"b.txt","content":"new"}""", "c2"),
            ScriptedChatModel.Text("只改了 a.txt"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(2, _harness.User.ApprovalRequests.Count);
        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("changed", _harness.Workspace.ReadFile("a.txt"));
        Assert.False(_harness.Workspace.Exists("b.txt"));
        Assert.Empty(result.RolledBackFiles);
        Assert.Contains("用户拒绝", model.Requests[2].Messages[^1].Content);
    }

    [Fact]
    public async Task ToolCancellingItself_WhileTheRunGoesOn_IsTransient_AndMayBeTriedAgain()
    {
        var timingOut = new FakeTool("slow", behaviour: _ => throw new TaskCanceledException("内部超时"));
        _harness.Tools.Register(timingOut);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("slow", """{"path":"x"}""", "c1"),
            ScriptedChatModel.CallTool("slow", """{"path":"x"}""", "c2"),
            ScriptedChatModel.Text("好"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(2, timingOut.InvocationCount);
        Assert.StartsWith("ERROR(Transient)", model.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task CancelledWhileAToolRuns_AnswersTheOpenCalls_AndRollsBack()
    {
        _harness.Options.Runtime.RollbackOnFailure = true;
        _harness.AutoApprove = true;
        _harness.Workspace.WriteFile("a.txt", "original");
        using var cancellation = new CancellationTokenSource();
        _harness.Tools.Register(new FakeTool("stop", behaviour: _ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }));
        var model = new ScriptedChatModel(ScriptedChatModel.CallTools(
            ("write_file", """{"path":"a.txt","content":"changed"}""", "c1"),
            ("stop", """{"path":"x"}""", "c2")));

        var result = await _harness.RunAsync(model, "t", cancellation.Token);

        Assert.Equal(RunStatus.Cancelled, result.Status);
        Assert.Equal("original", _harness.Workspace.ReadFile("a.txt"));
        Assert.Single(result.RolledBackFiles);
        var toolMessages = result.Messages.Where(message => message.Role == ChatRole.Tool).ToList();
        Assert.Equal(new[] { "c1", "c2" }, toolMessages.Select(message => message.ToolCallId).ToArray());
        Assert.All(toolMessages, message => Assert.Equal(UnansweredToolCallText, message.Content));
    }

    /// <summary>Hooks whose before-tool step throws for one tool, as a broken plug-in would.</summary>
    private sealed class ThrowingBeforeToolHooks(string toolThatThrows) : IAgentHooks
    {
        public Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(request);

        public Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken)
        {
            if (call.Name == toolThatThrows)
            {
                throw new InvalidOperationException("钩子坏了");
            }

            return Task.FromResult<ToolResult?>(null);
        }

        public Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }
}
