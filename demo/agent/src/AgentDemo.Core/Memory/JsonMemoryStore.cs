using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentDemo.Core.Text;

namespace AgentDemo.Core.Memory;

/// <summary>
/// Keeps long-term memories in one JSON file. The file is read again for every call (so a second instance sees changes
/// of the first) and written to <c>&lt;file&gt;.tmp</c> first and then moved over the real file. Calls of one instance
/// run one at a time. A file that is not valid JSON of the expected shape throws <see cref="InvalidDataException"/>
/// whose message contains the file path.
/// </summary>
public sealed class JsonMemoryStore : IMemoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly string _filePath;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates the store; the file and its directory are created on the first write.</summary>
    public JsonMemoryStore(string filePath, TimeProvider timeProvider)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("记忆文件路径不能为空", nameof(filePath));
        }

        _filePath = filePath;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <inheritdoc />
    public async Task<MemoryRecord> PutAsync(
        IReadOnlyList<string> @namespace,
        string key,
        string value,
        MemoryKind kind,
        CancellationToken cancellationToken)
    {
        ValidateAddress(@namespace, key);
        ArgumentNullException.ThrowIfNull(value);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var records = await LoadAsync(cancellationToken);
            var result = ApplyPut(records, @namespace, key, value, kind, _timeProvider.GetUtcNow());
            if (result.Changed)
            {
                await SaveAsync(records, cancellationToken);
            }

            return result.Stored;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<MemoryRecord?> GetAsync(IReadOnlyList<string> @namespace, string key, CancellationToken cancellationToken)
    {
        ValidateAddress(@namespace, key);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var records = await LoadAsync(cancellationToken);
            var index = IndexOf(records, @namespace, key);
            return index < 0 ? null : records[index];
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemorySearchHit>> SearchAsync(
        IReadOnlyList<string> @namespace,
        string query,
        int topK,
        MemoryKind? kind,
        CancellationToken cancellationToken)
    {
        ValidateNamespace(@namespace);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(topK, 1);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var records = await LoadAsync(cancellationToken);
            return Rank(records, @namespace, query, topK, kind);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(IReadOnlyList<string> @namespace, string key, CancellationToken cancellationToken)
    {
        ValidateAddress(@namespace, key);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var records = await LoadAsync(cancellationToken);
            var index = IndexOf(records, @namespace, key);
            if (index < 0)
            {
                return false;
            }

            records.RemoveAt(index);
            await SaveAsync(records, cancellationToken);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemoryRecord>> ListAsync(IReadOnlyList<string> @namespace, CancellationToken cancellationToken)
    {
        ValidateNamespace(@namespace);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var records = await LoadAsync(cancellationToken);
            return records
                .Where(record => SameNamespace(record.Namespace, @namespace))
                .OrderBy(record => record.Key, StringComparer.Ordinal)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The outcome of <see cref="ApplyPut"/>.</summary>
    /// <param name="Stored">The record as it is stored now.</param>
    /// <param name="Changed">Whether <c>records</c> was changed, so that the file has to be written.</param>
    private readonly record struct PutResult(MemoryRecord Stored, bool Changed);

    /// <summary>
    /// Stores the value in <paramref name="records"/> (the whole content of the file, changed in place). The rules are those of
    /// <see cref="IMemoryStore.PutAsync"/>: a new (namespace, key) is added with <c>CreatedAt = UpdatedAt = now</c> and an empty history;
    /// an existing record with the same value and kind stays as it is (<c>Changed = false</c>); an existing record with another value gets the old
    /// value appended to its history as <c>MemoryRevision(old value, old UpdatedAt)</c> (the oldest entries are dropped beyond
    /// <see cref="MemoryRecord.MaxHistory"/>), the new value and kind, and <c>UpdatedAt = now</c> (<c>CreatedAt</c> stays); an existing record with the
    /// same value but another kind only gets the new kind and <c>UpdatedAt = now</c> (no history entry). The record replaces the old one at the
    /// same position in the list. The namespace segments are compared with <see cref="SameNamespace"/>, the key with <see cref="StringComparison.Ordinal"/>.
    /// </summary>
    private static PutResult ApplyPut(
        List<MemoryRecord> records,
        IReadOnlyList<string> @namespace,
        string key,
        string value,
        MemoryKind kind,
        DateTimeOffset now)
    {
        var index = IndexOf(records, @namespace, key);
        if (index == -1)
        {
            var newRecord = new MemoryRecord
            {
                Namespace = @namespace.ToList(),
                Key = key,
                Value = value,
                Kind = kind,
                CreatedAt = now,
                UpdatedAt = now
            };
            records.Add(newRecord);
            return new PutResult(newRecord, true);
        }

        var existing = records[index];
        if (string.Equals(existing.Value, value, StringComparison.Ordinal) && existing.Kind == kind)
        {
            return new PutResult(existing, false);
        }

        if (string.Equals(existing.Value, value, StringComparison.Ordinal))
        {
            var updatedRecord = existing with { Kind = kind, UpdatedAt = now };
            records[index] = updatedRecord;
            return new PutResult(updatedRecord, true);
        }

        var history = existing.History.ToList();
        history.Add(new MemoryRevision(existing.Value, existing.UpdatedAt));
        while (history.Count > MemoryRecord.MaxHistory)
        {
            history.RemoveAt(0);
        }

        var newVersion = existing with { Value = value, Kind = kind, UpdatedAt = now, History = history };
        records[index] = newVersion;
        return new PutResult(newVersion, true);
    }

    /// <summary>
    /// The records of exactly this namespace (<see cref="SameNamespace"/>) and, when <paramref name="kind"/> is not null, of this kind, that share
    /// words with <paramref name="query"/>, best first, at most <paramref name="topK"/>. The query words are
    /// <c>TextTokenizer.UniqueTokens(query)</c>; the words of a record are <c>UniqueTokens(key + " " + value)</c>. The score is the number of query
    /// words found among the record's words divided by the number of query words; a record with score 0 is left out, and no query words give an empty list.
    /// Order: score descending, then <c>UpdatedAt</c> descending, then key ascending (ordinal).
    /// </summary>
    private static IReadOnlyList<MemorySearchHit> Rank(
        List<MemoryRecord> records,
        IReadOnlyList<string> @namespace,
        string query,
        int topK,
        MemoryKind? kind)
    {
        var queryTokens = TextTokenizer.UniqueTokens(query);
        if (queryTokens.Count == 0)
        {
            return [];
        }

        var hits = new List<MemorySearchHit>();
        foreach (var record in records)
        {
            if (!SameNamespace(record.Namespace, @namespace))
            {
                continue;
            }

            if (kind is not null && record.Kind != kind)
            {
                continue;
            }

            var words = TextTokenizer.UniqueTokens(record.Key + " " + record.Value);
            var score = (double)queryTokens.Count(words.Contains) / queryTokens.Count;
            if (score > 0)
            {
                hits.Add(new MemorySearchHit(record, score));
            }
        }

        return hits
            .OrderByDescending(hit => hit.Score)
            .ThenByDescending(hit => hit.Record.UpdatedAt)
            .ThenBy(hit => hit.Record.Key, StringComparer.Ordinal)
            .Take(topK)
            .ToList();
    }

    private static void ValidateNamespace(IReadOnlyList<string> @namespace)
    {
        ArgumentNullException.ThrowIfNull(@namespace);
        if (@namespace.Count == 0 || @namespace.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("命名空间不能为空，每一段也不能为空白", nameof(@namespace));
        }
    }

    private static void ValidateAddress(IReadOnlyList<string> @namespace, string key)
    {
        ValidateNamespace(@namespace);
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("键不能为空白", nameof(key));
        }
    }

    /// <summary>Same number of segments and every segment equal (ordinal); a prefix is not the same namespace.</summary>
    private static bool SameNamespace(IReadOnlyList<string> left, IReadOnlyList<string> right) =>
        left.Count == right.Count && left.Zip(right).All(pair => string.Equals(pair.First, pair.Second, StringComparison.Ordinal));

    private static int IndexOf(List<MemoryRecord> records, IReadOnlyList<string> @namespace, string key) =>
        records.FindIndex(record => SameNamespace(record.Namespace, @namespace) && string.Equals(record.Key, key, StringComparison.Ordinal));

    private async Task<List<MemoryRecord>> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
        {
            return [];
        }

        try
        {
            var text = await File.ReadAllTextAsync(_filePath, cancellationToken);
            var stored = JsonSerializer.Deserialize<List<StoredRecord?>>(text, JsonOptions)
                ?? throw new JsonException("文件内容是 null");
            if (stored.Any(item => item == null))
            {
                throw new JsonException("数组里有 null 元素");
            }

            return stored.Select(item => item!.ToRecord()).ToList();
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"记忆文件损坏：{_filePath}：{exception.Message}", exception);
        }
    }

    private async Task SaveAsync(List<MemoryRecord> records, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(_filePath))!;
        Directory.CreateDirectory(directory);

        var temporaryPath = _filePath + ".tmp";
        var json = JsonSerializer.Serialize(records.Select(StoredRecord.From).ToList(), JsonOptions);
        await File.WriteAllTextAsync(temporaryPath, json, cancellationToken);
        File.Move(temporaryPath, _filePath, overwrite: true);
    }

    /// <summary>The shape of one record in the file; <see cref="MemoryRecord"/> is not written directly so that the file format stays fixed.</summary>
    private sealed class StoredRecord
    {
        [JsonPropertyName("namespace")]
        [JsonRequired]
        public List<string> Namespace { get; set; } = [];

        [JsonPropertyName("key")]
        [JsonRequired]
        public string Key { get; set; } = "";

        [JsonPropertyName("value")]
        [JsonRequired]
        public string Value { get; set; } = "";

        [JsonPropertyName("kind")]
        [JsonRequired]
        public MemoryKind Kind { get; set; }

        [JsonPropertyName("createdAt")]
        [JsonRequired]
        public DateTimeOffset CreatedAt { get; set; }

        [JsonPropertyName("updatedAt")]
        [JsonRequired]
        public DateTimeOffset UpdatedAt { get; set; }

        [JsonPropertyName("history")]
        [JsonRequired]
        public List<StoredRevision> History { get; set; } = [];

        public static StoredRecord From(MemoryRecord record) => new()
        {
            Namespace = record.Namespace.ToList(),
            Key = record.Key,
            Value = record.Value,
            Kind = record.Kind,
            CreatedAt = record.CreatedAt,
            UpdatedAt = record.UpdatedAt,
            History = record.History.Select(revision => new StoredRevision { Value = revision.Value, At = revision.At }).ToList()
        };

        public MemoryRecord ToRecord() => new()
        {
            Namespace = Namespace,
            Key = Key,
            Value = Value,
            Kind = Kind,
            CreatedAt = CreatedAt,
            UpdatedAt = UpdatedAt,
            History = History.Select(revision => new MemoryRevision(revision.Value, revision.At)).ToList()
        };
    }

    private sealed class StoredRevision
    {
        [JsonPropertyName("value")]
        [JsonRequired]
        public string Value { get; set; } = "";

        [JsonPropertyName("at")]
        [JsonRequired]
        public DateTimeOffset At { get; set; }
    }
}
