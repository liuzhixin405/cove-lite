using AgentDemo.Core.Learning;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-15")]
[Trait("Card", "L-28")]
public class AC15_ExperienceStoreTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly ManualTimeProvider _clock = new();

    public void Dispose() => _workspace.Dispose();

    private string FilePath => Path.Combine(_workspace.Root, ".agent", "learning", "experiences.json");

    private ExperienceStore CreateStore() => new(FilePath);

    private static Experience Success(string id, string task, int feedback = 0, int minute = 0, string? lesson = null) => new(
        id, task, true, ["read_file", "write_file"], $"完成了：{task}", lesson, feedback,
        new DateTimeOffset(2026, 1, 1, 0, minute, 0, TimeSpan.Zero));

    private static Experience Failure(string id, string task, string? lesson, int minute = 0) => new(
        id, task, false, [], $"没做成：{task}", lesson, 0,
        new DateTimeOffset(2026, 1, 1, 0, minute, 0, TimeSpan.Zero));

    [Fact]
    public async Task ASimilarTask_FindsTheEarlierSuccess()
    {
        var store = CreateStore();
        await store.RecordAsync(Success("a", "给 Foo 类加单元测试"), CancellationToken.None);

        var found = await store.FindSimilarAsync("给 Bar 类加单元测试", 2, 0.2, CancellationToken.None);

        var experience = Assert.Single(found);
        Assert.Equal("a", experience.Id);
        Assert.Equal(new[] { "read_file", "write_file" }, experience.ToolsUsed.ToArray());
    }

    [Fact]
    public async Task AnUnrelatedTask_IsBelowTheThreshold()
    {
        var store = CreateStore();
        await store.RecordAsync(Success("a", "给 Foo 类加单元测试"), CancellationToken.None);

        Assert.Empty(await store.FindSimilarAsync("部署到服务器", 2, 0.2, CancellationToken.None));
    }

    [Fact]
    public async Task Similarity_IsTheJaccardOfTheUniqueTokens_BestFirst_AndLimitedByTopK()
    {
        var store = CreateStore();
        await store.RecordAsync(Success("half", "alpha beta gamma delta"), CancellationToken.None);
        await store.RecordAsync(Success("whole", "alpha beta"), CancellationToken.None);
        await store.RecordAsync(Success("third", "alpha x y z w"), CancellationToken.None);

        var all = await store.FindSimilarAsync("alpha beta", 10, 0.01, CancellationToken.None);
        var best = await store.FindSimilarAsync("alpha beta", 1, 0.01, CancellationToken.None);
        var strict = await store.FindSimilarAsync("alpha beta", 10, 0.6, CancellationToken.None);

        Assert.Equal(new[] { "whole", "half", "third" }, all.Select(e => e.Id).ToArray());
        Assert.Equal(new[] { "whole" }, best.Select(e => e.Id).ToArray());
        Assert.Equal(new[] { "whole" }, strict.Select(e => e.Id).ToArray());
    }

    [Fact]
    public async Task EqualSimilarity_NegativeFeedbackGoesLast_ThenNewerFirst()
    {
        var store = CreateStore();
        await store.RecordAsync(Success("liked-old", "fix the bug", feedback: 1, minute: 1), CancellationToken.None);
        await store.RecordAsync(Success("neutral-new", "fix the bug", minute: 5), CancellationToken.None);
        await store.RecordAsync(Success("disliked-newest", "fix the bug", feedback: -1, minute: 9), CancellationToken.None);

        var found = await store.FindSimilarAsync("fix the bug", 10, 0.1, CancellationToken.None);

        Assert.Equal(new[] { "neutral-new", "liked-old", "disliked-newest" }, found.Select(e => e.Id).ToArray());
    }

    [Fact]
    public async Task Failures_AreRecordedToo_AndRecordingTheSameIdReplacesTheEntry()
    {
        var store = CreateStore();
        await store.RecordAsync(Failure("f1", "deploy to server", "没有凭据"), CancellationToken.None);
        await store.RecordAsync(Failure("f1", "deploy to server", "网络不通"), CancellationToken.None);

        var found = await store.FindSimilarAsync("deploy to server", 5, 0.1, CancellationToken.None);

        var failure = Assert.Single(found);
        Assert.False(failure.Success);
        Assert.Equal("网络不通", failure.Lesson);
    }

    [Fact]
    public async Task SetFeedback_ChangesTheStoredRating_AndAnUnknownIdThrows()
    {
        var store = CreateStore();
        await store.RecordAsync(Success("a", "write the docs"), CancellationToken.None);

        await store.SetFeedbackAsync("a", -1, CancellationToken.None);
        var found = await store.FindSimilarAsync("write the docs", 1, 0.1, CancellationToken.None);

        Assert.Equal(-1, found[0].Feedback);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.SetFeedbackAsync("nope", 1, CancellationToken.None));
    }

    [Fact]
    public async Task ANewInstance_ReadsWhatTheFirstWrote()
    {
        await CreateStore().RecordAsync(Success("a", "write the docs", lesson: "先看目录"), CancellationToken.None);

        var found = await CreateStore().FindSimilarAsync("write the docs", 1, 0.1, CancellationToken.None);

        Assert.Equal(("a", "先看目录"), (found[0].Id, found[0].Lesson));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), found[0].At);
        Assert.False(File.Exists(FilePath + ".tmp"));
    }

    [Fact]
    public async Task ACorruptFile_ThrowsInvalidDataExceptionWithThePath()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, "{ 不是数组");

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CreateStore().FindSimilarAsync("x", 1, 0.1, CancellationToken.None));

        Assert.Contains(FilePath, exception.Message);
    }

    [Fact]
    public async Task NoFileYet_FindsNothing()
    {
        Assert.Empty(await CreateStore().FindSimilarAsync("anything", 3, 0.1, CancellationToken.None));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task ParallelRecords_AreAllKept()
    {
        var store = CreateStore();

        await Task.WhenAll(Enumerable.Range(1, 20).Select(number =>
            store.RecordAsync(Success($"id{number}", "same task text"), CancellationToken.None)));

        Assert.Equal(20, (await store.FindSimilarAsync("same task text", 50, 0.1, CancellationToken.None)).Count);
    }

    [Fact]
    public void FormatForPrompt_SeparatesSuccessesFromLessons()
    {
        var text = ExperienceStore.FormatForPrompt(
        [
            Success("a", "给 Foo 加测试"),
            Failure("b", "部署到服务器", "没有凭据"),
            Failure("c", "清理日志", null)
        ]);

        Assert.Equal(
            "成功经验：\n- 给 Foo 加测试：完成了：给 Foo 加测试（工具：read_file, write_file）\n" +
            "失败教训：\n- 部署到服务器：没做成：部署到服务器；教训：没有凭据\n- 清理日志：没做成：清理日志",
            text);
    }

    [Fact]
    public void FormatForPrompt_LeavesOutEmptyGroups_AndGivesAnEmptyStringForNothing()
    {
        Assert.Equal(string.Empty, ExperienceStore.FormatForPrompt([]));
        Assert.Equal(
            "失败教训：\n- 清理日志：没做成：清理日志",
            ExperienceStore.FormatForPrompt([Failure("c", "清理日志", null)]));
        Assert.StartsWith("成功经验：", ExperienceStore.FormatForPrompt([Success("a", "x")]));
        Assert.DoesNotContain("失败教训", ExperienceStore.FormatForPrompt([Success("a", "x")]));
    }
}
