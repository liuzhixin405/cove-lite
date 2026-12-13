namespace AgentDemo.Core.Memory;

/// <summary>
/// The state of a session in three scopes (chapter 8, state): keys without a prefix belong to the session,
/// <c>user:</c> keys to the user (all their sessions), <c>app:</c> keys to the whole application, and <c>temp:</c> keys
/// live only inside this object. The object never changes: <see cref="ApplyDelta"/> returns a new one.
/// </summary>
public sealed class SessionState
{
    /// <summary>Prefix of keys that belong to the user.</summary>
    public const string UserPrefix = "user:";

    /// <summary>Prefix of keys that belong to the application.</summary>
    public const string AppPrefix = "app:";

    /// <summary>Prefix of keys that are never stored.</summary>
    public const string TempPrefix = "temp:";

    private readonly Dictionary<string, string> _sessionScope;
    private readonly Dictionary<string, string> _userScope;
    private readonly Dictionary<string, string> _appScope;
    private readonly Dictionary<string, string> _tempScope;

    /// <summary>
    /// Creates a state from the stored scopes. The keys of <paramref name="userScope"/> and <paramref name="appScope"/>
    /// have no prefix (<c>lang</c>, not <c>user:lang</c>). The dictionaries are copied.
    /// </summary>
    public SessionState(
        IReadOnlyDictionary<string, string> sessionScope,
        IReadOnlyDictionary<string, string> userScope,
        IReadOnlyDictionary<string, string> appScope)
        : this(Copy(sessionScope), Copy(userScope), Copy(appScope), new Dictionary<string, string>())
    {
    }

    private SessionState(
        Dictionary<string, string> sessionScope,
        Dictionary<string, string> userScope,
        Dictionary<string, string> appScope,
        Dictionary<string, string> tempScope)
    {
        _sessionScope = sessionScope;
        _userScope = userScope;
        _appScope = appScope;
        _tempScope = tempScope;
    }

    /// <summary>The session scope (never contains <c>temp:</c> keys), keys as written.</summary>
    public IReadOnlyDictionary<string, string> SessionScope => new Dictionary<string, string>(_sessionScope);

    /// <summary>The user scope, keys without the <c>user:</c> prefix.</summary>
    public IReadOnlyDictionary<string, string> UserScope => new Dictionary<string, string>(_userScope);

    /// <summary>The application scope, keys without the <c>app:</c> prefix.</summary>
    public IReadOnlyDictionary<string, string> AppScope => new Dictionary<string, string>(_appScope);

    /// <summary>
    /// The value of <paramref name="key"/>, looked up in the scope its prefix names (no prefix: the session scope);
    /// <c>null</c> when there is none.
    /// </summary>
    public string? Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var (scope, name) = ResolveScope(key);
        return scope switch
        {
            Scope.User => _userScope.GetValueOrDefault(name),
            Scope.App => _appScope.GetValueOrDefault(name),
            Scope.Temp => _tempScope.GetValueOrDefault(name),
            _ => _sessionScope.GetValueOrDefault(name),
        };
    }

    /// <summary>
    /// All values in one dictionary with the prefixes (<c>user:lang</c>, <c>app:version</c>, <c>temp:x</c>, and session
    /// keys as written). It is a copy: changing it does not change the state.
    /// </summary>
    public IReadOnlyDictionary<string, string> View()
    {
        var result = new Dictionary<string, string>();
        foreach (var pair in _sessionScope)
        {
            result[pair.Key] = pair.Value;
        }
        foreach (var pair in _userScope)
        {
            result[UserPrefix + pair.Key] = pair.Value;
        }
        foreach (var pair in _appScope)
        {
            result[AppPrefix + pair.Key] = pair.Value;
        }
        foreach (var pair in _tempScope)
        {
            result[TempPrefix + pair.Key] = pair.Value;
        }
        return result;
    }

    /// <summary>
    /// Returns a new state with the changes applied: each key goes to the scope of its prefix, a <c>null</c> value deletes
    /// the key. This state is not changed.
    /// </summary>
    public SessionState ApplyDelta(IReadOnlyDictionary<string, string?> delta)
    {
        ArgumentNullException.ThrowIfNull(delta);
        var newSession = new Dictionary<string, string>(_sessionScope);
        var newUser = new Dictionary<string, string>(_userScope);
        var newApp = new Dictionary<string, string>(_appScope);
        var newTemp = new Dictionary<string, string>(_tempScope);
        foreach (var pair in delta)
        {
            var (scope, name) = ResolveScope(pair.Key);
            if (name.Length == 0)
            {
                throw new ArgumentException("Key name cannot be empty.", nameof(delta));
            }
            var target = scope switch
            {
                Scope.User => newUser,
                Scope.App => newApp,
                Scope.Temp => newTemp,
                _ => newSession,
            };
            if (pair.Value is null)
            {
                target.Remove(name);
            }
            else
            {
                target[name] = pair.Value;
            }
        }
        return new SessionState(newSession, newUser, newApp, newTemp);
    }

    /// <summary>Returns a new state without the <c>temp:</c> values.</summary>
    public SessionState WithoutTemp()
    {
        return new SessionState(_sessionScope, _userScope, _appScope, new Dictionary<string, string>());
    }

    private enum Scope
    {
        Session,
        User,
        App,
        Temp
    }

    private static Dictionary<string, string> Copy(IReadOnlyDictionary<string, string> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new Dictionary<string, string>(source);
    }

    private static (Scope Scope, string Name) ResolveScope(string key)
    {
        if (key.StartsWith(UserPrefix, StringComparison.Ordinal))
        {
            return (Scope.User, key[UserPrefix.Length..]);
        }
        if (key.StartsWith(AppPrefix, StringComparison.Ordinal))
        {
            return (Scope.App, key[AppPrefix.Length..]);
        }
        if (key.StartsWith(TempPrefix, StringComparison.Ordinal))
        {
            return (Scope.Temp, key[TempPrefix.Length..]);
        }
        return (Scope.Session, key);
    }
}
