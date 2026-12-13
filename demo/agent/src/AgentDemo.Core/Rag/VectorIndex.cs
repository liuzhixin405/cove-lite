using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentDemo.Core.Rag;

/// <summary>Similarity search over embeddings (chapter 14, vector search).</summary>
public sealed class VectorIndex
{
    private readonly Dictionary<string, (Chunk Chunk, float[] Vector, double Norm)> _entries = new(StringComparer.Ordinal);
    private int _dimension;

    /// <summary>Number of chunks in the index.</summary>
    public int Count => _entries.Count;

    /// <summary>
    /// Adds a chunk with its embedding. The first vector fixes the dimension; a vector of another length, or an empty one,
    /// throws <see cref="ArgumentException"/>. A chunk with an id that is already in the index replaces the old one.
    /// </summary>
    public void Add(Chunk chunk, float[] vector)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ArgumentNullException.ThrowIfNull(vector);
        if (vector.Length == 0)
        {
            throw new ArgumentException("Vector must not be empty.", nameof(vector));
        }
        if (_dimension == 0)
        {
            _dimension = vector.Length;
        }
        else if (vector.Length != _dimension)
        {
            throw new ArgumentException($"Vector dimension {vector.Length} does not match index dimension {_dimension}.", nameof(vector));
        }
        double sumOfSquares = 0;
        foreach (float value in vector)
        {
            sumOfSquares += (double)value * value;
        }
        double norm = Math.Sqrt(sumOfSquares);
        _entries[chunk.Id] = (chunk, (float[])vector.Clone(), norm);
    }

    /// <summary>Removes every chunk of the document; returns how many were removed.</summary>
    public int RemoveSource(string relativePath)
    {
        List<string> keysToRemove = _entries.Where(entry => string.Equals(entry.Value.Chunk.Source, relativePath, StringComparison.Ordinal))
                                            .Select(entry => entry.Key)
                                            .ToList();
        foreach (string key in keysToRemove)
        {
            _entries.Remove(key);
        }
        if (_entries.Count == 0)
        {
            _dimension = 0;
        }
        return keysToRemove.Count;
    }

    /// <summary>
    /// The chunks most like <paramref name="query"/> by cosine similarity, best first (equal scores: chunk id, ordinal).
    /// A zero vector (the query or a chunk) has similarity 0. A query of another dimension throws
    /// <see cref="ArgumentException"/>; an empty index gives an empty list. Chunks with similarity not above 0 are left out.
    /// </summary>
    public IReadOnlyList<RetrievalHit> Search(float[] query, int topK)
    {
        if (topK < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), topK, "topK must be at least 1.");
        }
        ArgumentNullException.ThrowIfNull(query);
        if (_entries.Count == 0)
        {
            return Array.Empty<RetrievalHit>();
        }
        if (query.Length != _dimension)
        {
            throw new ArgumentException($"Query dimension {query.Length} does not match index dimension {_dimension}.", nameof(query));
        }
        double queryNorm = 0;
        foreach (float value in query)
        {
            queryNorm += (double)value * value;
        }
        queryNorm = Math.Sqrt(queryNorm);
        List<RetrievalHit> hits = new();
        foreach (KeyValuePair<string, (Chunk Chunk, float[] Vector, double Norm)> entry in _entries)
        {
            double similarity = 0;
            if (queryNorm > 0 && entry.Value.Norm > 0)
            {
                double dotProduct = 0;
                for (int i = 0; i < query.Length; i++)
                {
                    dotProduct += (double)query[i] * entry.Value.Vector[i];
                }
                similarity = dotProduct / (queryNorm * entry.Value.Norm);
            }
            if (similarity > 0)
            {
                hits.Add(new RetrievalHit(entry.Value.Chunk, similarity));
            }
        }
        return hits.OrderByDescending(hit => hit.Score)
                   .ThenBy(hit => hit.Chunk.Id, StringComparer.Ordinal)
                   .Take(topK)
                   .ToList();
    }
}
