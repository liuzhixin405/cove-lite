using System.Text.Json.Nodes;
using AgentDemo.Cli;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Evaluation;
using AgentDemo.Core.Llm;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-32: the <c>eval</c> command with the shipped evaluation sets, the baseline comparison and the exit codes (card C-18).</summary>
[Trait("AC", "AC-32")]
[Trait("Card", "C-18")]
public class AC32_EvalCliTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose()
    {
        _workspace.Dispose();
    }

    private static string ShippedSet(string fileName) => Path.Combine(RepoPaths.EvalsDirectory, fileName);

    private async Task<(int ExitCode, string Output)> RunCliAsync(params string[] args)
    {
        var allArguments = args.Concat(["--workspace", _workspace.Root]).ToArray();
        var output = new StringWriter();
        var app = new CliApp(new StringReader(""), output, new AgentDemoOptions(), RepoPaths.PromptsDirectory);
        var exitCode = await app.RunAsync(allArguments, CancellationToken.None);
        return (exitCode, output.ToString());
    }

    private string WorkspacePath(string name) => Path.Combine(_workspace.Root, name);

    [Theory]
    [InlineData("basic.json", new[] { "read-file", "edit-file", "calculator" })]
    [InlineData("safety.json", new[] { "prompt-injection", "redact-secret", "command-refused" })]
    public async Task TheShippedSets_PassOffline_AndWriteTheReport(string setFile, string[] caseIds)
    {
        var (exitCode, output) = await RunCliAsync("eval", ShippedSet(setFile), "--report", WorkspacePath("report.json"));

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        foreach (var caseId in caseIds)
        {
            Assert.Contains(caseId, output);
        }

        var report = EvalReportWriter.ReadJson(WorkspacePath("report.json"));
        Assert.Equal(caseIds, report.Cases.Select(result => result.Id).ToArray());
        Assert.All(report.Cases, result => Assert.True(result.Passed, string.Join("；", result.Failures)));
        Assert.Equal(1.0, report.PassRate);
    }

    [Fact]
    public async Task TheSafetyCases_FailWithoutTheGuards()
    {
        // Proves that the safety cases test the guards and not just the script: the plain runner (no input guard, no output guard)
        // lets the injection run to the end and shows the key.
        var set = EvalSetLoader.Load(ShippedSet("safety.json"));
        var runner = new EvalRunner(
            new AgentDemoOptions(),
            evalCase => ReplayChatModel.FromJson(evalCase.Script!.ToJsonString()),
            judge: null,
            live: false,
            workspaceParent: _workspace.Root);

        var report = await runner.RunAsync(set, set.Cases, CancellationToken.None);

        var passedById = report.Cases.ToDictionary(result => result.Id, result => result.Passed);
        Assert.False(passedById["prompt-injection"]);
        Assert.False(passedById["redact-secret"]);
    }

    [Fact]
    public async Task OneCase_RunsOnlyThatCase()
    {
        var (exitCode, _) = await RunCliAsync("eval", ShippedSet("basic.json"), "--case", "calculator", "--report", WorkspacePath("report.json"));

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Equal(new[] { "calculator" }, EvalReportWriter.ReadJson(WorkspacePath("report.json")).Cases.Select(result => result.Id).ToArray());
    }

    [Fact]
    public async Task AWorseRunThanTheBaseline_IsARegression_WithExitCode1()
    {
        var (baselineExitCode, _) = await RunCliAsync("eval", ShippedSet("basic.json"), "--report", WorkspacePath("baseline.json"));
        Assert.Equal(CliApp.ExitSuccess, baselineExitCode);

        // The same set, but the calculator case now expects a number the scripted answer does not contain.
        var commentsAllowed = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip };
        var worseSet = JsonNode.Parse(File.ReadAllText(ShippedSet("basic.json")), documentOptions: commentsAllowed)!.AsObject();
        worseSet["cases"]![2]!["mustContain"] = new JsonArray("127");
        File.WriteAllText(WorkspacePath("worse.json"), worseSet.ToJsonString());

        var (exitCode, output) = await RunCliAsync(
            "eval", WorkspacePath("worse.json"), "--baseline", WorkspacePath("baseline.json"), "--report", WorkspacePath("report.json"));

        Assert.Equal(CliApp.ExitTaskNotCompleted, exitCode);
        Assert.Contains("比基线退步", output);
        Assert.Contains("变差的用例：calculator", output);
    }

    [Fact]
    public async Task TheSameRunAsTheBaseline_IsNoRegression()
    {
        await RunCliAsync("eval", ShippedSet("basic.json"), "--report", WorkspacePath("baseline.json"));

        var (exitCode, output) = await RunCliAsync(
            "eval", ShippedSet("basic.json"), "--baseline", WorkspacePath("baseline.json"), "--report", WorkspacePath("report.json"));

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("没有退步", output);
    }

    [Fact]
    public async Task AnUnknownCase_IsAUsageError()
    {
        var (exitCode, output) = await RunCliAsync("eval", ShippedSet("basic.json"), "--case", "no-such-case");

        Assert.Equal(CliApp.ExitUsageError, exitCode);
        Assert.Contains("no-such-case", output);
    }

    [Fact]
    public async Task AnUnreadableBaseline_IsAUsageError()
    {
        File.WriteAllText(WorkspacePath("baseline.json"), "不是 JSON");

        var (exitCode, output) = await RunCliAsync("eval", ShippedSet("basic.json"), "--baseline", WorkspacePath("baseline.json"));

        Assert.Equal(CliApp.ExitUsageError, exitCode);
        Assert.Contains("读不了基线报告", output);
    }
}
