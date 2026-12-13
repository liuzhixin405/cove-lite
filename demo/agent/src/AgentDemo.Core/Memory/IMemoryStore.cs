namespace AgentDemo.Core.Memory;

/// <summary>Long-term memory that outlives sessions (chapter 8), organised as namespace plus key.</summary>
public interface IMemoryStore
{
    /// <summary>
    /// Stores <paramref name="value"/> under the key. A new key creates a record. For an existing key with the same value
    /// and kind nothing changes; with a different value the old value goes to the history (see
    /// <see cref="MemoryRecord.History"/>) and <see cref="MemoryRecord.UpdatedAt"/> moves to now. Returns the stored record.
    /// An empty namespace, or a blank segment or key, throws <see cref="ArgumentException"/>.
    /// </summary>
    Task<MemoryRecord> PutAsync(
        IReadOnlyList<string> @namespace,
        string key,
        string value,
        MemoryKind kind,
        CancellationToken cancellationToken);

    /// <summary>Returns the record, or <c>null</c> when there is none.</summary>
    Task<MemoryRecord?> GetAsync(IReadOnlyList<string> @namespace, string key, CancellationToken cancellationToken);

    /// <summary>
    /// Finds records of exactly this namespace whose key and value share words with <paramref name="query"/>
    /// (see <see cref="MemorySearchHit.Score"/>). Best first; equal scores: most recently updated first.
    /// </summary>
    /// <param name="kind">Only records of this kind, or all kinds when <c>null</c>.</param>
    Task<IReadOnlyList<MemorySearchHit>> SearchAsync(
        IReadOnlyList<string> @namespace,
        string query,
        int topK,
        MemoryKind? kind,
        CancellationToken cancellationToken);

    /// <summary>Deletes the record; returns whether there was one.</summary>
    Task<bool> DeleteAsync(IReadOnlyList<string> @namespace, string key, CancellationToken cancellationToken);

    /// <summary>All records of exactly this namespace, ordered by key.</summary>
    Task<IReadOnlyList<MemoryRecord>> ListAsync(IReadOnlyList<string> @namespace, CancellationToken cancellationToken);
}
