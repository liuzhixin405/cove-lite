namespace AgentDemo.Core.Reflection;

/// <summary>A critic's verdict on one draft.</summary>
/// <param name="Approved">The draft is good enough; never <c>true</c> while <paramref name="Issues"/> is not empty.</param>
/// <param name="Issues">Problems to fix, one per entry.</param>
/// <param name="Reasoning">The critic's explanation, or <c>null</c>.</param>
public sealed record CritiqueResult(bool Approved, IReadOnlyList<string> Issues, string? Reasoning);

/// <summary>The critic of the producer–critic pattern (chapter 4, reflection).</summary>
public interface ICritic
{
    /// <summary>Judges <paramref name="draft"/> against <paramref name="task"/>, the goal it must meet (chapter 11).</summary>
    Task<CritiqueResult> CritiqueAsync(string task, string draft, CancellationToken cancellationToken);
}
