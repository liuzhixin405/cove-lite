using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Resources;
using AgentDemo.Core.Runtime;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-26")]
[Trait("Card", "L-47")]
public class AC26_BudgetTrackerTests
{
    private readonly ManualTimeProvider _clock = new();

    private BudgetTracker Create(
        int tokens = 0,
        int toolCalls = 0,
        int seconds = 0,
        decimal cost = 0,
        Dictionary<string, decimal>? prices = null) =>
        new(
            new BudgetOptions { MaxTotalTokens = tokens, MaxToolCalls = toolCalls, MaxWallClockSeconds = seconds, MaxCostUnits = cost },
            _clock,
            prices ?? []);

    [Fact]
    public void TokenLimit_IsReachedWithTheSecondCallOf600Tokens()
    {
        var budget = Create(tokens: 1000);

        budget.RecordModelCall(new TokenUsage(500, 100));
        Assert.False(budget.Check().Exceeded);
        budget.RecordModelCall(new TokenUsage(500, 100));

        var status = budget.Check();
        Assert.True(status.Exceeded);
        Assert.Equal(BudgetTracker.TokensReason, status.Reason);
    }

    [Fact]
    public void ExactlyAtTheLimit_CountsAsReached()
    {
        var budget = Create(tokens: 600);

        budget.RecordModelCall(new TokenUsage(500, 100));

        Assert.True(budget.Check().Exceeded);
    }

    [Fact]
    public void ToolCallLimit_IsReachedAfterTheLastAllowedCall()
    {
        var budget = Create(toolCalls: 2);

        budget.RecordToolCall();
        Assert.False(budget.Check().Exceeded);
        budget.RecordToolCall();

        Assert.Equal(BudgetTracker.ToolCallsReason, budget.Check().Reason);
    }

    [Fact]
    public void WallClockLimit_UsesTheInjectedClock_StartingAtCreation()
    {
        var budget = Create(seconds: 60);
        _clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(budget.Check().Exceeded);

        _clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(BudgetTracker.WallClockReason, budget.Check().Reason);
    }

    [Fact]
    public void CostIsTokensPer1000TimesThePriceOfTheProfile()
    {
        var budget = Create(cost: 1.0m, prices: new Dictionary<string, decimal> { ["strong"] = 0.4m, ["fast"] = 0.1m });

        budget.RecordModelCall(new TokenUsage(1000, 1000), "strong");
        Assert.Equal(0.8m, budget.Snapshot().CostUnits);
        Assert.False(budget.Check().Exceeded);
        budget.RecordModelCall(new TokenUsage(1000, 1000), "fast");

        Assert.Equal(1.0m, budget.Snapshot().CostUnits);
        Assert.Equal(BudgetTracker.CostReason, budget.Check().Reason);
    }

    [Fact]
    public void AProfileWithoutAPrice_CostsNothing_AndTheOneArgumentOverloadAddsNoCost()
    {
        var budget = Create(prices: new Dictionary<string, decimal> { ["strong"] = 0.4m });

        budget.RecordModelCall(new TokenUsage(1000, 0), "unknown");
        budget.RecordModelCall(new TokenUsage(1000, 0));

        Assert.Equal(0m, budget.Snapshot().CostUnits);
        Assert.Equal(2000, budget.Snapshot().TotalTokens);
    }

    [Fact]
    public void ZeroMeansNoLimit_ForEveryKind()
    {
        var budget = Create();
        budget.RecordModelCall(new TokenUsage(10_000_000, 10_000_000), "strong");
        for (var call = 0; call < 1000; call++)
        {
            budget.RecordToolCall();
        }

        _clock.Advance(TimeSpan.FromDays(3));

        var status = budget.Check();
        Assert.False(status.Exceeded);
        Assert.Null(status.Reason);
    }

    [Fact]
    public void WhenSeveralLimitsAreReached_TheFirstInTheOrderTokensToolsClockCostIsReported()
    {
        var budget = Create(tokens: 1, toolCalls: 1, seconds: 1, cost: 0.001m, prices: new Dictionary<string, decimal> { ["s"] = 1m });
        budget.RecordModelCall(new TokenUsage(100, 0), "s");
        budget.RecordToolCall();
        _clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(BudgetTracker.TokensReason, budget.Check().Reason);
    }

    [Fact]
    public void Snapshot_ShowsEverythingSoFar()
    {
        var budget = Create();
        budget.RecordModelCall(new TokenUsage(30, 20));
        budget.RecordToolCall();
        budget.RecordToolCall();
        _clock.Advance(TimeSpan.FromSeconds(7));

        var snapshot = budget.Snapshot();

        Assert.Equal(new BudgetSnapshot(50, 2, TimeSpan.FromSeconds(7), 0m), snapshot);
    }

    [Fact]
    public async Task ParallelRecording_LosesNothing()
    {
        var budget = Create();

        await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() =>
        {
            budget.RecordModelCall(new TokenUsage(1, 1), "s");
            budget.RecordToolCall();
        })));

        var snapshot = budget.Snapshot();
        Assert.Equal(400, snapshot.TotalTokens);
        Assert.Equal(200, snapshot.ToolCalls);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new BudgetTracker(null!, _clock, new Dictionary<string, decimal>()));
        Assert.Throws<ArgumentNullException>(() => new BudgetTracker(new BudgetOptions(), null!, new Dictionary<string, decimal>()));
        Assert.Throws<ArgumentNullException>(() => new BudgetTracker(new BudgetOptions(), _clock, null!));
    }
}

[Trait("AC", "AC-26")]
[Trait("Card", "L-48")]
public class AC26_ComplexityAndModelSelectorTests
{
    [Theory]
    [InlineData("今天几号", TaskComplexity.Simple)]
    [InlineData("你好", TaskComplexity.Simple)]
    [InlineData("请分析这个模块的依赖", TaskComplexity.Reasoning)]
    [InlineData("设计一个缓存", TaskComplexity.Reasoning)]
    [InlineData("重构登录", TaskComplexity.Reasoning)]
    [InlineData("证明这个命题", TaskComplexity.Reasoning)]
    [InlineData("Please REFACTOR this", TaskComplexity.Reasoning)]
    [InlineData("why is the sky blue", TaskComplexity.Reasoning)]
    [InlineData("", TaskComplexity.Simple)]
    [InlineData(null, TaskComplexity.Simple)]
    public void Rules_UseKeywords(string? input, TaskComplexity expected)
    {
        Assert.Equal(expected, ComplexityClassifier.ClassifyByRules(input));
    }

    [Fact]
    public void Rules_LongInputsAreReasoning_ButExactly400CharactersAreNot()
    {
        Assert.Equal(TaskComplexity.Reasoning, ComplexityClassifier.ClassifyByRules(new string('字', 401)));
        Assert.Equal(TaskComplexity.Simple, ComplexityClassifier.ClassifyByRules(new string('字', 400)));
    }

    [Fact]
    public async Task WithoutAModel_TheRulesDecide()
    {
        Assert.Equal(TaskComplexity.Reasoning, await ComplexityClassifier.ClassifyAsync("请分析", null, CancellationToken.None));
        Assert.Equal(TaskComplexity.Simple, await ComplexityClassifier.ClassifyAsync("你好", null, CancellationToken.None));
    }

    [Fact]
    public async Task TheModelsAnswerWins_OverTheRules()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"class":"reasoning"}"""),
            ScriptedChatModel.Text("""{"class":"SIMPLE"}"""));

        var first = await ComplexityClassifier.ClassifyAsync("你好", model, CancellationToken.None);
        var second = await ComplexityClassifier.ClassifyAsync("请分析一下", model, CancellationToken.None);

        Assert.Equal(TaskComplexity.Reasoning, first);
        Assert.Equal(TaskComplexity.Simple, second);
        var request = model.Requests[0];
        Assert.True(request.JsonMode);
        Assert.Equal(0, request.Temperature);
        Assert.Equal(
            "判断下面的任务是 simple（简单查询、闲聊、单步操作）还是 reasoning（需要分析、设计、多步推理）。只输出 JSON：{\"class\":\"simple\"|\"reasoning\"}\n任务：你好",
            request.Messages[0].Content);
    }

    [Theory]
    [InlineData("这不是 JSON")]
    [InlineData("""{"class":"medium"}""")]
    [InlineData("""{"other":1}""")]
    public async Task AnUnusableReply_FallsBackToTheRules(string reply)
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(reply));

        Assert.Equal(TaskComplexity.Reasoning, await ComplexityClassifier.ClassifyAsync("请设计方案", model, CancellationToken.None));
    }

    [Fact]
    public async Task AFailingModel_FallsBackToTheRules()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Fail(503));

        Assert.Equal(TaskComplexity.Reasoning, await ComplexityClassifier.ClassifyAsync("请设计方案", model, CancellationToken.None));
    }

    private static ModelsOptions Options() => new()
    {
        DefaultProfile = "main",
        Profiles =
        [
            new ModelProfileOptions { Name = "main", Tier = "other" },
            new ModelProfileOptions { Name = "quick", Tier = "fast" },
            new ModelProfileOptions { Name = "quick2", Tier = "fast" },
            new ModelProfileOptions { Name = "big", Tier = "STRONG" }
        ]
    };

    [Fact]
    public void TheTierDecidesTheProfile_FirstMatchWins_AndTierIsComparedIgnoringCase()
    {
        var selector = new ModelSelector(Options());

        Assert.Equal(("quick", (string?)null), selector.SelectProfile(TaskComplexity.Simple, null));
        Assert.Equal(("big", (string?)null), selector.SelectProfile(TaskComplexity.Reasoning, null));
    }

    [Fact]
    public void WithoutAMatchingTier_TheDefaultProfileIsUsed_WithoutAWarning()
    {
        var options = Options();
        options.Profiles.RemoveAll(profile => profile.Tier.Equals("fast", StringComparison.OrdinalIgnoreCase));

        var (name, warning) = new ModelSelector(options).SelectProfile(TaskComplexity.Simple, null);

        Assert.Equal("main", name);
        Assert.Null(warning);
    }

    [Fact]
    public void ARequestedProfile_IsUsedWhenItExists_IgnoringCase()
    {
        var (name, warning) = new ModelSelector(Options()).SelectProfile(TaskComplexity.Simple, "BIG");

        Assert.Equal("big", name);
        Assert.Null(warning);
    }

    [Fact]
    public void AnUnknownRequestedProfile_FallsBackToTheDefault_WithAWarning()
    {
        var (name, warning) = new ModelSelector(Options()).SelectProfile(TaskComplexity.Reasoning, "huge");

        Assert.Equal("main", name);
        Assert.Equal("档位 huge 不存在，使用默认档位 main", warning);
    }

    [Fact]
    public void ABlankRequest_IsNoRequest()
    {
        Assert.Equal("quick", new ModelSelector(Options()).SelectProfile(TaskComplexity.Simple, "  ").ProfileName);
    }

    [Fact]
    public void RoutingStats_CountAttemptsAndSuccessesPerProfileAndComplexity()
    {
        var selector = new ModelSelector(Options());
        selector.RecordOutcome("quick", TaskComplexity.Simple, true);
        selector.RecordOutcome("quick", TaskComplexity.Simple, false);
        selector.RecordOutcome("quick", TaskComplexity.Simple, true);
        selector.RecordOutcome("big", TaskComplexity.Reasoning, true);
        selector.RecordOutcome("big", TaskComplexity.Simple, false);

        var stats = selector.GetRoutingStats();

        Assert.Equal(
            new[] { ("big", TaskComplexity.Simple, 1, 0), ("big", TaskComplexity.Reasoning, 1, 1), ("quick", TaskComplexity.Simple, 3, 2) },
            stats.Select(stat => (stat.ProfileName, stat.Complexity, stat.Attempts, stat.Successes)).ToArray());
        Assert.Equal(2.0 / 3, stats[2].SuccessRate, 9);
        Assert.Empty(new ModelSelector(Options()).GetRoutingStats());
    }

    [Fact]
    public async Task RecordOutcome_IsThreadSafe()
    {
        var selector = new ModelSelector(Options());

        await Task.WhenAll(Enumerable.Range(0, 200).Select(index => Task.Run(() =>
            selector.RecordOutcome("quick", TaskComplexity.Simple, index % 2 == 0))));

        var stat = Assert.Single(selector.GetRoutingStats());
        Assert.Equal((200, 100), (stat.Attempts, stat.Successes));
    }

    [Fact]
    public void NullOptions_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new ModelSelector(null!));
    }
}
