using AgentDemo.Core.Configuration;
using AgentDemo.Core.Goals;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>A command runner for tests that answers from a function and records the commands.</summary>
internal sealed class FakeCommandRunner : ICommandRunner
{
    private readonly Func<IReadOnlyList<string>, CommandResult> _respond;

    public FakeCommandRunner(Func<IReadOnlyList<string>, CommandResult>? respond = null)
    {
        _respond = respond ?? (_ => new CommandResult(0, "", "", false));
    }

    public List<(IReadOnlyList<string> Argv, string WorkingDirectory, TimeSpan Timeout)> Calls { get; } = [];

    public Task<CommandResult> RunAsync(IReadOnlyList<string> argv, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls.Add((argv, workingDirectory, timeout));
        return Task.FromResult(_respond(argv));
    }
}

[Trait("AC", "AC-19")]
[Trait("Card", "L-50")]
public class AC19_GoalMonitorTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private GoalMonitor Create(IChatModel? judge = null, FakeCommandRunner? commands = null) =>
        new(_workspace.Root, new WorkspacePathResolver(_workspace.Root), commands ?? new FakeCommandRunner(), judge);

    private static Goal HelloGoal(params SuccessCriterion[] extra) => new(
        "生成 hello.txt 且内容含 hello",
        [
            new SuccessCriterion("文件存在", CriterionKind.FileExists, "hello.txt"),
            new SuccessCriterion("内容正确", CriterionKind.FileContains, "hello.txt", "hello"),
            .. extra
        ],
        3);

    [Fact]
    public async Task FileMissing_BothDeterministicCriteriaAreUnmet_WithOneFeedbackLineEach()
    {
        var evaluation = await Create().EvaluateAsync(HelloGoal(), "没写文件", CancellationToken.None);

        Assert.False(evaluation.Met);
        Assert.Equal(new[] { "文件存在", "内容正确" }, evaluation.Unmet.ToArray());
        Assert.Equal("- 文件存在：文件不存在：hello.txt\n- 内容正确：文件不存在：hello.txt", evaluation.Feedback);
    }

    [Fact]
    public async Task FileWithTheText_MeetsTheGoal()
    {
        _workspace.WriteFile("hello.txt", "say hello to all");

        var evaluation = await Create().EvaluateAsync(HelloGoal(), "完成", CancellationToken.None);

        Assert.True(evaluation.Met);
        Assert.Empty(evaluation.Unmet);
        Assert.Equal("", evaluation.Feedback);
    }

    [Fact]
    public async Task FileWithoutTheText_OnlyTheContentCriterionIsUnmet()
    {
        _workspace.WriteFile("hello.txt", "goodbye");

        var evaluation = await Create().EvaluateAsync(HelloGoal(), "完成", CancellationToken.None);

        Assert.Equal(new[] { "内容正确" }, evaluation.Unmet.ToArray());
        Assert.Equal("- 内容正确：文件里没有找到“hello”", evaluation.Feedback);
    }

    [Fact]
    public async Task FileContains_IsCaseSensitive()
    {
        _workspace.WriteFile("hello.txt", "HELLO");

        var evaluation = await Create().EvaluateAsync(HelloGoal(), "完成", CancellationToken.None);

        Assert.Equal(new[] { "内容正确" }, evaluation.Unmet.ToArray());
    }

    [Fact]
    public async Task APathOutsideTheWorkspace_IsUnmet_WithoutReadingAnything()
    {
        var goal = new Goal("g", [new SuccessCriterion("越界", CriterionKind.FileExists, "../secret.txt")], 1);

        var evaluation = await Create().EvaluateAsync(goal, "", CancellationToken.None);

        Assert.Equal("- 越界：路径不在工作区内：../secret.txt", evaluation.Feedback);
    }

    [Fact]
    public async Task Commands_RunWithoutAShell_InTheWorkspace_WithATimeout_AndExitCodeZeroMeansMet()
    {
        var commands = new FakeCommandRunner(argv => new CommandResult(argv[1] == "ok" ? 0 : 3, "", "", false));
        var goal = new Goal("g",
        [
            new SuccessCriterion("通过", CriterionKind.CommandSucceeds, "dotnet ok"),
            new SuccessCriterion("失败", CriterionKind.CommandSucceeds, "dotnet bad")
        ], 1);

        var evaluation = await Create(commands: commands).EvaluateAsync(goal, "", CancellationToken.None);

        Assert.Equal(new[] { "失败" }, evaluation.Unmet.ToArray());
        Assert.Equal("- 失败：命令失败（退出码 3）", evaluation.Feedback);
        Assert.Equal(new[] { "dotnet", "ok" }, commands.Calls[0].Argv.ToArray());
        Assert.Equal(_workspace.Root, commands.Calls[0].WorkingDirectory);
        Assert.Equal(GoalMonitor.CommandTimeout, commands.Calls[0].Timeout);
    }

    [Fact]
    public async Task ACommandThatTimesOutOrCannotStart_IsUnmet_WithTheReason()
    {
        var timedOut = new FakeCommandRunner(_ => new CommandResult(-1, "", "", true));
        var cannotStart = new FakeCommandRunner(_ => throw new InvalidOperationException("找不到 nope"));
        var goal = new Goal("g", [new SuccessCriterion("c", CriterionKind.CommandSucceeds, "nope run")], 1);

        var first = await Create(commands: timedOut).EvaluateAsync(goal, "", CancellationToken.None);
        var second = await Create(commands: cannotStart).EvaluateAsync(goal, "", CancellationToken.None);
        var empty = await Create().EvaluateAsync(new Goal("g", [new SuccessCriterion("c", CriterionKind.CommandSucceeds, "  ")], 1), "", CancellationToken.None);

        Assert.Equal("- c：命令超时", first.Feedback);
        Assert.Equal("- c：命令无法启动：找不到 nope", second.Feedback);
        Assert.Equal("- c：命令为空", empty.Feedback);
    }

    private static SuccessCriterion Judged(string name = "语气正式", string statement = "回答语气正式") =>
        new(name, CriterionKind.LlmJudge, "", statement);

    [Theory]
    [InlineData("经过检查，True。", true)]
    [InlineData("true，写得不错", true)]
    [InlineData("<think>先想想 False</think>True", true)]
    [InlineData("False，因为语气随意。", false)]
    [InlineData("FALSE", false)]
    public async Task TheJudgesReply_DecidesByTheFirstTrueOrFalse(string reply, bool expectedMet)
    {
        var judge = new ScriptedChatModel(ScriptedChatModel.Text(reply));

        var evaluation = await Create(judge).EvaluateAsync(new Goal("写一封信", [Judged()], 3), "尊敬的先生", CancellationToken.None);

        Assert.Equal(expectedMet, evaluation.Met);
        if (!expectedMet)
        {
            Assert.StartsWith("- 语气正式：", evaluation.Feedback);
        }
    }

    [Fact]
    public async Task ReplyWithNeitherTrueNorFalse_IsUnmet_WithTheUnparsableReason()
    {
        var judge = new ScriptedChatModel(ScriptedChatModel.Text("我觉得还行吧"));

        var evaluation = await Create(judge).EvaluateAsync(new Goal("g", [Judged()], 3), "x", CancellationToken.None);

        Assert.False(evaluation.Met);
        Assert.Equal("- 语气正式：判定无法解析", evaluation.Feedback);
    }

    [Fact]
    public async Task WordsContainingTrueOrFalse_AreNotAnAnswer()
    {
        var judge = new ScriptedChatModel(ScriptedChatModel.Text("untrue and falsely"));

        var evaluation = await Create(judge).EvaluateAsync(new Goal("g", [Judged()], 3), "x", CancellationToken.None);

        Assert.Equal("- 语气正式：判定无法解析", evaluation.Feedback);
    }

    [Fact]
    public async Task TheJudgeGetsTheGoalTheCriterionAndTheLatestOutput()
    {
        var judge = new ScriptedChatModel(ScriptedChatModel.Text("True"));

        await Create(judge).EvaluateAsync(new Goal("写一封信", [Judged()], 3), "尊敬的先生", CancellationToken.None);

        var request = Assert.Single(judge.Requests);
        Assert.Equal(0, request.Temperature);
        Assert.Equal(
            "目标：写一封信\n待判定的标准：语气正式：回答语气正式\n最新输出：\n尊敬的先生\n只回答 True 或 False，再用一句话说明理由。",
            Assert.Single(request.Messages).Content);
    }

    [Fact]
    public async Task TheJudgeIsOnlyAsked_WhenAllDeterministicCriteriaHold()
    {
        var judge = new ScriptedChatModel(ScriptedChatModel.Text("True"));
        var goal = HelloGoal(Judged());

        var failing = await Create(judge).EvaluateAsync(goal, "x", CancellationToken.None);
        _workspace.WriteFile("hello.txt", "hello");
        var passing = await Create(judge).EvaluateAsync(goal, "x", CancellationToken.None);

        Assert.Equal(new[] { "文件存在", "内容正确" }, failing.Unmet.ToArray());
        Assert.True(passing.Met);
        Assert.Single(judge.Requests);
    }

    [Fact]
    public async Task EveryJudgedCriterionIsAskedOnItsOwn()
    {
        var judge = new ScriptedChatModel(ScriptedChatModel.Text("True"), ScriptedChatModel.Text("False，太长"));
        var goal = new Goal("g", [Judged("甲", "短"), Judged("乙", "清楚")], 3);

        var evaluation = await Create(judge).EvaluateAsync(goal, "x", CancellationToken.None);

        Assert.Equal(new[] { "乙" }, evaluation.Unmet.ToArray());
        Assert.Equal(2, judge.Requests.Count);
    }

    [Fact]
    public async Task WithoutAJudgeModel_AJudgedCriterionIsUnmet()
    {
        var evaluation = await Create().EvaluateAsync(new Goal("g", [Judged()], 3), "x", CancellationToken.None);

        Assert.Equal("- 语气正式：未提供评审模型", evaluation.Feedback);
    }

    [Fact]
    public async Task AGoalWithoutCriteria_IsMet()
    {
        var evaluation = await Create().EvaluateAsync(new Goal("g", [], 3), "x", CancellationToken.None);

        Assert.True(evaluation.Met);
    }

    [Fact]
    public async Task AFailingJudgeCall_IsNotCaught()
    {
        var judge = new ScriptedChatModel(ScriptedChatModel.Fail(503));

        await Assert.ThrowsAsync<ModelCallException>(() => Create(judge).EvaluateAsync(new Goal("g", [Judged()], 3), "x", CancellationToken.None));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var paths = new WorkspacePathResolver(_workspace.Root);
        Assert.Throws<ArgumentNullException>(() => new GoalMonitor(_workspace.Root, null!, new FakeCommandRunner(), null));
        Assert.Throws<ArgumentNullException>(() => new GoalMonitor(_workspace.Root, paths, null!, null));
        Assert.ThrowsAny<ArgumentException>(() => new GoalMonitor(" ", paths, new FakeCommandRunner(), null));
    }
}

[Trait("AC", "AC-19")]
[Trait("Card", "L-51")]
public class AC19_GoalDrivenLoopTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly RecordingTraceSink _trace = new();

    public void Dispose() => _workspace.Dispose();

    private static TaskContract Contract(int maxIterations = 3, bool complete = true) => new(
        complete ? "生成 hello.txt" : "",
        complete ? ["hello.txt"] : [],
        new Goal("hello.txt 含 hello",
            complete
                ?
                [
                    new SuccessCriterion("文件存在", CriterionKind.FileExists, "hello.txt"),
                    new SuccessCriterion("内容正确", CriterionKind.FileContains, "hello.txt", "hello")
                ]
                : [],
            maxIterations),
        complete ? ["工作区根目录"] : [],
        new BudgetOptions());

    private GoalDrivenLoop CreateLoop(Func<string, CancellationToken, Task<string>> produce) =>
        new(produce, new GoalMonitor(_workspace.Root, new WorkspacePathResolver(_workspace.Root), new FakeCommandRunner(), null), _trace, "run-1");

    [Fact]
    public async Task TheFirstAttemptWritesNothing_TheSecondWritesTheFile_SoItTakesTwoRounds()
    {
        var inputs = new List<string>();
        var loop = CreateLoop((input, _) =>
        {
            inputs.Add(input);
            if (inputs.Count == 2)
            {
                _workspace.WriteFile("hello.txt", "hello world");
            }

            return Task.FromResult($"第{inputs.Count}次产出");
        });

        var result = await loop.RunAsync(Contract(), CancellationToken.None);

        Assert.True(result.Met);
        Assert.Equal(2, result.Iterations);
        Assert.Equal("第2次产出", result.Output);
        Assert.Empty(result.Unmet);
        Assert.Equal(2, _trace.OfKind(TraceKinds.Reflection).Count());
        Assert.Empty(_trace.OfKind(TraceKinds.Escalation));
    }

    [Fact]
    public async Task TheFirstInputIsTheContractAndLaterOnesAddThePreviousOutputAndTheUnmetFeedback()
    {
        var inputs = new List<string>();
        var contract = Contract();
        var loop = CreateLoop((input, _) => { inputs.Add(input); return Task.FromResult($"输出{inputs.Count}"); });

        await loop.RunAsync(contract, CancellationToken.None);

        Assert.Equal(contract.Describe(), inputs[0]);
        Assert.Equal(
            contract.Describe() + "\n\n上一轮输出：\n输出1\n\n未满足：\n- 文件存在：文件不存在：hello.txt\n- 内容正确：文件不存在：hello.txt",
            inputs[1]);
    }

    [Fact]
    public async Task WhenNeverMet_AfterMaxIterations_ItIsNotAccepted_AnEscalationIsTraced_AndUnmetIsListed()
    {
        var loop = CreateLoop((_, _) => Task.FromResult("还是没写"));

        var result = await loop.RunAsync(Contract(maxIterations: 3), CancellationToken.None);

        Assert.False(result.Met);
        Assert.Equal(3, result.Iterations);
        Assert.Equal("未通过验收：还是没写", result.Output);
        Assert.Equal(new[] { "文件存在", "内容正确" }, result.Unmet.ToArray());
        var escalation = Assert.Single(_trace.OfKind(TraceKinds.Escalation));
        Assert.Equal("goal_not_met", escalation.Data["reason"]!.GetValue<string>());
        Assert.Equal(new[] { "文件存在", "内容正确" }, escalation.Data["unmet"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray());
        Assert.All(_trace.Events, traceEvent => Assert.Equal("run-1", traceEvent.RunId));
    }

    [Fact]
    public async Task AnIncompleteContract_IsNotStarted_AndTheQuestionsAreReturned()
    {
        var produced = 0;
        var loop = CreateLoop((_, _) => { produced++; return Task.FromResult("x"); });
        var contract = Contract(complete: false);

        var result = await loop.RunAsync(contract, CancellationToken.None);

        Assert.Equal(0, produced);
        Assert.False(result.Met);
        Assert.Equal(0, result.Iterations);
        Assert.Equal(contract.Negotiate().ToArray(), result.Unmet.ToArray());
        Assert.StartsWith("合约不完整：请确认：任务目标是什么；", result.Output);
    }

    [Fact]
    public void Negotiate_AsksOneQuestionPerMissingPart_InOrder()
    {
        Assert.Empty(Contract().Negotiate());
        Assert.Equal(
            new[] { "请确认：任务目标是什么", "请确认：需要交付哪些成果", "请确认：用什么标准验收", "请确认：任务可以涉及哪些文件或系统" },
            Contract(complete: false).Negotiate().ToArray());
        var onlyScopeMissing = Contract() with { Scope = [] };
        Assert.Equal(new[] { "请确认：任务可以涉及哪些文件或系统" }, onlyScopeMissing.Negotiate().ToArray());
        Assert.Equal(new[] { "请确认：任务目标是什么" }, (Contract() with { Objective = "  " }).Negotiate().ToArray());
    }

    [Fact]
    public void Describe_ListsObjectiveDeliverablesScopeAndCriteria()
    {
        var contract = Contract() with
        {
            Acceptance = new Goal("g",
            [
                new SuccessCriterion("文件存在", CriterionKind.FileExists, "hello.txt"),
                new SuccessCriterion("内容正确", CriterionKind.FileContains, "hello.txt", "hello"),
                new SuccessCriterion("语气", CriterionKind.LlmJudge, "", "语气正式"),
                new SuccessCriterion("只有名字", CriterionKind.LlmJudge)
            ], 3)
        };

        Assert.Equal(
            "目标：生成 hello.txt\n可交付物：\n- hello.txt\n范围：\n- 工作区根目录\n验收标准：\n- 文件存在：hello.txt\n- 内容正确：hello\n- 语气：语气正式\n- 只有名字",
            contract.Describe());
    }

    [Fact]
    public async Task AProducerException_IsNotCaught()
    {
        var loop = CreateLoop((_, _) => throw new InvalidOperationException("坏了"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => loop.RunAsync(Contract(), CancellationToken.None));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var monitor = new GoalMonitor(_workspace.Root, new WorkspacePathResolver(_workspace.Root), new FakeCommandRunner(), null);
        Func<string, CancellationToken, Task<string>> produce = (_, _) => Task.FromResult("");
        Assert.Throws<ArgumentNullException>(() => new GoalDrivenLoop(null!, monitor, _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new GoalDrivenLoop(produce, null!, _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new GoalDrivenLoop(produce, monitor, null!, "r"));
        Assert.ThrowsAny<ArgumentException>(() => new GoalDrivenLoop(produce, monitor, _trace, " "));
    }
}
