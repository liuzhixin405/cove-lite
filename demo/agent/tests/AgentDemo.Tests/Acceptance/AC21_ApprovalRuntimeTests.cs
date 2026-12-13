using AgentDemo.Core.Configuration;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-21")]
[Trait("Card", "C-05")]
public class AC21_ApprovalRuntimeTests : IDisposable
{
    private readonly FakeUserInteraction _user = new();
    private readonly RuntimeHarness _harness;

    public AC21_ApprovalRuntimeTests()
    {
        _harness = new RuntimeHarness { User = _user };
    }

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task ReadOnlyTool_RunsWithoutAskingTheUser()
    {
        _harness.Workspace.WriteFile("a.txt", "hello");
        var model = new ScriptedChatModel(ScriptedChatModel.CallTool("read_file", """{"path":"a.txt"}"""), ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Empty(_user.ApprovalRequests);
    }

    [Fact]
    public async Task WriteTool_AsksTheUser_AndDenyKeepsTheFileUnchanged()
    {
        _harness.Workspace.WriteFile("a.txt", "original");
        _user.WillApprove(ApprovalAnswer.Deny);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":"a.txt","content":"changed"}"""),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        var request = Assert.Single(_user.ApprovalRequests);
        Assert.Equal("write_file", request.ToolName);
        Assert.Equal(ToolRisk.Write, request.Risk);
        Assert.Contains("a.txt", request.Summary);
        Assert.Equal("original", _harness.Workspace.ReadFile("a.txt"));
        Assert.StartsWith("ERROR(DeniedByUser)", model.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task WriteTool_AllowRunsIt()
    {
        _user.WillApprove(ApprovalAnswer.Allow);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":"new.txt","content":"hi"}"""),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Equal("hi", _harness.Workspace.ReadFile("new.txt"));
    }

    [Fact]
    public async Task AllowAlways_StopsAskingForThatToolDuringTheRun()
    {
        _user.WillApprove(ApprovalAnswer.AllowAlways);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":"a.txt","content":"1"}"""),
            ScriptedChatModel.CallTool("write_file", """{"path":"b.txt","content":"2"}"""),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Single(_user.ApprovalRequests);
        Assert.Equal("1", _harness.Workspace.ReadFile("a.txt"));
        Assert.Equal("2", _harness.Workspace.ReadFile("b.txt"));
    }

    [Fact]
    public async Task DenyRule_RefusesWithoutAskingAndWithoutRunningTheTool()
    {
        var runCommand = new FakeTool("run_command", ToolRisk.Execute);
        _harness.Tools.Register(runCommand);
        _harness.Options.Approval.Rules.Add(new ApprovalRule { Tool = "run_command", Decision = ApprovalDecision.Deny });
        var model = new ScriptedChatModel(ScriptedChatModel.CallTool("run_command", """{"path":"ls"}"""), ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Empty(_user.ApprovalRequests);
        Assert.Equal(0, runCommand.InvocationCount);
        Assert.StartsWith("ERROR(Blocked)", model.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task AutoApprove_SkipsQuestionsButDenyRulesStillApply()
    {
        _harness.AutoApprove = true;
        var runCommand = new FakeTool("run_command", ToolRisk.Execute);
        _harness.Tools.Register(runCommand);
        _harness.Options.Approval.Rules.Add(new ApprovalRule { Tool = "run_command", Decision = ApprovalDecision.Deny });
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":"a.txt","content":"x"}"""),
            ScriptedChatModel.CallTool("run_command", """{"path":"ls"}"""),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Empty(_user.ApprovalRequests);
        Assert.Equal("x", _harness.Workspace.ReadFile("a.txt"));
        Assert.Equal(0, runCommand.InvocationCount);
    }

    [Fact]
    public async Task ApprovalDecisions_AreTraced()
    {
        _user.WillApprove(ApprovalAnswer.Deny);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":"a.txt","content":"x"}"""),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        var approval = Assert.Single(_harness.Trace.OfKind(TraceKinds.Approval));
        Assert.Equal("write_file", approval.Data["tool"]!.GetValue<string>());
        Assert.Equal("Deny", approval.Data["user_answer"]!.GetValue<string>());
    }

    [Fact]
    public async Task ApprovalIsAskedBeforeAnyFileIsChanged_ForCallsAfterADeniedOne()
    {
        _harness.Workspace.WriteFile("a.txt", "original");
        _user.WillApprove(ApprovalAnswer.Deny).WillApprove(ApprovalAnswer.Allow);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(
                ("write_file", """{"path":"a.txt","content":"first"}""", "c1"),
                ("write_file", """{"path":"b.txt","content":"second"}""", "c2")),
            ScriptedChatModel.Text("好"));

        await _harness.RunAsync(model);

        Assert.Equal("original", _harness.Workspace.ReadFile("a.txt"));
        Assert.Equal("second", _harness.Workspace.ReadFile("b.txt"));
        Assert.Equal(2, _user.ApprovalRequests.Count);
    }
}
