using AgentDemo.Core.Exploration;
using AgentDemo.Core.Safety;

namespace AgentDemo.Cli.Commands;

/// <summary>The <c>explore</c> command: the research exploration of chapter 21 (generate, review, rank, evolve) with the scientist in the loop.</summary>
internal static class ExploreCommand
{
    /// <summary>The number of rounds without <c>--rounds</c>.</summary>
    public const int DefaultRounds = 2;

    public static async Task<int> RunAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        var fast = session.Model("fast");
        var redactor = new SensitiveDataRedactor();
        var workflow = new ExplorationWorkflow(
            session.DefaultModel,
            new IdeaReviewer(fast, IdeaReviewer.DefaultReviewers),
            LlmIdeaComparer.Create(fast),
            session.Dependencies.InputGuard ?? new InputGuard(session.Options.Safety, new InjectionDetector(), null),
            new OutputGuard(redactor),
            session.Dependencies.User);

        var outputPath = arguments.OutputFile != null
            ? Path.GetFullPath(arguments.OutputFile, session.Workspace)
            : Path.Combine(session.DataDirectory, "exploration", $"exploration-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        var result = await workflow.RunAsync(arguments.Task!, arguments.Rounds ?? DefaultRounds, arguments.IdeasPerRound, outputPath, cancellationToken);
        if (!result.Success)
        {
            await session.Output.WriteLineAsync($"探索没有完成：{result.Error}");
            return CliApp.ExitTaskNotCompleted;
        }

        for (var index = 0; index < result.Ranked.Count; index++)
        {
            var idea = result.Ranked[index];
            await session.Output.WriteLineAsync($"{index + 1}. [{idea.Id}] ({idea.Rating:0}) {idea.Text}");
        }

        await session.Output.WriteLineAsync("\n元评审：\n" + result.MetaReview);
        await session.Output.WriteLineAsync($"\n[结果已写入 {outputPath}]");
        return CliApp.ExitSuccess;
    }
}
