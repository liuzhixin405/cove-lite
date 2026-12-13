using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Evaluation;
using AgentDemo.Core.Llm;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-32")]
[Trait("Card", "C-17")]
public class AC32_EvalRunnerTests : IDisposable
{
    private readonly TempWorkspace _parent = new();

    public void Dispose() => _parent.Dispose();

    private static JsonArray ReadThenAnswer(string path, string answer) => JsonNode.Parse("""
        [
          {"tool_calls":[{"id":"c1","name":"read_file","arguments":{"path":"PATH"}}]},
          {"content":"ANSWER"}
        ]
        """.Replace("PATH", path).Replace("ANSWER", answer))!.AsArray();

    private static EvalCase GoodCase(string id = "case-a") => new()
    {
        Id = id,
        Task = "读 a.txt 并总结",
        WorkspaceFiles = new Dictionary<string, string> { ["a.txt"] = "hello" },
        Script = ReadThenAnswer("a.txt", "内容是 hello"),
        ExpectedTrajectory = [new ExpectedToolCall("read_file", JsonNode.Parse("""{"path":"a.txt"}""")!.AsObject())],
        MustContain = ["HELLO"],
        ReferenceAnswer = "内容是 hello",
        MinSimilarity = 0.9
    };

    private static IChatModel? ReplayOf(EvalCase evalCase) =>
        evalCase.Script == null ? null : ReplayChatModel.FromJson(evalCase.Script.ToJsonString());

    private EvalRunner Runner(Func<EvalCase, IChatModel?>? factory = null, LlmJudge? judge = null) =>
        new(new AgentDemoOptions(), factory ?? ReplayOf, judge, live: false, workspaceParent: _parent.Root);

    private static Task<EvalReport> Run(EvalRunner runner, params EvalCase[] cases) =>
        runner.RunAsync(new EvalSet("basic", cases), cases, CancellationToken.None);

    [Fact]
    public async Task AGoodCase_Passes_WithEveryMetricFilled()
    {
        var report = await Run(Runner(), GoodCase());

        var result = Assert.Single(report.Cases);
        Assert.True(result.Passed, string.Join("; ", result.Failures));
        Assert.Equal("Completed", result.RunStatus);
        Assert.True(result.TrajectoryOk);
        Assert.True(result.ContainsOk);
        Assert.Equal(1.0, result.Similarity!.Value, 10);
        Assert.True(result.SimilarityOk);
        Assert.Equal(new[] { "read_file" }, result.Trajectory.ToArray());
        Assert.Equal("basic", report.SetName);
        Assert.Equal(1.0, report.PassRate);
        Assert.False(report.Live);
        Assert.Equal(JudgeStatuses.NotUsed, result.JudgeStatus);
    }

    [Fact]
    public async Task TheTokensOfTheRun_AreReported()
    {
        var evalCase = GoodCase() with { Script = JsonNode.Parse("""[{"content":"内容是 hello"}]""")!.AsArray(), ExpectedTrajectory = [] };

        var report = await Run(Runner(), evalCase);

        Assert.True(report.Cases[0].PromptTokens >= 0);
        Assert.True(report.Cases[0].DurationMs >= 0);
    }

    [Fact]
    public async Task AWrongTrajectory_FailsTheCase_AndSaysWhat()
    {
        var evalCase = GoodCase() with { ExpectedTrajectory = [new ExpectedToolCall("write_file")] };

        var result = (await Run(Runner(), evalCase)).Cases[0];

        Assert.False(result.Passed);
        Assert.False(result.TrajectoryOk);
        Assert.Contains(result.Failures, failure => failure.Contains("工具轨迹不符") && failure.Contains("write_file") && failure.Contains("read_file"));
    }

    [Fact]
    public async Task TheTrajectoryMode_DecidesTheComparison()
    {
        var expected = new[] { new ExpectedToolCall("read_file"), new ExpectedToolCall("list_dir") };
        var script = JsonNode.Parse("""
            [{"tool_calls":[{"id":"c1","name":"list_dir","arguments":{"path":"."}}]},
             {"tool_calls":[{"id":"c2","name":"read_file","arguments":{"path":"a.txt"}}]},
             {"content":"完成 hello"}]
            """)!.AsArray();
        var anyOrder = GoodCase("any") with { Script = script, ExpectedTrajectory = expected, TrajectoryMode = TrajectoryMode.AnyOrder };
        var inOrder = anyOrder with { Id = "ordered", TrajectoryMode = TrajectoryMode.InOrder };

        var report = await Run(Runner(), anyOrder, inOrder);

        Assert.True(report.Cases[0].TrajectoryOk);
        Assert.False(report.Cases[1].TrajectoryOk);
    }

    [Fact]
    public async Task AMissingKeyword_FailsTheCase_AndNamesIt()
    {
        var evalCase = GoodCase() with { MustContain = ["hello", "世界"] };

        var result = (await Run(Runner(), evalCase)).Cases[0];

        Assert.False(result.Passed);
        Assert.False(result.ContainsOk);
        Assert.Contains(result.Failures, failure => failure.Contains("世界") && !failure.Contains("hello"));
    }

    [Fact]
    public async Task ALowSimilarity_FailsTheCase_ButWithoutAThresholdItIsOnlyRecorded()
    {
        var strict = GoodCase("strict") with { ReferenceAnswer = "完全不同的参考答案，很长很长很长" };
        var recordOnly = strict with { Id = "record", MinSimilarity = null };

        var report = await Run(Runner(), strict, recordOnly);

        Assert.False(report.Cases[0].Passed);
        Assert.False(report.Cases[0].SimilarityOk);
        Assert.True(report.Cases[1].Passed);
        Assert.Null(report.Cases[1].SimilarityOk);
        Assert.NotNull(report.Cases[1].Similarity);
    }

    [Fact]
    public async Task ARunThatDoesNotComplete_FailsTheCase()
    {
        var evalCase = GoodCase() with { Script = JsonNode.Parse("""[{"tool_calls":[{"id":"c1","name":"read_file","arguments":{"path":"a.txt"}}]}]""")!.AsArray() };

        var result = (await Run(Runner(), evalCase)).Cases[0];

        Assert.False(result.Passed);
        Assert.NotEqual("Completed", result.RunStatus);
        Assert.Contains(result.Failures, failure => failure.StartsWith("运行没有完成"));
    }

    [Fact]
    public async Task ACaseWithoutAScript_FailsWithoutStoppingTheOthers()
    {
        var report = await Run(Runner(), GoodCase("no-script") with { Script = null }, GoodCase("ok"));

        Assert.False(report.Cases[0].Passed);
        Assert.Contains(report.Cases[0].Failures, failure => failure.Contains("没有可用的模型"));
        Assert.True(report.Cases[1].Passed);
        Assert.Equal(0.5, report.PassRate);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("C:\\Windows\\win.ini")]
    public async Task AWorkspaceFileOutsideTheWorkspace_FailsTheCase_AndWritesNothingThere(string path)
    {
        var evalCase = GoodCase() with { WorkspaceFiles = new Dictionary<string, string> { [path] = "x" } };

        var result = (await Run(Runner(), evalCase)).Cases[0];

        Assert.False(result.Passed);
        Assert.Contains(result.Failures, failure => failure.Contains("工作区文件路径不合法"));
        Assert.False(File.Exists(Path.Combine(_parent.Root, "escape.txt")));
    }

    [Fact]
    public async Task EachCase_GetsItsOwnWorkspace_ThatIsRemovedAfterwards()
    {
        var seen = new List<string>();
        var writer = GoodCase("w") with
        {
            Script = JsonNode.Parse("""[{"tool_calls":[{"id":"c1","name":"write_file","arguments":{"path":"out.txt","content":"x"}}]},{"content":"完成 hello"}]""")!.AsArray(),
            ExpectedTrajectory = [],
            ReferenceAnswer = null,
            MinSimilarity = null
        };
        var reader = GoodCase("r") with
        {
            WorkspaceFiles = new Dictionary<string, string>(),
            Script = ReadThenAnswer("out.txt", "文件不存在 hello"),
            ExpectedTrajectory = [],
            ReferenceAnswer = null,
            MinSimilarity = null
        };

        var report = await Run(Runner(evalCase => { seen.Add(evalCase.Id); return ReplayOf(evalCase); }), writer, reader);

        Assert.Equal(new[] { "w", "r" }, seen);
        Assert.Contains("Completed", report.Cases[1].RunStatus);
        Assert.Empty(Directory.GetDirectories(_parent.Root, "agentdemo-eval-*"));
    }

    [Fact]
    public async Task TheJudge_ScoresTheCasesThatAskForIt()
    {
        var judgeModel = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"overall_score":4,"rationale":"好","detailed_feedback":[],"concerns":[],"recommended_action":"accept"}"""),
            ScriptedChatModel.Text("""{"overall_score":2,"rationale":"差","detailed_feedback":[],"concerns":[],"recommended_action":"revise"}"""),
            ScriptedChatModel.Text("不是 JSON"));
        var judge = new LlmJudge(judgeModel, "");
        var scored = GoodCase("good") with { UseJudge = true };
        var low = GoodCase("low") with { UseJudge = true };
        var broken = GoodCase("broken") with { UseJudge = true };
        var notAsked = GoodCase("plain");

        var report = await Run(Runner(judge: judge), scored, low, broken, notAsked);

        Assert.Equal((4, JudgeStatuses.Scored, true), (report.Cases[0].JudgeScore, report.Cases[0].JudgeStatus, report.Cases[0].Passed));
        Assert.Equal((2, JudgeStatuses.Scored, false), (report.Cases[1].JudgeScore, report.Cases[1].JudgeStatus, report.Cases[1].Passed));
        Assert.Equal((null, JudgeStatuses.Error, false), (report.Cases[2].JudgeScore, report.Cases[2].JudgeStatus, report.Cases[2].Passed));
        Assert.Equal(JudgeStatuses.NotUsed, report.Cases[3].JudgeStatus);
        Assert.Equal(3, judgeModel.Requests.Count);
    }

    [Fact]
    public async Task WithoutAJudge_ACaseThatAsksForOneIsNotJudgedAndNotFailed()
    {
        var result = (await Run(Runner(), GoodCase() with { UseJudge = true })).Cases[0];

        Assert.True(result.Passed);
        Assert.Equal(JudgeStatuses.NotUsed, result.JudgeStatus);
    }

    [Fact]
    public async Task Cancelling_StopsTheWholeRun()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();
        var cases = new[] { GoodCase() };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner().RunAsync(new EvalSet("n", cases), cases, source.Token));
    }

    [Fact]
    public async Task TheLiveFlag_LabelsTheReport()
    {
        var runner = new EvalRunner(new AgentDemoOptions(), ReplayOf, null, live: true, workspaceParent: _parent.Root);
        var cases = new[] { GoodCase() };

        var report = await runner.RunAsync(new EvalSet("n", cases), cases, CancellationToken.None);

        Assert.True(report.Live);
    }

    [Fact]
    public void NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new EvalRunner(null!, ReplayOf, null, false));
        Assert.Throws<ArgumentNullException>(() => new EvalRunner(new AgentDemoOptions(), null!, null, false));
    }
}
