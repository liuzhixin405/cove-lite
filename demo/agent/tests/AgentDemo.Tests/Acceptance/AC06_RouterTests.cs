using AgentDemo.Core.Llm;
using AgentDemo.Core.Routing;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-06")]
[Trait("Card", "L-17")]
public class AC06_RouterTests
{
    private static readonly Dictionary<string, string> Candidates = new()
    {
        ["booker"] = "预订机票和酒店",
        ["info"] = "回答一般问题",
        ["write"] = "创建或修改文件"
    };

    private static RuleRouter WriteRules() => new([("创建|新建|create", "write"), ("读|查看", "read")]);

    [Fact]
    public async Task RuleRouter_MatchingRule_ReturnsItsRouteFromSourceRule()
    {
        var decision = await WriteRules().RouteAsync("请新建一个 HTML 文件", CancellationToken.None);

        Assert.NotNull(decision);
        Assert.Equal("write", decision.Route);
        Assert.Equal(RouteSources.Rule, decision.Source);
        Assert.Equal("命中规则：创建|新建|create", decision.Reason);
    }

    [Fact]
    public async Task RuleRouter_IgnoresCase()
    {
        var decision = await WriteRules().RouteAsync("CREATE a page", CancellationToken.None);

        Assert.Equal("write", decision?.Route);
    }

    [Fact]
    public async Task RuleRouter_FirstMatchingRuleWins()
    {
        var decision = await WriteRules().RouteAsync("读完以后新建一个文件", CancellationToken.None);

        Assert.Equal("write", decision?.Route);
    }

    [Fact]
    public async Task RuleRouter_NoMatch_ReturnsNull()
    {
        Assert.Null(await new RuleRouter([("创建", "write")]).RouteAsync("你好", CancellationToken.None));
    }

    [Fact]
    public async Task RuleRouter_PatternTimingOut_CountsAsNotMatched_AndLaterRulesStillApply()
    {
        var router = new RuleRouter([("(a+)+$", "slow"), ("!", "bang")]);

        var decision = await router.RouteAsync(new string('a', 40) + "!", CancellationToken.None);

        Assert.Equal("bang", decision?.Route);
    }

    [Fact]
    public void RuleRouter_InvalidPattern_Throws()
    {
        Assert.ThrowsAny<ArgumentException>(() => new RuleRouter([("(", "x")]));
    }

    [Fact]
    public void RuleRouter_NullRules_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new RuleRouter(null!));
    }

    [Fact]
    public async Task RuleRouter_Cancelled_Throws()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WriteRules().RouteAsync("新建", cancellation.Token));
    }

    [Fact]
    public async Task LlmRouter_ReplyWithSpacesAndCapitals_IsTheCandidateFromSourceLlm()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(" Booker\n"));

        var decision = await new LlmRouter(model, Candidates, "clarify").RouteAsync("帮我订一张去上海的机票", CancellationToken.None);

        Assert.NotNull(decision);
        Assert.Equal("booker", decision.Route);
        Assert.Equal(RouteSources.Llm, decision.Source);
        Assert.Null(decision.Reason);
    }

    [Theory]
    [InlineData("<think>想一想</think>\"info\"。")]
    [InlineData("“info”")]
    [InlineData("`info`.")]
    [InlineData("<think>\n多行\n思考\n</think>\n'INFO'")]
    public async Task LlmRouter_StripsThinkingQuotesAndFullStops(string reply)
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(reply));

        var decision = await new LlmRouter(model, Candidates, "clarify").RouteAsync("今天天气", CancellationToken.None);

        Assert.Equal("info", decision?.Route);
        Assert.Equal(RouteSources.Llm, decision?.Source);
    }

    [Fact]
    public async Task LlmRouter_CandidateNamesAreComparedIgnoringCase_AndTheConfiguredNameIsReturned()
    {
        var candidates = new Dictionary<string, string> { ["CodeReview"] = "代码审查" };
        var model = new ScriptedChatModel(ScriptedChatModel.Text("codereview"));

        var decision = await new LlmRouter(model, candidates, "clarify").RouteAsync("看看这段代码", CancellationToken.None);

        Assert.Equal("CodeReview", decision?.Route);
    }

    [Fact]
    public async Task LlmRouter_ReplyNotACandidate_GivesTheFallbackRoute()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("xyz"));

        var decision = await new LlmRouter(model, Candidates, "clarify").RouteAsync("嗯", CancellationToken.None);

        Assert.NotNull(decision);
        Assert.Equal("clarify", decision.Route);
        Assert.Equal(RouteSources.Fallback, decision.Source);
        Assert.Equal("模型回复不在候选中：xyz", decision.Reason);
    }

    [Fact]
    public async Task LlmRouter_ModelCallFailing_GivesTheFallbackRoute()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Fail(503));

        var decision = await new LlmRouter(model, Candidates, "clarify").RouteAsync("嗯", CancellationToken.None);

        Assert.Equal("clarify", decision?.Route);
        Assert.Equal(RouteSources.Fallback, decision?.Source);
        Assert.Equal("模型调用失败：HTTP 503", decision?.Reason);
    }

    [Fact]
    public async Task LlmRouter_Prompt_ListsEveryCandidateAndAsksForOneName_AtTemperatureZero()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("info"));

        await new LlmRouter(model, Candidates, "clarify").RouteAsync("今天天气怎么样", CancellationToken.None);

        var request = Assert.Single(model.Requests);
        Assert.Equal(0, request.Temperature);
        Assert.Equal(2, request.Messages.Count);
        Assert.Equal(ChatRole.System, request.Messages[0].Role);
        Assert.Equal(
            "请判断用户的请求属于哪一类，只输出一个路由名，不要输出别的内容。\n可选的路由：\n- booker：预订机票和酒店\n- info：回答一般问题\n- write：创建或修改文件",
            request.Messages[0].Content);
        Assert.Equal(ChatRole.User, request.Messages[1].Role);
        Assert.Equal("今天天气怎么样", request.Messages[1].Content);
    }

    [Fact]
    public void LlmRouter_BadArguments_Throw()
    {
        var model = new ScriptedChatModel();
        Assert.Throws<ArgumentNullException>(() => new LlmRouter(null!, Candidates, "clarify"));
        Assert.Throws<ArgumentNullException>(() => new LlmRouter(model, null!, "clarify"));
        Assert.Throws<ArgumentException>(() => new LlmRouter(model, new Dictionary<string, string>(), "clarify"));
        Assert.ThrowsAny<ArgumentException>(() => new LlmRouter(model, Candidates, " "));
    }

    [Fact]
    public async Task CompositeRouter_RuleMatching_DoesNotCallTheModel()
    {
        var model = new ScriptedChatModel();
        var router = new CompositeRouter([WriteRules(), new LlmRouter(model, Candidates, "clarify")], "clarify");

        var decision = await router.RouteAsync("请新建一个 HTML 文件", CancellationToken.None);

        Assert.Equal("write", decision?.Route);
        Assert.Equal(RouteSources.Rule, decision?.Source);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task CompositeRouter_NoRuleMatching_AsksTheModel()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("booker"));
        var router = new CompositeRouter([WriteRules(), new LlmRouter(model, Candidates, "clarify")], "clarify");

        var decision = await router.RouteAsync("订机票", CancellationToken.None);

        Assert.Equal("booker", decision?.Route);
        Assert.Single(model.Requests);
    }
}
