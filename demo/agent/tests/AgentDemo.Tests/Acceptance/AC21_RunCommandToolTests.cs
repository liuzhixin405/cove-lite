using AgentDemo.Core.Configuration;
using AgentDemo.Core.Goals;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

internal sealed class RecordingCommandRunner : ICommandRunner
{
    private readonly Func<CommandResult> _result;

    public RecordingCommandRunner(Func<CommandResult>? result = null)
    {
        _result = result ?? (() => new CommandResult(0, "ok", "", false));
    }

    public List<(IReadOnlyList<string> Argv, string WorkingDirectory, TimeSpan Timeout)> Calls { get; } = [];

    public Task<CommandResult> RunAsync(IReadOnlyList<string> argv, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls.Add((argv, workingDirectory, timeout));
        return Task.FromResult(_result());
    }
}

[Trait("AC", "AC-21")]
[Trait("Card", "C-15")]
public class AC21_RunCommandToolTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private static SafetyOptions Options(params string[] allowed) =>
        new() { AllowedCommands = allowed.Length == 0 ? ["dotnet", "git"] : allowed.ToList(), CommandTimeoutSeconds = 120 };

    private RunCommandTool Create(RecordingCommandRunner runner, SafetyOptions? options = null)
    {
        options ??= Options();
        return new RunCommandTool(new CommandPolicy(options), runner, options);
    }

    private Task<ToolResult> Invoke(RunCommandTool tool, string json) =>
        tool.InvokeAsync(ToolArguments.Parse(json), TestToolContext.Create(_workspace), CancellationToken.None);

    [Fact]
    public async Task AllowedCommand_RunsInTheWorkspaceRoot_WithTheDefaultTimeout()
    {
        var runner = new RecordingCommandRunner(() => new CommandResult(0, "8.0.100\n", "", false));

        var result = await Invoke(Create(runner), """{"argv":["dotnet","--version"]}""");

        Assert.True(result.Success);
        Assert.Equal("8.0.100\n", result.Output);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(new[] { "dotnet", "--version" }, call.Argv.ToArray());
        Assert.Equal(_workspace.Root, call.WorkingDirectory);
        Assert.Equal(TimeSpan.FromSeconds(120), call.Timeout);
    }

    [Theory]
    [InlineData(30, 30)]
    [InlineData(500, 120)]
    public async Task TheRequestedTimeout_IsUsed_ButNeverAboveTheConfiguredOne(int requested, int expected)
    {
        var runner = new RecordingCommandRunner();

        await Invoke(Create(runner), $$"""{"argv":["dotnet","--version"],"timeout_seconds":{{requested}}}""");

        Assert.Equal(TimeSpan.FromSeconds(expected), runner.Calls.Single().Timeout);
    }

    [Theory]
    [InlineData("""{"argv":["dotnet","--version"],"timeout_seconds":0}""")]
    [InlineData("""{"argv":[]}""")]
    [InlineData("""{"argv":"dotnet --version"}""")]
    [InlineData("""{"argv":["dotnet",3]}""")]
    [InlineData("{}")]
    public async Task BadArguments_AreInvalid_AndNothingRuns(string json)
    {
        var runner = new RecordingCommandRunner();

        var result = await Invoke(Create(runner), json);

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("""{"argv":["powershell","-c","ls"]}""")]
    [InlineData("""{"argv":["cmd","/c","dir"]}""")]
    [InlineData("""{"argv":["dotnet","test;rm"]}""")]
    [InlineData("""{"argv":["curl","http://example.com"]}""")]
    public async Task APolicyViolation_IsPermissionDenied_AndNothingRuns(string json)
    {
        var runner = new RecordingCommandRunner();

        var result = await Invoke(Create(runner), json);

        Assert.Equal(ToolErrorKind.PermissionDenied, result.ErrorKind);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task ANonZeroExitCode_IsFailed_WithTheCodeAndTheOutput()
    {
        var runner = new RecordingCommandRunner(() => new CommandResult(2, "some output", "boom", false));

        var result = await Invoke(Create(runner), """{"argv":["dotnet","build"]}""");

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.Failed, result.ErrorKind);
        Assert.Contains("退出码 2", result.Error);
        Assert.Contains("some output", result.Error);
        Assert.Contains("boom", result.Error);
    }

    [Fact]
    public async Task StandardError_FollowsStandardOutput_AfterAMarkerLine()
    {
        var runner = new RecordingCommandRunner(() => new CommandResult(0, "out", "warn", false));

        var result = await Invoke(Create(runner), """{"argv":["git","status"]}""");

        Assert.Equal("out\n[stderr]\nwarn", result.Output);
    }

    [Fact]
    public async Task ATimeout_IsTransient_AndSaysTimeout()
    {
        var runner = new RecordingCommandRunner(() => new CommandResult(-1, "partial", "", true));

        var result = await Invoke(Create(runner), """{"argv":["dotnet","test"],"timeout_seconds":5}""");

        Assert.Equal(ToolErrorKind.Transient, result.ErrorKind);
        Assert.Contains("timeout", result.Error);
        Assert.Contains("5 秒", result.Error);
        Assert.Contains("partial", result.Error);
    }

    [Fact]
    public async Task ACommandThatCannotStart_IsFailed_WithTheReason()
    {
        var runner = new FailingRunner();

        var tool = new RunCommandTool(new CommandPolicy(Options()), runner, Options());
        var result = await Invoke(tool, """{"argv":["dotnet","--version"]}""");

        Assert.Equal(ToolErrorKind.Failed, result.ErrorKind);
        Assert.Contains("无法启动", result.Error);
    }

    private sealed class FailingRunner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(IReadOnlyList<string> argv, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("无法启动 dotnet：找不到文件");
    }

    [Fact]
    public void TheTool_IsAnExecuteTool_NamedRunCommand()
    {
        var tool = Create(new RecordingCommandRunner());

        Assert.Equal(("run_command", ToolRisk.Execute), (tool.Name, tool.Risk));
    }

    [Fact]
    public async Task ARealCommandThatRunsTooLong_IsStoppedAfterAboutOneSecond()
    {
        var options = Options("ping");
        var tool = new RunCommandTool(new CommandPolicy(options), new ProcessCommandRunner(), options);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await Invoke(tool, """{"argv":["ping","-n","10","127.0.0.1"],"timeout_seconds":1}""");

        watch.Stop();
        Assert.Equal(ToolErrorKind.Transient, result.ErrorKind);
        Assert.Contains("timeout", result.Error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), $"took {watch.Elapsed}");
    }

    [Fact]
    public void NullArguments_Throw()
    {
        var options = Options();

        Assert.Throws<ArgumentNullException>(() => new RunCommandTool(null!, new RecordingCommandRunner(), options));
        Assert.Throws<ArgumentNullException>(() => new RunCommandTool(new CommandPolicy(options), null!, options));
        Assert.Throws<ArgumentNullException>(() => new RunCommandTool(new CommandPolicy(options), new RecordingCommandRunner(), null!));
    }
}

[Trait("AC", "AC-21")]
[Trait("Card", "C-15")]
public class AC21_RunCommandApprovalTests : IDisposable
{
    private readonly RuntimeHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task TheUserIsAsked_BeforeEveryCommand_AndADenialStopsIt()
    {
        var runner = new RecordingCommandRunner();
        var options = new SafetyOptions();
        _harness.Tools.Register(new RunCommandTool(new CommandPolicy(options), runner, options));
        _harness.User.WillApprove(ApprovalAnswer.Deny);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("run_command", """{"argv":["dotnet","--version"]}"""),
            ScriptedChatModel.Text("没有执行"));

        await _harness.RunAsync(model);

        Assert.Single(_harness.User.ApprovalRequests);
        Assert.Empty(runner.Calls);
        Assert.Contains("DeniedByUser", model.Requests[1].Messages.Last().Content);
    }

    [Fact]
    public async Task AnApprovedCommand_Runs()
    {
        var runner = new RecordingCommandRunner(() => new CommandResult(0, "8.0.100", "", false));
        var options = new SafetyOptions();
        _harness.Tools.Register(new RunCommandTool(new CommandPolicy(options), runner, options));
        _harness.User.WillApprove(ApprovalAnswer.Allow);
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("run_command", """{"argv":["dotnet","--version"]}"""),
            ScriptedChatModel.Text("版本是 8.0.100"));

        var result = await _harness.RunAsync(model);

        Assert.Single(runner.Calls);
        Assert.Equal("版本是 8.0.100", result.FinalAnswer);
    }

    [Fact]
    public async Task ADenyRuleInTheConfiguration_RefusesWithoutAsking()
    {
        var runner = new RecordingCommandRunner();
        var options = new SafetyOptions();
        _harness.Tools.Register(new RunCommandTool(new CommandPolicy(options), runner, options));
        _harness.Options.Approval.Rules.Add(new() { Tool = "run_command", Decision = AgentDemo.Core.Safety.ApprovalDecision.Deny });
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("run_command", """{"argv":["dotnet","--version"]}"""),
            ScriptedChatModel.Text("拒绝了"));

        await _harness.RunAsync(model);

        Assert.Empty(_harness.User.ApprovalRequests);
        Assert.Empty(runner.Calls);
    }
}
