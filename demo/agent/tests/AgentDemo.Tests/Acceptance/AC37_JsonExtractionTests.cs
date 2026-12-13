using AgentDemo.Core.Prompts;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-37")]
[Trait("Card", "L-02")]
public class AC37_JsonExtractionTests
{
    [Fact]
    public void TryExtract_FencedJsonWithProse_ReturnsTheFencedObject()
    {
        const string reply = "说明文字\n```json\n{\"a\":1}\n```\n结尾";

        Assert.True(JsonExtraction.TryExtract(reply, out var node, out var error));
        Assert.Equal("", error);
        Assert.Equal(1, node!["a"]!.GetValue<int>());
    }

    [Fact]
    public void TryExtract_FenceWithoutLanguage_Works()
    {
        Assert.True(JsonExtraction.TryExtract("```\n{\"b\":true}\n```", out var node, out _));
        Assert.True(node!["b"]!.GetValue<bool>());
    }

    [Fact]
    public void TryExtract_ObjectAfterProseWithoutFence_ReturnsFirstObject()
    {
        Assert.True(JsonExtraction.TryExtract("好的，结果：{\"a\":1} 以上。", out var node, out _));
        Assert.Equal(1, node!["a"]!.GetValue<int>());
    }

    [Fact]
    public void TryExtract_Array_ReturnsArray()
    {
        Assert.True(JsonExtraction.TryExtract("[1,2]", out var node, out _));
        Assert.Equal(2, node!.AsArray().Count);
    }

    [Fact]
    public void TryExtract_BraceInsideString_DoesNotBreakMatching()
    {
        Assert.True(JsonExtraction.TryExtract("结果：{\"a\":\"x}y\"}", out var node, out _));
        Assert.Equal("x}y", node!["a"]!.GetValue<string>());
    }

    [Fact]
    public void TryExtract_EscapedQuoteInsideString_DoesNotBreakMatching()
    {
        Assert.True(JsonExtraction.TryExtract("{\"a\":\"he said \\\"}\\\"\"}", out var node, out _));
        Assert.Equal("he said \"}\"", node!["a"]!.GetValue<string>());
    }

    [Fact]
    public void TryExtract_NestedObjects_ReturnsOuterObject()
    {
        Assert.True(JsonExtraction.TryExtract("{\"a\":{\"b\":[1,{\"c\":2}]}} trailing {\"x\":1}", out var node, out _));
        Assert.Equal(2, node!["a"]!["b"]![1]!["c"]!.GetValue<int>());
        Assert.Null(node["x"]);
    }

    [Fact]
    public void TryExtract_IncompleteJson_FailsWithIncompleteMessage()
    {
        Assert.False(JsonExtraction.TryExtract("{\"a\":", out var node, out var error));
        Assert.Null(node);
        Assert.Contains("不完整", error);
    }

    [Theory]
    [InlineData("没有 JSON")]
    [InlineData("")]
    [InlineData(null)]
    public void TryExtract_NoJson_FailsWithNotFoundMessage(string? text)
    {
        Assert.False(JsonExtraction.TryExtract(text, out var node, out var error));
        Assert.Null(node);
        Assert.Contains("未找到", error);
    }

    [Fact]
    public void TryExtract_BracesButInvalidJson_FailsWithoutThrowing()
    {
        Assert.False(JsonExtraction.TryExtract("{not json}", out var node, out var error));
        Assert.Null(node);
        Assert.NotEqual("", error);
    }

    [Fact]
    public void StripCodeFence_RemovesOuterFenceAndTrims()
    {
        Assert.Equal("{\"a\":1}", JsonExtraction.StripCodeFence("```json\n{\"a\":1}\n```"));
        Assert.Equal("x", JsonExtraction.StripCodeFence("```\nx\n```"));
    }

    [Fact]
    public void StripCodeFence_TextWithoutFence_IsReturnedTrimmed()
    {
        Assert.Equal("hello", JsonExtraction.StripCodeFence("  hello \n"));
        Assert.Equal("", JsonExtraction.StripCodeFence(null));
    }
}
