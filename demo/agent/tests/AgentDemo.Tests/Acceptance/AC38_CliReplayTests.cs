using AgentDemo.Cli;
using AgentDemo.Core.Configuration;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-38 (part): the command line, run end to end with a replay script instead of a model.</summary>
[Trait("AC", "AC-38")]
[Trait("Card", "C-07")]
public class AC38_CliReplayTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly string _scriptPath;

    public AC38_CliReplayTests()
    {
        _scriptPath = Path.Combine(_workspace.Root, "..", Path.GetFileName(_workspace.Root) + ".script.json");
        _scriptPath = Path.GetFullPath(_scriptPath);
    }

    public void Dispose()
    {
        File.Delete(_scriptPath);
        _workspace.Dispose();
    }

    private async Task<(int ExitCode, string Output)> RunCliAsync(
        string script,
        string input,
        params string[] args)
    {
        File.WriteAllText(_scriptPath, script);
        var allArguments = args.Concat(["--workspace", _workspace.Root, "--model-script", _scriptPath]).ToArray();
        return await RunCliWithoutScriptAsync(input, allArguments);
    }

    private static async Task<(int ExitCode, string Output)> RunCliWithoutScriptAsync(
        string input,
        string[] args,
        AgentDemoOptions? options = null)
    {
        var output = new StringWriter();
        var app = new CliApp(new StringReader(input), output, options ?? new AgentDemoOptions(), RepoPaths.PromptsDirectory);
        var exitCode = await app.RunAsync(args, CancellationToken.None);
        return (exitCode, output.ToString());
    }

    private const string ReadThenAnswerScript = """
        [
          {"tool_calls":[{"id":"c1","name":"read_file","arguments":{"path":"a.txt"}}]},
          {"content":"a.txt 里写的是 hello"}
        ]
        """;

    [Fact]
    public async Task Run_WithReplayScript_ReadsTheFile_ShowsProgress_AndExitsWithZero()
    {
        _workspace.WriteFile("a.txt", "hello");

        var (exitCode, output) = await RunCliAsync(ReadThenAnswerScript, "", "run", "读取 a.txt", "--auto-approve");

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("→ read_file", output);
        Assert.Contains("← read_file 成功", output);
        Assert.Contains("a.txt 里写的是 hello", output);
        Assert.Contains("[状态：Completed", output);
    }

    [Fact]
    public async Task Run_ScriptRunningOutBeforeTheRunEnds_ExitsWithTwo()
    {
        _workspace.WriteFile("a.txt", "hello");
        const string script = """[{"tool_calls":[{"id":"c1","name":"read_file","arguments":{"path":"a.txt"}}]}]""";

        var (exitCode, output) = await RunCliAsync(script, "", "run", "读取 a.txt", "--auto-approve");

        Assert.Equal(CliApp.ExitReplayScriptExhausted, exitCode);
        Assert.Contains("回放脚本已用完", output);
    }

    [Theory]
    [InlineData("y\n", true)]
    [InlineData("a\n", true)]
    [InlineData("n\n", false)]
    [InlineData("", false)]
    public async Task Run_WriteNeedsApproval_OnlyYesAndAlwaysAllowIt(string typed, bool expectedWritten)
    {
        const string script = """
            [
              {"tool_calls":[{"id":"c1","name":"write_file","arguments":{"path":"out.txt","content":"data"}}]},
              {"content":"处理完了"}
            ]
            """;

        var (exitCode, output) = await RunCliAsync(script, typed, "run", "写 out.txt");

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Equal(expectedWritten, _workspace.Exists("out.txt"));
        Assert.Contains("[y]允许 / [n]拒绝 / [a]总是允许", output);
        Assert.Contains("write_file", output);
    }

    [Fact]
    public async Task Run_TaskNotCompleted_ExitsWithOne()
    {
        const string script = """[{"error":400}]""";

        var (exitCode, output) = await RunCliAsync(script, "", "run", "任意任务");

        Assert.Equal(CliApp.ExitTaskNotCompleted, exitCode);
        Assert.Contains("[状态：Failed，原因：model_error", output);
    }

    [Fact]
    public async Task Run_WithJsonProtocol_ReadsActionsFromTheReplyText()
    {
        _workspace.WriteFile("a.txt", "hello");
        const string script = """
            [
              {"content":"{\"tool\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}"},
              {"content":"{\"final_answer\":\"读完了\"}"}
            ]
            """;

        var (exitCode, output) = await RunCliAsync(script, "", "run", "读取 a.txt", "--protocol", "json");

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("读完了", output);
    }

    [Fact]
    public async Task RunWithPlan_PlansThenRunsTheSteps()
    {
        const string script = """
            [
              {"content":"{\"steps\":[{\"id\":\"1\",\"description\":\"整理\"}]}"},
              {"content":"整理完了"}
            ]
            """;

        var (exitCode, output) = await RunCliAsync(script, "", "run", "整理一下", "--plan", "--auto-approve");

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("1. 整理：整理完了", output);
    }

    [Fact]
    public async Task RunWithRoute_UsesTheRuleToChooseTheRoute()
    {
        var options = new AgentDemoOptions();
        options.Routing.UseLlmRouter = false;
        options.Routing.Rules = [new RoutingRule { Pattern = "创建|新建", Route = "write" }];
        File.WriteAllText(_scriptPath, """[{"content":"已创建"}]""");

        var (exitCode, output) = await RunCliWithoutScriptAsync(
            "",
            ["run", "新建一个文件", "--route", "--workspace", _workspace.Root, "--model-script", _scriptPath],
            options);

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("已创建", output);
    }

    [Fact]
    public async Task RunWithRoute_VagueTask_AsksTheUserForDetails_AndExitsWithOne()
    {
        var options = new AgentDemoOptions();
        options.Routing.UseLlmRouter = false;
        File.WriteAllText(_scriptPath, "[]");

        var (exitCode, output) = await RunCliWithoutScriptAsync(
            "",
            ["run", "弄一下", "--route", "--workspace", _workspace.Root, "--model-script", _scriptPath],
            options);

        Assert.Equal(CliApp.ExitTaskNotCompleted, exitCode);
        Assert.Contains("还不够具体", output);
    }

    [Theory]
    [InlineData("y\n", CliApp.ExitSuccess, "计划已批准")]
    [InlineData("n\n", CliApp.ExitTaskNotCompleted, "计划已拒绝")]
    public async Task Plan_ShowsThePlanAndAsksForApproval_WithoutRunningAnything(string typed, int expectedExitCode, string expectedText)
    {
        const string script = """[{"content":"{\"steps\":[{\"id\":\"1\",\"description\":\"读需求\"},{\"id\":\"2\",\"description\":\"写代码\",\"depends_on\":[\"1\"]}]}"}]""";

        var (exitCode, output) = await RunCliAsync(script, typed, "plan", "做一个计算器");

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Contains("[ ] 2. 写代码（依赖：1）", output);
        Assert.Contains(expectedText, output);
    }

    [Fact]
    public async Task Plan_WithAutoApprove_ShowsThePlanWithoutAsking()
    {
        const string script = """[{"content":"{\"steps\":[{\"id\":\"1\",\"description\":\"读需求\"}]}"}]""";

        // Nothing is typed: a question would read the end of input and count as a refusal.
        var (exitCode, output) = await RunCliAsync(script, "", "plan", "做一个计算器", "--auto-approve");

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("[ ] 1. 读需求", output);
        Assert.Contains("计划已批准", output);
        Assert.DoesNotContain("按下面的计划执行？", output);
    }

    [Fact]
    public async Task Chat_IsTheDefault_AnswersEachLine_AndStopsAtExit()
    {
        const string script = """[{"content":"你好呀"},{"content":"再见啦"}]""";

        var (exitCode, output) = await RunCliAsync(script, "你好\n\n再见\nexit\n何必再问\n");

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("你好呀", output);
        Assert.Contains("再见啦", output);
    }

    [Theory]
    [InlineData("run", "整理一下", "--plan", "--auto-approve")]
    [InlineData("run", "新建一个文件", "--route")]
    [InlineData("plan", "做一个计算器")]
    public async Task ScriptRunningOutInsideAPlanOrRouterOrPlanCommand_ExitsWithTwo_NotACrash(params string[] args)
    {
        var script = args.Contains("--plan")
            ? """[{"content":"{\"steps\":[{\"id\":\"1\",\"description\":\"整理\"}]}"}]"""
            : "[]";

        var (exitCode, output) = await RunCliAsync(script, "y\n", args);

        Assert.Equal(CliApp.ExitReplayScriptExhausted, exitCode);
        Assert.Contains("回放脚本已用完", output);
    }

    [Fact]
    public async Task ModelFailingInThePlanCommand_ExitsWithOne_NotACrash()
    {
        var (exitCode, output) = await RunCliAsync("""[{"error":400}]""", "", "plan", "做一个计算器");

        Assert.Equal(CliApp.ExitTaskNotCompleted, exitCode);
        Assert.Contains("模型调用失败", output);
    }

    [Theory]
    [InlineData("fly", "未知命令：fly")]
    [InlineData("run", "run 命令需要任务文字")]
    public async Task WrongCommandLine_ShowsTheProblemAndTheUsage_AndExitsWithSixtyFour(string command, string expectedError)
    {
        var (exitCode, output) = await RunCliWithoutScriptAsync("", [command]);

        Assert.Equal(CliApp.ExitUsageError, exitCode);
        Assert.Contains(expectedError, output);
        Assert.Contains("用法：AgentDemo.Cli", output);
    }

    [Fact]
    public async Task Help_ShowsTheUsage_AndExitsWithZero()
    {
        var (exitCode, output) = await RunCliWithoutScriptAsync("", ["--help"]);

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("--model-script", output);
    }

    [Fact]
    public async Task MissingWorkspace_OrBadScript_ExitsWithSixtyFour()
    {
        var missingWorkspace = await RunCliWithoutScriptAsync("", ["run", "x", "--workspace", Path.Combine(_workspace.Root, "不存在")]);
        File.WriteAllText(_scriptPath, "这不是 JSON");
        var badScript = await RunCliWithoutScriptAsync("", ["run", "x", "--workspace", _workspace.Root, "--model-script", _scriptPath]);
        var missingScript = await RunCliWithoutScriptAsync("", ["run", "x", "--workspace", _workspace.Root, "--model-script", _scriptPath + ".nope"]);

        Assert.Equal(CliApp.ExitUsageError, missingWorkspace.ExitCode);
        Assert.Contains("工作目录不存在", missingWorkspace.Output);
        Assert.Equal(CliApp.ExitUsageError, badScript.ExitCode);
        Assert.Contains("不是合法的 JSON", badScript.Output);
        Assert.Equal(CliApp.ExitUsageError, missingScript.ExitCode);
    }

    [Fact]
    public void ShippedPromptFiles_AreCopiedNextToTheProgram()
    {
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "prompts", "planner.md")));
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "prompts", "replanner.md")));
    }
}

/// <summary>
/// AC-38: the research assistant scenario, run end to end with the replay script <c>Fixtures/research.script.json</c>. It combines
/// planning, tools and RAG, a sequential team (researcher, then writer), reflection and memory (card C-26).
/// </summary>
[Trait("AC", "AC-38")]
[Trait("Card", "C-26")]
public class AC38_ResearchScenarioTests : IDisposable
{
    private const string Question = "比较三篇文档的退款规则";

    private static readonly string FixtureScript = Path.Combine(AppContext.BaseDirectory, "Fixtures", "research.script.json");

    private readonly TempWorkspace _workspace = new();

    public AC38_ResearchScenarioTests()
    {
        var docs = Path.Combine(_workspace.Root, "docs");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "refund-standard.md"), "# 标准商品\n\n标准商品签收后 7 天内可以无理由退款。");
        File.WriteAllText(Path.Combine(docs, "refund-fresh.md"), "# 生鲜商品\n\n生鲜商品只在签收后 24 小时内可以退款。");
        File.WriteAllText(Path.Combine(docs, "refund-custom.md"), "# 定制商品\n\n定制商品一经生产不支持退款。");
    }

    public void Dispose()
    {
        _workspace.Dispose();
    }

    private async Task<(int ExitCode, string Output)> RunCliAsync(string input, params string[] args)
    {
        var output = new StringWriter();
        var app = new CliApp(new StringReader(input), output, new AgentDemoOptions(), RepoPaths.PromptsDirectory);
        var exitCode = await app.RunAsync(args.Concat(["--workspace", _workspace.Root]).ToArray(), CancellationToken.None);
        return (exitCode, output.ToString());
    }

    private async Task IndexAsync()
    {
        var (exitCode, output) = await RunCliAsync("", "kb", "index");
        Assert.True(exitCode == CliApp.ExitSuccess, output);
    }

    private string ReportPath => Path.Combine(_workspace.Root, CliApp.ResearchReportFileName);

    /// <summary>The events of the research run, in the order they were written.</summary>
    private List<System.Text.Json.Nodes.JsonObject> TraceEventsOfTheRun()
    {
        var traceDirectory = Path.Combine(_workspace.Root, new AgentDemoOptions().Memory.DataDirectoryName, CliApp.TraceDirectoryName);
        var traceFile = Assert.Single(Directory.GetFiles(traceDirectory, "*.jsonl"));
        return File.ReadAllLines(traceFile)
            .Select(line => System.Text.Json.Nodes.JsonNode.Parse(line)!.AsObject())
            .ToList();
    }

    [Fact]
    public async Task Research_WritesTheReportWithCitations_AndTracesEveryPatternInOrder()
    {
        await IndexAsync();

        var (exitCode, output) = await RunCliAsync("", "research", Question, "--model-script", FixtureScript, "--auto-approve");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        var report = File.ReadAllText(ReportPath);
        Assert.Contains("[docs/refund-standard.md#0]", report);
        Assert.Contains("[docs/refund-fresh.md#0]", report);
        Assert.Contains("[docs/refund-custom.md#0]", report);

        var events = TraceEventsOfTheRun();
        var kinds = events.Select(traceEvent => (string)traceEvent["kind"]!).ToList();
        var expectedOrder = new[] { "plan", "tool_call", "reflection", "memory", "run_end" };
        var position = -1;
        foreach (var kind in expectedOrder)
        {
            position = kinds.IndexOf(kind, position + 1);
            Assert.True(position >= 0, $"trace 里在前一项之后没有 {kind}：{string.Join(", ", kinds)}");
        }

        var search = events.First(traceEvent => (string)traceEvent["kind"]! == "tool_call");
        Assert.Equal("search_knowledge", (string)search["data"]!["tool"]!);

        // The sequential team: the researcher's events come before the writer's.
        var agents = events.Select(traceEvent => (string)traceEvent["agent"]!).ToList();
        Assert.Contains("researcher", agents);
        Assert.Contains("writer", agents);
        Assert.True(agents.LastIndexOf("researcher") < agents.IndexOf("writer"), string.Join(", ", agents));
    }

    [Fact]
    public async Task Research_IsRememberedForTheUser()
    {
        await IndexAsync();

        await RunCliAsync("", "research", Question, "--model-script", FixtureScript, "--auto-approve");
        var (_, listOutput) = await RunCliAsync("", "memory", "list");

        Assert.Contains("research:" + Question, listOutput);
    }

    [Fact]
    public async Task AScriptThatRunsOut_ExitsWithTwo()
    {
        await IndexAsync();
        var shortScript = Path.Combine(_workspace.Root, "short.script.json");
        var firstEntry = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(FixtureScript))!.AsArray()[0]!.ToJsonString();
        File.WriteAllText(shortScript, "[" + firstEntry + "]");

        var (exitCode, output) = await RunCliAsync("", "research", Question, "--model-script", shortScript, "--auto-approve");

        Assert.Equal(CliApp.ExitReplayScriptExhausted, exitCode);
        Assert.Contains("回放脚本已用完", output);
    }

    [Fact]
    public async Task AnExistingReport_IsOnlyReplacedWhenTheUserAllowsIt()
    {
        await IndexAsync();
        File.WriteAllText(ReportPath, "旧报告");

        var (exitCode, output) = await RunCliAsync("n\n", "research", Question, "--model-script", FixtureScript);

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.Equal("旧报告", File.ReadAllText(ReportPath));
        Assert.Contains("报告没有写入文件", output);
    }
}
