using AgentDemo.Core.Memory;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-14")]
[Trait("Card", "L-25b")]
public class AC14_JsonMemoryStoreSearchTests : IDisposable
{
    private static readonly string[] Preferences = ["u1", "preferences"];
    private static readonly string[] OtherNamespace = ["u2", "preferences"];

    private readonly TempWorkspace _workspace = new();
    private readonly ManualTimeProvider _clock = new();

    public void Dispose() => _workspace.Dispose();

    private string FilePath => Path.Combine(_workspace.Root, ".agent", "memory", "memories.json");

    private JsonMemoryStore CreateStore() => new(FilePath, _clock);

    [Fact]
    public async Task Search_FindsTheMemoryByWordsOfItsKeyAndValue_InThatNamespaceOnly()
    {
        var store = CreateStore();
        await store.PutAsync(Preferences, "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);
        await store.PutAsync(OtherNamespace, "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);

        var hits = await store.SearchAsync(Preferences, "推荐川菜馆", 5, null, CancellationToken.None);
        var otherHits = await store.SearchAsync(["u3", "preferences"], "推荐川菜馆", 5, null, CancellationToken.None);

        var hit = Assert.Single(hits);
        Assert.Equal("food", hit.Record.Key);
        Assert.Equal(0.25, hit.Score, 3);
        Assert.Empty(otherHits);
    }

    [Fact]
    public async Task Search_NamespaceMustMatchSegmentBySegment_NotByPrefix()
    {
        var store = CreateStore();
        await store.PutAsync(["u1", "preferences", "food"], "a", "川菜", MemoryKind.Semantic, CancellationToken.None);

        Assert.Empty(await store.SearchAsync(Preferences, "川菜", 5, null, CancellationToken.None));
        Assert.Empty(await store.ListAsync(["u1"], CancellationToken.None));
        Assert.Single(await store.ListAsync(["u1", "preferences", "food"], CancellationToken.None));
    }

    [Fact]
    public async Task Search_ScoreIsTheShareOfQueryWordsFound_BestFirst_AndZeroScoresAreLeftOut()
    {
        var store = CreateStore();
        await store.PutAsync(Preferences, "a", "python java rust", MemoryKind.Semantic, CancellationToken.None);
        await store.PutAsync(Preferences, "b", "python only", MemoryKind.Semantic, CancellationToken.None);
        await store.PutAsync(Preferences, "c", "nothing related", MemoryKind.Semantic, CancellationToken.None);

        var hits = await store.SearchAsync(Preferences, "python java", 10, null, CancellationToken.None);

        Assert.Equal(new[] { "a", "b" }, hits.Select(hit => hit.Record.Key).ToArray());
        Assert.Equal(new[] { 1.0, 0.5 }, hits.Select(hit => hit.Score).ToArray());
    }

    [Fact]
    public async Task Search_EqualScores_NewerFirst_AndTopKAndKindAreApplied()
    {
        var store = CreateStore();
        await store.PutAsync(Preferences, "old", "tea", MemoryKind.Semantic, CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await store.PutAsync(Preferences, "new", "tea", MemoryKind.Episodic, CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await store.PutAsync(Preferences, "newest", "tea", MemoryKind.Semantic, CancellationToken.None);

        var all = await store.SearchAsync(Preferences, "tea", 10, null, CancellationToken.None);
        var top2 = await store.SearchAsync(Preferences, "tea", 2, null, CancellationToken.None);
        var semantic = await store.SearchAsync(Preferences, "tea", 10, MemoryKind.Semantic, CancellationToken.None);

        Assert.Equal(new[] { "newest", "new", "old" }, all.Select(hit => hit.Record.Key).ToArray());
        Assert.Equal(new[] { "newest", "new" }, top2.Select(hit => hit.Record.Key).ToArray());
        Assert.Equal(new[] { "newest", "old" }, semantic.Select(hit => hit.Record.Key).ToArray());
    }
}
