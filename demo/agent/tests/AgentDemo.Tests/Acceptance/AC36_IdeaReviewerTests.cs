using AgentDemo.Core.Exploration;
using AgentDemo.Core.Llm;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-36")]
[Trait("Card", "L-74")]
public class AC36_IdeaReviewerTests
{
    private static readonly IReadOnlyList<(string Name, string Persona)> OneRole = [("审稿人", "你是审稿人。")];

    private static Idea Make() => new() { Id = "IDEA-001", Text = "用缓存减少模型调用" };

    private static string Review(int novelty = 8, int correctness = 7, int quality = 6, string summary = "不错") =>
        "{\"novelty\":" + novelty + ",\"correctness\":" + correctness + ",\"quality\":" + quality + ",\"summary\":\"" + summary + "\"}";

    [Fact]
    public async Task AValidReply_GivesOneReview_StoredOnTheIdea()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(Review(9, 8, 7, "  很新颖  ")));
        var reviewer = new IdeaReviewer(model, OneRole);
        var idea = Make();

        var reviews = await reviewer.ReviewAsync(idea, "如何降低成本", CancellationToken.None);

        var review = Assert.Single(reviews);
        Assert.Equal(new IdeaReview("审稿人", 9, 8, 7, "很新颖"), review);
        Assert.Equal(reviews, idea.Reviews);
        Assert.Equal(IdeaStatus.Active, idea.Status);
    }

    [Fact]
    public async Task EveryRole_GivesItsOwnReview_InTheOrderOfTheRoles()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(Review(1, 2, 3, "甲")), ScriptedChatModel.Text(Review(4, 5, 6, "乙")));
        var reviewer = new IdeaReviewer(model, [("甲", "persona 甲"), ("乙", "persona 乙")]);

        var reviews = await reviewer.ReviewAsync(Make(), "问题", CancellationToken.None);

        Assert.Equal(new[] { "甲", "乙" }, reviews.Select(review => review.Reviewer).ToArray());
        Assert.Equal("persona 甲", model.Requests[0].Messages[0].Content);
        Assert.Equal("persona 乙", model.Requests[1].Messages[0].Content);
    }

    [Fact]
    public async Task TheRequest_ContainsTheProblemAndTheIdea_AndAsksForJson()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(Review()));

        await new IdeaReviewer(model, OneRole).ReviewAsync(Make(), "如何降低成本", CancellationToken.None);

        var request = model.Requests[0];
        Assert.True(request.JsonMode);
        Assert.Contains("如何降低成本", request.Messages[1].Content);
        Assert.Contains("用缓存减少模型调用", request.Messages[1].Content);
        Assert.Contains("novelty", request.Messages[1].Content);
    }

    [Fact]
    public async Task ANonJsonReply_IsRetried_AndTheSecondTryCounts()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("我觉得很好"), ScriptedChatModel.Text(Review(5, 5, 5)));

        var reviews = await new IdeaReviewer(model, OneRole).ReviewAsync(Make(), "p", CancellationToken.None);

        Assert.Single(reviews);
        Assert.Equal(2, model.Requests.Count);
    }

    [Theory]
    [InlineData(0, 5, 5)]
    [InlineData(11, 5, 5)]
    [InlineData(5, -1, 5)]
    [InlineData(5, 5, 99)]
    public async Task AScoreOutsideOneToTen_IsInvalid(int novelty, int correctness, int quality)
    {
        var bad = ScriptedChatModel.Text(Review(novelty, correctness, quality));
        var model = new ScriptedChatModel(bad, bad, bad);
        var idea = Make();

        var reviews = await new IdeaReviewer(model, OneRole).ReviewAsync(idea, "p", CancellationToken.None);

        Assert.Empty(reviews);
        Assert.Equal(IdeaStatus.ReviewFailed, idea.Status);
    }

    [Fact]
    public async Task AMissingScore_IsInvalid()
    {
        var bad = ScriptedChatModel.Text("{\"novelty\":5,\"summary\":\"x\"}");
        var model = new ScriptedChatModel(bad, bad, bad);

        var reviews = await new IdeaReviewer(model, OneRole).ReviewAsync(Make(), "p", CancellationToken.None);

        Assert.Empty(reviews);
    }

    [Fact]
    public async Task ARoleThatFailsThreeTimes_IsSkipped_WhileTheOthersCount()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("x"), ScriptedChatModel.Text("y"), ScriptedChatModel.Text("z"),
            ScriptedChatModel.Text(Review(7, 7, 7, "乙")));
        var idea = Make();

        var reviews = await new IdeaReviewer(model, [("甲", "a"), ("乙", "b")]).ReviewAsync(idea, "p", CancellationToken.None);

        Assert.Equal("乙", Assert.Single(reviews).Reviewer);
        Assert.Equal(IdeaStatus.Active, idea.Status);
        Assert.Equal(4, model.Requests.Count);
    }

    [Fact]
    public async Task WhenEveryRoleFails_TheIdeaIsMarkedReviewFailed_WithoutReviews()
    {
        var bad = ScriptedChatModel.Text("kein JSON");
        var model = new ScriptedChatModel(bad, bad, bad, bad, bad, bad);
        var idea = Make();

        var reviews = await new IdeaReviewer(model, [("甲", "a"), ("乙", "b")]).ReviewAsync(idea, "p", CancellationToken.None);

        Assert.Empty(reviews);
        Assert.Empty(idea.Reviews);
        Assert.Equal(IdeaStatus.ReviewFailed, idea.Status);
    }

    [Fact]
    public async Task MaxAttempts_IsHonoured()
    {
        var bad = ScriptedChatModel.Text("nope");
        var model = new ScriptedChatModel(bad, bad, bad, bad);

        await new IdeaReviewer(model, OneRole, maxAttempts: 2).ReviewAsync(Make(), "p", CancellationToken.None);

        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task ANewReview_ReplacesTheOldReviews()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(Review(3, 3, 3, "neu")));
        var idea = Make();
        idea.Reviews = [new IdeaReview("alt", 1, 1, 1, "alt")];

        await new IdeaReviewer(model, OneRole).ReviewAsync(idea, "p", CancellationToken.None);

        Assert.Equal("neu", Assert.Single(idea.Reviews).Summary);
    }

    [Fact]
    public async Task AMissingSummary_BecomesAnEmptyText()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("{\"novelty\":5,\"correctness\":5,\"quality\":5}"));

        var reviews = await new IdeaReviewer(model, OneRole).ReviewAsync(Make(), "p", CancellationToken.None);

        Assert.Equal("", Assert.Single(reviews).Summary);
    }

    [Fact]
    public async Task AModelFailure_IsNotCaught()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Fail(500));

        await Assert.ThrowsAsync<ModelCallException>(() => new IdeaReviewer(model, OneRole).ReviewAsync(Make(), "p", CancellationToken.None));
    }

    [Fact]
    public async Task ACancelledToken_Throws()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();
        var model = new ScriptedChatModel(ScriptedChatModel.Text(Review()));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new IdeaReviewer(model, OneRole).ReviewAsync(Make(), "p", source.Token));
    }

    [Fact]
    public void TheDefaultRoles_AreThree_WithDistinctNames()
    {
        var roles = IdeaReviewer.DefaultReviewers;

        Assert.Equal(3, roles.Count);
        Assert.Equal(3, roles.Select(role => role.Name).Distinct().Count());
        Assert.All(roles, role => Assert.False(string.IsNullOrWhiteSpace(role.Persona)));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var model = new ScriptedChatModel();

        Assert.Throws<ArgumentNullException>(() => new IdeaReviewer(null!, OneRole));
        Assert.Throws<ArgumentException>(() => new IdeaReviewer(model, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => new IdeaReviewer(model, OneRole, 0));
    }
}
