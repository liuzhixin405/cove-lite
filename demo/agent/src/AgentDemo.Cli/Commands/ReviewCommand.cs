using AgentDemo.Core.Coding;
using AgentDemo.Core.Goals;

namespace AgentDemo.Cli.Commands;

/// <summary>The <c>review</c> command: reviews a diff in two rounds (appendix G).</summary>
internal static class ReviewCommand
{
    /// <summary>The command that makes the diff when no file is given.</summary>
    public static readonly IReadOnlyList<string> DefaultDiffCommand = ["git", "diff", "HEAD"];

    public static async Task<int> RunAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        string diff;
        try
        {
            diff = arguments.DiffFile != null
                ? await File.ReadAllTextAsync(Path.GetFullPath(arguments.DiffFile, session.Workspace), cancellationToken)
                : await ReadGitDiffAsync(session, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await session.Output.WriteLineAsync($"拿不到 diff：{exception.Message}");
            return CliApp.ExitUsageError;
        }

        var result = await new CodeReviewWorkflow(session.DefaultModel, session.Prompts).ReviewAsync(diff, cancellationToken);
        // A finding may quote a key from the diff: the summary goes through the output guard.
        await session.Output.WriteLineAsync(session.CleanOutput(result.Summary));
        return result.Findings.Any(finding => finding.Severity == ReviewSeverity.P0) ? CliApp.ExitTaskNotCompleted : CliApp.ExitSuccess;
    }

    private static async Task<string> ReadGitDiffAsync(CliSession session, CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(session.Options.Safety.CommandTimeoutSeconds);
        var result = await new ProcessCommandRunner().RunAsync(DefaultDiffCommand, session.Workspace, timeout, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git diff 失败（退出码 {result.ExitCode}）：{result.StdErr.Trim()}");
        }

        return result.StdOut;
    }
}
