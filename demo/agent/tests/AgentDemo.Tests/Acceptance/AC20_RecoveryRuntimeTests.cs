using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-20")]
[Trait("Card", "C-05")]
public class AC20_RecoveryRuntimeTests : IDisposable
{
    private readonly RuntimeHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task ModelFailsTwiceWith503ThenSucceeds_IsRetriedWithBackoff()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Fail(503),
            ScriptedChatModel.Fail(503),
            ScriptedChatModel.Text("好"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(3, model.Requests.Count);
        Assert.Equal(2, _harness.Delay.Delays.Count);
        Assert.InRange(_harness.Delay.Delays[0].TotalSeconds, 0.8, 1.2);
        Assert.InRange(_harness.Delay.Delays[1].TotalSeconds, 1.6, 2.4);
        Assert.Equal(2, _harness.Trace.OfKind(TraceKinds.Retry).Count);
    }

    [Fact]
    public async Task ModelFailsThreeTimesWith503_FailsAfterThreeCalls()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Fail(503), ScriptedChatModel.Fail(503), ScriptedChatModel.Fail(503), ScriptedChatModel.Text("不该被调用"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal(3, model.Requests.Count);
    }

    [Fact]
    public async Task BadRequest400_IsNotRetried()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Fail(400), ScriptedChatModel.Text("不该被调用"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Single(model.Requests);
        Assert.Empty(_harness.Delay.Delays);
    }

    [Fact]
    public async Task FailedRunWithRollbackOn_RestoresOverwrittenFilesAndDeletesNewOnes()
    {
        _harness.Options.Runtime.RollbackOnFailure = true;
        _harness.Workspace.WriteFile("a.txt", "original");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(
                ("write_file", """{"path":"a.txt","content":"changed"}""", "c1"),
                ("write_file", """{"path":"new.txt","content":"created"}""", "c2")),
            ScriptedChatModel.CallTool("read_file", """{"path":"missing.txt"}""", "c3"),
            ScriptedChatModel.Text("不该被调用"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal("tool_failed: read_file", result.StopReason);
        Assert.Equal("original", _harness.Workspace.ReadFile("a.txt"));
        Assert.False(_harness.Workspace.Exists("new.txt"));
        Assert.Equal(2, result.RolledBackFiles.Count);
    }

    [Fact]
    public async Task FailedToolWithRollbackOff_KeepsTheChangesAndTheRunGoesOn()
    {
        _harness.Workspace.WriteFile("a.txt", "original");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":"a.txt","content":"changed"}""", "c1"),
            ScriptedChatModel.CallTool("read_file", """{"path":"missing.txt"}""", "c2"),
            ScriptedChatModel.Text("好"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("changed", _harness.Workspace.ReadFile("a.txt"));
        Assert.Empty(result.RolledBackFiles);
    }

    [Fact]
    public async Task CompletedRunWithRollbackOn_KeepsChangesAndRemovesTheBackups()
    {
        _harness.Options.Runtime.RollbackOnFailure = true;
        _harness.Workspace.WriteFile("a.txt", "original");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":"a.txt","content":"changed"}"""),
            ScriptedChatModel.Text("好"));

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("changed", _harness.Workspace.ReadFile("a.txt"));
        var checkpointRoot = _harness.Workspace.PathOf(".agent/checkpoints");
        Assert.False(Directory.Exists(checkpointRoot) && Directory.EnumerateFileSystemEntries(checkpointRoot).Any());
    }

    [Fact]
    public async Task CancelledRunWithRollbackOn_RestoresFiles()
    {
        _harness.Options.Runtime.RollbackOnFailure = true;
        _harness.Workspace.WriteFile("a.txt", "original");
        using var cancellation = new CancellationTokenSource();
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":"a.txt","content":"changed"}"""),
            _ =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });

        var result = await _harness.RunAsync(model, "t", cancellation.Token);

        Assert.Equal(RunStatus.Cancelled, result.Status);
        Assert.Equal("original", _harness.Workspace.ReadFile("a.txt"));
    }

    [Fact]
    public async Task SameFailedCallTwice_IsNotExecutedTheSecondTime()
    {
        var flaky = new FakeTool("flaky", behaviour: _ => ToolResult.Fail(ToolErrorKind.NotFound, "没有这个东西"));
        _harness.Tools.Register(flaky);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("flaky", """{"path":"x"}""", "c1"),
            ScriptedChatModel.CallTool("flaky", """{"path":"x"}""", "c2"),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Equal(1, flaky.InvocationCount);
        var secondObservation = model.Requests[2].Messages[^1].Content;
        Assert.Contains("此调用已失败过", secondObservation);
        Assert.Contains("没有这个东西", secondObservation);
    }

    [Fact]
    public async Task SameToolWithOtherArguments_IsStillExecuted()
    {
        var flaky = new FakeTool("flaky", behaviour: _ => ToolResult.Fail(ToolErrorKind.NotFound, "没有"));
        _harness.Tools.Register(flaky);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("flaky", """{"path":"x"}"""),
            ScriptedChatModel.CallTool("flaky", """{"path":"y"}"""),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Equal(2, flaky.InvocationCount);
    }

    [Fact]
    public async Task TransientFailure_IsNotRememberedSoTheCallMayBeTriedAgain()
    {
        var flaky = new FakeTool("flaky", behaviour: _ => ToolResult.Fail(ToolErrorKind.Transient, "网络抖动"));
        _harness.Tools.Register(flaky);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("flaky", """{"path":"x"}"""),
            ScriptedChatModel.CallTool("flaky", """{"path":"x"}"""),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Equal(2, flaky.InvocationCount);
    }

    [Fact]
    public async Task ToolThrowingIOException_IsReportedAsTransient()
    {
        _harness.Tools.Register(new FakeTool("disk", behaviour: _ => throw new IOException("磁盘忙")));
        var model = new ScriptedChatModel(ScriptedChatModel.CallTool("disk", """{"path":"x"}"""), ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.StartsWith("ERROR(Transient)", model.Requests[1].Messages[^1].Content);
    }
}
