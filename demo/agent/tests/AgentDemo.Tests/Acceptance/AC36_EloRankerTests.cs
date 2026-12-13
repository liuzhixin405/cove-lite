using AgentDemo.Core.Exploration;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-36")]
[Trait("Card", "L-73")]
public class AC36_EloRankerTests
{
    [Theory]
    [InlineData(1200, 1200, 1, 1216, 1184)]
    [InlineData(1200, 1200, 0, 1184, 1216)]
    [InlineData(1200, 1200, 0.5, 1200, 1200)]
    [InlineData(1400, 1200, 1, 1407.69, 1192.31)]
    [InlineData(1200, 1400, 1, 1224.31, 1375.69)]
    [InlineData(1500, 1000, 0.5, 1485.7, 1014.3)]
    public void Update_FollowsTheEloFormula_RoundedToTwoDecimals(double a, double b, double score, double expectedA, double expectedB)
    {
        var (newA, newB) = EloRanker.Update(a, b, score);

        Assert.Equal(expectedA, newA);
        Assert.Equal(expectedB, newB);
    }

    [Fact]
    public void Update_UsesTheGivenK()
    {
        var (newA, newB) = EloRanker.Update(1200, 1200, 1, k: 16);

        Assert.Equal((1208d, 1192d), (newA, newB));
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void Update_AScoreOutsideZeroToOne_Throws(double score)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => EloRanker.Update(1200, 1200, score));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Update_AKThatIsNotPositive_Throws(double k)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => EloRanker.Update(1200, 1200, 1, k));
    }

    private static Idea Make(string id, string text = "x", double rating = 1200, IdeaStatus status = IdeaStatus.Active) =>
        new() { Id = id, Text = text, Rating = rating, Status = status };

    [Fact]
    public async Task Tournament_ComparesEveryPairOnce_InIdOrder_WhateverTheOrderOfTheList()
    {
        var ideas = new[] { Make("C"), Make("A"), Make("B") };
        var pairs = new List<string>();

        await EloRanker.RunTournamentAsync(ideas, (a, b, _) =>
        {
            pairs.Add(a.Id + b.Id);
            return Task.FromResult(1d);
        }, CancellationToken.None);

        Assert.Equal(new[] { "AB", "AC", "BC" }, pairs.ToArray());
    }

    [Fact]
    public async Task Tournament_UpdatesTheRatings_PairAfterPair()
    {
        var a = Make("A");
        var b = Make("B");
        var c = Make("C");

        await EloRanker.RunTournamentAsync([a, b, c], (_, _, _) => Task.FromResult(1d), CancellationToken.None);

        Assert.Equal((1231.26, 1200.03, 1168.71), (a.Rating, b.Rating, c.Rating));
    }

    [Fact]
    public async Task Tournament_ADraw_KeepsEqualRatings()
    {
        var ideas = new[] { Make("A"), Make("B") };

        await EloRanker.RunTournamentAsync(ideas, (_, _, _) => Task.FromResult(0.5), CancellationToken.None);

        Assert.All(ideas, idea => Assert.Equal(1200, idea.Rating));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Tournament_FewerThanTwoIdeas_ComparesNothing(int count)
    {
        var ideas = Enumerable.Range(0, count).Select(index => Make($"I{index}")).ToList();
        var calls = 0;

        await EloRanker.RunTournamentAsync(ideas, (_, _, _) =>
        {
            calls++;
            return Task.FromResult(1d);
        }, CancellationToken.None);

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Tournament_DoesNotChangeTheGivenList()
    {
        var ideas = new List<Idea> { Make("B"), Make("A") };

        await EloRanker.RunTournamentAsync(ideas, (_, _, _) => Task.FromResult(1d), CancellationToken.None);

        Assert.Equal(new[] { "B", "A" }, ideas.Select(idea => idea.Id).ToArray());
    }

    [Fact]
    public async Task Tournament_ACancelledToken_StopsBeforeTheNextComparison()
    {
        using var source = new CancellationTokenSource();
        var calls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EloRanker.RunTournamentAsync(
            [Make("A"), Make("B"), Make("C")],
            async (_, _, token) =>
            {
                calls++;
                await source.CancelAsync();
                token.ThrowIfCancellationRequested();
                return 1d;
            },
            source.Token));

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Tournament_AScoreOutsideZeroToOne_Throws()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => EloRanker.RunTournamentAsync(
            [Make("A"), Make("B")], (_, _, _) => Task.FromResult(2d), CancellationToken.None));
    }
}

[Trait("AC", "AC-36")]
[Trait("Card", "L-73")]
public class AC36_IdeaDeduplicatorTests
{
    private static Idea Make(string id, string text, double rating = 1200, IdeaStatus status = IdeaStatus.Active) =>
        new() { Id = id, Text = text, Rating = rating, Status = status };

    [Fact]
    public void TwoIdeasWithJaccardOfAtLeastTheThreshold_AreMerged_KeepingTheBetterRated()
    {
        var weak = Make("IDEA-001", "use a cache for the model replies", rating: 1190);
        var strong = Make("IDEA-002", "use a cache for the model replies today", rating: 1230);

        var kept = IdeaDeduplicator.Deduplicate([weak, strong], threshold: 0.8);

        Assert.Equal(new[] { "IDEA-002" }, kept.Select(idea => idea.Id).ToArray());
        Assert.Equal((IdeaStatus.Merged, "IDEA-002"), (weak.Status, weak.MergedInto));
        Assert.Equal((IdeaStatus.Active, (string?)null), (strong.Status, strong.MergedInto));
    }

    [Fact]
    public void EqualRatings_KeepTheSmallerId()
    {
        var first = Make("IDEA-001", "alpha beta gamma delta");
        var second = Make("IDEA-002", "alpha beta gamma delta");

        IdeaDeduplicator.Deduplicate([second, first]);

        Assert.Equal(IdeaStatus.Active, first.Status);
        Assert.Equal((IdeaStatus.Merged, "IDEA-001"), (second.Status, second.MergedInto));
    }

    [Fact]
    public void ADifferentIdea_IsKept()
    {
        var a = Make("IDEA-001", "alpha beta gamma delta");
        var b = Make("IDEA-002", "one two three four");

        var kept = IdeaDeduplicator.Deduplicate([a, b]);

        Assert.Equal(2, kept.Count);
        Assert.All(kept, idea => Assert.Equal(IdeaStatus.Active, idea.Status));
    }

    [Fact]
    public void ASimilarityBelowTheThreshold_IsNotMerged_AndTheThresholdItselfIs()
    {
        // 3 of 4 distinct words are shared: Jaccard 0.75.
        var a = Make("IDEA-001", "a b c");
        var b = Make("IDEA-002", "a b c d");

        Assert.Equal(2, IdeaDeduplicator.Deduplicate([a, b], threshold: 0.8).Count);
        Assert.Single(IdeaDeduplicator.Deduplicate([a, b], threshold: 0.75));
        Assert.Equal(IdeaStatus.Merged, b.Status);
    }

    [Fact]
    public void IdeasThatAreNotActive_AreIgnored()
    {
        var failed = Make("IDEA-001", "alpha beta gamma delta", status: IdeaStatus.ReviewFailed);
        var active = Make("IDEA-002", "alpha beta gamma delta");
        var merged = Make("IDEA-003", "alpha beta gamma delta", status: IdeaStatus.Merged);

        var kept = IdeaDeduplicator.Deduplicate([failed, active, merged]);

        Assert.Equal(new[] { "IDEA-002" }, kept.Select(idea => idea.Id).ToArray());
        Assert.Equal(IdeaStatus.ReviewFailed, failed.Status);
        Assert.Null(active.MergedInto);
    }

    [Fact]
    public void AGroupOfThree_IsMergedIntoTheBestOne()
    {
        var ideas = new[]
        {
            Make("IDEA-001", "same words in every idea", rating: 1190),
            Make("IDEA-002", "same words in every idea", rating: 1250),
            Make("IDEA-003", "same words in every idea", rating: 1210)
        };

        var kept = IdeaDeduplicator.Deduplicate(ideas);

        Assert.Equal("IDEA-002", Assert.Single(kept).Id);
        Assert.All(new[] { ideas[0], ideas[2] }, idea => Assert.Equal("IDEA-002", idea.MergedInto));
    }

    [Fact]
    public void TheKeptIdeas_AreOrderedById()
    {
        var kept = IdeaDeduplicator.Deduplicate([Make("IDEA-003", "c c"), Make("IDEA-001", "a a"), Make("IDEA-002", "b b")]);

        Assert.Equal(new[] { "IDEA-001", "IDEA-002", "IDEA-003" }, kept.Select(idea => idea.Id).ToArray());
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.5)]
    public void ABadThreshold_Throws(double threshold)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => IdeaDeduplicator.Deduplicate([], threshold));
    }

    [Fact]
    public void NoIdeas_GiveNoKeptIdeas()
    {
        Assert.Empty(IdeaDeduplicator.Deduplicate([]));
    }
}
