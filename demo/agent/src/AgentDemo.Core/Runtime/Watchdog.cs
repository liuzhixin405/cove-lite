namespace AgentDemo.Core.Runtime;

/// <summary>What the watchdog says after a turn.</summary>
public enum WatchdogVerdict
{
    /// <summary>Nothing suspicious.</summary>
    Continue,

    /// <summary>Send <see cref="WatchdogDecision.Message"/> to the model as a reminder.</summary>
    Warn,

    /// <summary>Stop the run.</summary>
    Stop
}

/// <summary>The watchdog's decision.</summary>
/// <param name="Verdict">Continue, warn or stop.</param>
/// <param name="Reason"><c>repeated_call</c> or <c>no_progress</c>; <c>null</c> for <see cref="WatchdogVerdict.Continue"/>.</param>
/// <param name="Message">Text for the model (warn) or the user (stop); <c>null</c> for <see cref="WatchdogVerdict.Continue"/>.</param>
public sealed record WatchdogDecision(WatchdogVerdict Verdict, string? Reason, string? Message);

/// <summary>
/// Detects loops and stalls (chapter 9 SICA supervisor, chapter 12): the same call over and over, or many turns
/// in which no tool call succeeded.
/// </summary>
/// <remarks>
/// Rules, applied after each turn that has at least one call:
/// <list type="number">
/// <item>Repeat count: walk the calls in order; a call equal (same tool name and canonical arguments) to the previous
/// observed call adds 1, any other call resets the count to 1. The count carries over between turns.</item>
/// <item>No-progress count: a turn where no call succeeded adds 1; a turn with at least one success resets it to 0.</item>
/// <item>Repeat count ≥ stopAfterRepeats → Stop, reason <c>repeated_call</c>, message <c>已停止：连续 &lt;n&gt; 次重复同一调用 &lt;tool&gt;</c>.</item>
/// <item>Otherwise no-progress count ≥ stopAfterTurnsWithoutProgress → Stop, reason <c>no_progress</c>,
/// message <c>已停止：连续 &lt;n&gt; 个回合没有成功的工具调用</c>.</item>
/// <item>Otherwise repeat count ≥ warnAfterRepeats → Warn, reason <c>repeated_call</c>,
/// message <c>你已重复同一调用 &lt;tool&gt; &lt;n&gt; 次，请换一种方法或结束任务。</c>.</item>
/// <item>Otherwise Continue with null reason and message.</item>
/// </list>
/// A turn without any call (a final answer) returns Continue and changes no count.
/// </remarks>
public sealed class Watchdog
{
    private readonly int _warnAfterRepeats;
    private readonly int _stopAfterRepeats;
    private readonly int _stopAfterTurnsWithoutProgress;
    private string? _lastToolName;
    private string? _lastCanonicalArguments;
    private int _repeatCount;
    private int _noProgressCount;

    /// <summary>Creates the watchdog with its thresholds.</summary>
    public Watchdog(int warnAfterRepeats = 3, int stopAfterRepeats = 5, int stopAfterTurnsWithoutProgress = 6)
    {
        _warnAfterRepeats = warnAfterRepeats;
        _stopAfterRepeats = stopAfterRepeats;
        _stopAfterTurnsWithoutProgress = stopAfterTurnsWithoutProgress;
    }

    /// <summary>Observes the calls of one turn and decides what to do.</summary>
    public WatchdogDecision ObserveTurn(IReadOnlyList<(string ToolName, string CanonicalArguments, bool Success)> calls)
    {
        if (calls.Count == 0)
        {
            return new WatchdogDecision(WatchdogVerdict.Continue, null, null);
        }

        foreach (var call in calls)
        {
            if (call.ToolName == _lastToolName && call.CanonicalArguments == _lastCanonicalArguments)
            {
                _repeatCount++;
            }
            else
            {
                _repeatCount = 1;
            }

            _lastToolName = call.ToolName;
            _lastCanonicalArguments = call.CanonicalArguments;
        }

        if (calls.Any(call => call.Success))
        {
            _noProgressCount = 0;
        }
        else
        {
            _noProgressCount++;
        }

        if (_repeatCount >= _stopAfterRepeats)
        {
            return new WatchdogDecision(WatchdogVerdict.Stop, "repeated_call", $"已停止：连续 {_repeatCount} 次重复同一调用 {_lastToolName}");
        }
        if (_noProgressCount >= _stopAfterTurnsWithoutProgress)
        {
            return new WatchdogDecision(WatchdogVerdict.Stop, "no_progress", $"已停止：连续 {_noProgressCount} 个回合没有成功的工具调用");
        }
        if (_repeatCount >= _warnAfterRepeats)
        {
            return new WatchdogDecision(WatchdogVerdict.Warn, "repeated_call", $"你已重复同一调用 {_lastToolName} {_repeatCount} 次，请换一种方法或结束任务。");
        }

        return new WatchdogDecision(WatchdogVerdict.Continue, null, null);
    }
}
