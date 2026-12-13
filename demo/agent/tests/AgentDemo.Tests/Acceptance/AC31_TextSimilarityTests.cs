using AgentDemo.Core.Evaluation;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-31")]
[Trait("Card", "L-61")]
public class AC31_TextSimilarityTests
{
    [Theory]
    [InlineData("kitten", "sitting", 3)]
    [InlineData("", "abc", 3)]
    [InlineData("abc", "", 3)]
    [InlineData("", "", 0)]
    [InlineData("abc", "abc", 0)]
    [InlineData("flaw", "lawn", 2)]
    [InlineData("ABC", "abc", 3)]
    [InlineData("退款", "退货款", 1)]
    public void LevenshteinDistance_CountsSingleCharacterEdits(string a, string b, int expected)
    {
        Assert.Equal(expected, TextSimilarity.LevenshteinDistance(a, b));
        Assert.Equal(expected, TextSimilarity.LevenshteinDistance(b, a));
    }

    [Fact]
    public void LevenshteinDistance_NullIsEmpty()
    {
        Assert.Equal(3, TextSimilarity.LevenshteinDistance(null, "abc"));
        Assert.Equal(0, TextSimilarity.LevenshteinDistance(null, null));
    }

    [Fact]
    public void LevenshteinDistance_WorksOnLongTexts()
    {
        var a = new string('a', 3000);
        var b = new string('a', 2990) + new string('b', 10);

        Assert.Equal(10, TextSimilarity.LevenshteinDistance(a, b));
    }

    [Fact]
    public void LevenshteinSimilarity_IsOneMinusDistanceOverTheLongerLength()
    {
        Assert.Equal(1.0 - 3.0 / 7.0, TextSimilarity.LevenshteinSimilarity("kitten", "sitting"), 10);
        Assert.Equal(1.0, TextSimilarity.LevenshteinSimilarity("abc", "abc"), 10);
    }

    [Fact]
    public void LevenshteinSimilarity_TwoEmptyTextsAreIdentical_OneEmptyIsDifferent()
    {
        Assert.Equal(1.0, TextSimilarity.LevenshteinSimilarity("", ""), 10);
        Assert.Equal(1.0, TextSimilarity.LevenshteinSimilarity(null, ""), 10);
        Assert.Equal(0.0, TextSimilarity.LevenshteinSimilarity("", "abc"), 10);
        Assert.Equal(0.0, TextSimilarity.LevenshteinSimilarity("abc", ""), 10);
    }

    [Fact]
    public void Jaccard_IsIntersectionOverUnion()
    {
        Assert.Equal(0.5, TextSimilarity.Jaccard("a b c", "b c d"), 10);
        Assert.Equal(1.0, TextSimilarity.Jaccard("a b", "b a"), 10);
        Assert.Equal(0.0, TextSimilarity.Jaccard("a b", "c d"), 10);
    }

    [Fact]
    public void Jaccard_TextsWithoutTokens()
    {
        Assert.Equal(1.0, TextSimilarity.Jaccard("", "  "), 10);
        Assert.Equal(0.0, TextSimilarity.Jaccard("", "a"), 10);
        Assert.Equal(1.0, TextSimilarity.Jaccard(null, null), 10);
    }

    [Fact]
    public void KeywordCoverage_IsTheShareOfKeywordsFound()
    {
        Assert.Equal(1.0, TextSimilarity.KeywordCoverage(["退款", "7 天"], "退款需要 7 天"), 10);
        Assert.Equal(0.5, TextSimilarity.KeywordCoverage(["退款", "30 天"], "退款需要 7 天"), 10);
        Assert.Equal(0.0, TextSimilarity.KeywordCoverage(["发票"], "退款需要 7 天"), 10);
    }

    [Fact]
    public void KeywordCoverage_IgnoresCase_AndEdgeCases()
    {
        Assert.Equal(1.0, TextSimilarity.KeywordCoverage(["HELLO"], "say hello"), 10);
        Assert.Equal(1.0, TextSimilarity.KeywordCoverage([], "x"), 10);
        Assert.Equal(1.0, TextSimilarity.KeywordCoverage([" "], "x"), 10);
        Assert.Equal(0.0, TextSimilarity.KeywordCoverage(["a"], null), 10);
    }

    [Theory]
    [InlineData("  Hello ", "hello", true)]
    [InlineData("Hello", "hello!", false)]
    [InlineData("", null, true)]
    [InlineData("a b", "a  b", false)]
    public void ExactMatch_IgnoresOuterWhiteSpaceAndCase(string? expected, string? actual, bool match)
    {
        Assert.Equal(match, TextSimilarity.ExactMatch(expected, actual));
    }
}
