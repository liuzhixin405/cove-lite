using AgentDemo.Core.Evaluation;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-33")]
[Trait("Card", "L-63")]
public class AC33_LlmJudgeTests
{
    private const string Good = """{"overall_score":4,"rationale":"基本正确","detailed_feedback":["清楚","缺例子"],"concerns":[],"recommended_action":"accept"}""";

    private static ScriptedChatModel Model(params string[] replies) =>
        new(replies.Select(reply => ScriptedChatModel.Text(reply)).ToArray());

    private static LlmJudge Judge(AgentDemo.Core.Llm.IChatModel model, string rubric = "按准确性打分") => new(model, rubric);

    [Fact]
    public async Task AGoodReply_BecomesAVerdict()
    {
        var verdict = await Judge(Model(Good)).JudgeAsync("问", "答", null, CancellationToken.None);

        Assert.NotNull(verdict);
        Assert.Equal(4, verdict.OverallScore);
        Assert.Equal("基本正确", verdict.Rationale);
        Assert.Equal(new[] { "清楚", "缺例子" }, verdict.DetailedFeedback.ToArray());
        Assert.Empty(verdict.Concerns);
        Assert.Equal("accept", verdict.RecommendedAction);
    }

    [Fact]
    public async Task AReplyInACodeFence_IsAccepted_AndTheActionIsLowerCased()
    {
        var reply = "```json\n" + Good.Replace("accept", "REVISE") + "\n```";

        var verdict = await Judge(Model(reply)).JudgeAsync("问", "答", null, CancellationToken.None);

        Assert.Equal("revise", verdict!.RecommendedAction);
    }

    [Theory]
    [InlineData("""{"overall_score":0,"rationale":"x","detailed_feedback":[],"concerns":[],"recommended_action":"accept"}""")]
    [InlineData("""{"overall_score":6,"rationale":"x","detailed_feedback":[],"concerns":[],"recommended_action":"accept"}""")]
    [InlineData("""{"overall_score":3.5,"rationale":"x","detailed_feedback":[],"concerns":[],"recommended_action":"accept"}""")]
    [InlineData("""{"overall_score":"4","rationale":"x","detailed_feedback":[],"concerns":[],"recommended_action":"accept"}""")]
    [InlineData("""{"rationale":"x","detailed_feedback":[],"concerns":[],"recommended_action":"accept"}""")]
    [InlineData("""{"overall_score":4,"detailed_feedback":[],"concerns":[],"recommended_action":"accept"}""")]
    [InlineData("""{"overall_score":4,"rationale":"x","concerns":[],"recommended_action":"accept"}""")]
    [InlineData("""{"overall_score":4,"rationale":"x","detailed_feedback":[],"recommended_action":"accept"}""")]
    [InlineData("""{"overall_score":4,"rationale":"x","detailed_feedback":[],"concerns":[]}""")]
    [InlineData("""{"overall_score":4,"rationale":"x","detailed_feedback":[],"concerns":[],"recommended_action":"maybe"}""")]
    [InlineData("""{"overall_score":4,"rationale":"x","detailed_feedback":"一条","concerns":[],"recommended_action":"accept"}""")]
    [InlineData("""{"overall_score":4,"rationale":"x","detailed_feedback":[1],"concerns":[],"recommended_action":"accept"}""")]
    [InlineData("""{"overall_score":4,"rationale":5,"detailed_feedback":[],"concerns":[],"recommended_action":"accept"}""")]
    [InlineData("不是 JSON")]
    [InlineData("[1,2]")]
    [InlineData("")]
    public async Task AnInvalidReply_GivesNull_WithoutThrowing(string reply)
    {
        var verdict = await Judge(Model(reply)).JudgeAsync("问", "答", null, CancellationToken.None);

        Assert.Null(verdict);
    }

    [Fact]
    public async Task AFailingModelCall_GivesNull()
    {
        var verdict = await Judge(new ScriptedChatModel(ScriptedChatModel.Fail(503))).JudgeAsync("问", "答", null, CancellationToken.None);

        Assert.Null(verdict);
    }

    [Fact]
    public async Task TheRequest_HasTheDocumentedShape_WithoutAReference()
    {
        var model = Model(Good);

        await Judge(model, "按准确性打分").JudgeAsync("什么是 RAG", "检索增强生成", null, CancellationToken.None);

        var request = Assert.Single(model.Requests);
        Assert.True(request.JsonMode);
        Assert.Equal(0, request.Temperature);
        Assert.Equal(
            "你是评审员。请按评分标准评价回答。\n评分标准：\n按准确性打分\n问题：\n什么是 RAG\n回答：\n检索增强生成\n" +
            "只输出 JSON：{\"overall_score\":1到5的整数,\"rationale\":\"理由\",\"detailed_feedback\":[\"…\"],\"concerns\":[\"…\"],\"recommended_action\":\"accept\"|\"revise\"|\"reject\"}",
            Assert.Single(request.Messages).Content);
    }

    [Fact]
    public async Task AReference_IsAddedBeforeTheOutputFormat()
    {
        var model = Model(Good);

        await Judge(model).JudgeAsync("问", "答", "标准答案", CancellationToken.None);

        var text = model.Requests[0].Messages[0].Content;
        Assert.Contains("回答：\n答\n参考答案：\n标准答案\n只输出 JSON：", text);
    }

    [Fact]
    public async Task ABlankRubric_UsesTheDefault()
    {
        var model = Model(Good);

        await Judge(model, "  ").JudgeAsync("问", "答", null, CancellationToken.None);

        Assert.Contains("评分标准：\n" + LlmJudge.DefaultRubric + "\n问题：", model.Requests[0].Messages[0].Content);
    }

    [Fact]
    public async Task Cancelling_IsPassedOn()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Judge(new CancellingChatModel()).JudgeAsync("问", "答", null, source.Token));
    }

    [Fact]
    public void NullModel_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new LlmJudge(null!, "x"));
    }

    private sealed class CancellingChatModel : AgentDemo.Core.Llm.IChatModel
    {
        public string Name => "cancelling";

        public Task<AgentDemo.Core.Llm.ChatResponse> CompleteAsync(AgentDemo.Core.Llm.ChatRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("not reached");
        }
    }
}
