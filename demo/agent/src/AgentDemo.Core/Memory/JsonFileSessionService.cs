using System.Text.Json;

namespace AgentDemo.Core.Memory;

/// <summary>
/// Keeps sessions and their state in JSON files under a data directory (<c>.agent</c> of the workspace):
/// <c>sessions/&lt;appName&gt;/&lt;userId&gt;/&lt;sessionId&gt;.json</c> for a session and its session-scope state,
/// <c>state/users/&lt;appName&gt;/&lt;userId&gt;.json</c> for the user scope and <c>state/app/&lt;appName&gt;.json</c> for the
/// application scope. Every file is written to <c>&lt;file&gt;.tmp</c> first and then moved over the real file, so a crash
/// never leaves half a file. The contract is the one of <see cref="ISessionService"/>, and the data survives a new instance.
/// All operations run one at a time (an asynchronous lock, so a waiting caller does not block a thread), because sessions of the
/// same user and application share the state files.
/// </summary>
public sealed class JsonFileSessionService : ISessionService
{
    private readonly string _dataDirectory;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public JsonFileSessionService(string dataDirectory, TimeProvider timeProvider)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            throw new ArgumentException("Data directory cannot be blank.", nameof(dataDirectory));
        }

        _dataDirectory = dataDirectory;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <inheritdoc />
    public async Task<Session> CreateAsync(string appName, string userId, string? sessionId, CancellationToken cancellationToken)
    {
        ValidateSegment(appName, nameof(appName));
        ValidateSegment(userId, nameof(userId));
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var id = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N") : sessionId;
            ValidateSegment(id, nameof(sessionId));
            var path = SessionPath(appName, userId, id);
            if (File.Exists(path))
            {
                throw new InvalidOperationException($"Session '{id}' already exists.");
            }

            var sessionFile = new SessionFile { Id = id, AppName = appName, UserId = userId, LastUpdateTime = _timeProvider.GetUtcNow() };
            await WriteJsonAsync(path, sessionFile, cancellationToken);
            return ToSession(sessionFile);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<Session?> GetAsync(string appName, string userId, string sessionId, CancellationToken cancellationToken)
    {
        ValidateSegment(appName, nameof(appName));
        ValidateSegment(userId, nameof(userId));
        ValidateSegment(sessionId, nameof(sessionId));
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var path = SessionPath(appName, userId, sessionId);
            if (!File.Exists(path))
            {
                return null;
            }

            return ToSession(await ReadSessionFileAsync(path, cancellationToken));
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Session>> ListAsync(string appName, string userId, CancellationToken cancellationToken)
    {
        ValidateSegment(appName, nameof(appName));
        ValidateSegment(userId, nameof(userId));
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.Combine(_dataDirectory, "sessions", appName, userId);
            if (!Directory.Exists(directory))
            {
                return [];
            }

            var sessions = new List<Session>();
            foreach (var file in Directory.GetFiles(directory, "*.json"))
            {
                sessions.Add(ToSession(await ReadSessionFileAsync(file, cancellationToken)));
            }

            sessions.Sort((first, second) => second.LastUpdateTime.CompareTo(first.LastUpdateTime));
            return sessions;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<Session> AppendEventAsync(Session session, SessionEvent sessionEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sessionEvent);
        ValidateSegment(session.AppName, nameof(session.AppName));
        ValidateSegment(session.UserId, nameof(session.UserId));
        ValidateSegment(session.Id, nameof(session.Id));
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var path = SessionPath(session.AppName, session.UserId, session.Id);
            if (!File.Exists(path))
            {
                throw new KeyNotFoundException($"Session '{session.Id}' not found.");
            }

            var sessionFile = await ReadSessionFileAsync(path, cancellationToken);
            sessionFile.Events.Add(new StoredEvent
            {
                Id = sessionEvent.Id,
                Author = sessionEvent.Author,
                Timestamp = sessionEvent.Timestamp,
                Content = sessionEvent.Content,
                StateDelta = new Dictionary<string, string?>(sessionEvent.StateDelta)
            });
            sessionFile.LastUpdateTime = _timeProvider.GetUtcNow();

            var userPath = UserStatePath(session.AppName, session.UserId);
            var appPath = AppStatePath(session.AppName);
            var userScope = await ReadJsonAsync<Dictionary<string, string>>(userPath, cancellationToken) ?? [];
            var appScope = await ReadJsonAsync<Dictionary<string, string>>(appPath, cancellationToken) ?? [];
            var state = new SessionState(sessionFile.State, userScope, appScope).ApplyDelta(sessionEvent.StateDelta);
            sessionFile.State = new Dictionary<string, string>(state.SessionScope);

            await WriteJsonAsync(userPath, state.UserScope, cancellationToken);
            await WriteJsonAsync(appPath, state.AppScope, cancellationToken);
            await WriteJsonAsync(path, sessionFile, cancellationToken);
            return ToSession(sessionFile);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string appName, string userId, string sessionId, CancellationToken cancellationToken)
    {
        ValidateSegment(appName, nameof(appName));
        ValidateSegment(userId, nameof(userId));
        ValidateSegment(sessionId, nameof(sessionId));
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var path = SessionPath(appName, userId, sessionId);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<SessionState> GetStateAsync(Session session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ValidateSegment(session.AppName, nameof(session.AppName));
        ValidateSegment(session.UserId, nameof(session.UserId));
        ValidateSegment(session.Id, nameof(session.Id));
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var path = SessionPath(session.AppName, session.UserId, session.Id);
            var sessionFile = await ReadJsonAsync<SessionFile>(path, cancellationToken);
            var sessionScope = sessionFile?.State ?? [];
            var userScope = await ReadJsonAsync<Dictionary<string, string>>(UserStatePath(session.AppName, session.UserId), cancellationToken) ?? [];
            var appScope = await ReadJsonAsync<Dictionary<string, string>>(AppStatePath(session.AppName), cancellationToken) ?? [];
            return new SessionState(sessionScope, userScope, appScope);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Checks that a name can be used as one part of a file path (no separators, no <c>.</c> or <c>..</c>).</summary>
    private static void ValidateSegment(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{parameterName} cannot be blank.", parameterName);
        }

        if (value == "." || value == "..")
        {
            throw new ArgumentException($"{parameterName} cannot be '.' or '..'.", parameterName);
        }

        if (value.Contains('/') || value.Contains('\\') || value.Contains(':'))
        {
            throw new ArgumentException($"{parameterName} cannot contain '/', '\\', or ':'.", parameterName);
        }

        if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"{parameterName} contains invalid file name characters.", parameterName);
        }
    }

    /// <summary>The content of a session file (the property names are the JSON names).</summary>
    private sealed class SessionFile
    {
        public string Id { get; set; } = "";
        public string AppName { get; set; } = "";
        public string UserId { get; set; } = "";
        public DateTimeOffset LastUpdateTime { get; set; }
        public List<StoredEvent> Events { get; set; } = [];
        public Dictionary<string, string> State { get; set; } = [];
    }

    /// <summary>One event in a session file.</summary>
    private sealed class StoredEvent
    {
        public string Id { get; set; } = "";
        public string Author { get; set; } = "";
        public DateTimeOffset Timestamp { get; set; }
        public string Content { get; set; } = "";
        public Dictionary<string, string?> StateDelta { get; set; } = [];
    }

    private string SessionPath(string appName, string userId, string sessionId) =>
        Path.Combine(_dataDirectory, "sessions", appName, userId, sessionId + ".json");

    private string UserStatePath(string appName, string userId) =>
        Path.Combine(_dataDirectory, "state", "users", appName, userId + ".json");

    private string AppStatePath(string appName) =>
        Path.Combine(_dataDirectory, "state", "app", appName + ".json");

    /// <summary>Writes <paramref name="value"/> to <c>&lt;path&gt;.tmp</c> and moves it over <paramref name="path"/>.</summary>
    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = path + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(value), cancellationToken);
        File.Move(temporaryPath, path, overwrite: true);
    }

    /// <summary>The value of a JSON file; <c>default</c> when the file does not exist. A file that is not valid JSON is damaged.</summary>
    private static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        var json = await File.ReadAllTextAsync(path, cancellationToken);
        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"会话文件损坏：{path}：{exception.Message}", exception);
        }
    }

    /// <summary>Reads a session file that must exist; a file that holds <c>null</c> is damaged.</summary>
    private static async Task<SessionFile> ReadSessionFileAsync(string path, CancellationToken cancellationToken) =>
        await ReadJsonAsync<SessionFile>(path, cancellationToken) ?? throw new InvalidDataException($"会话文件损坏：{path}：内容为空");

    private static Session ToSession(SessionFile sessionFile)
    {
        var events = sessionFile.Events.Select(storedEvent => new SessionEvent
        {
            Id = storedEvent.Id,
            Author = storedEvent.Author,
            Timestamp = storedEvent.Timestamp,
            Content = storedEvent.Content,
            StateDelta = storedEvent.StateDelta
        }).ToList();
        return new Session
        {
            Id = sessionFile.Id,
            AppName = sessionFile.AppName,
            UserId = sessionFile.UserId,
            LastUpdateTime = sessionFile.LastUpdateTime,
            Events = events
        };
    }
}
