using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Rag;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-23")]
[Trait("Card", "L-42")]
public class AC23_AgenticRetrieverTests : IAsyncLifetime
{
    private readonly TempWorkspace _workspace = new();
    private KnowledgeBase _knowledgeBase = null!;

    public async Task InitializeAsync()
    {
        _workspace.WriteFile("docs/refund-a.md", "# 退款\n\n普通商品退款时限是七天，申请后三个工作日到账。");
        _workspace.WriteFile("docs/refund-b.md", "# 退款\n\n普通商品退款时限是十四天，申请后五个工作日到账。");
        _workspace.WriteFile("docs/shipping.md", "# 发货\n\n订单支付后三天内发货。");
        File.SetLastWriteTimeUtc(_workspace.PathOf("docs/refund-a.md"), new DateTime(2025, 1, 10, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(_workspace.PathOf("docs/refund-b.md"), new DateTime(2026, 2, 20, 0, 0, 0, DateTimeKind.Utc));
        _knowledgeBase = new KnowledgeBase(
            _workspace.Root,
            new RagOptions { SourceDirectories = ["docs"], Extensions = [".md"] },
            Path.Combine(_workspace.Root, ".agent", "rag", "index.json"),
            new Chunker(800, 100),
            null);
        await _knowledgeBase.IndexAsync(CancellationToken.None);
    }

    public Task DisposeAsync()
    {
        _workspace.Dispose();
        return Task.CompletedTask;
    }

    private static ScriptedChatModel Model(params string[] replies) =>
        new(replies.Select(reply => ScriptedChatModel.Text(reply)).ToArray());

    [Fact]
    public async Task AQuestionIsBrokenIntoSubQueries_EachIsSearched_AndTheResultsAreMergedWithoutRepeats()
    {
        var model = Model("""{"sub_queries":["退款时限","发货 三天"]}""", """{"conflicts":[]}""");
        var retriever = new AgenticRetriever(_knowledgeBase, model);

        var result = await retriever.RetrieveAsync("比较退款时限和发货时间", 5, CancellationToken.None);

        Assert.Equal(new[] { "退款时限", "发货 三天" }, result.SubQueries.ToArray());
        var ids = result.Hits.Select(hit => hit.Chunk.Id).ToArray();
        Assert.Equal(ids.Distinct().Count(), ids.Length);
        Assert.Contains("docs/shipping.md#0", ids);
        Assert.Contains("docs/refund-a.md#0", ids);
        Assert.False(result.KnowledgeGap);
        var firstRequest = model.Requests[0];
        Assert.True(firstRequest.JsonMode);
        Assert.Equal(0, firstRequest.Temperature);
        Assert.Contains("比较退款时限和发货时间", firstRequest.Messages[^1].Content);
    }

    [Fact]
    public async Task SubQueriesAreLimitedToFour_BlankAndRepeatedOnesDropped()
    {
        var model = Model("""{"sub_queries":["退款时限"," ","退款时限","发货","订单","三天","到账"]}""", """{"conflicts":[]}""");
        var retriever = new AgenticRetriever(_knowledgeBase, model);

        var result = await retriever.RetrieveAsync("问题", 5, CancellationToken.None);

        Assert.Equal(new[] { "退款时限", "发货", "订单", "三天" }, result.SubQueries.ToArray());
    }

    [Theory]
    [InlineData("这不是 JSON")]
    [InlineData("""{"sub_queries":[]}""")]
    [InlineData("""{"other":1}""")]
    public async Task AReplyThatCannotBeUsed_FallsBackToTheQuestionItself(string reply)
    {
        var retriever = new AgenticRetriever(_knowledgeBase, Model(reply, """{"conflicts":[]}"""));

        var result = await retriever.RetrieveAsync("发货时间", 5, CancellationToken.None);

        Assert.Equal(new[] { "发货时间" }, result.SubQueries.ToArray());
        Assert.Contains(result.Hits, hit => hit.Chunk.Id == "docs/shipping.md#0");
    }

    [Fact]
    public async Task HitsFromTwoFiles_AreCheckedForConflicts_AndTheNewerChunkComesFirst()
    {
        var model = Model(
            """{"sub_queries":["退款时限"]}""",
            """{"conflicts":[{"chunks":["docs/refund-a.md#0","docs/refund-b.md#0"],"description":"退款时限一处写七天，一处写十四天"}]}""");
        var retriever = new AgenticRetriever(_knowledgeBase, model);

        var result = await retriever.RetrieveAsync("退款需要几天", 5, CancellationToken.None);

        Assert.Equal(new[] { "退款时限一处写七天，一处写十四天" }, result.Conflicts.ToArray());
        Assert.Equal("docs/refund-b.md#0", result.Hits[0].Chunk.Id);
        Assert.Equal("docs/refund-a.md#0", result.Hits[1].Chunk.Id);
        Assert.Equal(2, model.Requests.Count);
        Assert.Contains("docs/refund-a.md#0", model.Requests[1].Messages[^1].Content);
        Assert.Contains("十四天", model.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task HitsFromOneFileOnly_DoNotCostAConflictCheck()
    {
        var model = Model("""{"sub_queries":["发货"]}""");
        var retriever = new AgenticRetriever(_knowledgeBase, model);

        var result = await retriever.RetrieveAsync("发货", 5, CancellationToken.None);

        Assert.Single(model.Requests);
        Assert.Empty(result.Conflicts);
    }

    [Fact]
    public async Task ConflictReplyThatCannotBeRead_MeansNoConflicts_AndUnknownChunkIdsAreIgnored()
    {
        var unreadable = new AgenticRetriever(_knowledgeBase, Model("""{"sub_queries":["退款时限"]}""", "乱码"));
        var unknownIds = new AgenticRetriever(_knowledgeBase, Model(
            """{"sub_queries":["退款时限"]}""",
            """{"conflicts":[{"chunks":["docs/ghost.md#0"],"description":"不存在的块"}]}"""));

        var first = await unreadable.RetrieveAsync("退款", 5, CancellationToken.None);
        var second = await unknownIds.RetrieveAsync("退款", 5, CancellationToken.None);

        Assert.Empty(first.Conflicts);
        Assert.Empty(second.Hits.Where(hit => hit.Chunk.Id == "docs/ghost.md#0"));
    }

    [Fact]
    public async Task NothingFound_IsAKnowledgeGap_WithoutAConflictCheck()
    {
        var model = Model("""{"sub_queries":["量子纠缠"]}""");
        var retriever = new AgenticRetriever(_knowledgeBase, model);

        var result = await retriever.RetrieveAsync("量子纠缠", 5, CancellationToken.None);

        Assert.True(result.KnowledgeGap);
        Assert.Empty(result.Hits);
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task TopK_LimitsTheMergedHits()
    {
        var retriever = new AgenticRetriever(_knowledgeBase, Model("""{"sub_queries":["退款时限","发货"]}""", """{"conflicts":[]}"""));

        var result = await retriever.RetrieveAsync("x", 2, CancellationToken.None);

        Assert.Equal(2, result.Hits.Count);
    }

    [Fact]
    public async Task AFailingModel_IsNotCaught()
    {
        var retriever = new AgenticRetriever(_knowledgeBase, new ScriptedChatModel(ScriptedChatModel.Fail(503)));

        await Assert.ThrowsAsync<ModelCallException>(() => retriever.RetrieveAsync("退款", 5, CancellationToken.None));
    }

    private Task<ToolResult> Search(ScriptedChatModel model, string argumentsJson)
    {
        var tool = new KnowledgeSearchTool(new AgenticRetriever(_knowledgeBase, model));
        return tool.InvokeAsync(ToolArguments.Parse(argumentsJson), TestToolContext.Create(_workspace, new FakeUserInteraction()), CancellationToken.None);
    }

    [Fact]
    public async Task Tool_PrintsEveryPassageWithItsSourceAndDate_AndTheConflictAtTheEnd()
    {
        var model = Model(
            """{"sub_queries":["退款时限"]}""",
            """{"conflicts":[{"chunks":["docs/refund-a.md#0","docs/refund-b.md#0"],"description":"天数不一致"}]}""");

        var result = await Search(model, """{"query":"退款需要几天"}""");

        Assert.True(result.Success);
        var blocks = result.Output.Split("\n\n");
        Assert.Equal("[docs/refund-b.md#0]（2026-02-20）普通商品退款时限是十四天，申请后五个工作日到账。", blocks[0]);
        Assert.StartsWith("[docs/refund-a.md#0]（2025-01-10）", blocks[1]);
        Assert.Equal("冲突：天数不一致", blocks[^1]);
    }

    [Fact]
    public async Task Tool_NothingFound_SaysSo_InsteadOfReturningAnEmptyString()
    {
        var result = await Search(Model("""{"sub_queries":["量子纠缠"]}"""), """{"query":"量子纠缠"}""");

        Assert.True(result.Success);
        Assert.Equal(KnowledgeSearchTool.NothingFoundText, result.Output);
        Assert.Equal("知识库中没有找到相关内容", result.Output);
    }

    [Fact]
    public async Task Tool_TopKDefaultsToFive_AndALowOneIsInvalid()
    {
        var invalid = await Search(Model(), """{"query":"退款","top_k":0}""");
        var limited = await Search(Model("""{"sub_queries":["退款时限","发货"]}""", """{"conflicts":[]}"""), """{"query":"x","top_k":1}""");

        Assert.Equal(ToolErrorKind.InvalidArguments, invalid.ErrorKind);
        Assert.Single(limited.Output.Split("\n\n"));
    }

    [Fact]
    public void Tool_Definition_IsValid()
    {
        var tool = new KnowledgeSearchTool(new AgenticRetriever(_knowledgeBase, Model()));

        Assert.Equal(("search_knowledge", ToolRisk.ReadOnly), (tool.Name, tool.Risk));
        Assert.Empty(ToolArguments.Parse("""{"query":"a"}""").Validate(tool.ParametersSchema));
        Assert.NotEmpty(ToolArguments.Parse("""{}""").Validate(tool.ParametersSchema));
    }
}
