using AgentDemo.Core.Text;

namespace AgentDemo.Core.Rag;

/// <summary>Keyword search with the BM25 formula (chapter 14).</summary>
public sealed class Bm25Index
{
    /// <summary>Creates an empty index. <paramref name="k1"/> must be above 0 and <paramref name="b"/> between 0 and 1.</summary>
    public Bm25Index(double k1 = 1.2, double b = 0.75)
    {
        if (k1 <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(k1), k1, "k1 must be above 0.");
        }

        if (b < 0 || b > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(b), b, "b must be between 0 and 1.");
        }

        _k1 = k1;
        _b = b;
    }

    /// <summary>Number of chunks in the index.</summary>
    public int Count => _chunks.Count;

    /// <summary>
    /// Adds a chunk; its words are those of <see cref="Chunk.SearchText"/> (<c>TextTokenizer.Tokenize</c>, repeats kept for the
    /// frequency and the length). A chunk with an id that is already in the index replaces the old one.
    /// </summary>
    public void Add(Chunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        if (_chunks.TryGetValue(chunk.Id, out var existingChunk))
        {
            RemoveChunkStatistics(existingChunk);
            _chunks.Remove(chunk.Id);
        }

        var tokens = TextTokenizer.Tokenize(chunk.SearchText);
        var termFrequencies = new Dictionary<string, int>();
        foreach (var token in tokens)
        {
            termFrequencies[token] = termFrequencies.GetValueOrDefault(token) + 1;
        }

        var indexedChunk = new IndexedChunk(chunk, termFrequencies, tokens.Count);
        _chunks[chunk.Id] = indexedChunk;
        AddChunkStatistics(indexedChunk);
    }

    /// <summary>Removes every chunk of the document; the statistics (N, document frequency, average length) follow. Returns how many were removed.</summary>
    public int RemoveSource(string relativePath)
    {
        var chunksToRemove = _chunks.Values
            .Where(indexedChunk => string.Equals(indexedChunk.Chunk.Source, relativePath, StringComparison.Ordinal))
            .ToList();

        foreach (var indexedChunk in chunksToRemove)
        {
            _chunks.Remove(indexedChunk.Chunk.Id);
            RemoveChunkStatistics(indexedChunk);
        }

        return chunksToRemove.Count;
    }

    /// <summary>
    /// The chunks that contain query words, best first. The score of a chunk is the sum over the unique query words
    /// (<c>TextTokenizer.UniqueTokens</c>) that occur in it of
    /// <c>idf × tf × (k1 + 1) / (tf + k1 × (1 − b + b × length / averageLength))</c> with
    /// <c>idf = ln(1 + (N − df + 0.5) / (df + 0.5))</c>; <c>tf</c> is the number of times the word occurs in the chunk and
    /// <c>length</c> its number of words. Chunks whose score is below <paramref name="minScore"/> (or not above 0) are left out;
    /// equal scores are ordered by chunk id (ordinal). At most <paramref name="topK"/> hits.
    /// </summary>
    public IReadOnlyList<RetrievalHit> Search(string query, int topK, double minScore)
    {
        if (topK < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), topK, "topK must be at least 1.");
        }

        if (_chunks.Count == 0)
        {
            return Array.Empty<RetrievalHit>();
        }

        var queryTokens = TextTokenizer.UniqueTokens(query);
        if (queryTokens.Count == 0)
        {
            return Array.Empty<RetrievalHit>();
        }

        var queryTokenSet = queryTokens.ToHashSet(StringComparer.Ordinal);
        var chunkCount = _chunks.Count;
        var averageLength = (double)_totalLength / chunkCount;
        if (averageLength == 0)
        {
            averageLength = 1;
        }

        var hits = new List<RetrievalHit>();
        foreach (var indexedChunk in _chunks.Values)
        {
            var score = ScoreChunk(indexedChunk, queryTokenSet, chunkCount, averageLength);
            if (score > 0 && score >= minScore)
            {
                hits.Add(new RetrievalHit(indexedChunk.Chunk, score));
            }
        }

        hits = hits
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Chunk.Id, StringComparer.Ordinal)
            .Take(topK)
            .ToList();

        return hits;
    }

    private double ScoreChunk(IndexedChunk chunk, IReadOnlySet<string> queryTokens, int n, double averageLength)
    {
        double score = 0;
        foreach (var token in queryTokens)
        {
            if (!chunk.TermFrequencies.TryGetValue(token, out var termFrequency))
            {
                continue;
            }

            var documentFrequency = _documentFrequency[token];
            var idf = Math.Log(1 + (n - documentFrequency + 0.5) / (documentFrequency + 0.5));
            score += idf * termFrequency * (_k1 + 1) / (termFrequency + _k1 * (1 - _b + _b * chunk.Length / averageLength));
        }

        return score;
    }

    private void AddChunkStatistics(IndexedChunk chunk)
    {
        _totalLength += chunk.Length;
        foreach (var token in chunk.TermFrequencies.Keys)
        {
            _documentFrequency[token] = _documentFrequency.GetValueOrDefault(token) + 1;
        }
    }

    private void RemoveChunkStatistics(IndexedChunk chunk)
    {
        _totalLength -= chunk.Length;
        foreach (var token in chunk.TermFrequencies.Keys)
        {
            var count = _documentFrequency[token] - 1;
            if (count == 0)
            {
                _documentFrequency.Remove(token);
            }
            else
            {
                _documentFrequency[token] = count;
            }
        }
    }

    private readonly Dictionary<string, IndexedChunk> _chunks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _documentFrequency = new(StringComparer.Ordinal);
    private long _totalLength;
    private readonly double _k1;
    private readonly double _b;

    private sealed record IndexedChunk(Chunk Chunk, Dictionary<string, int> TermFrequencies, int Length);
}
