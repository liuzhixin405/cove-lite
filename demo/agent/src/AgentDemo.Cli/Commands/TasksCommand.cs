using AgentDemo.Core.Prioritization;
using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Cli.Commands;

/// <summary>The <c>tasks</c> command: shows the priority task queue and adds tasks to it (chapter 20, AC-35).</summary>
internal static class TasksCommand
{
    public static async Task<int> RunAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        var store = new TaskStore(session.DataDirectory, session.Dependencies.Time);
        if (arguments.SubCommand == "add")
        {
            Priority? priority = null;
            if (arguments.Priority != null && TaskToolSupport.TryParsePriority(arguments.Priority, out var parsedPriority))
            {
                priority = parsedPriority;
            }

            var description = arguments.Operands[0];
            var created = store.Update(queue => queue.Create(description, priority));
            await session.Output.WriteLineAsync("已添加：" + TaskToolSupport.FormatLine(created));
            return CliApp.ExitSuccess;
        }

        var tasks = store.Read(queue => queue.List());
        if (tasks.Count == 0)
        {
            await session.Output.WriteLineAsync("任务队列是空的");
            return CliApp.ExitSuccess;
        }

        foreach (var task in tasks)
        {
            await session.Output.WriteLineAsync(TaskToolSupport.FormatLine(task));
        }

        return CliApp.ExitSuccess;
    }
}
