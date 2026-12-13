using System;
using System.Collections.Generic;
using System.Linq;
using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Rag;

/// <summary>
/// Combines keyword search and vector search with reciprocal rank fusion (chapter 14, hybrid search). Without a vector index
/// or embedder, or when the embedder fails, only the keyword search is used.
/// </summary>
public sealed class HybridRetriever
{
    /// <summary>The warning that is returned when the embedder failed.</summary>
    public const string EmbeddingUnavailableWarning = "嵌入不可用，只使用关键字检索";

    private readonly Bm25Index _keywordIndex;
    private readonly VectorIndex? _vectorIndex;
    private readonly IEmbedder? _embedder;
    private readonly int _rrfK;
    private readonly double _minKeywordScore;

    /// <summary>Creates the retriever.</summary>
    /// <param name="keywordIndex">The BM25 index.</param>
    /// <param name="vectorIndex">The vector index, or <c>null</c> for keyword search only.</param>
    /// <param name="embedder">Embeds the query, or <c>null</c> for keyword search only.</param>
    /// <param name="rrfK">The constant of reciprocal rank fusion.</param>
    /// <param name="minKeywordScore">BM25 hits below this score are ignored (so a weak word match is not a result).</param>
    public HybridRetriever(Bm25Index keywordIndex, VectorIndex? vectorIndex, IEmbedder? embedder, int rrfK = 60, double minKeywordScore = 0.3)
    {
        ArgumentNullException.ThrowIfNull(keywordIndex);
        if (rrfK < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(rrfK), rrfK, "rrfK must be at least 1.");
        }
        if (minKeywordScore < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minKeywordScore), minKeywordScore, "minKeywordScore must not be negative.");
        }
        _keywordIndex = keywordIndex;
        _vectorIndex = vectorIndex;
        _embedder = embedder;
        _rrfK = rrfK;
        _minKeywordScore = minKeywordScore;
    }

    /// <summary>
    /// Searches. Keyword only (no vector parts): the BM25 hits with their BM25 scores. Hybrid: each of the two searches
    /// gives its best <c>topK × 3</c> chunks; the score of a chunk is the sum over the searches that found it of
    /// <c>1 / (rrfK + rank)</c> (rank from 1); the best <paramref name="topK"/> are returned, equal scores ordered by chunk id.
    /// When <c>EmbedAsync</c> throws <see cref="ModelCallException"/> the result is the keyword result and
    /// <see cref="EmbeddingUnavailableWarning"/> is in <c>Warnings</c>; other exceptions are not caught.
    /// A query vector of another dimension than the index throws <see cref="ArgumentException"/>.
    /// </summary>
    public async Task<HybridSearchResult> SearchAsync(string query, int topK, CancellationToken cancellationToken)
    {
        if (topK < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), topK, "topK must be at least 1.");
        }
        int candidates = topK * 3;
        IReadOnlyList<RetrievalHit> keywordHits = _keywordIndex.Search(query, candidates, _minKeywordScore);
        if (_vectorIndex == null || _embedder == null)
        {
            return new HybridSearchResult(keywordHits.Take(topK).ToList(), Array.Empty<string>());
        }
        float[] vector;
        try
        {
            vector = await _embedder.EmbedAsync(query, cancellationToken);
        }
        catch (ModelCallException)
        {
            return new HybridSearchResult(keywordHits.Take(topK).ToList(), new[] { EmbeddingUnavailableWarning });
        }
        IReadOnlyList<RetrievalHit> vectorHits = _vectorIndex.Search(vector, candidates);
        return Fuse(keywordHits, vectorHits, _rrfK, topK);
    }

    private static HybridSearchResult Fuse(IReadOnlyList<RetrievalHit> keywordHits, IReadOnlyList<RetrievalHit> vectorHits, int rrfK, int topK)
    {
        Dictionary<string, (Chunk chunk, double score)> merged = new(StringComparer.Ordinal);
        for (int rank = 1; rank <= keywordHits.Count; rank++)
        {
            RetrievalHit hit = keywordHits[rank - 1];
            double contribution = 1.0 / (rrfK + rank);
            if (merged.TryGetValue(hit.Chunk.Id, out (Chunk chunk, double score) existing))
            {
                merged[hit.Chunk.Id] = (existing.chunk, existing.score + contribution);
            }
            else
            {
                merged[hit.Chunk.Id] = (hit.Chunk, contribution);
            }
        }
        for (int rank = 1; rank <= vectorHits.Count; rank++)
        {
            RetrievalHit hit = vectorHits[rank - 1];
            double contribution = 1.0 / (rrfK + rank);
            if (merged.TryGetValue(hit.Chunk.Id, out (Chunk chunk, double score) existing))
            {
                merged[hit.Chunk.Id] = (existing.chunk, existing.score + contribution);
            }
            else
            {
                merged[hit.Chunk.Id] = (hit.Chunk, contribution);
            }
        }
        return new HybridSearchResult(
            merged.Values.OrderByDescending(entry => entry.score)
                       .ThenBy(entry => entry.chunk.Id, StringComparer.Ordinal)
                       .Take(topK)
                       .Select(entry => new RetrievalHit(entry.chunk, entry.score))
                       .ToList(),
            Array.Empty<string>());
    }
}
