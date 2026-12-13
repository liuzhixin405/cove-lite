using AgentDemo.Core.Text;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-22")]
[Trait("Card", "L-01")]
public class AC22_TextTokenizerTests
{
    [Fact]
    public void Tokenize_CjkText_ProducesOverlappingPairs()
    {
        Assert.Equal(["退款", "款政", "政策"], TextTokenizer.Tokenize("退款政策"));
    }

    [Fact]
    public void Tokenize_SingleCjkCharacter_IsOneToken()
    {
        Assert.Equal(["款"], TextTokenizer.Tokenize("款"));
    }

    [Fact]
    public void Tokenize_LatinWords_AreLowerCasedAndSplitOnPunctuation()
    {
        Assert.Equal(["refund", "policy"], TextTokenizer.Tokenize("refund-policy"));
        Assert.Equal(["http2"], TextTokenizer.Tokenize("HTTP2"));
    }

    [Fact]
    public void Tokenize_MixedText_KeepsOrderOfAppearance()
    {
        Assert.Equal(["退款", "款政", "政策", "refund", "policy"], TextTokenizer.Tokenize("退款政策 refund-policy"));
    }

    [Fact]
    public void Tokenize_CjkRunsSeparatedByPunctuation_DoNotPairAcrossTheSeparator()
    {
        Assert.Equal(["你好", "世界"], TextTokenizer.Tokenize("你好，世界"));
    }

    [Fact]
    public void Tokenize_KeepsDuplicates()
    {
        Assert.Equal(["a", "a", "b"], TextTokenizer.Tokenize("a A b"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!! ---")]
    public void Tokenize_NullEmptyOrOnlySeparators_ReturnsEmptyList(string? text)
    {
        Assert.Empty(TextTokenizer.Tokenize(text));
    }

    [Fact]
    public void UniqueTokens_RemovesDuplicates()
    {
        var tokens = TextTokenizer.UniqueTokens("a A b 退款退款");

        Assert.Equal(new HashSet<string> { "a", "b", "退款", "款退" }, tokens);
    }
}
