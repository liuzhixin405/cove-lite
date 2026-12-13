using AgentDemo.Core.Agents;
using AgentDemo.Core.Llm;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-44")]
[Trait("Card", "L-35")]
public class AC44_DebateAgentTests
{
    private static ScriptedChatModel Model(params string[] replies) =>
        new(replies.Select(reply => ScriptedChatModel.Text(reply)).ToArray());

    private static string UserMessage(ChatRequest request) => Assert.Single(request.Messages).Content;

    [Fact]
    public async Task TwoDebaters_TwoRounds_OneJudge_TheResultIsTheJudgesConclusion()
    {
        var pro = Model("正方一", "正方二");
        var con = Model("反方一", "反方二");
        var judge = Model("结论：折中");
        var agent = new DebateAgent("debate", "辩论", [("正方", pro, "支持"), ("反方", con, "反对")], judge, rounds: 2);

        var outcome = await agent.RunAsync(AgentTestContext.Create("要不要用 RAG"), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("结论：折中", outcome.Output);
        Assert.Equal(2, pro.Requests.Count);
        Assert.Equal(2, con.Requests.Count);
    }

    [Fact]
    public async Task Round1_ShowsTheQuestionAndOnlyTheOwnStance()
    {
        var pro = Model("正方一");
        var con = Model("反方一");
        var agent = new DebateAgent("debate", "辩论", [("正方", pro, "支持"), ("反方", con, "反对")], Model("结论"), rounds: 1);

        await agent.RunAsync(AgentTestContext.Create("要不要用 RAG"), CancellationToken.None);

        Assert.Equal("问题：要不要用 RAG\n你的立场：支持\n请陈述你的论点。", UserMessage(pro.Requests[0]));
        Assert.Equal("问题：要不要用 RAG\n你的立场：反对\n请陈述你的论点。", UserMessage(con.Requests[0]));
    }

    [Fact]
    public async Task Round2_ShowsTheOthersStatementsOfRound1_NotTheOwn()
    {
        var pro = Model("正方一", "正方二");
        var con = Model("反方一", "反方二");
        var third = Model("中立一", "中立二");
        var agent = new DebateAgent("debate", "辩论", [("正方", pro, "支持"), ("反方", con, "反对"), ("中立", third, "中立")], Model("结论"), rounds: 2);

        await agent.RunAsync(AgentTestContext.Create("问"), CancellationToken.None);

        var proRound2 = UserMessage(pro.Requests[1]);
        Assert.Equal("问题：问\n你的立场：支持\n其他辩手上一轮的发言：\n[反方] 反方一\n[中立] 中立一\n请回应并完善你的论点。", proRound2);
        Assert.DoesNotContain("正方一", proRound2);
    }

    [Fact]
    public async Task TheJudgeGetsAllStatements_AndTheTranscriptIsKeptInTheState()
    {
        var judge = Model("结论");
        var state = new SharedState();
        var agent = new DebateAgent(
            "debate", "辩论",
            [("正方", Model("正方一", "正方二"), "支持"), ("反方", Model("反方一", "反方二"), "反对")],
            judge, rounds: 2);

        await agent.RunAsync(AgentTestContext.Create("问", state: state), CancellationToken.None);

        var transcript = "[第 1 轮][正方] 正方一\n[第 1 轮][反方] 反方一\n[第 2 轮][正方] 正方二\n[第 2 轮][反方] 反方二";
        Assert.Equal(transcript, state.Get(DebateAgent.TranscriptStateKey));
        Assert.Equal(
            $"问题：问\n以下是全部辩论发言：\n{transcript}\n请综合各方论点，指出最有力的论证和仍存在的分歧，给出结论。",
            UserMessage(judge.Requests[0]));
    }

    [Fact]
    public async Task ADebaterWhoFails_SpeaksTheFailureMark_AndTheDebateAndJudgeGoOn()
    {
        var state = new SharedState();
        var broken = new ScriptedChatModel(ScriptedChatModel.Fail(503));
        var judge = Model("结论");
        var agent = new DebateAgent("debate", "辩论", [("正方", Model("正方一"), "支持"), ("反方", broken, "反对")], judge, rounds: 1);

        var outcome = await agent.RunAsync(AgentTestContext.Create("问", state: state), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Contains($"[第 1 轮][反方] {DebateAgent.FailedStatement}", state.Get(DebateAgent.TranscriptStateKey));
        Assert.Single(judge.Requests);
    }

    [Fact]
    public async Task AFailingJudge_FailsTheRun()
    {
        var agent = new DebateAgent(
            "debate", "辩论",
            [("正方", Model("一"), "支持"), ("反方", Model("二"), "反对")],
            new ScriptedChatModel(ScriptedChatModel.Fail(500)), rounds: 1);

        var outcome = await agent.RunAsync(AgentTestContext.Create("问"), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.StartsWith("裁判调用失败：", outcome.Error);
    }

    [Fact]
    public async Task UsageOfAllCallsIsAddedUp()
    {
        var pro = new ScriptedChatModel(ScriptedChatModel.Text("一", new TokenUsage(10, 1)));
        var con = new ScriptedChatModel(ScriptedChatModel.Text("二", new TokenUsage(20, 2)));
        var judge = new ScriptedChatModel(ScriptedChatModel.Text("论", new TokenUsage(30, 3)));
        var agent = new DebateAgent("debate", "辩论", [("正方", pro, "支持"), ("反方", con, "反对")], judge, rounds: 1);

        var outcome = await agent.RunAsync(AgentTestContext.Create("问"), CancellationToken.None);

        Assert.Equal(new TokenUsage(60, 6), outcome.Usage);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var model = Model();
        Assert.Throws<ArgumentException>(() => new DebateAgent("d", "d", [("正方", model, "支持")], model, 1));
        Assert.Throws<ArgumentException>(() => new DebateAgent("d", "d", [("甲", model, "支持"), ("甲", model, "反对")], model, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DebateAgent("d", "d", [("甲", model, "支持"), ("乙", model, "反对")], model, 0));
        Assert.Throws<ArgumentNullException>(() => new DebateAgent("d", "d", [("甲", model, "支持"), ("乙", model, "反对")], null!, 1));
    }
}
