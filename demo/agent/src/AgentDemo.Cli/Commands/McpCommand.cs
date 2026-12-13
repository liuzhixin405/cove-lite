using AgentDemo.Core.Agents;
using AgentDemo.Core.Mcp;
using AgentDemo.Core.Tools;

namespace AgentDemo.Cli.Commands;

/// <summary>
/// The <c>mcp</c> command: <c>serve</c> offers the read-only tools of the agent as an MCP server on the standard input and output;
/// <c>list</c> connects to every configured MCP server (<c>Mcp.Servers</c>) and lists the tools the agent would get from it.
/// </summary>
internal static class McpCommand
{
    public const string ServerName = "agentdemo";
    public const string ServerVersion = "1.0";

    public static async Task<int> RunAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        if (arguments.SubCommand == "list")
        {
            return await ListServersAsync(session, cancellationToken);
        }

        return await ServeAsync(session, cancellationToken);
    }

    /// <summary>
    /// Prints every configured server with the tools it gives (named as they are registered, after the server's <c>ToolFilter</c>).
    /// Returns <see cref="CliApp.ExitTaskNotCompleted"/> when a server could not be reached (its line says why).
    /// </summary>
    private static async Task<int> ListServersAsync(CliSession session, CancellationToken cancellationToken)
    {
        var servers = session.Options.Mcp.Servers;
        if (servers.Count == 0)
        {
            await session.Output.WriteLineAsync("没有配置 MCP 服务器（配置节 Mcp.Servers）。");
            return CliApp.ExitSuccess;
        }

        var allReached = true;
        foreach (var (name, server) in servers)
        {
            try
            {
                var connected = await ExternalTools.ConnectMcpServerAsync(session, name, server, cancellationToken);
                await using (connected.Client)
                await using (connected.Process)
                {
                    await session.Output.WriteLineAsync($"{name}：{connected.Tools.Count} 个工具");
                    foreach (var tool in connected.Tools)
                    {
                        await session.Output.WriteLineAsync($"  {tool.Name}（{tool.Risk}）：{tool.Description}");
                    }
                }
            }
            catch (Exception exception) when (ExternalTools.IsMcpConnectionFailure(exception))
            {
                allReached = false;
                await session.Output.WriteLineAsync($"{name}：不可用：{exception.Message}");
            }
        }

        return allReached ? CliApp.ExitSuccess : CliApp.ExitTaskNotCompleted;
    }

    private static async Task<int> ServeAsync(CliSession session, CancellationToken cancellationToken)
    {
        var tools = RemoteCallerTools.Select(session.Dependencies.Tools);
        var server = new McpServer(
            tools,
            ServerName,
            ServerVersion,
            () => new ToolContext
            {
                WorkspaceRoot = session.Workspace,
                Paths = new WorkspacePathResolver(session.Workspace, session.DataDirectory),
                RunId = Guid.NewGuid().ToString("N")[..12],
                State = new SharedState(),
                User = session.Dependencies.User,
                Trace = session.Trace,
                DataDirectory = session.DataDirectory
            },
            message => Console.Error.WriteLine(message));
        await server.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), cancellationToken);
        return CliApp.ExitSuccess;
    }
}
