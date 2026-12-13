using AgentDemo.Core.Runtime;

namespace AgentDemo.Cli.Commands;

/// <summary>The <c>memory</c> command: lists, searches and deletes the long-term memories of the user.</summary>
internal static class MemoryCommand
{
    /// <summary>How many hits <c>memory search</c> shows.</summary>
    public const int SearchLimit = 10;

    public static async Task<int> RunAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        var memoryNamespace = PromptExtrasProvider.UserNamespace(session.UserId);
        switch (arguments.SubCommand)
        {
            case "list":
                var records = await session.Memory.ListAsync(memoryNamespace, cancellationToken);
                await session.Output.WriteLineAsync(records.Count == 0 ? "没有长期记忆" : string.Join("\n", records.Select(Describe)));
                return CliApp.ExitSuccess;

            case "search":
                var hits = await session.Memory.SearchAsync(memoryNamespace, arguments.Task!, SearchLimit, null, cancellationToken);
                await session.Output.WriteLineAsync(hits.Count == 0 ? "没有找到" : string.Join("\n", hits.Select(hit => Describe(hit.Record))));
                return CliApp.ExitSuccess;

            default:
                var key = arguments.Task!;
                var deleted = await session.Memory.DeleteAsync(memoryNamespace, key, cancellationToken);
                await session.Output.WriteLineAsync(deleted ? $"已删除：{key}" : $"没有这个键：{key}");
                return deleted ? CliApp.ExitSuccess : CliApp.ExitTaskNotCompleted;
        }
    }

    private static string Describe(AgentDemo.Core.Memory.MemoryRecord record) => $"[{record.Kind}] {record.Key}：{record.Value}";
}
