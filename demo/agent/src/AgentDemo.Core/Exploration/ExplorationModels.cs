namespace AgentDemo.Core.Exploration;

/// <summary>Where an idea stands (chapter 21).</summary>
public enum IdeaStatus
{
    /// <summary>Takes part in the ranking.</summary>
    Active,

    /// <summary>Was too much like another idea; <see cref="Idea.MergedInto"/> names that idea.</summary>
    Merged,

    /// <summary>No reviewer could give a valid review; the idea is not ranked.</summary>
    ReviewFailed,

    /// <summary>The scientist in the loop chose not to keep it.</summary>
    Dropped
}

/// <summary>One review of one idea by one reviewer role.</summary>
/// <param name="Reviewer">Name of the reviewer role.</param>
/// <param name="Novelty">1 to 10.</param>
/// <param name="Correctness">1 to 10.</param>
/// <param name="Quality">1 to 10.</param>
/// <param name="Summary">The reviewer's reasoning.</param>
public sealed record IdeaReview(string Reviewer, int Novelty, int Correctness, int Quality, string Summary);

/// <summary>A candidate idea of the exploration (chapter 21). The workflow changes the idea while it runs.</summary>
public sealed class Idea
{
    /// <summary>The rating every new idea starts with.</summary>
    public const double InitialRating = 1200;

    /// <summary>Identity: <c>IDEA-001</c>, <c>IDEA-002</c> ... in the order the ideas were generated.</summary>
    public required string Id { get; init; }

    /// <summary>The idea in words.</summary>
    public required string Text { get; init; }

    /// <summary>The round (starting at 1) that generated it.</summary>
    public int Round { get; init; }

    /// <summary>The Elo rating.</summary>
    public double Rating { get; set; } = InitialRating;

    /// <summary>The reviews it got.</summary>
    public List<IdeaReview> Reviews { get; set; } = [];

    /// <summary>Where the idea stands.</summary>
    public IdeaStatus Status { get; set; } = IdeaStatus.Active;

    /// <summary>The idea this one was merged into (only when <see cref="Status"/> is <see cref="IdeaStatus.Merged"/>).</summary>
    public string? MergedInto { get; set; }
}

/// <summary>The outcome of an exploration.</summary>
/// <param name="Success">Whether the exploration ran to its end.</param>
/// <param name="Error">Why it did not; <c>null</c> on success.</param>
/// <param name="Ranked">The active ideas, best first (empty on failure).</param>
/// <param name="MetaReview">The summary of strengths, problems and next steps over all ideas (empty on failure).</param>
public sealed record ExplorationResult(bool Success, string? Error, IReadOnlyList<Idea> Ranked, string MetaReview)
{
    /// <summary>A failed exploration.</summary>
    public static ExplorationResult Fail(string error) => new(false, error, [], "");
}
