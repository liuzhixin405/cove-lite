namespace AgentDemo.Core.Memory;

/// <summary>
/// Where the long-term memories of a user are stored: the namespace <c>[userId, "memories"]</c> (card L-28). The memory tools, the
/// extractor at the end of a chat, the recall before a run and the <c>memory</c> command all use it, so what one writes the others find.
/// </summary>
public static class UserMemoryNamespace
{
    /// <summary>The second part of the namespace.</summary>
    public const string MemoriesPart = "memories";

    /// <summary>The user id when none is known.</summary>
    public const string DefaultUserId = "local";

    /// <summary>The namespace of <paramref name="userId"/>; a blank id is <see cref="DefaultUserId"/>.</summary>
    public static IReadOnlyList<string> For(string? userId)
    {
        var effectiveUserId = string.IsNullOrWhiteSpace(userId) ? DefaultUserId : userId;
        return [effectiveUserId, MemoriesPart];
    }
}
