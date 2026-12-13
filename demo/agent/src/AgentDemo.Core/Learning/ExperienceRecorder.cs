using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Learning;

/// <summary>Turns a finished run into an <see cref="Experience"/> and stores it (chapter 9, learning).</summary>
public sealed class ExperienceRecorder
{
    /// <summary>The longest summary kept, in characters.</summary>
    public const int MaximumSummaryLength = 300;

    private readonly ExperienceStore _store;
    private readonly TimeProvider _time;

    /// <summary>Creates the recorder.</summary>
    public ExperienceRecorder(ExperienceStore store, TimeProvider time)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>
    /// Stores the experience of a run and returns it. <c>Id</c> is the run id; <c>Success</c> is <c>Status == Completed</c>; <c>ToolsUsed</c> are the distinct tool names
    /// of the trajectory in the order of first use; <c>Summary</c> is the final answer, whitespace squeezed, cut at <see cref="MaximumSummaryLength"/>
    /// characters (a failed run: <c>（&lt;status&gt;）&lt;reason&gt;</c>); <c>Lesson</c> is <c>null</c> for a success and <c>运行以 &lt;status&gt; 结束：&lt;reason&gt;</c> otherwise;
    /// <c>Feedback</c> is 0.
    /// </summary>
    public async Task<Experience> RecordAsync(string task, RunResult result, CancellationToken cancellationToken)
    {
        var success = result.Status == RunStatus.Completed;
        var experience = new Experience(
            result.RunId,
            task,
            success,
            result.Trajectory.Select(call => call.Name).Distinct(StringComparer.Ordinal).ToList(),
            Shorten(success ? result.FinalAnswer : $"（{result.Status}）{result.StopReason}"),
            success ? null : $"运行以 {result.Status} 结束：{result.StopReason}",
            0,
            _time.GetUtcNow());
        await _store.RecordAsync(experience, cancellationToken);
        return experience;
    }

    private static string Shorten(string text)
    {
        var squeezed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return squeezed.Length <= MaximumSummaryLength ? squeezed : squeezed[..MaximumSummaryLength];
    }
}
