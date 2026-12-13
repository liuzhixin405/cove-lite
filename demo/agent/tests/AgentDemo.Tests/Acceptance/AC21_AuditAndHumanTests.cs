using System.Text.Json.Nodes;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Learning;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-21")]
[Trait("Card", "L-58")]
public class AC21_AuditLogTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly ManualTimeProvider _clock = new();

    public void Dispose() => _workspace.Dispose();

    private string LogPath => Path.Combine(_workspace.Root, "logs", "audit.jsonl");

    private string[] Lines() => File.ReadAllText(LogPath).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task AppendAsync_WritesOneJsonLine_AndCreatesTheDirectory()
    {
        var log = new AuditLog(LogPath, _clock);

        await log.AppendAsync("input_blocked", "run-1", new JsonObject { ["reason"] = "prompt_injection" }, CancellationToken.None);

        var line = Assert.Single(Lines());
        var json = JsonNode.Parse(line)!.AsObject();
        Assert.Equal("input_blocked", json["category"]!.GetValue<string>());
        Assert.Equal("run-1", json["runId"]!.GetValue<string>());
        Assert.Equal("prompt_injection", json["data"]!["reason"]!.GetValue<string>());
        Assert.Equal(_clock.GetUtcNow(), DateTimeOffset.Parse(json["at"]!.GetValue<string>()));
    }

    [Fact]
    public async Task EntriesAreAppended_InOrder_WithTheClockOfEachCall()
    {
        var log = new AuditLog(LogPath, _clock);

        await log.AppendAsync("a", "r", new JsonObject(), CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await log.AppendAsync("b", "r", new JsonObject(), CancellationToken.None);

        var lines = Lines().Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.Equal(new[] { "a", "b" }, lines.Select(entry => entry["category"]!.GetValue<string>()).ToArray());
        Assert.Equal(TimeSpan.FromMinutes(5), DateTimeOffset.Parse(lines[1]["at"]!.GetValue<string>()) - DateTimeOffset.Parse(lines[0]["at"]!.GetValue<string>()));
    }

    [Fact]
    public async Task TheFile_HasNoBom_EndsWithANewline_AndKeepsChineseText()
    {
        await new AuditLog(LogPath, _clock).AppendAsync("x", "r", new JsonObject { ["note"] = "拦截了越狱" }, CancellationToken.None);

        var bytes = File.ReadAllBytes(LogPath);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Equal((byte)'\n', bytes[^1]);
        Assert.Contains("拦截了越狱", File.ReadAllText(LogPath));
    }

    [Fact]
    public async Task ConcurrentAppends_NeverMixUpLines()
    {
        var log = new AuditLog(LogPath, _clock);

        await Task.WhenAll(Enumerable.Range(0, 60).Select(index =>
            Task.Run(() => log.AppendAsync("c", "r" + index, new JsonObject { ["text"] = new string('字', 500) }, CancellationToken.None))));

        var lines = Lines();
        Assert.Equal(60, lines.Length);
        Assert.Equal(60, lines.Select(line => JsonNode.Parse(line)!["runId"]!.GetValue<string>()).Distinct().Count());
    }

    [Theory]
    [InlineData("", "r")]
    [InlineData(" ", "r")]
    [InlineData("c", "")]
    [InlineData("c", "  ")]
    public async Task ABlankCategoryOrRunId_Throws_AndNothingIsWritten(string category, string runId)
    {
        var log = new AuditLog(LogPath, _clock);

        await Assert.ThrowsAsync<ArgumentException>(() => log.AppendAsync(category, runId, new JsonObject(), CancellationToken.None));

        Assert.False(File.Exists(LogPath));
    }
}

[Trait("AC", "AC-21")]
[Trait("Card", "L-58")]
public class AC21_HumanToolsTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly ManualTimeProvider _clock = new();

    public void Dispose() => _workspace.Dispose();

    private string EscalationFile => Path.Combine(_workspace.Root, ".agent", "escalations.jsonl");

    [Fact]
    public async Task AskUser_ReturnsTheTrimmedAnswer_AndAsksTheQuestion()
    {
        var user = new FakeUserInteraction().WillAnswer("  用 SQLite  \n");
        var context = TestToolContext.Create(_workspace, user);

        var result = await new AskUserTool().InvokeAsync(ToolArguments.Parse("""{"question":"用哪个数据库？"}"""), context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("用 SQLite", result.Output);
        Assert.Equal(new[] { "用哪个数据库？" }, user.Questions.ToArray());
    }

    [Fact]
    public async Task AskUser_AnEmptyAnswer_GivesTheNoAnswerText()
    {
        var result = await new AskUserTool().InvokeAsync(ToolArguments.Parse("""{"question":"?"}"""), TestToolContext.Create(_workspace, new FakeUserInteraction()), CancellationToken.None);

        Assert.Equal("（用户没有回答）", result.Output);
    }

    [Fact]
    public async Task AskUser_ABlankQuestion_IsInvalid_AndNobodyIsAsked()
    {
        var user = new FakeUserInteraction();

        var result = await new AskUserTool().InvokeAsync(ToolArguments.Parse("""{"question":" "}"""), TestToolContext.Create(_workspace, user), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Empty(user.Questions);
    }

    [Fact]
    public async Task AskUser_AMissingQuestion_ThrowsToolArgumentException_ForTheRuntimeToConvert()
    {
        await Assert.ThrowsAsync<ToolArgumentException>(() =>
            new AskUserTool().InvokeAsync(ToolArguments.Parse("{}"), TestToolContext.Create(_workspace), CancellationToken.None));
    }

    [Fact]
    public void AskUserAndEscalate_AreReadOnly_WithTheDocumentedNames()
    {
        Assert.Equal(("ask_user", ToolRisk.ReadOnly), (new AskUserTool().Name, new AskUserTool().Risk));
        var escalate = new EscalateTool(_clock);
        Assert.Equal(("escalate", ToolRisk.ReadOnly), (escalate.Name, escalate.Risk));
    }

    [Fact]
    public async Task Escalate_AppendsALine_SetsTheStateKey_AndConfirms()
    {
        var context = TestToolContext.Create(_workspace);

        var result = await new EscalateTool(_clock).InvokeAsync(
            ToolArguments.Parse("""{"reason":"缺少部署权限","summary":"已完成构建"}"""), context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("已升级给人工处理：缺少部署权限", result.Output);
        Assert.Equal("true", context.State.Get("temp:escalated"));
        var json = JsonNode.Parse(File.ReadAllText(EscalationFile).TrimEnd('\n'))!.AsObject();
        Assert.Equal("缺少部署权限", json["reason"]!.GetValue<string>());
        Assert.Equal("已完成构建", json["summary"]!.GetValue<string>());
        Assert.Equal(_clock.GetUtcNow(), DateTimeOffset.Parse(json["at"]!.GetValue<string>()));
        Assert.Contains("缺少部署权限", File.ReadAllText(EscalationFile));
        Assert.Equal((byte)'\n', File.ReadAllBytes(EscalationFile)[^1]);
    }

    [Fact]
    public async Task Escalate_ASecondCall_AppendsASecondLine()
    {
        var context = TestToolContext.Create(_workspace);
        var tool = new EscalateTool(_clock);

        await tool.InvokeAsync(ToolArguments.Parse("""{"reason":"一"}"""), context, CancellationToken.None);
        await tool.InvokeAsync(ToolArguments.Parse("""{"reason":"二"}"""), context, CancellationToken.None);

        var lines = File.ReadAllText(EscalationFile).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal("", JsonNode.Parse(lines[0])!["summary"]!.GetValue<string>());
    }

    [Fact]
    public async Task Escalate_AMissingReason_ThrowsToolArgumentException_ForTheRuntimeToConvert()
    {
        await Assert.ThrowsAsync<ToolArgumentException>(() =>
            new EscalateTool(_clock).InvokeAsync(ToolArguments.Parse("""{"summary":"只有摘要"}"""), TestToolContext.Create(_workspace), CancellationToken.None));
    }

    [Fact]
    public async Task Escalate_ABlankReason_IsInvalid_AndNothingIsWritten()
    {
        var context = TestToolContext.Create(_workspace);

        var result = await new EscalateTool(_clock).InvokeAsync(ToolArguments.Parse("""{"reason":" "}"""), context, CancellationToken.None);

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.False(File.Exists(EscalationFile));
        Assert.Null(context.State.Get("temp:escalated"));
    }
}

[Trait("AC", "AC-21")]
[Trait("Card", "L-59")]
public class AC21_FeedbackStoreTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly ManualTimeProvider _clock = new();
    private readonly ExperienceStore _experiences;
    private readonly FeedbackStore _store;

    public AC21_FeedbackStoreTests()
    {
        _experiences = new ExperienceStore(Path.Combine(_workspace.Root, "experiences.json"));
        _store = new FeedbackStore(FilePath, _experiences, _clock);
    }

    public void Dispose() => _workspace.Dispose();

    private string FilePath => Path.Combine(_workspace.Root, "data", "feedback.jsonl");

    private Task AddExperience(string id) => _experiences.RecordAsync(
        new Experience(id, "读文件", true, ["read_file"], "完成", null, 0, _clock.GetUtcNow()), CancellationToken.None);

    [Fact]
    public async Task RecordAsync_WritesALine_AndPassesTheRatingToTheExperience()
    {
        await AddExperience("e1");

        await _store.RecordAsync("run-1", "e1", -1, "不对", CancellationToken.None);

        var json = JsonNode.Parse(File.ReadAllText(FilePath).TrimEnd('\n'))!.AsObject();
        Assert.Equal(("run-1", "e1", -1, "不对"), (json["runId"]!.GetValue<string>(), json["experienceId"]!.GetValue<string>(), json["rating"]!.GetValue<int>(), json["comment"]!.GetValue<string>()));
        var experience = (await _experiences.FindSimilarAsync("读文件", 5, 0.1, CancellationToken.None)).Single();
        Assert.Equal(-1, experience.Feedback);
    }

    [Fact]
    public async Task WithoutAnExperienceId_OnlyTheLineIsWritten_WithNulls()
    {
        await _store.RecordAsync("run-2", null, 1, null, CancellationToken.None);

        var json = JsonNode.Parse(File.ReadAllText(FilePath).TrimEnd('\n'))!.AsObject();
        Assert.Null(json["experienceId"]);
        Assert.Null(json["comment"]);
        Assert.Equal(1, json["rating"]!.GetValue<int>());
        Assert.False(File.Exists(Path.Combine(_workspace.Root, "experiences.json")));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-2)]
    public async Task ARatingOutsideMinusOneToOne_Throws_AndNothingIsWritten(int rating)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.RecordAsync("r", null, rating, null, CancellationToken.None));

        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task ABlankRunId_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _store.RecordAsync(" ", null, 0, null, CancellationToken.None));
    }

    [Fact]
    public async Task AnUnknownExperienceId_Throws_AndNothingIsWritten()
    {
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _store.RecordAsync("r", "nope", 1, null, CancellationToken.None));

        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task ListAsync_ReturnsTheNewestFirst_AtMostTheLimit()
    {
        foreach (var index in Enumerable.Range(1, 4))
        {
            await _store.RecordAsync("run-" + index, null, 0, "c" + index, CancellationToken.None);
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        var entries = await _store.ListAsync(3, CancellationToken.None);

        Assert.Equal(new[] { "run-4", "run-3", "run-2" }, entries.Select(entry => entry.RunId).ToArray());
        Assert.Equal("c4", entries[0].Comment);
        Assert.True(entries[0].At > entries[1].At);
    }

    [Fact]
    public async Task ListAsync_WithoutAFile_IsEmpty()
    {
        Assert.Empty(await _store.ListAsync(5, CancellationToken.None));
    }

    [Fact]
    public async Task ListAsync_ABrokenLine_ThrowsWithThePathAndTheLineNumber()
    {
        await _store.RecordAsync("run-1", null, 0, null, CancellationToken.None);
        await File.AppendAllTextAsync(FilePath, "kaputt\n");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => _store.ListAsync(5, CancellationToken.None));

        Assert.Contains(FilePath, error.Message);
        Assert.Contains("2", error.Message);
    }

    [Fact]
    public async Task ListAsync_ALimitBelowOne_Throws()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.ListAsync(0, CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentRecords_AreAllWritten_OnSeparateLines()
    {
        await Task.WhenAll(Enumerable.Range(0, 30).Select(index =>
            Task.Run(() => _store.RecordAsync("run-" + index, null, 1, new string('字', 300), CancellationToken.None))));

        Assert.Equal(30, (await _store.ListAsync(100, CancellationToken.None)).Count);
    }
}
