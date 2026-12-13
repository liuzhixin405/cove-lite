using AgentDemo.Core.Runtime;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-16")]
[Trait("Card", "C-05")]
public class AC16_WatchdogRuntimeTests : IDisposable
{
    private readonly RuntimeHarness _harness = new();

    public AC16_WatchdogRuntimeTests()
    {
        _harness.Workspace.WriteFile("a.txt", "hello");
    }

    public void Dispose() => _harness.Dispose();

    private static Func<AgentDemo.Core.Llm.ChatRequest, AgentDemo.Core.Llm.ChatResponse> SameCall(int number) =>
        ScriptedChatModel.CallTool(
            "read_file",
            number % 2 == 0 ? """{"path":"a.txt","start_line":1}""" : """{"start_line":1,"path":"a.txt"}""");

    [Fact]
    public async Task SameCallSixTimes_IsWarnedFromTheThirdAndStoppedAtTheFifth()
    {
        var model = new ScriptedChatModel(Enumerable.Range(1, 6).Select(SameCall).ToArray());

        var result = await _harness.RunAsync(model);

        Assert.Equal(RunStatus.StoppedByWatchdog, result.Status);
        Assert.Equal("repeated_call", result.StopReason);
        Assert.Equal(5, result.Turns);
        Assert.Equal(5, model.Requests.Count);
        Assert.DoesNotContain(model.Requests[2].Messages, message => message.Content.Contains("你已重复同一调用"));
        Assert.Contains("你已重复同一调用 read_file 3 次", model.Requests[3].Messages[^1].Content);
        Assert.Contains(_harness.User.Notifications, notification => notification.Contains("连续 5 次重复同一调用"));
    }

    [Fact]
    public async Task DifferentFilesEveryTurn_NeverTriggerTheWatchdog()
    {
        for (var number = 0; number < 8; number++)
        {
            _harness.Workspace.WriteFile($"f{number}.txt", "x");
        }

        var replies = Enumerable.Range(0, 8)
            .Select(number => ScriptedChatModel.CallTool("read_file", $$"""{"path":"f{{number}}.txt"}"""))
            .Append(ScriptedChatModel.Text("完成"))
            .ToArray();

        var result = await _harness.RunAsync(new ScriptedChatModel(replies));

        Assert.Equal(RunStatus.Completed, result.Status);
    }

    [Fact]
    public async Task SixTurnsWithoutASuccessfulCall_StopWithNoProgress()
    {
        var replies = Enumerable.Range(0, 7)
            .Select(number => ScriptedChatModel.CallTool("read_file", $$"""{"path":"missing{{number}}.txt"}"""))
            .ToArray();

        var result = await _harness.RunAsync(new ScriptedChatModel(replies));

        Assert.Equal(RunStatus.StoppedByWatchdog, result.Status);
        Assert.Equal("no_progress", result.StopReason);
        Assert.Equal(6, result.Turns);
    }
}
