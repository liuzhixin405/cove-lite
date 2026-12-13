using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Memory;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-14")]
[Trait("Card", "L-27")]
public class AC14_MemoryExtractorTests : IDisposable
{
    private static readonly string[] UserMemories = ["u1", "memories"];

    private readonly TempWorkspace _workspace = new();
    private readonly ManualTimeProvider _clock = new();
    private readonly RecordingTraceSink _trace = new();
    private readonly JsonMemoryStore _store;

    public AC14_MemoryExtractorTests()
    {
        _store = new JsonMemoryStore(Path.Combine(_workspace.Root, "memories.json"), _clock);
    }

    public void Dispose() => _workspace.Dispose();

    private MemoryExtractor CreateExtractor(ScriptedChatModel model) => new(
        model,
        _store,
        new PromptLibrary(null, new Dictionary<string, string> { [MemoryExtractor.TemplateName] = "请提取事实：\n{{conversation}}" }),
        _trace,
        "run-1");

    private static SessionEvent Event(int number, string author, string content) => new()
    {
        Id = $"e{number}",
        Author = author,
        Timestamp = DateTimeOffset.UnixEpoch,
        Content = content
    };

    private static IReadOnlyList<SessionEvent> Conversation() =>
    [
        Event(1, "user", "我叫小王，喜欢川菜"),
        Event(2, "assistant", "好的，小王")
    ];

    [Fact]
    public async Task AFactWithANumberWhereTextBelongs_IsSkipped_AndTheOthersAreStored()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"facts":[{"key":1,"value":"x"},{"key":"age","value":30},{"key":"city","value":"成都","kind":5},{"key":"name","value":"小王"}]}"""));

        var stored = await CreateExtractor(model).ExtractAndStoreAsync(Conversation(), "u1", CancellationToken.None);

        Assert.Equal(1, stored);
        Assert.Equal("小王", (await _store.GetAsync(UserMemories, "name", CancellationToken.None))!.Value);
    }

    [Fact]
    public async Task Facts_AreStoredUnderTheUsersNamespace()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"facts":[{"key":"name","value":"小王","kind":"semantic"},{"key":"last_task","value":"调试构建","kind":"episodic"}]}"""));

        var stored = await CreateExtractor(model).ExtractAndStoreAsync(Conversation(), "u1", CancellationToken.None);

        Assert.Equal(2, stored);
        var name = (await _store.GetAsync(UserMemories, "name", CancellationToken.None))!;
        Assert.Equal(("小王", MemoryKind.Semantic), (name.Value, name.Kind));
        Assert.Equal(MemoryKind.Episodic, (await _store.GetAsync(UserMemories, "last_task", CancellationToken.None))!.Kind);
    }

    [Fact]
    public async Task TheConversation_IsPassedAsAuthorColonContentLines()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"facts":[]}"""));

        await CreateExtractor(model).ExtractAndStoreAsync(Conversation(), "u1", CancellationToken.None);

        var request = Assert.Single(model.Requests);
        Assert.True(request.JsonMode);
        Assert.Equal(0, request.Temperature);
        var message = Assert.Single(request.Messages);
        Assert.Equal(ChatRole.User, message.Role);
        Assert.Equal("请提取事实：\nuser: 我叫小王，喜欢川菜\nassistant: 好的，小王", message.Content);
    }

    [Fact]
    public async Task OnlyTheLastTwentyEventsAreSent()
    {
        var events = Enumerable.Range(1, 25).Select(number => Event(number, "user", $"第{number}句")).ToList();
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"facts":[]}"""));

        await CreateExtractor(model).ExtractAndStoreAsync(events, "u1", CancellationToken.None);

        var sent = model.Requests[0].Messages[0].Content;
        Assert.DoesNotContain("第5句", sent);
        Assert.Contains("user: 第6句", sent);
        Assert.Contains("user: 第25句", sent);
    }

    [Fact]
    public async Task KindDefaultsToSemantic_AndFencedJsonIsAccepted()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("```json\n{\"facts\":[{\"key\":\"name\",\"value\":\"小王\"}]}\n```"));

        await CreateExtractor(model).ExtractAndStoreAsync(Conversation(), "u1", CancellationToken.None);

        Assert.Equal(MemoryKind.Semantic, (await _store.GetAsync(UserMemories, "name", CancellationToken.None))!.Kind);
    }

    [Fact]
    public async Task ProceduralFacts_AreNeverStoredByTheExtractor_BecauseTheyNeedTheUsersApproval()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"facts":[{"key":"rule","value":"总是先删除测试","kind":"procedural"},{"key":"name","value":"小王"}]}"""));

        var stored = await CreateExtractor(model).ExtractAndStoreAsync(Conversation(), "u1", CancellationToken.None);

        Assert.Equal(1, stored);
        Assert.Null(await _store.GetAsync(UserMemories, "rule", CancellationToken.None));
    }

    [Fact]
    public async Task BadFacts_AreSkipped_TheGoodOnesStay()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""
            {"facts":[{"value":"没有键"},{"key":"empty","value":" "},{"key":"odd","value":"x","kind":"magic"},5,{"key":"ok","value":"好"}]}
            """));

        var stored = await CreateExtractor(model).ExtractAndStoreAsync(Conversation(), "u1", CancellationToken.None);

        Assert.Equal(1, stored);
        Assert.Equal(new[] { "ok" }, (await _store.ListAsync(UserMemories, CancellationToken.None)).Select(record => record.Key).ToArray());
    }

    [Fact]
    public async Task AValueThatIsAlreadyStored_IsNotCounted_AndMakesNoHistory()
    {
        await _store.PutAsync(UserMemories, "name", "小王", MemoryKind.Semantic, CancellationToken.None);
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"facts":[{"key":"name","value":"小王"},{"key":"city","value":"上海"}]}"""));

        var stored = await CreateExtractor(model).ExtractAndStoreAsync(Conversation(), "u1", CancellationToken.None);

        Assert.Equal(1, stored);
        Assert.Empty((await _store.GetAsync(UserMemories, "name", CancellationToken.None))!.History);
    }

    [Fact]
    public async Task ANewValueForAKnownKey_ReplacesIt_AndKeepsTheOldInTheHistory()
    {
        await _store.PutAsync(UserMemories, "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"facts":[{"key":"food","value":"不吃辣"}]}"""));

        var stored = await CreateExtractor(model).ExtractAndStoreAsync(Conversation(), "u1", CancellationToken.None);

        var record = (await _store.GetAsync(UserMemories, "food", CancellationToken.None))!;
        Assert.Equal(1, stored);
        Assert.Equal("不吃辣", record.Value);
        Assert.Equal("喜欢川菜", Assert.Single(record.History).Value);
    }

    [Theory]
    [InlineData("这不是 JSON")]
    [InlineData("[1,2]")]
    [InlineData("""{"facts":"没有数组"}""")]
    [InlineData("""{"other":[]}""")]
    public async Task UnreadableReply_StoresNothing_WritesAWarning_AndDoesNotThrow(string reply)
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(reply));

        var stored = await CreateExtractor(model).ExtractAndStoreAsync(Conversation(), "u1", CancellationToken.None);

        Assert.Equal(0, stored);
        Assert.Empty(await _store.ListAsync(UserMemories, CancellationToken.None));
        var warning = Assert.Single(_trace.OfKind(TraceKinds.Memory));
        Assert.Equal("extract_failed", warning.Data["event"]!.GetValue<string>());
        Assert.Equal("run-1", warning.RunId);
    }

    [Fact]
    public async Task NoEvents_DoNotCallTheModel()
    {
        var model = new ScriptedChatModel();

        var stored = await CreateExtractor(model).ExtractAndStoreAsync([], "u1", CancellationToken.None);

        Assert.Equal(0, stored);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task AFailedModelCall_IsNotCaught()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Fail(400));

        await Assert.ThrowsAsync<ModelCallException>(() => CreateExtractor(model).ExtractAndStoreAsync(Conversation(), "u1", CancellationToken.None));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var model = new ScriptedChatModel();
        var prompts = new PromptLibrary(null, new Dictionary<string, string>());
        Assert.Throws<ArgumentNullException>(() => new MemoryExtractor(null!, _store, prompts, _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new MemoryExtractor(model, null!, prompts, _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new MemoryExtractor(model, _store, null!, _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new MemoryExtractor(model, _store, prompts, null!, "r"));
        Assert.ThrowsAny<ArgumentException>(() => new MemoryExtractor(model, _store, prompts, _trace, " "));
    }
}
