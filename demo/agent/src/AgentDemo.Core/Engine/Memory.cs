namespace AgentDemo.Core.Engine;

/// <summary>
/// Implements the Memory pattern: store and retrieve context across steps and sessions.
/// </summary>
public class AgentMemory
{
    private readonly List<MemoryEntry> _entries = new();
    private readonly int _maxEntries;

    public AgentMemory(int maxEntries = 100)
    {
        _maxEntries = maxEntries;
    }

    public void Store(string key, string value, string? category = null)
    {
        _entries.Add(new MemoryEntry
        {
            Key = key,
            Value = value,
            Category = category ?? "general",
            Timestamp = DateTime.UtcNow
        });

        // Evict oldest if over capacity
        while (_entries.Count > _maxEntries)
            _entries.RemoveAt(0);
    }

    public string? Retrieve(string key)
    {
        return _entries.LastOrDefault(e => e.Key == key)?.Value;
    }

    public IEnumerable<string> RetrieveByCategory(string category)
    {
        return _entries.Where(e => e.Category == category).Select(e => e.Value);
    }

    public string BuildContextString(int maxEntries = 10)
    {
        var recent = _entries.TakeLast(maxEntries);
        return string.Join("\n", recent.Select(e => $"[{e.Category}] {e.Key}: {e.Value}"));
    }

    public void Clear()
    {
        _entries.Clear();
    }

    public int Count => _entries.Count;
}

public class MemoryEntry
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Category { get; set; } = "general";
    public DateTime Timestamp { get; set; }
}
