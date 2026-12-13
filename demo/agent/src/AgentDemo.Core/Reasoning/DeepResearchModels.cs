namespace AgentDemo.Core.Reasoning;

/// <summary>One round of a research.</summary>
/// <param name="Queries">The queries searched in this round.</param>
/// <param name="HitIds">Ids of the chunks that were found (all queries, without repeats).</param>
/// <param name="Gaps">What the reflection found to be missing after this round (empty when enough).</param>
public sealed record ResearchRound(IReadOnlyList<string> Queries, IReadOnlyList<string> HitIds, IReadOnlyList<string> Gaps);

/// <summary>The result of a research.</summary>
/// <param name="Markdown">The report; every claim ends with the chunk it comes from, <c>[docs/refund.md#0]</c>.</param>
/// <param name="Citations">Ids of the chunks the report cites (only chunks that were really found), without repeats.</param>
/// <param name="UnresolvedGaps">Gaps still open when the rounds ran out.</param>
/// <param name="Rounds">What was done in each round.</param>
public sealed record ResearchReport(
    string Markdown,
    IReadOnlyList<string> Citations,
    IReadOnlyList<string> UnresolvedGaps,
    IReadOnlyList<ResearchRound> Rounds);
