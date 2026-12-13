using AgentDemo.Core.Rag;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-22")]
[Trait("Card", "L-38")]
public class AC22_ChunkerTests
{
    private static readonly DateTimeOffset Modified = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

    private static SourceDocument Document(string text, string path = "docs/refund.md") => new(path, text, Modified);

    [Fact]
    public void OneSectionOf1800Characters_GivesThreeChunks_EachWithinTheSize_AndTheOverlapMatches()
    {
        var text = string.Concat(Enumerable.Range(0, 1800).Select(index => (char)('一' + index % 500)));

        var chunks = new Chunker(800, 100).Split(Document(text));

        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, chunk => Assert.InRange(chunk.Text.Length, 1, 800));
        Assert.Equal(chunks[0].Text[^100..], chunks[1].Text[..100]);
        Assert.Equal(chunks[1].Text[^100..], chunks[2].Text[..100]);
        Assert.Equal(text[..800], chunks[0].Text);
        Assert.Equal(text[800..1500], chunks[1].Text[100..]);
        Assert.Equal(text[1500..], chunks[2].Text[100..]);
    }

    [Fact]
    public void ChunkIds_AreThePathAndTheIndex_AndEveryChunkKnowsItsSourceAndTime()
    {
        var chunks = new Chunker(10, 2).Split(Document(new string('x', 25), "docs/a/b.md"));

        Assert.Equal(new[] { "docs/a/b.md#0", "docs/a/b.md#1", "docs/a/b.md#2" }, chunks.Select(chunk => chunk.Id).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, chunks.Select(chunk => chunk.Index).ToArray());
        Assert.All(chunks, chunk =>
        {
            Assert.Equal("docs/a/b.md", chunk.Source);
            Assert.Equal(Modified, chunk.LastModified);
        });
    }

    [Fact]
    public void SmallParagraphs_ArePackedIntoOneChunk_JoinedByABlankLine()
    {
        var chunks = new Chunker(100, 10).Split(Document("第一段\n\n第二段\n\n第三段"));

        var chunk = Assert.Single(chunks);
        Assert.Equal("第一段\n\n第二段\n\n第三段", chunk.Text);
    }

    [Fact]
    public void WhenAParagraphDoesNotFit_ANewChunkStartsWithTheTailOfTheLastOne()
    {
        var first = new string('甲', 30);
        var second = new string('乙', 30);

        var chunks = new Chunker(40, 5).Split(Document($"{first}\n\n{second}"));

        Assert.Equal(2, chunks.Count);
        Assert.Equal(first, chunks[0].Text);
        Assert.Equal(first[^5..] + second, chunks[1].Text);
        Assert.All(chunks, chunk => Assert.True(chunk.Text.Length <= 40));
    }

    [Fact]
    public void AChunkShorterThanTheOverlap_IsRepeatedWhole_InTheNextChunk()
    {
        // A short paragraph followed by one that does not fit next to it: the finished chunk (3 characters) is shorter than the overlap (5).
        var shortParagraph = "甲甲甲";
        var longParagraph = new string('乙', 38);

        var chunks = new Chunker(40, 5).Split(Document($"{shortParagraph}\n\n{longParagraph}"));

        Assert.Equal(shortParagraph, chunks[0].Text);
        // The whole short chunk, then as much of the long paragraph as fits (37 characters).
        Assert.Equal(shortParagraph + new string('乙', 37), chunks[1].Text);
        // The last 5 characters of that chunk, then the rest of the long paragraph (1 character).
        Assert.Equal(new string('乙', 5) + "乙", chunks[2].Text);
        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, chunk => Assert.True(chunk.Text.Length <= 40));
    }

    [Fact]
    public void Headings_BecomeThePath_AreNotPartOfTheText_AndSectionsDoNotOverlap()
    {
        const string text = "# 退款\n\n退款说明\n\n## 时限\n\n七天内可以退款\n\n# 发货\n\n三天内发货";

        var chunks = new Chunker(100, 10).Split(Document(text));

        Assert.Equal(
            new[] { ("退款", "退款说明"), ("退款 > 时限", "七天内可以退款"), ("发货", "三天内发货") },
            chunks.Select(chunk => (chunk.HeadingPath, chunk.Text)).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, chunks.Select(chunk => chunk.Index).ToArray());
    }

    [Fact]
    public void ANewHeadingOfTheSameOrHigherLevel_ReplacesTheDeeperOnes()
    {
        const string text = "# A\n\n## B\n\n### C\n\nc文\n\n## D\n\nd文\n\n# E\n\ne文";

        var chunks = new Chunker(100, 10).Split(Document(text));

        Assert.Equal(new[] { "A > B > C", "A > D", "E" }, chunks.Select(chunk => chunk.HeadingPath).ToArray());
    }

    [Fact]
    public void TextBeforeTheFirstHeading_HasAnEmptyPath_AndAHeadingWithoutTextGivesNoChunk()
    {
        var chunks = new Chunker(100, 10).Split(Document("前言\n\n# 空章节\n\n# 有内容\n\n正文"));

        Assert.Equal(new[] { ("", "前言"), ("有内容", "正文") }, chunks.Select(chunk => (chunk.HeadingPath, chunk.Text)).ToArray());
    }

    [Fact]
    public void LongSectionsOverlapInsideTheSection_ButNotAcrossSections()
    {
        var firstSection = string.Concat(Enumerable.Repeat("甲", 24));
        var text = $"# 一\n\n{firstSection}\n\n# 二\n\n{new string('乙', 12)}";

        var chunks = new Chunker(10, 3).Split(Document(text));

        var sectionOne = chunks.Where(chunk => chunk.HeadingPath == "一").ToList();
        var sectionTwo = chunks.Where(chunk => chunk.HeadingPath == "二").ToList();
        Assert.Equal(3, sectionOne.Count);
        Assert.Equal(sectionOne[0].Text[^3..], sectionOne[1].Text[..3]);
        Assert.DoesNotContain('甲', sectionTwo[0].Text);
        Assert.All(chunks, chunk => Assert.True(chunk.Text.Length <= 10));
    }

    [Fact]
    public void WindowsLineEndings_AreHandledLikeUnixOnes()
    {
        var unix = new Chunker(100, 10).Split(Document("# 标题\n\n第一段\n\n第二段"));
        var windows = new Chunker(100, 10).Split(Document("# 标题\r\n\r\n第一段\r\n\r\n第二段"));

        Assert.Equal(unix.Select(chunk => chunk.Text).ToArray(), windows.Select(chunk => chunk.Text).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\n  \n")]
    [InlineData("# 只有标题")]
    public void NothingToCut_GivesNoChunks(string text)
    {
        Assert.Empty(new Chunker(100, 10).Split(Document(text)));
    }

    [Theory]
    [InlineData(100, 100)]
    [InlineData(100, 150)]
    [InlineData(100, -1)]
    [InlineData(1, 0)]
    public void BadSizes_Throw(int chunkSize, int overlap)
    {
        Assert.ThrowsAny<ArgumentException>(() => new Chunker(chunkSize, overlap));
    }

    [Fact]
    public void ZeroOverlap_IsAllowed_AndChunksJustFollowEachOther()
    {
        var chunks = new Chunker(10, 0).Split(Document(new string('x', 25)));

        Assert.Equal(new[] { 10, 10, 5 }, chunks.Select(chunk => chunk.Text.Length).ToArray());
    }
}
