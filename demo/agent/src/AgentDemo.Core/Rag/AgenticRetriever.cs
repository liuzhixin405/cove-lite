using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;

namespace AgentDemo.Core.Rag;

/// <summary>What an agentic retrieval found.</summary>
/// <param name="Hits">The chunks, best first; chunks that take part in a conflict come first, the most recently modified first.</param>
/// <param name="SubQueries">The queries that were searched.</param>
/// <param name="Conflicts">Descriptions of contradictions between chunks.</param>
/// <param name="KnowledgeGap"><c>true</c> when nothing was found.</param>
public sealed record AgenticRetrievalResult(
    IReadOnlyList<RetrievalHit> Hits,
    IReadOnlyList<string> SubQueries,
    IReadOnlyList<string> Conflicts,
    bool KnowledgeGap);

/// <summary>
/// Retrieval that thinks before it searches (chapter 14, agentic RAG): a model breaks the question into sub-queries, each is
/// searched, the results are merged, and when they come from several files a model checks them for contradictions.
/// </summary>
public sealed class AgenticRetriever
{
    /// <summary>Largest number of sub-queries.</summary>
    public const int MaxSubQueries = 4;

    private readonly KnowledgeBase _knowledgeBase;
    private readonly IChatModel _model;

    /// <summary>Creates the retriever.</summary>
    public AgenticRetriever(KnowledgeBase knowledgeBase, IChatModel model)
    {
        _knowledgeBase = knowledgeBase ?? throw new ArgumentNullException(nameof(knowledgeBase));
        _model = model ?? throw new ArgumentNullException(nameof(model));
    }

    /// <summary>
    /// 1. One model call (<c>JsonMode</c>, temperature 0) asks for <c>{"sub_queries":["…"]}</c>; the sub-queries are trimmed,
    /// blank and repeated ones dropped, at most <see cref="MaxSubQueries"/> kept; if the reply cannot be read or has no
    /// usable sub-query, the question itself is the only sub-query. 2. Every sub-query is searched with
    /// <c>knowledgeBase.SearchAsync(subQuery, topK, ...)</c>; hits are merged by chunk id (the best score stays) and ordered by
    /// score, then id; the best <paramref name="topK"/> remain. 3. Only when those hits come from at least two files, a second
    /// model call (<c>JsonMode</c>, temperature 0) lists contradictions as
    /// <c>{"conflicts":[{"chunks":["id1","id2"],"description":"…"}]}</c>; an unreadable reply means no conflicts, a chunk id
    /// that is not among the hits is ignored. 4. With conflicts, the chunks named in them move to the front, the most recently
    /// modified first (others keep their order). Model failures (<see cref="ModelCallException"/>) are not caught.
    /// </summary>
    public async Task<AgenticRetrievalResult> RetrieveAsync(string question, int topK, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            throw new ArgumentException("Question must not be empty.", nameof(question));
        }

        if (topK < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), topK, "topK must be at least 1.");
        }

        string prompt = $"请把下面的问题拆成最多 {MaxSubQueries} 个适合检索的子查询（短语或关键词），只输出 JSON：{{\"sub_queries\":[\"…\"]}}\n问题：{question}";
        ChatResponse response = await _model.CompleteAsync(new ChatRequest
        {
            Messages = [ChatMessage.User(prompt)],
            JsonMode = true,
            Temperature = 0
        }, cancellationToken);

        List<string> subQueries = ParseSubQueries(response.Content, question);

        var bestByChunkId = new Dictionary<string, RetrievalHit>(StringComparer.Ordinal);
        foreach (string subQuery in subQueries)
        {
            IReadOnlyList<RetrievalHit> hits = await _knowledgeBase.SearchAsync(subQuery, topK, cancellationToken);
            foreach (RetrievalHit hit in hits)
            {
                if (!bestByChunkId.TryGetValue(hit.Chunk.Id, out RetrievalHit? existing) || hit.Score > existing.Score)
                {
                    bestByChunkId[hit.Chunk.Id] = hit;
                }
            }
        }

        List<RetrievalHit> merged = bestByChunkId.Values
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Chunk.Id, StringComparer.Ordinal)
            .Take(topK)
            .ToList();

        if (merged.Count == 0)
        {
            return new AgenticRetrievalResult([], subQueries, [], KnowledgeGap: true);
        }

        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (RetrievalHit hit in merged)
        {
            sources.Add(hit.Chunk.Source);
        }

        if (sources.Count < 2)
        {
            return new AgenticRetrievalResult(merged, subQueries, [], KnowledgeGap: false);
        }

        var segments = new List<string>();
        foreach (RetrievalHit hit in merged)
        {
            segments.Add($"[{hit.Chunk.Id}]（{hit.Chunk.LastModified.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}）{hit.Chunk.Text}");
        }

        string conflictPrompt = $"下面是检索到的片段。请找出其中互相矛盾的内容（例如同一件事给出不同的数字或结论），只输出 JSON：{{\"conflicts\":[{{\"chunks\":[\"块id\",\"块id\"],\"description\":\"…\"}}]}}；没有矛盾就输出 {{\"conflicts\":[]}}。description 里要引用文字时用「」，不要用英文双引号。\n问题：{question}\n{string.Join("\n\n", segments)}";
        ChatResponse conflictResponse = await _model.CompleteAsync(new ChatRequest
        {
            Messages = [ChatMessage.User(conflictPrompt)],
            JsonMode = true,
            Temperature = 0
        }, cancellationToken);

        var hitIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (RetrievalHit hit in merged)
        {
            hitIds.Add(hit.Chunk.Id);
        }

        (List<string> Descriptions, HashSet<string> InvolvedIds) parsed = ParseConflicts(conflictResponse.Content, hitIds);

        if (parsed.InvolvedIds.Count > 0)
        {
            List<RetrievalHit> involved = merged
                .Where(hit => parsed.InvolvedIds.Contains(hit.Chunk.Id))
                .OrderByDescending(hit => hit.Chunk.LastModified)
                .ToList();
            List<RetrievalHit> others = merged
                .Where(hit => !parsed.InvolvedIds.Contains(hit.Chunk.Id))
                .ToList();
            merged = [.. involved, .. others];
        }

        return new AgenticRetrievalResult(merged, subQueries, parsed.Descriptions, KnowledgeGap: false);
    }

    private static List<string> ParseSubQueries(string reply, string question)
    {
        if (JsonExtraction.TryExtract(reply, out JsonNode? node, out _) && node is JsonObject parsed)
        {
            if (parsed["sub_queries"] is JsonArray array)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var result = new List<string>();
                foreach (JsonNode? item in array)
                {
                    if (item is JsonValue value && value.TryGetValue<string>(out string? raw))
                    {
                        string trimmed = raw.Trim();
                        if (trimmed.Length > 0 && seen.Add(trimmed))
                        {
                            result.Add(trimmed);
                            if (result.Count >= MaxSubQueries)
                            {
                                break;
                            }
                        }
                    }
                }

                if (result.Count > 0)
                {
                    return result;
                }
            }
        }

        return [question.Trim()];
    }

    private static (List<string> Descriptions, HashSet<string> InvolvedIds) ParseConflicts(string reply, IReadOnlySet<string> hitIds)
    {
        var descriptions = new List<string>();
        var involvedIds = new HashSet<string>(StringComparer.Ordinal);
        var seenDescriptions = new HashSet<string>(StringComparer.Ordinal);

        if (JsonExtraction.TryExtract(reply, out JsonNode? node, out _) && node is JsonObject parsed)
        {
            if (parsed["conflicts"] is JsonArray array)
            {
                foreach (JsonNode? item in array)
                {
                    if (item is JsonObject conflict)
                    {
                        // TryGetValue: a description that is not text is left out, it does not end the conflict check.
                        if (conflict["description"] is JsonValue descriptionValue && descriptionValue.TryGetValue<string>(out var description))
                        {
                            string trimmed = description.Trim();
                            if (trimmed.Length > 0 && seenDescriptions.Add(trimmed))
                            {
                                descriptions.Add(trimmed);
                            }
                        }

                        if (conflict["chunks"] is JsonArray chunks)
                        {
                            foreach (JsonNode? chunkNode in chunks)
                            {
                                if (chunkNode is JsonValue chunkValue && chunkValue.TryGetValue<string>(out string? chunkId))
                                {
                                    if (hitIds.Contains(chunkId))
                                    {
                                        involvedIds.Add(chunkId);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        return (descriptions, involvedIds);
    }
}
