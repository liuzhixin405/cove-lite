using AgentDemo.Core.Agents;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-12")]
[Trait("Card", "L-31")]
public class AC12_SequentialAgentTests
{
    [Fact]
    public async Task FunctionAgent_RunsTheFunction_AndHasANameAndDescription()
    {
        var agent = new FunctionAgent("up", "makes upper case", (context, _) =>
            Task.FromResult(new AgentOutcome(true, context.Input.ToUpperInvariant())));

        var outcome = await agent.RunAsync(AgentTestContext.Create("abc"), CancellationToken.None);

        Assert.Equal(("up", "makes upper case"), (agent.Name, agent.Description));
        Assert.Equal("ABC", outcome.Output);
    }

    [Fact]
    public void FunctionAgent_BadArguments_Throw()
    {
        Assert.ThrowsAny<ArgumentException>(() => new FunctionAgent(" ", "d", (_, _) => Task.FromResult(new AgentOutcome(true, ""))));
        Assert.ThrowsAny<ArgumentException>(() => new FunctionAgent("n", "", (_, _) => Task.FromResult(new AgentOutcome(true, ""))));
        Assert.Throws<ArgumentNullException>(() => new FunctionAgent("n", "d", null!));
    }

    [Fact]
    public async Task TheWriterSeesWhatTheResearcherLeftInTheSharedState_AndTheResultIsTheWritersOutput()
    {
        var researcher = new FunctionAgent("researcher", "finds facts", (context, _) =>
        {
            context.State.Set("research", "RAG 把检索结果放进提示");
            return Task.FromResult(new AgentOutcome(true, "研究完成"));
        });
        var writer = new FunctionAgent("writer", "writes", (context, _) =>
            Task.FromResult(new AgentOutcome(true, $"文章：{context.State.Get("research")}")));
        var team = new SequentialAgent("pipeline", "research then write", [researcher, writer]);

        var outcome = await team.RunAsync(AgentTestContext.Create("写一篇 RAG 介绍"), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("文章：RAG 把检索结果放进提示", outcome.Output);
    }

    [Fact]
    public async Task PassOutputAsNextInput_IsTheDefault_AndSwitchedOffGivesEveryAgentTheOriginalInput()
    {
        var chained = new[] { FakeAgent.Echoing("a"), FakeAgent.Echoing("b") };
        var original = new[] { FakeAgent.Echoing("a"), FakeAgent.Echoing("b") };

        var chainedOutcome = await new SequentialAgent("s", "d", chained).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);
        var originalOutcome = await new SequentialAgent("s", "d", original, passOutputAsNextInput: false).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.Equal("b:a:x", chainedOutcome.Output);
        Assert.Equal(new[] { "x" }, original[1].Inputs.ToArray());
        Assert.Equal("b:x", originalOutcome.Output);
    }

    [Fact]
    public async Task SubAgentsRunOneDeeper_ThanTheSequence()
    {
        var child = FakeAgent.Returning("child", "ok");

        await new SequentialAgent("s", "d", [child]).RunAsync(AgentTestContext.Create("x", depth: 2), CancellationToken.None);

        Assert.Equal(new[] { 3 }, child.Depths.ToArray());
    }

    [Fact]
    public async Task AFailingSubAgent_EndsTheRun_NamesItInTheError_AndTheRestDoNotRun()
    {
        var first = FakeAgent.Returning("first", "ok");
        var broken = FakeAgent.Failing("broken", "磁盘已满");
        var last = FakeAgent.Returning("last", "ok");

        var outcome = await new SequentialAgent("s", "d", [first, broken, last]).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("broken 失败：磁盘已满", outcome.Error);
        Assert.Equal(0, last.Calls);
    }

    [Fact]
    public async Task AnEscalatingSubAgent_StopsTheRest_AndPassesTheEscalationOn()
    {
        var checker = FakeAgent.Escalating("checker", "够好了", escalateOnCall: 1);
        var after = FakeAgent.Returning("after", "不会运行");

        var outcome = await new SequentialAgent("s", "d", [checker, after]).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.True(outcome.Escalate);
        Assert.Equal("够好了", outcome.Output);
        Assert.Equal(0, after.Calls);
    }

    [Fact]
    public async Task UsageOfAllSubAgentsIsAddedUp()
    {
        var first = new FakeAgent("a", (_, _) => FakeAgent.WithUsage(new AgentOutcome(true, "1"), 10, 5));
        var second = new FakeAgent("b", (_, _) => FakeAgent.WithUsage(new AgentOutcome(true, "2"), 20, 7));

        var outcome = await new SequentialAgent("s", "d", [first, second]).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.Equal(new TokenUsage(30, 12), outcome.Usage);
    }

    [Fact]
    public async Task EverySubAgentIsWrappedInRunStartAndRunEndEvents_NamedAfterIt()
    {
        var trace = new RecordingTraceSink();

        await new SequentialAgent("s", "d", [FakeAgent.Returning("a", "1"), FakeAgent.Returning("b", "2")])
            .RunAsync(AgentTestContext.Create("x", trace), CancellationToken.None);

        var lifecycle = trace.Events.Where(e => e.Kind is TraceKinds.RunStart or TraceKinds.RunEnd).Select(e => (e.Kind, e.Agent)).ToArray();
        Assert.Equal(
            new[] { (TraceKinds.RunStart, "a"), (TraceKinds.RunEnd, "a"), (TraceKinds.RunStart, "b"), (TraceKinds.RunEnd, "b") },
            lifecycle);
    }

    [Fact]
    public async Task CancellationIsNotSwallowed()
    {
        using var source = new CancellationTokenSource();
        var slow = new FakeAgent("slow", (_, _) => new AgentOutcome(true, "x")) { Delay = TimeSpan.FromSeconds(30) };
        var task = new SequentialAgent("s", "d", [slow]).RunAsync(AgentTestContext.Create("x"), source.Token);

        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Assert.Throws<ArgumentException>(() => new SequentialAgent("s", "d", []));
        Assert.Throws<ArgumentNullException>(() => new SequentialAgent("s", "d", null!));
        Assert.ThrowsAny<ArgumentException>(() => new SequentialAgent("", "d", [FakeAgent.Returning("a", "1")]));
    }
}

[Trait("AC", "AC-12")]
[Trait("Card", "L-32")]
public class AC12_LoopAgentTests
{
    [Fact]
    public async Task CheckerEscalatingInTheThirdRound_StopsAfterExactlyThreeRounds()
    {
        var worker = FakeAgent.Returning("worker", "草稿");
        var checker = FakeAgent.Escalating("checker", "通过", escalateOnCall: 3);
        var state = new SharedState();

        var outcome = await new LoopAgent("loop", "d", [worker, checker], 5).RunAsync(AgentTestContext.Create("写", state: state), CancellationToken.None);

        Assert.Equal(3, worker.Calls);
        Assert.Equal(3, checker.Calls);
        Assert.True(outcome.Success);
        Assert.False(outcome.Escalate);
        Assert.Equal("通过", outcome.Output);
        Assert.Equal("3", state.Get(LoopAgent.IterationStateKey));
    }

    [Fact]
    public async Task WithoutEarlyStop_RunsExactlyMaxIterations_AndSucceedsWithTheLastOutput()
    {
        var worker = new FakeAgent("worker", (_, call) => new AgentOutcome(true, $"第{call}稿"));
        var checker = FakeAgent.Returning("checker", "再改");

        var outcome = await new LoopAgent("loop", "d", [worker, checker], 5).RunAsync(AgentTestContext.Create("写"), CancellationToken.None);

        Assert.Equal(5, worker.Calls);
        Assert.Equal(5, checker.Calls);
        Assert.True(outcome.Success);
        Assert.Equal("再改", outcome.Output);
    }

    [Fact]
    public async Task AnEscalationEndsTheRoundAtOnce_TheAgentsAfterItDoNotRun()
    {
        var checker = FakeAgent.Escalating("checker", "停", escalateOnCall: 1);
        var after = FakeAgent.Returning("after", "不会运行");

        var outcome = await new LoopAgent("loop", "d", [checker, after], 3).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.Equal(1, checker.Calls);
        Assert.Equal(0, after.Calls);
        Assert.Equal("停", outcome.Output);
    }

    [Fact]
    public async Task InputsFlowAlongTheBody_AndTheNextRoundStartsWithTheLastOutput()
    {
        var worker = FakeAgent.Echoing("w");
        var checker = FakeAgent.Echoing("c");

        await new LoopAgent("loop", "d", [worker, checker], 2).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.Equal(new[] { "x", "c:w:x" }, worker.Inputs.ToArray());
        Assert.Equal(new[] { "w:x", "w:c:w:x" }, checker.Inputs.ToArray());
    }

    [Fact]
    public async Task AFailingAgent_EndsTheLoopWithAFailure()
    {
        var worker = FakeAgent.Returning("worker", "草稿");
        var broken = FakeAgent.Failing("checker", "超时");

        var outcome = await new LoopAgent("loop", "d", [worker, broken], 5).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("checker 失败：超时", outcome.Error);
        Assert.Equal(1, worker.Calls);
    }

    [Fact]
    public async Task UsageOfAllRoundsIsAddedUp()
    {
        var worker = new FakeAgent("worker", (_, _) => FakeAgent.WithUsage(new AgentOutcome(true, "x"), 10, 1));

        var outcome = await new LoopAgent("loop", "d", [worker], 4).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.Equal(new TokenUsage(40, 4), outcome.Usage);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var worker = FakeAgent.Returning("w", "x");
        Assert.Throws<ArgumentException>(() => new LoopAgent("l", "d", [], 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoopAgent("l", "d", [worker], 0));
        Assert.Throws<ArgumentNullException>(() => new LoopAgent("l", "d", null!, 3));
    }
}
