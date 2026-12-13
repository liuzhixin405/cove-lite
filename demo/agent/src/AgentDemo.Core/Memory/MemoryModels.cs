namespace AgentDemo.Core.Memory;

/// <summary>The kind of a long-term memory (chapter 8).</summary>
public enum MemoryKind
{
    /// <summary>A fact or preference, for example "the user likes Sichuan food".</summary>
    Semantic,

    /// <summary>Something that happened, for example "last time the build failed because of X".</summary>
    Episodic,

    /// <summary>A rule for how to act. Saving one needs the user's approval, because it changes the agent's behaviour.</summary>
    Procedural
}

/// <summary>An earlier value of a memory.</summary>
/// <param name="Value">The value before it was replaced.</param>
/// <param name="At">When that value was stored (the <see cref="MemoryRecord.UpdatedAt"/> it had).</param>
public sealed record MemoryRevision(string Value, DateTimeOffset At);

/// <summary>One long-term memory: a value under a key inside a namespace.</summary>
public sealed record MemoryRecord
{
    /// <summary>Path of the memory, for example <c>["u1","preferences"]</c>; compared segment by segment.</summary>
    public required IReadOnlyList<string> Namespace { get; init; }

    /// <summary>Key inside the namespace.</summary>
    public required string Key { get; init; }

    /// <summary>The current value.</summary>
    public required string Value { get; init; }

    /// <summary>The kind of memory.</summary>
    public required MemoryKind Kind { get; init; }

    /// <summary>When the memory was first stored.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the value was last changed.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Earlier values, oldest first; at most <see cref="MaxHistory"/> (the oldest are dropped).</summary>
    public IReadOnlyList<MemoryRevision> History { get; init; } = [];

    /// <summary>Largest number of entries kept in <see cref="History"/>.</summary>
    public const int MaxHistory = 10;
}

/// <summary>A memory found by a search.</summary>
/// <param name="Record">The memory.</param>
/// <param name="Score">Share of the query tokens that appear in the memory, above 0 and at most 1.</param>
public sealed record MemorySearchHit(MemoryRecord Record, double Score);
