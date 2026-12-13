using AgentDemo.Core.Agents;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Workflows;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-07")]
[Trait("Card", "C-10")]
public class AC07_ParallelRunnerTests
{
    private static (string Key, Func<CancellationToken, Task<string>> Work) Branch(string key, Func<CancellationToken, Task<string>> work) => (key, work);

    private static (string, Func<CancellationToken, Task<string>>) Instant(string key, string output) =>
        Branch(key, _ => Task.FromResult(output));

    [Fact]
    public async Task ThreeBranches_LimitTwo_NeverMoreThanTwoRunAtOnce_AndTwoDoRunTogether()
    {
        var running = 0;
        var peak = 0;
        Func<string, (string, Func<CancellationToken, Task<string>>)> slow = key => Branch(key, async token =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            await Task.Delay(100, token);
            Interlocked.Decrement(ref running);
            return key + "-done";
        });

        var results = await ParallelRunner.RunAsync([slow("a"), slow("b"), slow("c")], 2, null, CancellationToken.None);

        Assert.Equal(2, peak);
        Assert.Equal(new[] { "a", "b", "c" }, results.Select(r => r.Key).ToArray());
        Assert.Equal(new[] { "a-done", "b-done", "c-done" }, results.Select(r => r.Output).ToArray());
        Assert.All(results, result => Assert.True(result.Success));
    }

    [Fact]
    public async Task ResultsFollowTheOrderOfTheBranches_EvenWhenTheyFinishInAnotherOrder()
    {
        var results = await ParallelRunner.RunAsync(
            [Branch("slow", async token => { await Task.Delay(80, token); return "1"; }), Instant("fast", "2")],
            2, null, CancellationToken.None);

        Assert.Equal(new[] { "slow", "fast" }, results.Select(r => r.Key).ToArray());
    }

    [Fact]
    public async Task AFailingBranch_DoesNotStopTheOthers_AndIsMarkedFailedWithItsMessage()
    {
        var results = await ParallelRunner.RunAsync(
            [Instant("a", "1"), Branch("b", _ => throw new InvalidOperationException("坏了")), Instant("c", "3")],
            2, null, CancellationToken.None);

        Assert.True(results[0].Success);
        Assert.False(results[1].Success);
        Assert.Equal("坏了", results[1].Error);
        Assert.Equal("", results[1].Output);
        Assert.True(results[2].Success);
        Assert.Equal("3", results[2].Output);
    }

    [Fact]
    public async Task ABranchThatRunsTooLong_IsFailedWithATimeout_AndTheOthersFinish()
    {
        var results = await ParallelRunner.RunAsync(
            [Branch("stuck", async token => { await Task.Delay(TimeSpan.FromSeconds(30), token); return "never"; }), Instant("ok", "fine")],
            2, TimeSpan.FromMilliseconds(100), CancellationToken.None);

        Assert.False(results[0].Success);
        Assert.Contains("超时", results[0].Error);
        Assert.True(results[1].Success);
    }

    [Fact]
    public async Task CancellingWhileRunning_StopsTheStartedBranches_DoesNotStartTheWaitingOnes_AndThrows()
    {
        using var source = new CancellationTokenSource();
        var started = new List<string>();
        var twoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, (string, Func<CancellationToken, Task<string>>)> blocking = key => Branch(key, async token =>
        {
            lock (started)
            {
                started.Add(key);
                if (started.Count == 2)
                {
                    twoStarted.TrySetResult();
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return key;
        });
        var run = ParallelRunner.RunAsync([blocking("a"), blocking("b"), blocking("c")], 2, null, source.Token);

        // Cancel only once the limit is reached, so "c" is really waiting for a free slot.
        await twoStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        string[] startedKeys;
        lock (started)
        {
            startedKeys = started.OrderBy(key => key).ToArray();
        }

        Assert.Equal(new[] { "a", "b" }, startedKeys);
    }

    [Fact]
    public async Task APreCancelledToken_StartsNothing()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var started = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ParallelRunner.RunAsync(
            [Branch("a", _ => { Interlocked.Increment(ref started); return Task.FromResult("x"); })], 1, null, source.Token));

        Assert.Equal(0, started);
    }

    [Fact]
    public async Task EmptyBranchList_GivesAnEmptyResult()
    {
        Assert.Empty(await ParallelRunner.RunAsync([], 3, null, CancellationToken.None));
    }

    [Fact]
    public async Task TheDurationOfAFinishedBranchIsMeasured()
    {
        var results = await ParallelRunner.RunAsync(
            [Branch("a", async token => { await Task.Delay(80, token); return "x"; })], 1, null, CancellationToken.None);

        Assert.True(results[0].Duration >= TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public async Task BadArguments_Throw()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => ParallelRunner.RunAsync(null!, 1, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ParallelRunner.RunAsync([Instant("a", "x")], 0, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ParallelRunner.RunAsync([Instant("a", "x")], 1, TimeSpan.Zero, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => ParallelRunner.RunAsync([Instant("a", "x"), Instant("a", "y")], 1, null, CancellationToken.None));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => ParallelRunner.RunAsync([Instant(" ", "x")], 1, null, CancellationToken.None));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (value <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, value, current) != current);
    }

    [Fact]
    public async Task ACancellationInsideABranchWithoutTimeLimit_IsAFailedBranch_NotACrash()
    {
        var results = await ParallelRunner.RunAsync(
            [("a", _ => Task.FromResult("ok")), ("b", _ => Task.FromException<string>(new OperationCanceledException("HTTP 请求超时")))],
            2,
            null,
            CancellationToken.None);

        Assert.True(results[0].Success);
        Assert.False(results[1].Success);
        Assert.Contains("已取消", results[1].Error);
    }
}

[Trait("AC", "AC-07")]
[Trait("Card", "C-10")]
public class AC07_ParallelAgentTests
{
    [Fact]
    public async Task EveryBranchGetsTheInput_AndItsOutputIsWrittenToTheStateUnderItsName()
    {
        var state = new SharedState();
        var a = FakeAgent.Echoing("a");
        var b = FakeAgent.Echoing("b");
        var agent = new ParallelAgent("par", "d", [a, b], maxConcurrency: 2);

        var outcome = await agent.RunAsync(AgentTestContext.Create("任务", state: state), CancellationToken.None);

        Assert.Equal("a:任务", state.Get("a"));
        Assert.Equal("b:任务", state.Get("b"));
        Assert.Equal("[a] a:任务\n[b] b:任务", outcome.Output);
        Assert.True(outcome.Success);
        Assert.Equal(new[] { 1 }, a.Depths.ToArray());
    }

    [Fact]
    public async Task AFailedBranch_IsShownAsFailed_TheOthersStay_AndTheOutcomeStillSucceeds()
    {
        var state = new SharedState();
        var agent = new ParallelAgent("par", "d", [FakeAgent.Returning("a", "好"), FakeAgent.Failing("b", "超时")], 2);

        var outcome = await agent.RunAsync(AgentTestContext.Create("x", state: state), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("[a] 好\n[b] （失败：超时）", outcome.Output);
        Assert.Null(state.Get("b"));
    }

    [Fact]
    public async Task AllBranchesFailing_FailsTheOutcome()
    {
        var agent = new ParallelAgent("par", "d", [FakeAgent.Failing("a", "x"), FakeAgent.Failing("b", "y")], 2);

        var outcome = await agent.RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("所有分支都失败", outcome.Error);
    }

    [Fact]
    public async Task TheMerger_GetsTheResultsAndTheRule_AndItsOutputIsTheResult()
    {
        var merger = FakeAgent.Returning("merger", "合并后的结论");
        var agent = new ParallelAgent("par", "d", [FakeAgent.Returning("a", "甲"), FakeAgent.Returning("b", "乙")], 2, merger);

        var outcome = await agent.RunAsync(AgentTestContext.Create("总结"), CancellationToken.None);

        Assert.Equal("合并后的结论", outcome.Output);
        Assert.Equal("总结\n\n以下是各分支的结果：\n[a] 甲\n[b] 乙\n" + ParallelAgent.MergerRule, Assert.Single(merger.Inputs));
        Assert.Contains("不要引入外部知识", merger.Inputs[0]);
    }

    [Fact]
    public async Task UsageOfBranchesAndMergerIsAddedUp()
    {
        var a = new FakeAgent("a", (_, _) => FakeAgent.WithUsage(new AgentOutcome(true, "1"), 10, 1));
        var b = new FakeAgent("b", (_, _) => FakeAgent.WithUsage(new AgentOutcome(true, "2"), 20, 2));
        var merger = new FakeAgent("m", (_, _) => FakeAgent.WithUsage(new AgentOutcome(true, "3"), 5, 5));

        var outcome = await new ParallelAgent("par", "d", [a, b], 2, merger).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.Equal(new TokenUsage(35, 8), outcome.Usage);
    }

    [Fact]
    public async Task BranchesReallyRunAtTheSameTime()
    {
        // Each branch waits until both branches have started. Run one after the other, the first branch would
        // wait for ever; the 10-second token then cancels the run and the test fails with OperationCanceledException.
        // So the test does not depend on how fast the machine is.
        const int branchCount = 2;
        int startedBranches = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<CancellationToken, Task> waitForTheOtherBranch = async cancellationToken =>
        {
            if (Interlocked.Increment(ref startedBranches) == branchCount)
            {
                allStarted.TrySetResult();
            }

            await allStarted.Task.WaitAsync(cancellationToken);
        };
        var a = new FakeAgent("a", (_, _) => new AgentOutcome(true, "1")) { WaitBeforeAnswer = waitForTheOtherBranch };
        var b = new FakeAgent("b", (_, _) => new AgentOutcome(true, "2")) { WaitBeforeAnswer = waitForTheOtherBranch };

        using var giveUp = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var outcome = await new ParallelAgent("par", "d", [a, b], branchCount).RunAsync(AgentTestContext.Create("x"), giveUp.Token);

        Assert.True(outcome.Success);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var branch = FakeAgent.Returning("a", "x");
        Assert.Throws<ArgumentException>(() => new ParallelAgent("p", "d", [], 1));
        Assert.Throws<ArgumentException>(() => new ParallelAgent("p", "d", [branch, FakeAgent.Returning("a", "y")], 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ParallelAgent("p", "d", [branch], 0));
        Assert.Throws<ArgumentNullException>(() => new ParallelAgent("p", "d", null!, 1));
    }
}
