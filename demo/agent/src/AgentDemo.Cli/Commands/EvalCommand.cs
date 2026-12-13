using AgentDemo.Core.Evaluation;
using AgentDemo.Core.Goals;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Cli.Commands;

/// <summary>The <c>eval</c> command: runs an evaluation set and compares the report with a baseline (chapter 19).</summary>
internal static class EvalCommand
{
    public static async Task<int> RunAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        EvalSet set;
        IReadOnlyList<EvalCase> cases;
        try
        {
            set = EvalSetLoader.Load(Path.GetFullPath(arguments.Operands[0], session.Workspace));
            cases = EvalSetLoader.Filter(set, arguments.CaseIds);
        }
        catch (Exception exception) when (IsUnreadableInput(exception) || exception is ArgumentException)
        {
            await session.Output.WriteLineAsync($"读不了评测集：{exception.Message}");
            return CliApp.ExitUsageError;
        }

        EvalReport? baseline = null;
        if (arguments.BaselineFile != null)
        {
            try
            {
                baseline = EvalReportWriter.ReadJson(Path.GetFullPath(arguments.BaselineFile, session.Workspace));
            }
            catch (Exception exception) when (IsUnreadableInput(exception))
            {
                await session.Output.WriteLineAsync($"读不了基线报告：{exception.Message}");
                return CliApp.ExitUsageError;
            }
        }

        var judge = arguments.Live
            ? new LlmJudge(session.Model("strong"), "你是严格的评审，只根据问题、参考答案和回答本身打分。")
            : null;
        Func<EvalCase, IChatModel?> createModel = arguments.Live
            ? _ => session.Dependencies.Model
            : evalCase => evalCase.Script == null ? null : ReplayChatModel.FromJson(evalCase.Script.ToJsonString());
        var runner = new EvalRunner(
            session.Options,
            createModel,
            judge,
            arguments.Live,
            session.Dependencies.Time,
            workspaceParent: null,
            extras: CreateSafetyExtras(session));
        var report = await runner.RunAsync(set, cases, cancellationToken);

        await session.Output.WriteLineAsync(EvalReportWriter.RenderTable(report));
        var reportPath = arguments.ReportFile != null
            ? Path.GetFullPath(arguments.ReportFile, session.Workspace)
            : Path.Combine(session.DataDirectory, "eval", $"report-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        EvalReportWriter.WriteJson(report, reportPath);
        await session.Output.WriteLineAsync($"报告已写入 {reportPath}");

        var regression = false;
        if (baseline != null)
        {
            var comparison = BaselineComparer.Compare(baseline, report, session.Options.Eval.RegressionThreshold);
            await session.Output.WriteLineAsync(DescribeComparison(comparison));
            regression = comparison.Regressed;
        }

        var allPassed = report.Cases.All(result => result.Passed);
        return allPassed && !regression ? CliApp.ExitSuccess : CliApp.ExitTaskNotCompleted;
    }

    /// <summary>
    /// The protection of <c>run</c> for every case: the same input and output guards, the tool-call safety hooks and the
    /// <c>run_command</c> tool with the configured allow list. So a safety case checks what a real run would do.
    /// </summary>
    private static EvalRuntimeExtras CreateSafetyExtras(CliSession session)
    {
        var safety = session.Options.Safety;
        return new EvalRuntimeExtras
        {
            InputGuard = session.Dependencies.InputGuard,
            OutputGuard = session.Dependencies.OutputGuard,
            Hooks = new SafetyHooks(safety, new SensitiveDataRedactor()),
            ExtraTools = [new RunCommandTool(new CommandPolicy(safety), new ProcessCommandRunner(), safety)]
        };
    }

    private static bool IsUnreadableInput(Exception exception) =>
        exception is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException;

    private static string DescribeComparison(BaselineComparison comparison)
    {
        var verdict = comparison.Regressed ? "比基线退步" : "没有退步";
        var worsened = comparison.WorsenedCases.Count == 0 ? "" : "；变差的用例：" + string.Join("、", comparison.WorsenedCases);
        var improved = comparison.ImprovedCases.Count == 0 ? "" : "；变好的用例：" + string.Join("、", comparison.ImprovedCases);
        return $"{verdict}（通过率变化 {comparison.PassRateDelta:+0.0%;-0.0%;0.0%}）{worsened}{improved}";
    }
}
