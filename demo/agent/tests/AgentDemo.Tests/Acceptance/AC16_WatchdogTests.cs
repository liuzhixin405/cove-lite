using AgentDemo.Core.Resilience;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-16")]
[Trait("Card", "L-14")]
public class AC16_WatchdogTests
{
    private static readonly (string, string, bool)[] ReadA = [("read_file", """{"path":"a.txt"}""", true)];

    private static (string, string, bool)[] Read(string path, bool success = true) =>
        [("read_file", $$"""{"path":"{{path}}"}""", success)];

    [Fact]
    public void SameCallEveryTurn_WarnsFromThirdAndStopsAtFifth()
    {
        var watchdog = new Watchdog();

        var verdicts = Enumerable.Range(0, 5).Select(_ => watchdog.ObserveTurn(ReadA)).ToList();

        Assert.Equal(
            [WatchdogVerdict.Continue, WatchdogVerdict.Continue, WatchdogVerdict.Warn, WatchdogVerdict.Warn, WatchdogVerdict.Stop],
            verdicts.Select(decision => decision.Verdict).ToList());
        Assert.Equal("你已重复同一调用 read_file 3 次，请换一种方法或结束任务。", verdicts[2].Message);
        Assert.Equal("repeated_call", verdicts[2].Reason);
        Assert.Equal("repeated_call", verdicts[4].Reason);
        Assert.Equal("已停止：连续 5 次重复同一调用 read_file", verdicts[4].Message);
        Assert.Null(verdicts[0].Reason);
        Assert.Null(verdicts[0].Message);
    }

    [Fact]
    public void DifferentFilesEachTurn_NeverTrigger()
    {
        var watchdog = new Watchdog();

        for (var turn = 0; turn < 10; turn++)
        {
            Assert.Equal(WatchdogVerdict.Continue, watchdog.ObserveTurn(Read($"file{turn}.txt")).Verdict);
        }
    }

    [Fact]
    public void RepeatsInsideOneTurn_CountToo()
    {
        var watchdog = new Watchdog();

        var decision = watchdog.ObserveTurn([.. ReadA, .. ReadA, .. ReadA]);

        Assert.Equal(WatchdogVerdict.Warn, decision.Verdict);
    }

    [Fact]
    public void DifferentCallInBetween_ResetsTheRepeatCount()
    {
        var watchdog = new Watchdog();
        watchdog.ObserveTurn(ReadA);
        watchdog.ObserveTurn(ReadA);
        watchdog.ObserveTurn(Read("b.txt"));

        Assert.Equal(WatchdogVerdict.Continue, watchdog.ObserveTurn(ReadA).Verdict);
        Assert.Equal(WatchdogVerdict.Continue, watchdog.ObserveTurn(ReadA).Verdict);
    }

    [Fact]
    public void SixTurnsWithoutSuccess_StopsWithNoProgress()
    {
        var watchdog = new Watchdog();

        var decisions = Enumerable.Range(0, 6).Select(turn => watchdog.ObserveTurn(Read($"missing{turn}.txt", success: false))).ToList();

        Assert.All(decisions.Take(5), decision => Assert.Equal(WatchdogVerdict.Continue, decision.Verdict));
        Assert.Equal(WatchdogVerdict.Stop, decisions[5].Verdict);
        Assert.Equal("no_progress", decisions[5].Reason);
        Assert.Equal("已停止：连续 6 个回合没有成功的工具调用", decisions[5].Message);
    }

    [Fact]
    public void OneSuccessfulCallInATurn_ResetsNoProgress()
    {
        var watchdog = new Watchdog();
        for (var turn = 0; turn < 5; turn++)
        {
            watchdog.ObserveTurn(Read($"missing{turn}.txt", success: false));
        }

        watchdog.ObserveTurn([("read_file", "{\"path\":\"x\"}", false), ("list_dir", "{}", true)]);

        Assert.Equal(WatchdogVerdict.Continue, watchdog.ObserveTurn(Read("missing9.txt", success: false)).Verdict);
    }

    [Fact]
    public void TurnWithoutCalls_DoesNotCount()
    {
        var watchdog = new Watchdog();
        watchdog.ObserveTurn(ReadA);
        watchdog.ObserveTurn(ReadA);

        Assert.Equal(WatchdogVerdict.Continue, watchdog.ObserveTurn([]).Verdict);
        Assert.Equal(WatchdogVerdict.Warn, watchdog.ObserveTurn(ReadA).Verdict);
    }

    [Fact]
    public void CustomThresholds_AreUsed()
    {
        var watchdog = new Watchdog(warnAfterRepeats: 2, stopAfterRepeats: 3, stopAfterTurnsWithoutProgress: 10);

        Assert.Equal(WatchdogVerdict.Continue, watchdog.ObserveTurn(ReadA).Verdict);
        Assert.Equal(WatchdogVerdict.Warn, watchdog.ObserveTurn(ReadA).Verdict);
        Assert.Equal(WatchdogVerdict.Stop, watchdog.ObserveTurn(ReadA).Verdict);
    }

    [Fact]
    public void Ledger_RemembersFailedCallsExactly()
    {
        var ledger = new FailedCallLedger();

        Assert.False(ledger.HasFailedBefore("read_file", """{"path":"missing.txt"}"""));
        Assert.Null(ledger.GetPreviousError("read_file", """{"path":"missing.txt"}"""));

        ledger.RecordFailure("read_file", """{"path":"missing.txt"}""", "not found");

        Assert.True(ledger.HasFailedBefore("read_file", """{"path":"missing.txt"}"""));
        Assert.Equal("not found", ledger.GetPreviousError("read_file", """{"path":"missing.txt"}"""));
        Assert.False(ledger.HasFailedBefore("read_file", """{"path":"Missing.txt"}"""));
        Assert.False(ledger.HasFailedBefore("list_dir", """{"path":"missing.txt"}"""));
    }

    [Fact]
    public void Ledger_LaterFailureReplacesTheError()
    {
        var ledger = new FailedCallLedger();
        ledger.RecordFailure("t", "{}", "first");
        ledger.RecordFailure("t", "{}", "second");

        Assert.Equal("second", ledger.GetPreviousError("t", "{}"));
    }
}
