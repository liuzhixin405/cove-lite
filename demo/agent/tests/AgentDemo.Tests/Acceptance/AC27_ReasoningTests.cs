using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Rag;
using AgentDemo.Core.Reasoning;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-27")]
[Trait("Card", "L-43")]
public class AC27_ReasoningTextTests
{
    [Theory]
    [InlineData("<think>想想</think>答案：42。", "答案：42。")]
    [InlineData("前<think>a</think>中<think>b\n多行</think>后", "前中后")]
    [InlineData("答案：42。<think>还没想完", "答案：42。")]
    [InlineData("<THINK>x</Think>结果", "结果")]
    [InlineData("  没有思考  ", "没有思考")]
    [InlineData("", "")]
    public void StripThinking_RemovesTheBlocks(string content, string expected)
    {
        Assert.Equal(expected, ReasoningText.StripThinking(content));
    }

    [Fact]
    public void StripThinking_Null_GivesEmpty()
    {
        Assert.Equal("", ReasoningText.StripThinking(null));
    }

    [Theory]
    [InlineData("答案：42。", "42。")]
    [InlineData("推理过程\n最终答案：北京", "北京")]
    [InlineData("最终答案:  Paris ", "Paris")]
    [InlineData("先说一些\nFinal Answer: 7\n", "7")]
    [InlineData("final answer: yes", "yes")]
    [InlineData("答案：甲\n再想想\n答案：乙", "乙")]
    [InlineData("没有标记\n\n最后一行  \n\n", "最后一行")]
    [InlineData("只有一行", "只有一行")]
    [InlineData("", "")]
    [InlineData("答案：第一行\n第二行", "第一行\n第二行")]
    public void ExtractFinalAnswer_TakesTheTextAfterTheLastMarker_OrTheLastLine(string content, string expected)
    {
        Assert.Equal(expected, ReasoningText.ExtractFinalAnswer(content));
    }

    [Theory]
    [InlineData("42。", "42")]
    [InlineData("４２", "42")]
    [InlineData("  Hello World!！ ", "hello world")]
    [InlineData("是的 。 ", "是的")]
    [InlineData("3.14", "3.14")]
    [InlineData("a,b;", "a,b")]
    [InlineData("", "")]
    public void NormalizeAnswer_MakesAnswersComparable(string answer, string expected)
    {
        Assert.Equal(expected, ReasoningText.NormalizeAnswer(answer));
    }

    [Fact]
    public void NormalizeAnswer_Null_GivesEmpty()
    {
        Assert.Equal("", ReasoningText.NormalizeAnswer(null));
    }

    [Fact]
    public void TheThreeStepsTogether_TurnAThinkingReplyIntoAnAnswer()
    {
        var reply = "<think>想想</think>答案：42。";

        var answer = ReasoningText.NormalizeAnswer(ReasoningText.ExtractFinalAnswer(ReasoningText.StripThinking(reply)));

        Assert.Equal("42", answer);
    }
}

[Trait("AC", "AC-27")]
[Trait("Card", "L-44")]
public class AC27_SelfConsistencyTests
{
    private static ScriptedChatModel Model(params string[] replies) =>
        new(replies.Select(reply => ScriptedChatModel.Text(reply)).ToArray());

    private static readonly IReadOnlyList<ChatMessage> Question = [ChatMessage.User("6 乘 7 等于几？")];

    [Fact]
    public async Task FiveSamples_42_42_41_42_40_Return42_WithThreeOfFiveVotes()
    {
        var model = Model("答案：42", "答案：42", "答案：41", "答案：42", "答案：40");

        var result = await new SelfConsistency(model, 5, 0.8).RunAsync(Question, CancellationToken.None);

        Assert.Equal("42", result.Answer);
        Assert.Equal((3, 5), (result.Votes, result.Total));
        Assert.Equal(new[] { "42", "42", "41", "42", "40" }, result.AllAnswers.ToArray());
    }

    [Fact]
    public async Task ATie_GoesToTheAnswerThatAppearedFirst()
    {
        var model = Model("答案：甲", "答案：乙", "答案：乙", "答案：甲");

        var result = await new SelfConsistency(model, 4, 0.8).RunAsync(Question, CancellationToken.None);

        Assert.Equal("甲", result.Answer);
        Assert.Equal(2, result.Votes);
    }

    [Fact]
    public async Task AnswersAreComparedNormalised_AndTheFirstFormIsReturned()
    {
        var model = Model("答案：42。", "<think>x</think>答案：４２", "答案：41");

        var result = await new SelfConsistency(model, 3, 0.8).RunAsync(Question, CancellationToken.None);

        Assert.Equal("42。", result.Answer);
        Assert.Equal(2, result.Votes);
    }

    [Fact]
    public async Task EverySampleUsesTheTemperature_AndTheSameMessages_OneAfterTheOther()
    {
        var model = Model("答案：1", "答案：1", "答案：1");

        await new SelfConsistency(model, 3, 0.65).RunAsync(Question, CancellationToken.None);

        Assert.Equal(3, model.Requests.Count);
        Assert.All(model.Requests, request =>
        {
            Assert.Equal(0.65, request.Temperature);
            Assert.Equal("6 乘 7 等于几？", Assert.Single(request.Messages).Content);
        });
    }

    [Fact]
    public async Task TheDefaultTemperatureIsPointEight()
    {
        var model = Model("答案：1");

        await new SelfConsistency(model, 1).RunAsync(Question, CancellationToken.None);

        Assert.Equal(0.8, model.Requests[0].Temperature);
    }

    [Fact]
    public async Task SamplesWithoutAnAnswer_DoNotVote_ButOthersStillCan()
    {
        var model = Model("   ", "答案：42", "<think>只有思考</think>");

        var result = await new SelfConsistency(model, 3, 0.8).RunAsync(Question, CancellationToken.None);

        Assert.Equal("42", result.Answer);
        Assert.Equal((1, 3), (result.Votes, result.Total));
        Assert.Equal(new[] { "", "42", "" }, result.AllAnswers.ToArray());
    }

    [Fact]
    public async Task WhenNoSampleHasAnAnswer_ItFails_WithTheMessage()
    {
        var model = Model("", "   ", "<think>x</think>");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new SelfConsistency(model, 3, 0.8).RunAsync(Question, CancellationToken.None));

        Assert.Contains("没有可投票的答案", exception.Message);
    }

    [Fact]
    public async Task AFailingModelCall_IsNotCaught()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Fail(503));

        await Assert.ThrowsAsync<ModelCallException>(() => new SelfConsistency(model, 2, 0.8).RunAsync(Question, CancellationToken.None));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var model = Model();
        Assert.Throws<ArgumentOutOfRangeException>(() => new SelfConsistency(model, 0, 0.8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SelfConsistency(model, 3, -0.1));
        Assert.Throws<ArgumentNullException>(() => new SelfConsistency(null!, 3, 0.8));
    }

    [Fact]
    public async Task StepBack_AsksForThePrincipleFirst_ThenAnswersWithItAndTheQuestion()
    {
        var model = Model("<think>先想</think>热胀冷缩是物质受热体积变大。", "它会变大，因为受热膨胀。");

        var (principle, answer) = await new StepBackPrompting(model).RunAsync("为什么夏天铁轨会变长？", CancellationToken.None);

        Assert.Equal("热胀冷缩是物质受热体积变大。", principle);
        Assert.Equal("它会变大，因为受热膨胀。", answer);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal(
            "回答这个问题之前，先说明解决这类问题需要用到的一般原理或概念：为什么夏天铁轨会变长？",
            Assert.Single(model.Requests[0].Messages).Content);
        Assert.Equal(
            "一般原理：\n热胀冷缩是物质受热体积变大。\n\n请运用上面的原理回答原问题：为什么夏天铁轨会变长？",
            Assert.Single(model.Requests[1].Messages).Content);
        Assert.All(model.Requests, request => Assert.Equal(0, request.Temperature));
    }

    [Fact]
    public void StepBack_NullModel_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new StepBackPrompting(null!));
    }

    [Fact]
    public async Task StepBack_BlankQuestion_Throws()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => new StepBackPrompting(Model()).RunAsync(" ", CancellationToken.None));
    }
}

[Trait("AC", "AC-27")]
[Trait("Card", "L-45")]
public class AC27_TreeOfThoughtTests
{
    private sealed class Search
    {
        public List<string> ExpandedPaths { get; } = [];

        public Dictionary<string, double> Scores { get; init; } = [];

        public Dictionary<string, string[]> Candidates { get; init; } = [];

        public Task<IReadOnlyList<string>> Expand(string pathText, int branches, CancellationToken token)
        {
            ExpandedPaths.Add(pathText);
            return Task.FromResult<IReadOnlyList<string>>(Candidates.TryGetValue(pathText, out var next) ? next : []);
        }

        public Task<double> Score(string pathText, CancellationToken token) =>
            Task.FromResult(Scores.TryGetValue(pathText, out var score) ? score : 0.0);

        public TreeOfThought Create(int breadth, int depth, double pruneBelow) => new(Expand, Score, breadth, depth, pruneBelow);
    }

    [Fact]
    public async Task BreadthTwoDepthTwo_ReturnsTheBestCompletePath()
    {
        var search = new Search
        {
            Candidates =
            {
                ["题"] = ["甲", "乙"],
                ["题\n甲"] = ["甲1", "甲2"],
                ["题\n乙"] = ["乙1", "乙2"]
            },
            Scores =
            {
                ["题\n甲"] = 0.6, ["题\n乙"] = 0.5,
                ["题\n甲\n甲1"] = 0.7, ["题\n甲\n甲2"] = 0.4,
                ["题\n乙\n乙1"] = 0.95, ["题\n乙\n乙2"] = 0.3
            }
        };

        var path = await search.Create(2, 2, 0.0).SearchAsync("题", CancellationToken.None);

        Assert.Equal(new[] { "乙", "乙1" }, path.Steps.ToArray());
        Assert.Equal(0.95, path.Score);
        Assert.Equal(3, path.Expansions);
    }

    [Fact]
    public async Task PathsBelowThePruneScore_AreNotExpanded()
    {
        var search = new Search
        {
            Candidates =
            {
                ["题"] = ["好", "差"],
                ["题\n好"] = ["好1"],
                ["题\n差"] = ["差1"]
            },
            Scores = { ["题\n好"] = 0.8, ["题\n差"] = 0.1, ["题\n好\n好1"] = 0.9 }
        };

        var path = await search.Create(2, 2, 0.5).SearchAsync("题", CancellationToken.None);

        Assert.Equal(new[] { "题", "题\n好" }, search.ExpandedPaths.ToArray());
        Assert.Equal(2, path.Expansions);
        Assert.Equal(new[] { "好", "好1" }, path.Steps.ToArray());
    }

    [Fact]
    public async Task OnlyTheBestBreadthPathsAreKept_BestFirst_AndTheSearchStopsWhenNothingNewComes()
    {
        var search = new Search
        {
            Candidates =
            {
                ["题"] = ["a", "b"],
                ["题\nb"] = ["b1", "b2"],
                ["题\na"] = ["a1", "a2"]
            },
            Scores =
            {
                ["题\na"] = 0.3, ["题\nb"] = 0.9,
                ["题\nb\nb1"] = 0.8, ["题\nb\nb2"] = 0.7,
                ["题\na\na1"] = 0.95, ["题\na\na2"] = 0.2
            }
        };

        var path = await search.Create(2, 3, 0.0).SearchAsync("题", CancellationToken.None);

        Assert.Equal(
            new[] { "题", "题\nb", "题\na", "题\na\na1", "题\nb\nb1" },
            search.ExpandedPaths.ToArray());
        Assert.Equal(new[] { "a", "a1" }, path.Steps.ToArray());
        Assert.Equal(0.95, path.Score);
        Assert.Equal(5, path.Expansions);
    }

    [Fact]
    public async Task AtMostBreadthCandidatesAreTakenFromAnExpansion()
    {
        var search = new Search
        {
            Candidates = { ["题"] = ["a", "b", "c"] },
            Scores = { ["题\na"] = 0.3, ["题\nb"] = 0.4, ["题\nc"] = 0.99 }
        };

        var path = await search.Create(2, 1, 0.0).SearchAsync("题", CancellationToken.None);

        Assert.Equal(new[] { "b" }, path.Steps.ToArray());
    }

    [Fact]
    public async Task WhenEverythingIsPruned_TheBestScoredPathIsReturned()
    {
        var search = new Search
        {
            Candidates = { ["题"] = ["a", "b"] },
            Scores = { ["题\na"] = 0.2, ["题\nb"] = 0.3 }
        };

        var path = await search.Create(2, 3, 0.9).SearchAsync("题", CancellationToken.None);

        Assert.Equal(new[] { "b" }, path.Steps.ToArray());
        Assert.Equal(0.3, path.Score);
        Assert.Equal(1, path.Expansions);
    }

    [Fact]
    public async Task NoCandidatesAtTheRoot_GivesAnEmptyPathWithScoreZero()
    {
        var path = await new Search().Create(2, 2, 0.0).SearchAsync("题", CancellationToken.None);

        Assert.Empty(path.Steps);
        Assert.Equal(0, path.Score);
    }

    [Fact]
    public async Task EqualScores_KeepTheCandidateGeneratedFirst()
    {
        var search = new Search
        {
            Candidates = { ["题"] = ["第一", "第二"] },
            Scores = { ["题\n第一"] = 0.5, ["题\n第二"] = 0.5 }
        };

        var path = await search.Create(2, 1, 0.0).SearchAsync("题", CancellationToken.None);

        Assert.Equal(new[] { "第一" }, path.Steps.ToArray());
    }

    [Fact]
    public async Task Cancellation_StopsTheSearch()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var tree = new TreeOfThought(
            (_, _, token) => { token.ThrowIfCancellationRequested(); return Task.FromResult<IReadOnlyList<string>>([]); },
            (_, _) => Task.FromResult(0.0), 2, 2, 0.0);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tree.SearchAsync("题", source.Token));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Func<string, int, CancellationToken, Task<IReadOnlyList<string>>> expand = (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]);
        Func<string, CancellationToken, Task<double>> score = (_, _) => Task.FromResult(0.0);
        Assert.Throws<ArgumentNullException>(() => new TreeOfThought(null!, score, 2, 2, 0));
        Assert.Throws<ArgumentNullException>(() => new TreeOfThought(expand, null!, 2, 2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TreeOfThought(expand, score, 0, 2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TreeOfThought(expand, score, 2, 0, 0));
    }

    [Fact]
    public async Task LlmExpand_AsksForJsonThoughts_AndReadsThem()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"thoughts":[" 思路一 ","","思路二"]}"""));
        var expand = LlmThoughtFunctions.CreateExpand(model);

        var thoughts = await expand("题\n甲", 2, CancellationToken.None);

        Assert.Equal(new[] { "思路一", "思路二" }, thoughts.ToArray());
        var request = Assert.Single(model.Requests);
        Assert.True(request.JsonMode);
        Assert.Equal(0.8, request.Temperature);
        Assert.Equal("问题与已有思路：\n题\n甲\n\n请给出 2 个不同的下一步思路，只输出 JSON：{\"thoughts\":[\"…\"]}", request.Messages[0].Content);
    }

    [Fact]
    public async Task LlmExpand_UnreadableReply_GivesNoCandidates()
    {
        var expand = LlmThoughtFunctions.CreateExpand(new ScriptedChatModel(ScriptedChatModel.Text("乱码")));

        Assert.Empty(await expand("题", 2, CancellationToken.None));
    }

    [Theory]
    [InlineData("0.75", 0.75)]
    [InlineData("评分：0.4，因为……", 0.4)]
    [InlineData("<think>先想 0.9</think>0.2", 0.2)]
    [InlineData("1.7", 1.0)]
    [InlineData("没有数字", 0.0)]
    [InlineData("", 0.0)]
    public async Task LlmScore_ReadsTheFirstNumber_LimitedToZeroToOne(string reply, double expected)
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(reply));
        var score = LlmThoughtFunctions.CreateScore(model);

        var value = await score("题\n甲", CancellationToken.None);

        Assert.Equal(expected, value, 6);
        Assert.Equal(0, model.Requests[0].Temperature);
        Assert.Equal("请给下面的思路打分，0 表示毫无希望，1 表示几乎已解决。只回答一个 0 到 1 之间的数字。\n题\n甲", model.Requests[0].Messages[0].Content);
    }
}
