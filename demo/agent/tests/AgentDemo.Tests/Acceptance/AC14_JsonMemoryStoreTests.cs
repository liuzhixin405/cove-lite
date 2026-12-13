using AgentDemo.Core.Memory;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-14")]
[Trait("Card", "L-25")]
public class AC14_JsonMemoryStoreTests : IDisposable
{
    private static readonly string[] Preferences = ["u1", "preferences"];
    private static readonly string[] OtherNamespace = ["u2", "preferences"];

    private readonly TempWorkspace _workspace = new();
    private readonly ManualTimeProvider _clock = new();

    public void Dispose() => _workspace.Dispose();

    private string FilePath => Path.Combine(_workspace.Root, ".agent", "memory", "memories.json");

    private JsonMemoryStore CreateStore() => new(FilePath, _clock);

    /// <summary>Records hold lists, so two records read at different times are compared field by field.</summary>
    private static void AssertSameRecord(MemoryRecord expected, MemoryRecord actual)
    {
        Assert.Equal(expected.Namespace.ToArray(), actual.Namespace.ToArray());
        Assert.Equal((expected.Key, expected.Value, expected.Kind), (actual.Key, actual.Value, actual.Kind));
        Assert.Equal((expected.CreatedAt, expected.UpdatedAt), (actual.CreatedAt, actual.UpdatedAt));
        Assert.Equal(expected.History.ToArray(), actual.History.ToArray());
    }

    [Fact]
    public async Task Put_ThenGet_ReturnsTheRecord()
    {
        var store = CreateStore();

        var stored = await store.PutAsync(Preferences, "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);
        var loaded = await store.GetAsync(Preferences, "food", CancellationToken.None);

        AssertSameRecord(stored, loaded!);
        Assert.Equal(("food", "喜欢川菜", MemoryKind.Semantic), (loaded!.Key, loaded.Value, loaded.Kind));
        Assert.Equal(Preferences, loaded.Namespace.ToArray());
        Assert.Equal(_clock.GetUtcNow(), loaded.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), loaded.UpdatedAt);
        Assert.Empty(loaded.History);
    }

    [Fact]
    public async Task Get_MissingKeyOrFile_ReturnsNull()
    {
        var store = CreateStore();

        Assert.Null(await store.GetAsync(Preferences, "food", CancellationToken.None));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task Put_NewValueForTheKey_ReplacesIt_AndKeepsTheOldOneInTheHistoryWithItsTime()
    {
        var store = CreateStore();
        var firstTime = _clock.GetUtcNow();
        await store.PutAsync(Preferences, "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));

        var updated = await store.PutAsync(Preferences, "food", "不吃辣", MemoryKind.Semantic, CancellationToken.None);

        Assert.Equal("不吃辣", updated.Value);
        Assert.Equal(firstTime, updated.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), updated.UpdatedAt);
        var revision = Assert.Single(updated.History);
        Assert.Equal(("喜欢川菜", firstTime), (revision.Value, revision.At));
        Assert.Equal("不吃辣", (await store.GetAsync(Preferences, "food", CancellationToken.None))!.Value);
    }

    [Fact]
    public async Task Put_SameValueAndKind_ChangesNothing()
    {
        var store = CreateStore();
        var first = await store.PutAsync(Preferences, "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(1));

        var again = await store.PutAsync(Preferences, "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);

        AssertSameRecord(first, again);
    }

    [Fact]
    public async Task Put_SameValueButOtherKind_UpdatesTheKind()
    {
        var store = CreateStore();
        await store.PutAsync(Preferences, "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);

        var updated = await store.PutAsync(Preferences, "food", "喜欢川菜", MemoryKind.Procedural, CancellationToken.None);

        Assert.Equal(MemoryKind.Procedural, updated.Kind);
    }

    [Fact]
    public async Task History_KeepsTheLastTenValues_DroppingTheOldest()
    {
        var store = CreateStore();
        for (var version = 0; version <= 12; version++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await store.PutAsync(Preferences, "counter", $"v{version}", MemoryKind.Semantic, CancellationToken.None);
        }

        var record = (await store.GetAsync(Preferences, "counter", CancellationToken.None))!;

        Assert.Equal("v12", record.Value);
        Assert.Equal(MemoryRecord.MaxHistory, record.History.Count);
        Assert.Equal("v2", record.History[0].Value);
        Assert.Equal("v11", record.History[^1].Value);
    }

    [Fact]
    public async Task Delete_RemovesTheRecord_AndReportsWhetherThereWasOne()
    {
        var store = CreateStore();
        await store.PutAsync(Preferences, "food", "川菜", MemoryKind.Semantic, CancellationToken.None);

        Assert.True(await store.DeleteAsync(Preferences, "food", CancellationToken.None));
        Assert.False(await store.DeleteAsync(Preferences, "food", CancellationToken.None));
        Assert.Null(await store.GetAsync(Preferences, "food", CancellationToken.None));
    }

    [Fact]
    public async Task List_ReturnsTheNamespaceOrderedByKey()
    {
        var store = CreateStore();
        await store.PutAsync(Preferences, "b", "2", MemoryKind.Semantic, CancellationToken.None);
        await store.PutAsync(Preferences, "a", "1", MemoryKind.Semantic, CancellationToken.None);
        await store.PutAsync(OtherNamespace, "c", "3", MemoryKind.Semantic, CancellationToken.None);

        var records = await store.ListAsync(Preferences, CancellationToken.None);

        Assert.Equal(new[] { "a", "b" }, records.Select(record => record.Key).ToArray());
    }

    [Fact]
    public async Task ANewInstance_ReadsWhatTheFirstWrote_IncludingHistory()
    {
        await CreateStore().PutAsync(Preferences, "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);
        await CreateStore().PutAsync(Preferences, "food", "不吃辣", MemoryKind.Semantic, CancellationToken.None);

        var loaded = await CreateStore().GetAsync(Preferences, "food", CancellationToken.None);

        Assert.Equal("不吃辣", loaded!.Value);
        Assert.Equal("喜欢川菜", Assert.Single(loaded.History).Value);
        Assert.False(File.Exists(FilePath + ".tmp"));
    }

    [Fact]
    public async Task ParallelPuts_AreAllKept()
    {
        var store = CreateStore();

        await Task.WhenAll(Enumerable.Range(1, 25).Select(number =>
            store.PutAsync(Preferences, $"k{number}", $"value {number}", MemoryKind.Semantic, CancellationToken.None)));

        Assert.Equal(25, (await store.ListAsync(Preferences, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task ACorruptFile_ThrowsInvalidDataExceptionWithThePath()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, "[ 这不是合法的内容");

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CreateStore().GetAsync(Preferences, "food", CancellationToken.None));

        Assert.Contains(FilePath, exception.Message);
    }

    [Theory]
    [InlineData(new string[0], "k")]
    [InlineData(new[] { "u1", " " }, "k")]
    [InlineData(new[] { "u1" }, "")]
    public async Task Put_EmptyNamespaceSegmentOrKey_Throws(string[] @namespace, string key)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            CreateStore().PutAsync(@namespace, key, "v", MemoryKind.Semantic, CancellationToken.None));
    }
}
