namespace AgentDemo.Core.Reflection;

/// <summary>Outcome of a <see cref="ReflectionLoop"/>.</summary>
/// <param name="FinalDraft">The approved draft, or the last one when none was approved.</param>
/// <param name="Approved">The critic approved <paramref name="FinalDraft"/>.</param>
/// <param name="Iterations">Number of produce–critique rounds that ran.</param>
/// <param name="OpenIssues">Issues of the last critique when not approved; empty when approved.</param>
/// <param name="History">Every critique, in order.</param>
public sealed record ReflectionResult(
    string FinalDraft,
    bool Approved,
    int Iterations,
    IReadOnlyList<string> OpenIssues,
    IReadOnlyList<CritiqueResult> History);

/// <summary>
/// Producer–critic reflection (chapter 4): the producer writes a draft, the critic judges it, and the producer
/// revises it with the critic's issues until the critic approves or the rounds run out.
/// </summary>
public sealed class ReflectionLoop
{
    private readonly IProducer _producer;
    private readonly ICritic _critic;
    private readonly int _maxIterations;

    /// <summary>Creates the loop.</summary>
    /// <param name="producer">Writes and revises drafts.</param>
    /// <param name="critic">Judges drafts.</param>
    /// <param name="maxIterations">Maximum produce–critique rounds (at least 1).</param>
    public ReflectionLoop(IProducer producer, ICritic critic, int maxIterations = 3)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(critic);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIterations, 1);
        _producer = producer;
        _critic = critic;
        _maxIterations = maxIterations;
    }

    /// <summary>Runs rounds until a draft is approved or <c>maxIterations</c> rounds have run.</summary>
    public async Task<ReflectionResult> RunAsync(string task, CancellationToken cancellationToken)
    {
        var history = new List<CritiqueResult>();
        string draft = string.Empty;

        for (int iteration = 1; iteration <= _maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string input = iteration == 1
                ? task
                : BuildRevisionInput(task, draft, history[^1].Issues);

            draft = await _producer.ProduceAsync(input, cancellationToken);
            var critique = await _critic.CritiqueAsync(task, draft, cancellationToken);
            history.Add(critique);

            if (critique.Approved)
            {
                return new ReflectionResult(draft, true, iteration, [], history);
            }
        }

        return new ReflectionResult(draft, false, _maxIterations, history[^1].Issues, history);
    }

    private static string BuildRevisionInput(string task, string previousDraft, IReadOnlyList<string> issues)
    {
        var lines = new List<string>
        {
            task,
            string.Empty,
            "上一版草稿：",
            previousDraft,
            string.Empty,
            "评审意见："
        };

        foreach (var issue in issues)
        {
            lines.Add($"- {issue}");
        }

        return string.Join("\n", lines);
    }
}
