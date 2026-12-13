using AgentDemo.Core.Hitl;
using AgentDemo.Core.Memory;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-14")]
[Trait("Card", "L-26")]
public class AC14_MemoryToolsTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly JsonMemoryStore _store;
    private readonly FakeUserInteraction _user = new();

    public AC14_MemoryToolsTests()
    {
        _store = new JsonMemoryStore(Path.Combine(_workspace.Root, "memories.json"), new ManualTimeProvider());
    }

    public void Dispose() => _workspace.Dispose();

    private ToolContext Context(string? userId = null)
    {
        var context = TestToolContext.Create(_workspace, _user);
        if (userId != null)
        {
            context.State.Set("user:id", userId);
        }

        return context;
    }

    private Task<ToolResult> Save(string argumentsJson, string? userId = null) =>
        new SaveMemoryTool(_store).InvokeAsync(ToolArguments.Parse(argumentsJson), Context(userId), CancellationToken.None);

    private Task<ToolResult> Recall(string argumentsJson, string? userId = null) =>
        new RecallMemoryTool(_store).InvokeAsync(ToolArguments.Parse(argumentsJson), Context(userId), CancellationToken.None);

    [Fact]
    public async Task Save_StoresASemanticMemoryForTheLocalUser_ByDefault()
    {
        var result = await Save("""{"key":"food","value":"喜欢川菜"}""");

        Assert.True(result.Success);
        Assert.Contains("food", result.Output);
        var record = await _store.GetAsync(["local", "memories"], "food", CancellationToken.None);
        Assert.Equal(("喜欢川菜", MemoryKind.Semantic), (record!.Value, record.Kind));
        Assert.Empty(_user.ApprovalRequests);
    }

    [Fact]
    public async Task Save_UsesTheUserIdFromTheState()
    {
        await Save("""{"key":"food","value":"喜欢川菜","kind":"episodic"}""", userId: "u7");

        var record = await _store.GetAsync(["u7", "memories"], "food", CancellationToken.None);
        Assert.Equal(MemoryKind.Episodic, record!.Kind);
        Assert.Null(await _store.GetAsync(["local", "memories"], "food", CancellationToken.None));
    }

    [Theory]
    [InlineData("""{"key":"","value":"x"}""")]
    [InlineData("""{"key":"food","value":" "}""")]
    [InlineData("""{"key":"food","value":"x","kind":"magic"}""")]
    public async Task Save_BadArguments_AreInvalidArguments(string argumentsJson)
    {
        var result = await Save(argumentsJson);

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Empty(await _store.ListAsync(["local", "memories"], CancellationToken.None));
    }

    [Fact]
    public async Task Save_MissingValue_ThrowsToolArgumentException_ForTheRuntimeToConvert()
    {
        await Assert.ThrowsAsync<ToolArgumentException>(() => Save("""{"key":"food"}"""));
    }

    [Fact]
    public async Task Save_Procedural_AsksTheUser_AndSavesWhenAllowed()
    {
        _user.WillApprove(ApprovalAnswer.Allow);

        var result = await Save("""{"key":"style","value":"提交前先跑测试","kind":"procedural"}""");

        Assert.True(result.Success);
        var request = Assert.Single(_user.ApprovalRequests);
        Assert.Equal("save_memory", request.ToolName);
        Assert.Contains("提交前先跑测试", request.Summary);
        Assert.NotNull(await _store.GetAsync(["local", "memories"], "style", CancellationToken.None));
    }

    [Fact]
    public async Task Save_Procedural_WhenTheUserRefuses_SavesNothing_AndReportsDeniedByUser()
    {
        _user.WillApprove(ApprovalAnswer.Deny);

        var result = await Save("""{"key":"style","value":"提交前先跑测试","kind":"procedural"}""");

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.DeniedByUser, result.ErrorKind);
        Assert.Null(await _store.GetAsync(["local", "memories"], "style", CancellationToken.None));
    }

    [Fact]
    public async Task Recall_ListsTheMemoriesOnePerLine_BestFirst()
    {
        await _store.PutAsync(["local", "memories"], "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);
        await _store.PutAsync(["local", "memories"], "drink", "喜欢川菜配茶", MemoryKind.Episodic, CancellationToken.None);

        var result = await Recall("""{"query":"川菜 配茶"}""");

        Assert.True(result.Success);
        Assert.Equal("- [Episodic] drink: 喜欢川菜配茶\n- [Semantic] food: 喜欢川菜", result.Output);
    }

    [Fact]
    public async Task Recall_OnlyLooksAtTheMemoriesOfTheCurrentUser()
    {
        await _store.PutAsync(["u1", "memories"], "food", "喜欢川菜", MemoryKind.Semantic, CancellationToken.None);

        var otherUser = await Recall("""{"query":"川菜"}""", userId: "u2");
        var owner = await Recall("""{"query":"川菜"}""", userId: "u1");

        Assert.Equal("没有相关记忆", otherUser.Output);
        Assert.Contains("food", owner.Output);
    }

    [Fact]
    public async Task Recall_TopKLimitsTheLines_AndNothingFoundIsNotAnError()
    {
        for (var number = 1; number <= 4; number++)
        {
            await _store.PutAsync(["local", "memories"], $"k{number}", "川菜", MemoryKind.Semantic, CancellationToken.None);
        }

        var limited = await Recall("""{"query":"川菜","top_k":2}""");
        var none = await Recall("""{"query":"完全无关的话题"}""");

        Assert.Equal(2, limited.Output.Split('\n').Length);
        Assert.True(none.Success);
        Assert.Equal("没有相关记忆", none.Output);
    }

    [Fact]
    public async Task Recall_DefaultTopKIsFive_AndABadTopKIsInvalid()
    {
        for (var number = 1; number <= 8; number++)
        {
            await _store.PutAsync(["local", "memories"], $"k{number}", "川菜", MemoryKind.Semantic, CancellationToken.None);
        }

        var defaulted = await Recall("""{"query":"川菜"}""");
        var invalid = await Recall("""{"query":"川菜","top_k":0}""");

        Assert.Equal(RecallMemoryTool.DefaultTopK, defaulted.Output.Split('\n').Length);
        Assert.Equal(ToolErrorKind.InvalidArguments, invalid.ErrorKind);
    }

    [Fact]
    public void ToolDefinitions_AreValid()
    {
        var save = new SaveMemoryTool(_store);
        var recall = new RecallMemoryTool(_store);

        Assert.Equal(("save_memory", ToolRisk.Write), (save.Name, save.Risk));
        Assert.Equal(("recall_memory", ToolRisk.ReadOnly), (recall.Name, recall.Risk));
        Assert.Empty(ToolArguments.Parse("""{"key":"a","value":"b"}""").Validate(save.ParametersSchema));
        Assert.NotEmpty(ToolArguments.Parse("""{"value":"b"}""").Validate(save.ParametersSchema));
        Assert.Empty(ToolArguments.Parse("""{"query":"a"}""").Validate(recall.ParametersSchema));
    }
}
