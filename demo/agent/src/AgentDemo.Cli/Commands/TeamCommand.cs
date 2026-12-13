using AgentDemo.Core.Agents;
using AgentDemo.Core.Tools;

namespace AgentDemo.Cli.Commands;

/// <summary>The <c>team</c> command: loads a team definition and lets the team do a task (chapter 7).</summary>
internal static class TeamCommand
{
    public static async Task<int> RunAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        var teamFile = Path.GetFullPath(arguments.Operands[0], session.Workspace);
        TeamDefinition definition;
        try
        {
            definition = TeamDefinition.FromJson(await File.ReadAllTextAsync(teamFile, cancellationToken));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            await session.Output.WriteLineAsync($"读不了团队文件 {teamFile}：{exception.Message}");
            return CliApp.ExitUsageError;
        }

        IAgent team;
        try
        {
            var knownTools = session.Dependencies.Tools.All.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
            team = AgentTeamLoader.Load(definition, role => CreateRoleAgent(session, role), session.DefaultModel, knownTools);
        }
        catch (InvalidDataException exception)
        {
            await session.Output.WriteLineAsync($"团队定义有问题：{exception.Message}");
            return CliApp.ExitUsageError;
        }

        // The first model to see the task can be the manager of a hierarchical team, which is not a runtime run with its own check.
        var verdict = await session.CheckInputAsync(arguments.Task!, cancellationToken);
        if (!verdict.Allowed)
        {
            await session.Output.WriteLineAsync($"输入被拦截：{verdict.Reason}");
            return CliApp.ExitTaskNotCompleted;
        }

        var state = new SharedState();
        state.Set("user:id", session.UserId);
        var context = new AgentContext
        {
            Input = arguments.Task!,
            State = state,
            Trace = session.Trace,
            Depth = 0
        };
        var outcome = await team.RunAsync(context, cancellationToken);
        // The roles' answers went through the runtime's output guard; the team's combined answer goes through it too.
        await session.Output.WriteLineAsync(session.CleanOutput(outcome.Output));
        if (!outcome.Success)
        {
            await session.Output.WriteLineAsync($"[团队没有完成：{outcome.Error}]");
        }

        return outcome.Success ? CliApp.ExitSuccess : CliApp.ExitTaskNotCompleted;
    }

    /// <summary>One role of the team as an agent that runs the shared runtime with the role's prompt and tools.</summary>
    private static IAgent CreateRoleAgent(CliSession session, TeamAgentDefinition role)
    {
        var persona = $"你的角色：{role.Role}\n你的目标：{role.Goal}\n背景：{role.Backstory}";
        var rolePrompt = TryReadRoleTemplate(session, role.Name) is { } template ? template + "\n\n" + persona : persona;
        return new LlmAgent(
            new LlmAgentOptions
            {
                Name = role.Name,
                Description = $"{role.Role}：{role.Goal}",
                RolePrompt = rolePrompt,
                // Least privilege: the role gets exactly the tools of its definition, so an empty list means no tools at all.
                AllowedTools = role.Tools,
                ModelTier = string.IsNullOrWhiteSpace(role.Profile) ? null : role.Profile,
                UserId = session.UserId
            },
            session.Runtime);
    }

    /// <summary>
    /// The text of <c>prompts/roles/&lt;name&gt;.md</c>, or <c>null</c> when the team has a role without a template of its own. A
    /// template with variables (such as <c>roles/reviewer</c>, the code review prompt with <c>{{diff}}</c>) is not a team role
    /// template either: the team has nothing to fill in, so the role uses its role and goal text.
    /// </summary>
    private static string? TryReadRoleTemplate(CliSession session, string roleName)
    {
        try
        {
            var template = session.Prompts.Get($"roles/{roleName}");
            if (template.VariableNames.Count > 0)
            {
                return null;
            }

            return template.Render(new Dictionary<string, string>());
        }
        catch (Exception exception) when (exception is KeyNotFoundException or ArgumentException)
        {
            return null;
        }
    }
}
