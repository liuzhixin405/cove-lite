namespace AgentDemo.Core.Memory;

/// <summary>Stores sessions and the state that belongs to them (chapter 8).</summary>
public interface ISessionService
{
    /// <summary>
    /// Creates an empty session. A <c>null</c> or empty <paramref name="sessionId"/> gets a generated id (a GUID without
    /// dashes). An id that already exists for this application and user throws <see cref="InvalidOperationException"/>;
    /// a blank <paramref name="appName"/> or <paramref name="userId"/> throws <see cref="ArgumentException"/>.
    /// </summary>
    Task<Session> CreateAsync(string appName, string userId, string? sessionId, CancellationToken cancellationToken);

    /// <summary>Returns the session, or <c>null</c> when there is none.</summary>
    Task<Session?> GetAsync(string appName, string userId, string sessionId, CancellationToken cancellationToken);

    /// <summary>All sessions of the user, most recently changed first.</summary>
    Task<IReadOnlyList<Session>> ListAsync(string appName, string userId, CancellationToken cancellationToken);

    /// <summary>
    /// Adds the event to the stored session and applies its <see cref="SessionEvent.StateDelta"/> to the session, user
    /// and application scopes (the <c>temp:</c> keys are not stored). Returns the session after the change.
    /// A session that does not exist throws <see cref="KeyNotFoundException"/>.
    /// </summary>
    Task<Session> AppendEventAsync(Session session, SessionEvent sessionEvent, CancellationToken cancellationToken);

    /// <summary>Deletes the session and its session-scope state; the user and application state stay.</summary>
    Task DeleteAsync(string appName, string userId, string sessionId, CancellationToken cancellationToken);

    /// <summary>The state of the session: its own scope plus the user scope and the application scope.</summary>
    Task<SessionState> GetStateAsync(Session session, CancellationToken cancellationToken);
}
