using System.Text.Json.Nodes;

namespace AgentDemo.Core.Mcp;

/// <summary>What <c>McpToolAdapter</c> needs from an MCP connection; <see cref="McpClient"/> implements it and tests use a fake.</summary>
public interface IMcpToolClient
{
    /// <summary>All tools of the server (every page).</summary>
    Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken cancellationToken);

    /// <summary>Calls a tool. A JSON-RPC error is thrown as <c>JsonRpcException</c>, a missing answer as <see cref="TimeoutException"/>.</summary>
    Task<CallToolResult> CallToolAsync(string toolName, JsonObject arguments, CancellationToken cancellationToken);
}
