namespace AgentDemo.Core.Memory;

/// <summary>
/// Keeps sessions and their state in memory. All changes run one at a time under one lock, because sessions of
/// the same user (and all sessions of the application) share the user and application scopes.
/// </summary>
public sealed class InMemorySessionService : ISessionService
{
    private readonly object _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<(string App, string User, string Id), StoredSession> _sessions = new();
    private readonly Dictionary<(string App, string User), Dictionary<string, string>> _userScopes = new();
    private readonly Dictionary<string, Dictionary<string, string>> _appScopes = new();

    private sealed class StoredSession
    {
        public required Session Session { get; set; }
        public required Dictionary<string, string> SessionScope { get; set; }
    }

    /// <summary>Creates the service; <paramref name="timeProvider"/> gives <see cref="Session.LastUpdateTime"/>.</summary>
    public InMemorySessionService(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public Task<Session> CreateAsync(string appName, string userId, string? sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appName);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var id = string.IsNullOrEmpty(sessionId) ? Guid.NewGuid().ToString("N") : sessionId;
            var key = (appName, userId, id);
            if (_sessions.ContainsKey(key))
            {
                throw new InvalidOperationException($"Session '{id}' already exists.");
            }
            var session = new Session
            {
                Id = id,
                AppName = appName,
                UserId = userId,
                Events = [],
                LastUpdateTime = _timeProvider.GetUtcNow(),
            };
            _sessions[key] = new StoredSession { Session = session, SessionScope = new Dictionary<string, string>() };
            return Task.FromResult(session);
        }
    }

    /// <inheritdoc />
    public Task<Session?> GetAsync(string appName, string userId, string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(_sessions.GetValueOrDefault((appName, userId, sessionId))?.Session);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<Session>> ListAsync(string appName, string userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var result = _sessions.Values
                .Where(stored => stored.Session.AppName == appName && stored.Session.UserId == userId)
                .OrderByDescending(stored => stored.Session.LastUpdateTime)
                .Select(stored => stored.Session)
                .ToList();
            return Task.FromResult<IReadOnlyList<Session>>(result);
        }
    }

    /// <inheritdoc />
    public Task<Session> AppendEventAsync(Session session, SessionEvent sessionEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sessionEvent);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var key = (session.AppName, session.UserId, session.Id);
            if (!_sessions.TryGetValue(key, out var stored))
            {
                throw new KeyNotFoundException($"Session '{session.Id}' not found.");
            }
            var state = BuildState(stored, key);
            var newState = state.ApplyDelta(sessionEvent.StateDelta);
            stored.SessionScope = new Dictionary<string, string>(newState.SessionScope);
            _userScopes[(key.AppName, key.UserId)] = new Dictionary<string, string>(newState.UserScope);
            _appScopes[key.AppName] = new Dictionary<string, string>(newState.AppScope);
            var events = stored.Session.Events.Append(sessionEvent).ToArray();
            var updated = stored.Session with { Events = events, LastUpdateTime = _timeProvider.GetUtcNow() };
            stored.Session = updated;
            return Task.FromResult(updated);
        }
    }

    /// <inheritdoc />
    public Task DeleteAsync(string appName, string userId, string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _sessions.Remove((appName, userId, sessionId));
            return Task.CompletedTask;
        }
    }

    /// <inheritdoc />
    public Task<SessionState> GetStateAsync(Session session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var key = (session.AppName, session.UserId, session.Id);
            if (!_sessions.TryGetValue(key, out var stored))
            {
                throw new KeyNotFoundException($"Session '{session.Id}' not found.");
            }
            var state = BuildState(stored, key);
            return Task.FromResult(state);
        }
    }

    private SessionState BuildState(StoredSession stored, (string App, string User, string Id) key)
    {
        var userScope = _userScopes.GetValueOrDefault((key.App, key.User)) ?? new Dictionary<string, string>();
        var appScope = _appScopes.GetValueOrDefault(key.App) ?? new Dictionary<string, string>();
        return new SessionState(stored.SessionScope, userScope, appScope);
    }
}
