namespace AgentDemo.Core.Agents;

/// <summary>
/// Thread-safe string key/value state that agents share during one run
/// (the equivalent of ADK's <c>session.state</c> with <c>output_key</c>).
/// </summary>
public sealed class SharedState
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _values = new();

    /// <summary>Returns the value for <paramref name="key"/>, or <c>null</c> when it is not set.</summary>
    public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

    /// <summary>Sets <paramref name="key"/> to <paramref name="value"/>, replacing any previous value.</summary>
    public void Set(string key, string value) => _values[key] = value;

    /// <summary>Removes <paramref name="key"/>. Returns <c>true</c> when it existed.</summary>
    public bool Remove(string key) => _values.TryRemove(key, out _);

    /// <summary>Returns a copy of all entries at this moment.</summary>
    public IReadOnlyDictionary<string, string> Snapshot() => new Dictionary<string, string>(_values);
}
