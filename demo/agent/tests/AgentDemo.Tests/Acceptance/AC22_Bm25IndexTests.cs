using AgentDemo.Core.Rag;
using AgentDemo.Core.Text;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-22")]
[Trait("Card", "L-39")]
public class AC22_Bm25IndexTests
{
    private static readonly DateTimeOffset Modified = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static Chunk MakeChunk(string path, int index, string text, string heading = "") =>
        new($"{path}#{index}", path, text, heading, Modified, index);

    private static Bm25Index CreateRefundShippingPrivacy()
    {
        var index = new Bm25Index();
        index.Add(MakeChunk("docs/refund.md", 0, "退款政策：商品签收后七天内可以申请退款，退款需要三个工作日到账。"));
        index.Add(MakeChunk("docs/shipping.md", 0, "发货时间：订单支付后三天内发货，偏远地区可能延迟。"));
        index.Add(MakeChunk("docs/privacy.md", 0, "隐私政策：我们不会向第三方出售您的个人信息。"));
        return index;
    }

    [Fact]
    public void TheRefundQuestion_FindsTheRefundDocumentFirst_WithSourceIdAndScore()
    {
        var hits = CreateRefundShippingPrivacy().Search("退款需要几天", 3, 0.0);

        Assert.NotEmpty(hits);
        Assert.Equal("docs/refund.md#0", hits[0].Chunk.Id);
        Assert.Equal("docs/refund.md", hits[0].Chunk.Source);
        Assert.True(hits[0].Score > 0);
        Assert.Equal(hits.OrderByDescending(hit => hit.Score).Select(hit => hit.Chunk.Id).ToArray(), hits.Select(hit => hit.Chunk.Id).ToArray());
    }

    [Fact]
    public void ScoresFollowTheBm25Formula()
    {
        var index = new Bm25Index(k1: 1.2, b: 0.75);
        var texts = new[] { "alpha beta beta", "alpha gamma", "delta delta delta delta" };
        for (var number = 0; number < texts.Length; number++)
        {
            index.Add(MakeChunk("docs/f.md", number, texts[number]));
        }

        var hits = index.Search("alpha beta", 10, 0.0);

        var lengths = texts.Select(text => TextTokenizer.Tokenize(text).Count).ToArray();
        var averageLength = lengths.Average();
        double Expected(int docNumber)
        {
            var tokens = TextTokenizer.Tokenize(texts[docNumber]);
            double sum = 0;
            foreach (var word in new[] { "alpha", "beta" })
            {
                var termFrequency = tokens.Count(token => token == word);
                if (termFrequency == 0)
                {
                    continue;
                }

                var documentFrequency = texts.Count(text => TextTokenizer.Tokenize(text).Contains(word));
                var idf = Math.Log(1 + (texts.Length - documentFrequency + 0.5) / (documentFrequency + 0.5));
                sum += idf * termFrequency * 2.2 / (termFrequency + 1.2 * (1 - 0.75 + 0.75 * lengths[docNumber] / averageLength));
            }

            return sum;
        }

        Assert.Equal(2, hits.Count);
        Assert.Equal("docs/f.md#0", hits[0].Chunk.Id);
        Assert.Equal(Expected(0), hits[0].Score, 6);
        Assert.Equal(Expected(1), hits[1].Score, 6);
    }

    [Fact]
    public void QueryWithNoMatch_GivesNothing()
    {
        Assert.Empty(CreateRefundShippingPrivacy().Search("量子纠缠", 5, 0.0));
    }

    [Fact]
    public void MinScore_LeavesOutWeakHits()
    {
        var index = CreateRefundShippingPrivacy();
        var all = index.Search("退款需要几天", 10, 0.0);

        var strict = index.Search("退款需要几天", 10, all[0].Score + 0.001);

        Assert.Empty(strict);
        Assert.Equal(all[0].Chunk.Id, index.Search("退款需要几天", 10, all[0].Score)[0].Chunk.Id);
    }

    [Fact]
    public void TopK_LimitsTheHits_AndEqualScoresAreOrderedByChunkId()
    {
        var index = new Bm25Index();
        index.Add(MakeChunk("docs/b.md", 0, "same words here"));
        index.Add(MakeChunk("docs/a.md", 0, "same words here"));
        index.Add(MakeChunk("docs/c.md", 0, "same words here"));

        var hits = index.Search("same words", 2, 0.0);

        Assert.Equal(new[] { "docs/a.md#0", "docs/b.md#0" }, hits.Select(hit => hit.Chunk.Id).ToArray());
    }

    [Fact]
    public void TheHeadingPath_IsSearchedToo()
    {
        var index = new Bm25Index();
        index.Add(MakeChunk("docs/a.md", 0, "七天", heading: "退款 > 时限"));
        index.Add(MakeChunk("docs/b.md", 0, "三天", heading: "发货"));

        var hits = index.Search("退款", 5, 0.0);

        Assert.Equal("docs/a.md#0", Assert.Single(hits).Chunk.Id);
    }

    [Fact]
    public void RemoveSource_DropsItsChunks_AndTheScoresAreAsIfTheyWereNeverAdded()
    {
        var withRemoved = CreateRefundShippingPrivacy();
        withRemoved.Add(MakeChunk("docs/extra.md", 0, "退款退款退款 额外的长文档 退款 需要 几天 天天"));
        withRemoved.Add(MakeChunk("docs/extra.md", 1, "更多内容 退款"));
        var never = CreateRefundShippingPrivacy();

        var removed = withRemoved.RemoveSource("docs/extra.md");

        Assert.Equal(2, removed);
        Assert.Equal(never.Count, withRemoved.Count);
        var before = never.Search("退款需要几天", 10, 0.0);
        var after = withRemoved.Search("退款需要几天", 10, 0.0);
        Assert.Equal(before.Select(hit => hit.Chunk.Id).ToArray(), after.Select(hit => hit.Chunk.Id).ToArray());
        for (var position = 0; position < before.Count; position++)
        {
            Assert.Equal(before[position].Score, after[position].Score, 9);
        }
    }

    [Fact]
    public void RemovingAnUnknownSource_RemovesNothing()
    {
        var index = CreateRefundShippingPrivacy();

        Assert.Equal(0, index.RemoveSource("docs/none.md"));
        Assert.Equal(3, index.Count);
    }

    [Fact]
    public void AddingTheSameIdAgain_ReplacesTheChunk()
    {
        var index = new Bm25Index();
        index.Add(MakeChunk("docs/a.md", 0, "旧的内容苹果"));
        index.Add(MakeChunk("docs/a.md", 0, "新的内容香蕉"));

        Assert.Equal(1, index.Count);
        Assert.Empty(index.Search("苹果", 5, 0.0));
        Assert.Single(index.Search("香蕉", 5, 0.0));
    }

    [Fact]
    public void EmptyIndexOrEmptyQuery_GiveNothing()
    {
        Assert.Empty(new Bm25Index().Search("退款", 5, 0.0));
        Assert.Empty(CreateRefundShippingPrivacy().Search("", 5, 0.0));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Index(k1: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Index(b: 1.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateRefundShippingPrivacy().Search("退款", 0, 0.0));
        Assert.Throws<ArgumentNullException>(() => new Bm25Index().Add(null!));
    }
}
