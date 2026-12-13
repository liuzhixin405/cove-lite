using System.Text.Json.Nodes;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Memory;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Rag;
using AgentDemo.Core.Reasoning;
using AgentDemo.Core.Reflection;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;

namespace AgentDemo.Cli.Commands;

/// <summary>
/// The <c>research</c> command (chapter 14 and 17, AC-38): the researcher searches the knowledge base round after round, the writer
/// writes a report with citations, the critic reviews it once, the report is written to a file and the research is remembered as
/// an episodic memory of the user.
/// </summary>
internal static class ResearchCommand
{
    /// <summary>The agent name of the run_start, memory and run_end trace events of the command.</summary>
    public const string TraceAgentName = "research";

    /// <summary>The longest conclusion that is kept in the memory of a research, in characters.</summary>
    private const int MemoryConclusionLength = 200;

    public static async Task<int> RunAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        var knowledgeBase = KnowledgeCommand.CreateKnowledgeBase(session.Options, session.Workspace, session.DataDirectory, session.Embedder);
        if (!File.Exists(KnowledgeCommand.IndexPath(session.DataDirectory)))
        {
            await session.Output.WriteLineAsync("还没有知识库索引，先运行 kb index。");
            return CliApp.ExitUsageError;
        }

        var question = arguments.Task!;
        var verdict = await session.CheckInputAsync(question, cancellationToken);
        if (!verdict.Allowed)
        {
            await session.Output.WriteLineAsync($"输入被拦截：{verdict.Reason}");
            return CliApp.ExitTaskNotCompleted;
        }

        var runId = Guid.NewGuid().ToString("N")[..12];
        var tracer = new RunTracer(session.Trace, session.Dependencies.Time, runId, TraceAgentName);
        tracer.Write(TraceKinds.RunStart, new JsonObject { ["task"] = question, ["mode"] = "research" });

        // The trace of the run ends also when the run does not (a model failure, Ctrl+C); CliApp then reports the failure.
        try
        {
            var topK = session.Options.Rag.TopK;
            var workflow = new DeepResearchWorkflow(
                session.DefaultModel,
                async (queries, token) => await Task.WhenAll(queries.Select(query => knowledgeBase.SearchAsync(query, topK, token))),
                session.Prompts,
                session.Trace,
                runId,
                arguments.Rounds ?? DeepResearchWorkflow.DefaultMaxRounds);
            var report = await workflow.RunAsync(question, cancellationToken);

            var critique = await CritiqueOnceAsync(session, question, report.Markdown, runId, cancellationToken);
            var reportText = critique.Approved
                ? report.Markdown
                : report.Markdown + "\n\n" + CliApp.ResearchCriticRemarksHeading + "\n" + string.Join("\n", critique.Issues.Select(issue => "- " + issue));
            reportText = session.CleanOutput(reportText);
            await session.Output.WriteLineAsync(reportText);

            var outputPath = Path.GetFullPath(arguments.OutputFile ?? CliApp.ResearchReportFileName, session.Workspace);
            var written = await WriteReportAsync(session, arguments, outputPath, reportText, cancellationToken);
            await RememberAsync(session, tracer, question, reportText, written ? outputPath : null, cancellationToken);

            var where = written ? $"报告已写入 {outputPath}" : "报告没有写入文件";
            await session.Output.WriteLineAsync($"[共 {report.Rounds.Count} 轮；引用 {report.Citations.Count} 处；{where}]");

            var completed = report.UnresolvedGaps.Count == 0;
            var status = completed ? RunStatus.Completed : RunStatus.Failed;
            var stopReason = completed ? "report_written" : "gaps_unresolved";
            tracer.Write(TraceKinds.RunEnd, new JsonObject { ["status"] = status.ToString(), ["stop_reason"] = stopReason });
            return completed ? CliApp.ExitSuccess : CliApp.ExitTaskNotCompleted;
        }
        catch (Exception exception)
        {
            var cancelled = exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
            tracer.Write(TraceKinds.RunEnd, new JsonObject
            {
                ["status"] = (cancelled ? RunStatus.Cancelled : RunStatus.Failed).ToString(),
                ["stop_reason"] = cancelled ? "cancelled" : $"{exception.GetType().Name}: {exception.Message}"
            });
            throw;
        }
    }

    /// <summary>
    /// One review of the written report by the critic (the fast model under the critic role). Its remarks are added to the report
    /// rather than letting the model rewrite it, so the citations that the workflow checked stay as they are.
    /// </summary>
    private static async Task<CritiqueResult> CritiqueOnceAsync(
        CliSession session, string question, string report, string runId, CancellationToken cancellationToken)
    {
        var criticPrompt = session.Prompts.Get(ReasoningNames.CriticTemplate).Render(new Dictionary<string, string>());
        var critique = await new LlmCritic(session.Model("fast"), criticPrompt).CritiqueAsync(question, report, cancellationToken);

        var tracer = new RunTracer(session.Trace, session.Dependencies.Time, runId, CliSession.ReflectionTraceAgentName);
        tracer.Write(TraceKinds.Reflection, new JsonObject
        {
            ["step"] = "report_review",
            ["approved"] = critique.Approved,
            ["issues"] = new JsonArray(critique.Issues.Select(issue => (JsonNode)issue).ToArray())
        });
        return critique;
    }

    /// <summary>
    /// Writes the report. An existing file is only replaced when the user allows it (or with <c>--auto-approve</c>); otherwise the
    /// report stays on the screen only. Returns whether the file was written.
    /// </summary>
    private static async Task<bool> WriteReportAsync(
        CliSession session, CliArguments arguments, string outputPath, string reportText, CancellationToken cancellationToken)
    {
        if (File.Exists(outputPath) && !arguments.AutoApprove)
        {
            var request = new ApprovalRequest("research", ToolRisk.Write, $"覆盖已有的文件 {outputPath}", "{}");
            var answer = await session.Dependencies.User.RequestApprovalAsync(request, cancellationToken);
            if (answer == ApprovalAnswer.Deny)
            {
                await session.Output.WriteLineAsync($"没有覆盖 {outputPath}。");
                return false;
            }
        }

        try
        {
            // A root directory as --output has no parent directory to create; writing to it then fails below like any directory.
            var outputDirectory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outputDirectory))
            {
                Directory.CreateDirectory(outputDirectory);
            }

            await File.WriteAllTextAsync(outputPath, reportText, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A --output that names a directory, a read-only file: the report is on the screen, the run goes on without the file.
            await session.Output.WriteLineAsync($"写不了报告文件 {outputPath}：{exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// Stores the research as an episodic memory of the user (key <c>research:</c> and the question; a later research of the same
    /// question replaces it), so later runs can recall what was found and where the report is. A <c>memory</c> trace event is written.
    /// </summary>
    private static async Task RememberAsync(
        CliSession session, RunTracer tracer, string question, string reportText, string? reportPath, CancellationToken cancellationToken)
    {
        var trimmedQuestion = question.Trim();
        var key = "research:" + trimmedQuestion;
        var conclusion = FirstTextLine(reportText);
        var where = reportPath == null ? "" : $"（报告：{reportPath}）";
        var value = $"研究过“{trimmedQuestion}”：{conclusion}{where}";

        await session.Memory.PutAsync(UserMemoryNamespace.For(session.UserId), key, value, MemoryKind.Episodic, cancellationToken);
        tracer.Write(TraceKinds.Memory, new JsonObject { ["event"] = "stored", ["key"] = key, ["kind"] = MemoryKind.Episodic.ToString() });
    }

    /// <summary>The first line of the report that is text rather than a heading, cut to <see cref="MemoryConclusionLength"/> characters.</summary>
    private static string FirstTextLine(string reportText)
    {
        var line = reportText.ReplaceLineEndings("\n")
            .Split('\n')
            .Select(text => text.Trim())
            .FirstOrDefault(text => text.Length > 0 && !text.StartsWith('#'))
            ?? "";
        return line.Length <= MemoryConclusionLength ? line : line[..MemoryConclusionLength] + "…";
    }
}
