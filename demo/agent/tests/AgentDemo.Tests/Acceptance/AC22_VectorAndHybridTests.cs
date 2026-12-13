using AgentDemo.Core.Llm;
using AgentDemo.Core.Rag;

namespace AgentDemo.Tests.Acceptance;

/// <summary>An embedder for tests: looks the text up in a table, or throws like a service that does not support embeddings.</summary>
internal sealed class FakeEmbedder : IEmbedder
{
    private readonly Dictionary<string, float[]> _vectors;
    private readonly bool _failing;

    public FakeEmbedder(Dictionary<string, float[]>? vectors = null, bool failing = false)
    {
        _vectors = vectors ?? [];
        _failing = failing;
    }

    public int Calls { get; private set; }

    public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken)
    {
        Calls++;
        if (_failing)
        {
            throw new ModelCallException("HTTP 501", 501);
        }

        return Task.FromResult(_vectors.TryGetValue(text, out var vector) ? vector : [0f, 0f, 1f]);
    }
}

[Trait("AC", "AC-22")]
[Trait("Card", "L-40")]
public class AC22_VectorAndHybridTests
{
    private static readonly DateTimeOffset Modified = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static Chunk MakeChunk(string id, string text) =>
        new(id, id.Split('#')[0], text, "", Modified, 0);

    [Fact]
    public void VectorSearch_OrdersByCosineSimilarity_AndLeavesOutOrthogonalChunks()
    {
        var index = new VectorIndex();
        index.Add(MakeChunk("docs/a.md#0", "a"), [1f, 0f]);
        index.Add(MakeChunk("docs/b.md#0", "b"), [1f, 1f]);
        index.Add(MakeChunk("docs/c.md#0", "c"), [0f, 1f]);

        var hits = index.Search([1f, 0f], 10);

        Assert.Equal(new[] { "docs/a.md#0", "docs/b.md#0" }, hits.Select(hit => hit.Chunk.Id).ToArray());
        Assert.Equal(1.0, hits[0].Score, 6);
        Assert.Equal(Math.Sqrt(0.5), hits[1].Score, 6);
    }

    [Fact]
    public void VectorSearch_ZeroVectorsScoreZero_TopKApplies_AndEqualScoresGoByChunkId()
    {
        var index = new VectorIndex();
        index.Add(MakeChunk("docs/b.md#0", "b"), [1f, 0f]);
        index.Add(MakeChunk("docs/a.md#0", "a"), [1f, 0f]);
        index.Add(MakeChunk("docs/z.md#0", "z"), [0f, 0f]);

        Assert.Equal(new[] { "docs/a.md#0" }, index.Search([2f, 0f], 1).Select(hit => hit.Chunk.Id).ToArray());
        Assert.Empty(index.Search([0f, 0f], 5));
    }

    [Fact]
    public void VectorIndex_RemoveSourceAndReplace()
    {
        var index = new VectorIndex();
        index.Add(MakeChunk("docs/a.md#0", "a"), [1f, 0f]);
        index.Add(MakeChunk("docs/a.md#1", "a"), [0f, 1f]);
        index.Add(MakeChunk("docs/b.md#0", "b"), [1f, 1f]);
        index.Add(MakeChunk("docs/b.md#0", "b2"), [1f, 0f]);

        Assert.Equal(3, index.Count);
        Assert.Equal(2, index.RemoveSource("docs/a.md"));
        Assert.Equal(1, index.Count);
        Assert.Equal(1.0, index.Search([1f, 0f], 1)[0].Score, 6);
    }

    [Fact]
    public void WrongDimensions_Throw()
    {
        var index = new VectorIndex();
        index.Add(MakeChunk("docs/a.md#0", "a"), [1f, 0f]);

        Assert.Throws<ArgumentException>(() => index.Add(MakeChunk("docs/b.md#0", "b"), [1f, 0f, 0f]));
        Assert.Throws<ArgumentException>(() => index.Search([1f, 0f, 0f], 3));
        Assert.Throws<ArgumentException>(() => new VectorIndex().Add(MakeChunk("docs/c.md#0", "c"), []));
        Assert.Empty(new VectorIndex().Search([1f], 3));
    }

    private static (Bm25Index Keyword, VectorIndex Vector, FakeEmbedder Embedder) CreateCorpus(bool failingEmbedder = false)
    {
        var keyword = new Bm25Index();
        var vector = new VectorIndex();
        var chunks = new[]
        {
            (MakeChunk("docs/a.md#0", "苹果 手机 价格"), new[] { 1f, 0f, 0f }),
            (MakeChunk("docs/b.md#0", "香蕉 水果 价格"), new[] { 0f, 1f, 0f }),
            (MakeChunk("docs/c.md#0", "手机 电池 续航"), new[] { 0.9f, 0f, 0.1f })
        };
        foreach (var (chunk, embedding) in chunks)
        {
            keyword.Add(chunk);
            vector.Add(chunk, embedding);
        }

        var embedder = new FakeEmbedder(new Dictionary<string, float[]> { ["手机"] = [1f, 0f, 0f] }, failingEmbedder);
        return (keyword, vector, embedder);
    }

    [Fact]
    public async Task Hybrid_FusesBothRankings_WithReciprocalRankFusion()
    {
        var (keyword, vector, embedder) = CreateCorpus();
        var retriever = new HybridRetriever(keyword, vector, embedder, rrfK: 60);

        var result = await retriever.SearchAsync("手机", 3, CancellationToken.None);

        var keywordIds = keyword.Search("手机", 9, 0.3).Select(hit => hit.Chunk.Id).ToList();
        var vectorIds = vector.Search([1f, 0f, 0f], 9).Select(hit => hit.Chunk.Id).ToList();
        double Expected(string id) =>
            (keywordIds.Contains(id) ? 1.0 / (60 + keywordIds.IndexOf(id) + 1) : 0) +
            (vectorIds.Contains(id) ? 1.0 / (60 + vectorIds.IndexOf(id) + 1) : 0);
        Assert.Empty(result.Warnings);
        Assert.NotEmpty(result.Hits);
        foreach (var hit in result.Hits)
        {
            Assert.Equal(Expected(hit.Chunk.Id), hit.Score, 9);
        }

        Assert.Equal(
            result.Hits.OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Chunk.Id, StringComparer.Ordinal).Select(hit => hit.Chunk.Id).ToArray(),
            result.Hits.Select(hit => hit.Chunk.Id).ToArray());
    }

    [Fact]
    public async Task Hybrid_EqualFusedScores_AreOrderedByChunkId_SoTheResultIsStable()
    {
        var keyword = new Bm25Index();
        var vector = new VectorIndex();
        keyword.Add(MakeChunk("docs/x.md#0", "词甲"));
        vector.Add(MakeChunk("docs/x.md#0", "词甲"), [0f, 1f]);
        keyword.Add(MakeChunk("docs/y.md#0", "词乙"));
        vector.Add(MakeChunk("docs/y.md#0", "词乙"), [1f, 0f]);
        var embedder = new FakeEmbedder(new Dictionary<string, float[]> { ["词甲 词乙"] = [1f, 0.2f] });
        var retriever = new HybridRetriever(keyword, vector, embedder);

        var first = await retriever.SearchAsync("词甲 词乙", 5, CancellationToken.None);
        var second = await retriever.SearchAsync("词甲 词乙", 5, CancellationToken.None);

        Assert.Equal(first.Hits.Select(hit => hit.Chunk.Id).ToArray(), second.Hits.Select(hit => hit.Chunk.Id).ToArray());
        Assert.Equal(first.Hits[0].Score, first.Hits[1].Score, 12);
        Assert.Equal(new[] { "docs/x.md#0", "docs/y.md#0" }, first.Hits.Select(hit => hit.Chunk.Id).ToArray());
    }

    [Fact]
    public async Task WhenTheEmbedderReturns501_OnlyKeywordSearchIsUsed_AndTheWarningSaysSo()
    {
        var (keyword, vector, embedder) = CreateCorpus(failingEmbedder: true);
        var retriever = new HybridRetriever(keyword, vector, embedder);

        var result = await retriever.SearchAsync("手机", 3, CancellationToken.None);

        Assert.Contains(HybridRetriever.EmbeddingUnavailableWarning, result.Warnings);
        Assert.Equal(
            keyword.Search("手机", 3, 0.3).Select(hit => (hit.Chunk.Id, hit.Score)).ToArray(),
            result.Hits.Select(hit => (hit.Chunk.Id, hit.Score)).ToArray());
    }

    [Fact]
    public async Task WithoutVectorParts_ItIsPlainKeywordSearch_WithoutWarnings()
    {
        var (keyword, _, _) = CreateCorpus();
        var retriever = new HybridRetriever(keyword, null, null);

        var result = await retriever.SearchAsync("手机", 3, CancellationToken.None);

        Assert.Empty(result.Warnings);
        Assert.Equal(keyword.Search("手机", 3, 0.3).Count, result.Hits.Count);
    }

    [Fact]
    public async Task KeywordHitsBelowTheMinimumScore_AreIgnored()
    {
        var (keyword, _, _) = CreateCorpus();
        var retriever = new HybridRetriever(keyword, null, null, minKeywordScore: 100);

        var result = await retriever.SearchAsync("手机", 3, CancellationToken.None);

        Assert.Empty(result.Hits);
    }

    [Fact]
    public async Task TopK_LimitsTheFusedResult()
    {
        var (keyword, vector, embedder) = CreateCorpus();
        var retriever = new HybridRetriever(keyword, vector, embedder);

        var result = await retriever.SearchAsync("手机", 1, CancellationToken.None);

        Assert.Single(result.Hits);
    }

    [Fact]
    public async Task AnEmbedderOfAnotherDimension_Throws()
    {
        var (keyword, vector, _) = CreateCorpus();
        var embedder = new FakeEmbedder(new Dictionary<string, float[]> { ["手机"] = [1f, 0f] });
        var retriever = new HybridRetriever(keyword, vector, embedder);

        await Assert.ThrowsAsync<ArgumentException>(() => retriever.SearchAsync("手机", 3, CancellationToken.None));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new HybridRetriever(null!, null, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HybridRetriever(new Bm25Index(), null, null, rrfK: 0));
    }
}
