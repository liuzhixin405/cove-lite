namespace AgentDemo.Core.Memory;

/// <summary>One thing that happened in a session: a message, a tool result or a state change.</summary>
public sealed record SessionEvent
{
    /// <summary>Unique id within the session.</summary>
    public required string Id { get; init; }

    /// <summary>Who produced the event, for example <c>user</c>, <c>assistant</c> or a tool name.</summary>
    public required string Author { get; init; }

    /// <summary>When the event happened.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>The text of the event.</summary>
    public required string Content { get; init; }

    /// <summary>
    /// State changes this event makes: key to new value, <c>null</c> deletes the key. Keys may start with
    /// <c>user:</c>, <c>app:</c> or <c>temp:</c> (see <see cref="SessionState"/>). State changes only happen this way.
    /// </summary>
    public IReadOnlyDictionary<string, string?> StateDelta { get; init; } = new Dictionary<string, string?>();
}

/// <summary>A conversation between one user and the agent (chapter 8, session).</summary>
public sealed record Session
{
    /// <summary>Unique id within the application and user.</summary>
    public required string Id { get; init; }

    /// <summary>Name of the application the session belongs to.</summary>
    public required string AppName { get; init; }

    /// <summary>The user the session belongs to.</summary>
    public required string UserId { get; init; }

    /// <summary>The events so far, oldest first.</summary>
    public IReadOnlyList<SessionEvent> Events { get; init; } = [];

    /// <summary>When the session was last changed.</summary>
    public required DateTimeOffset LastUpdateTime { get; init; }
}
