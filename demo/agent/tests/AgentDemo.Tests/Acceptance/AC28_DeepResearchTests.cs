using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Rag;
using AgentDemo.Core.Reasoning;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-28")]
[Trait("Card", "L-46")]
public class AC28_DeepResearchTests
{
    private static readonly DateTimeOffset Modified = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly RecordingTraceSink _trace = new();
    private readonly List<IReadOnlyList<string>> _searched = [];

    private static Chunk MakeChunk(string id, string text) => new(id, id.Split('#')[0], text, "", Modified, 0);

    private static readonly Dictionary<string, Chunk> Corpus = new()
    {
        ["退款政策"] = MakeChunk("docs/refund.md#0", "退款七天内可申请。"),
        ["发货时间"] = MakeChunk("docs/shipping.md#0", "订单支付后三天内发货。"),
        ["运费标准"] = MakeChunk("docs/shipping.md#1", "运费统一十元，满九十九元包邮。"),
        ["隐私条款"] = MakeChunk("docs/privacy.md#0", "不会向第三方出售个人信息。")
    };

    private static PromptLibrary Prompts() => new(null, new Dictionary<string, string>
    {
        [DeepResearchWorkflow.QueryTemplateName] = "问题：{{question}}\n缺口：\n{{gaps}}\n最多 {{max_queries}} 个查询",
        [DeepResearchWorkflow.ReflectionTemplateName] = "问题：{{question}}\n证据：\n{{evidence}}",
        [DeepResearchWorkflow.ReportTemplateName] = "问题：{{question}}\n证据：\n{{evidence}}"
    });

    private Task<IReadOnlyList<IReadOnlyList<RetrievalHit>>> Retrieve(IReadOnlyList<string> queries, CancellationToken token)
    {
        _searched.Add(queries);
        IReadOnlyList<IReadOnlyList<RetrievalHit>> result = queries
            .Select(query => (IReadOnlyList<RetrievalHit>)(Corpus.TryGetValue(query, out var chunk) ? [new RetrievalHit(chunk, 1.0)] : []))
            .ToList();
        return Task.FromResult(result);
    }

    private DeepResearchWorkflow Create(ScriptedChatModel model, int maxRounds = 3, int maxQueries = 3) =>
        new(model, Retrieve, Prompts(), _trace, "run-1", maxRounds, maxQueries);

    private static ScriptedChatModel Model(params string[] replies) =>
        new(replies.Select(reply => ScriptedChatModel.Text(reply)).ToArray());

    private ScriptedChatModel TwoRoundScript(string report = "退款七天内 [docs/refund.md#0]，发货三天 [docs/shipping.md#0]，运费十元 [docs/shipping.md#1]。") => Model(
        """{"queries":["退款政策","发货时间"]}""",
        """{"gaps":["缺少运费信息"],"sufficient":false}""",
        """{"queries":["运费标准"]}""",
        """{"gaps":[],"sufficient":true}""",
        report);

    [Fact]
    public async Task TwoRounds_TheSecondQueryTargetsTheGap_AndTheReportCitesFoundChunks()
    {
        var model = TwoRoundScript();

        var report = await Create(model).RunAsync("退款、发货和运费怎么规定？", CancellationToken.None);

        Assert.Equal(2, report.Rounds.Count);
        Assert.Equal(new[] { "退款政策", "发货时间" }, report.Rounds[0].Queries.ToArray());
        Assert.Equal(new[] { "运费标准" }, report.Rounds[1].Queries.ToArray());
        Assert.Equal(new[] { "缺少运费信息" }, report.Rounds[0].Gaps.ToArray());
        Assert.Empty(report.Rounds[1].Gaps);
        Assert.Equal(new[] { "docs/refund.md#0", "docs/shipping.md#0" }, report.Rounds[0].HitIds.ToArray());
        Assert.Equal(new[] { "docs/refund.md#0", "docs/shipping.md#0", "docs/shipping.md#1" }, report.Citations.ToArray());
        Assert.Empty(report.UnresolvedGaps);
        Assert.Contains("[docs/shipping.md#1]", report.Markdown);
        Assert.DoesNotContain(DeepResearchWorkflow.UnverifiedCitation, report.Markdown);
        Assert.Equal(new[] { 2, 1 }, _searched.Select(queries => queries.Count).ToArray());
    }

    [Fact]
    public async Task ThePromptsCarryTheQuestionTheGapsAndTheEvidence()
    {
        var model = TwoRoundScript();

        await Create(model, maxQueries: 2).RunAsync("总问题", CancellationToken.None);

        Assert.Equal("问题：总问题\n缺口：\n\n最多 2 个查询", model.Requests[0].Messages[0].Content);
        Assert.Equal(
            "问题：总问题\n证据：\n[docs/refund.md#0] 退款七天内可申请。\n\n[docs/shipping.md#0] 订单支付后三天内发货。",
            model.Requests[1].Messages[0].Content);
        Assert.Equal("问题：总问题\n缺口：\n- 缺少运费信息\n最多 2 个查询", model.Requests[2].Messages[0].Content);
        Assert.Contains("[docs/shipping.md#1] 运费统一十元，满九十九元包邮。", model.Requests[3].Messages[0].Content);
        Assert.Contains("[docs/shipping.md#1] 运费统一十元", model.Requests[4].Messages[0].Content);
    }

    [Fact]
    public async Task RequestModes_QueriesAndReflectionAreJson_TheReportIsFreeText()
    {
        var model = TwoRoundScript();

        await Create(model).RunAsync("问", CancellationToken.None);

        Assert.Equal(new[] { true, true, true, true, false }, model.Requests.Select(request => request.JsonMode).ToArray());
        Assert.Equal(new double?[] { 0, 0, 0, 0, 0.2 }, model.Requests.Select(request => request.Temperature).ToArray());
    }

    [Fact]
    public async Task ACitationOfAChunkThatWasNeverFound_IsMarkedUnverified()
    {
        var model = Model(
            """{"queries":["退款政策"]}""",
            """{"gaps":[],"sufficient":true}""",
            "退款七天 [docs/refund.md#0]，赔偿三倍 [docs/ghost.md#3]。");

        var report = await Create(model).RunAsync("问", CancellationToken.None);

        Assert.Equal("退款七天 [docs/refund.md#0]，赔偿三倍 [未核实]。", report.Markdown);
        Assert.Equal(new[] { "docs/refund.md#0" }, report.Citations.ToArray());
    }

    [Fact]
    public async Task MaxRoundsOne_StopsAfterOneRound_AndTheReportListsTheOpenGaps()
    {
        var model = Model(
            """{"queries":["退款政策"]}""",
            """{"gaps":["缺少运费信息","缺少发票规则"],"sufficient":false}""",
            "退款七天 [docs/refund.md#0]。");

        var report = await Create(model, maxRounds: 1).RunAsync("问", CancellationToken.None);

        Assert.Single(report.Rounds);
        Assert.Equal(new[] { "缺少运费信息", "缺少发票规则" }, report.UnresolvedGaps.ToArray());
        Assert.EndsWith("\n\n未解决的缺口：\n- 缺少运费信息\n- 缺少发票规则", report.Markdown);
        Assert.Equal(3, model.Requests.Count);
    }

    [Fact]
    public async Task ASufficientReflection_EndsTheResearchEarly()
    {
        var model = Model(
            """{"queries":["退款政策"]}""",
            """{"gaps":[],"sufficient":true}""",
            "报告 [docs/refund.md#0]");

        var report = await Create(model, maxRounds: 5).RunAsync("问", CancellationToken.None);

        Assert.Single(report.Rounds);
        Assert.Equal(3, model.Requests.Count);
    }

    [Fact]
    public async Task AReportCutOffAtTheOutputLimit_SaysSo_AndTheTraceMarksIt()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"queries":["退款政策"]}"""),
            ScriptedChatModel.Text("""{"gaps":[],"sufficient":true}"""),
            _ => new ChatResponse { Content = "退款七天内 [docs/refund.md#0]，另外", FinishReason = "length" });

        var report = await Create(model).RunAsync("问", CancellationToken.None);

        Assert.EndsWith(DeepResearchWorkflow.TruncatedReportNotice, report.Markdown);
        Assert.Equal(new[] { "docs/refund.md#0" }, report.Citations.ToArray());
        var reportEvent = _trace.Events.Single(traceEvent => traceEvent.Agent == DeepResearchWorkflow.WriterAgentName);
        Assert.True(reportEvent.Data["truncated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ACompleteReport_HasNoTruncationNotice()
    {
        var report = await Create(TwoRoundScript()).RunAsync("问", CancellationToken.None);

        Assert.DoesNotContain(DeepResearchWorkflow.TruncatedReportNotice, report.Markdown);
        var reportEvent = _trace.Events.Single(traceEvent => traceEvent.Agent == DeepResearchWorkflow.WriterAgentName);
        Assert.False(reportEvent.Data["truncated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task UnreadableQueryReply_UsesTheQuestionAsTheQuery_AndAnUnreadableReflectionCountsAsSufficient()
    {
        var model = Model("乱码", "也是乱码", "报告");

        var report = await Create(model).RunAsync("退款政策", CancellationToken.None);

        Assert.Equal(new[] { "退款政策" }, report.Rounds[0].Queries.ToArray());
        Assert.Single(report.Rounds);
        Assert.Empty(report.UnresolvedGaps);
    }

    [Fact]
    public async Task QueriesAreLimited_BlankAndRepeatedOnesDropped()
    {
        var model = Model(
            """{"queries":["退款政策"," ","退款政策","发货时间","运费标准","隐私条款"]}""",
            """{"gaps":[],"sufficient":true}""",
            "报告");

        var report = await Create(model, maxQueries: 3).RunAsync("问", CancellationToken.None);

        Assert.Equal(new[] { "退款政策", "发货时间", "运费标准" }, report.Rounds[0].Queries.ToArray());
    }

    [Fact]
    public async Task ChunksFoundTwice_AreKeptOnce_AndThinkingIsRemovedFromTheReport()
    {
        var model = Model(
            """{"queries":["退款政策"]}""",
            """{"gaps":["再查一次"],"sufficient":false}""",
            """{"queries":["退款政策"]}""",
            """{"gaps":[],"sufficient":true}""",
            "<think>想想</think>结论 [docs/refund.md#0]");

        var report = await Create(model).RunAsync("问", CancellationToken.None);

        Assert.Equal("结论 [docs/refund.md#0]", report.Markdown);
        Assert.Equal(new[] { "docs/refund.md#0" }, report.Citations.ToArray());
        var evidence = model.Requests[^1].Messages[0].Content;
        Assert.Equal(1, evidence.Split("[docs/refund.md#0]").Length - 1);
    }

    [Fact]
    public async Task EveryStepIsInTheTrace_QueriesHitsAndGaps()
    {
        await Create(TwoRoundScript()).RunAsync("问", CancellationToken.None);

        var plans = _trace.OfKind(TraceKinds.Plan).ToList();
        var searches = _trace.OfKind(TraceKinds.ToolCall).ToList();
        var reflections = _trace.OfKind(TraceKinds.Reflection).ToList();
        Assert.Equal(2, plans.Count);
        Assert.Equal(new[] { "退款政策", "发货时间" }, plans[0].Data["queries"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray());
        Assert.Equal(1, plans[0].Data["round"]!.GetValue<int>());
        Assert.Equal(2, searches[0].Data["hits"]!.GetValue<int>());
        Assert.Equal(2, reflections.Count);
        Assert.Equal("缺少运费信息", reflections[0].Data["gaps"]!.AsArray()[0]!.GetValue<string>());
        Assert.All(plans.Concat(searches).Concat(reflections), traceEvent => Assert.Equal("run-1", traceEvent.RunId));
    }

    [Fact]
    public async Task AFailingModelCall_IsNotCaught()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Fail(503));

        await Assert.ThrowsAsync<ModelCallException>(() => Create(model).RunAsync("问", CancellationToken.None));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var model = Model();
        Assert.Throws<ArgumentNullException>(() => new DeepResearchWorkflow(null!, Retrieve, Prompts(), _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new DeepResearchWorkflow(model, null!, Prompts(), _trace, "r"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DeepResearchWorkflow(model, Retrieve, Prompts(), _trace, "r", maxRounds: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DeepResearchWorkflow(model, Retrieve, Prompts(), _trace, "r", maxQueriesPerRound: 0));
        Assert.ThrowsAny<ArgumentException>(() => new DeepResearchWorkflow(model, Retrieve, Prompts(), _trace, " "));
    }
}
