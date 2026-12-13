using AgentDemo.Core.A2a;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Mcp;
using AgentDemo.Core.Protocols;
using AgentDemo.Core.Tools;

namespace AgentDemo.Cli.Commands;

/// <summary>Adds the tools of the outside world to the registry: the tools of the configured MCP servers and the configured remote A2A agents.</summary>
internal static class ExternalTools
{
    /// <summary>How long a request to an MCP server may take.</summary>
    public static readonly TimeSpan McpRequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The commands that run without the external tools. Most of them never use tools. <c>mcp serve</c> and <c>a2a serve</c> give
    /// their tools to callers outside: those get the agent's own read-only tools only, not the local user's MCP servers (whose
    /// "read-only" is just a hint the server gives about itself) or remote agents. <c>a2a card</c> and <c>a2a send</c> talk to
    /// one address directly.
    /// </summary>
    private static readonly HashSet<string> CommandsWithoutExternalTools = ["mcp", "a2a", "kb", "memory", "eval", "review", "explore"];

    /// <summary>
    /// Starts the configured MCP servers and fetches the cards of the configured remote agents; their tools join the registry. A server or an agent that
    /// cannot be reached is reported with one line and skipped; the command goes on without it.
    /// </summary>
    public static async Task RegisterAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        if (CommandsWithoutExternalTools.Contains(arguments.Command) || arguments.ModelScript != null)
        {
            return;
        }

        foreach (var (name, server) in session.Options.Mcp.Servers)
        {
            await RegisterMcpServerAsync(session, name, server, cancellationToken);
        }

        foreach (var remote in session.Options.A2a.RemoteAgents)
        {
            await RegisterRemoteAgentAsync(session, remote, cancellationToken);
        }
    }

    private static async Task RegisterMcpServerAsync(CliSession session, string name, AgentDemo.Core.Configuration.McpServerOptions server, CancellationToken cancellationToken)
    {
        try
        {
            var connected = await ConnectMcpServerAsync(session, name, server, cancellationToken);
            var clashingName = connected.Tools
                .Select(tool => tool.Name)
                .FirstOrDefault(toolName => session.Dependencies.Tools.TryGet(toolName, out _));
            if (clashingName != null)
            {
                // Registering only part of the server would be confusing; the server is closed again and left out as a whole.
                await connected.Client.DisposeAsync();
                await connected.Process.DisposeAsync();
                await session.Output.WriteLineAsync($"MCP 服务器 {name} 的工具 {clashingName} 与已注册的工具重名，已跳过这个服务器");
                return;
            }

            session.Resources.Add(connected.Client);
            session.Resources.Add(connected.Process);
            foreach (var tool in connected.Tools)
            {
                session.Dependencies.Tools.Register(tool);
            }
        }
        catch (Exception exception) when (IsMcpConnectionFailure(exception))
        {
            await session.Output.WriteLineAsync($"MCP 服务器 {name} 不可用，已跳过：{exception.Message}");
        }
    }

    /// <summary>A connected MCP server: its process, its client and its tools as adapters (after the server's <c>ToolFilter</c>).</summary>
    public sealed record ConnectedMcpServer(McpStdioProcess Process, McpClient Client, IReadOnlyList<IAgentTool> Tools);

    /// <summary>
    /// Starts the server, connects and lists its tools. On any failure, cancellation included, what was started is disposed again
    /// and the exception is thrown (see <see cref="IsMcpConnectionFailure"/> for the ones that mean "server not available"); on
    /// success the caller owns the process and the client.
    /// </summary>
    public static async Task<ConnectedMcpServer> ConnectMcpServerAsync(
        CliSession session, string name, AgentDemo.Core.Configuration.McpServerOptions server, CancellationToken cancellationToken)
    {
        McpStdioProcess? process = null;
        McpClient? client = null;
        try
        {
            process = McpStdioProcess.Start(server, session.Workspace, message => session.Output.WriteLine($"[mcp:{name}] {message}"));
            var connection = new JsonRpcConnection(process.Output, process.Input, null, null, message => session.Output.WriteLine($"[mcp:{name}] {message}"));
            client = new McpClient(connection, "agentdemo", "1.0", McpRequestTimeout);
            connection.Start();
            await client.ConnectAsync(cancellationToken);
            var tools = await McpToolAdapter.CreateAllAsync(name, client, server.ToolFilter, cancellationToken);
            return new ConnectedMcpServer(process, client, tools);
        }
        catch
        {
            if (client != null)
            {
                await client.DisposeAsync();
            }

            if (process != null)
            {
                await process.DisposeAsync();
            }

            throw;
        }
    }

    /// <summary>Whether the exception means the MCP server could not be started or reached (rather than a bug of the agent).</summary>
    public static bool IsMcpConnectionFailure(Exception exception) =>
        exception is McpProtocolException or JsonRpcException or InvalidOperationException or IOException
            or System.ComponentModel.Win32Exception or TimeoutException;

    private static async Task RegisterRemoteAgentAsync(CliSession session, AgentDemo.Core.Configuration.RemoteAgentOptions remote, CancellationToken cancellationToken)
    {
        var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            var client = A2aCommand.CreateClient(session, httpClient, remote.ApiKey);
            var card = await client.GetAgentCardAsync(new Uri(remote.CardUrl), cancellationToken);
            var context = new AgentContext { Input = "", State = new SharedState(), Trace = session.Trace, Depth = 0 };
            var tool = new RemoteAgent(client, card).ToTool(context, session.Options.Agents.MaxDepth);
            if (session.Dependencies.Tools.TryGet(tool.Name, out _))
            {
                httpClient.Dispose();
                await session.Output.WriteLineAsync($"远程智能体 {remote.Name} 的工具名 {tool.Name} 与已注册的工具重名，已跳过");
                return;
            }

            session.Resources.Add(new HttpClientResource(httpClient));
            session.Dependencies.Tools.Register(tool);
        }
        catch (Exception exception) when (exception is A2aException or HttpRequestException or UriFormatException
            || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // TaskCanceledException without cancellation by the user: the HTTP request timed out.
            httpClient.Dispose();
            await session.Output.WriteLineAsync($"远程智能体 {remote.Name} 不可用，已跳过：{exception.Message}");
        }
        catch
        {
            httpClient.Dispose();
            throw;
        }
    }

    private sealed class HttpClientResource(HttpClient client) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            client.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
