using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Protocols;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Mcp;

/// <summary>
/// An MCP server that offers a set of local tools (chapter 10: the agent as an MCP server). It answers both protocol generations: the modern one
/// (<c>server/discover</c>; every request names its version in <c>params._meta</c>) and the legacy one (<c>initialize</c>, then
/// <c>notifications/initialized</c>). Only the tools it is given are offered; the application gives it read-only tools.
/// </summary>
public sealed class McpServer
{
    /// <summary>JSON-RPC error code for a protocol version the server does not speak.</summary>
    public const int UnsupportedVersionCode = -32022;

    private readonly Dictionary<string, IAgentTool> _tools;
    private readonly string _serverName;
    private readonly string _serverVersion;
    private readonly Func<ToolContext> _createContext;
    private readonly Action<string> _log;

    /// <summary>Creates the server.</summary>
    /// <param name="tools">The tools to offer; names must be unique.</param>
    /// <param name="serverName">Reported to clients.</param>
    /// <param name="serverVersion">Reported to clients.</param>
    /// <param name="createContext">Makes the context of one tool call.</param>
    /// <param name="log">Where diagnostics go; the standard output is the protocol, so a console server logs to the standard error.</param>
    public McpServer(
        IEnumerable<IAgentTool> tools,
        string serverName,
        string serverVersion,
        Func<ToolContext> createContext,
        Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(tools);
        _serverName = serverName ?? throw new ArgumentNullException(nameof(serverName));
        _serverVersion = serverVersion ?? throw new ArgumentNullException(nameof(serverVersion));
        _createContext = createContext ?? throw new ArgumentNullException(nameof(createContext));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _tools = tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
    }

    /// <summary>The names of the offered tools, in name order.</summary>
    public IReadOnlyList<string> ToolNames => _tools.Keys.Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Serves one connection until its input ends or the token is cancelled. The connection is created here on the two streams, and
    /// disposed at the end (the streams stay open).
    /// </summary>
    public async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        var connection = new JsonRpcConnection(input, output, HandleRequestAsync, HandleNotificationAsync, _log);
        connection.Start();
        try
        {
            await connection.Completion.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Asked to stop.
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    /// <summary>Answers one request; public so that tests can call it without a connection.</summary>
    public async Task<JsonNode?> HandleRequestAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        switch (method)
        {
            case "server/discover":
                RequireModernVersion(parameters);
                return JsonSerializer.SerializeToNode(CreateDiscoverResult());
            case "initialize":
                return JsonSerializer.SerializeToNode(CreateInitializeResult());
            case "ping":
                return new JsonObject();
            case "tools/list":
                RequireModernVersionWhenGiven(parameters);
                return CreateToolList();
            case "tools/call":
                RequireModernVersionWhenGiven(parameters);
                return await CallToolAsync(parameters, cancellationToken);
            default:
                throw new JsonRpcException(-32601, $"Method not found: {method}");
        }
    }

    /// <summary>Receives a notification; the only one a client sends is <c>notifications/initialized</c>, which needs no action.</summary>
    public Task HandleNotificationAsync(string method, JsonNode? parameters)
    {
        _log($"通知 {method}");
        return Task.CompletedTask;
    }

    private DiscoverResult CreateDiscoverResult() => new()
    {
        SupportedVersions = [McpMeta.ModernVersion],
        Capabilities = new JsonObject { ["tools"] = new JsonObject() },
        Instructions = null,
        TtlMs = 60_000,
        CacheScope = "public",
        Meta = new JsonObject
        {
            [McpMeta.ServerInfoKey] = new JsonObject { ["name"] = _serverName, ["version"] = _serverVersion }
        }
    };

    private InitializeResult CreateInitializeResult() => new()
    {
        ProtocolVersion = McpMeta.LegacyVersion,
        Capabilities = new JsonObject { ["tools"] = new JsonObject() },
        ServerInfo = new McpImplementation { Name = _serverName, Version = _serverVersion }
    };

    private JsonObject CreateToolList()
    {
        var tools = new JsonArray();
        foreach (var name in ToolNames)
        {
            var tool = _tools[name];
            var entry = new McpTool
            {
                Name = tool.Name,
                Description = tool.Description,
                InputSchema = (JsonObject)tool.ParametersSchema.DeepClone(),
                Annotations = new JsonObject { ["readOnlyHint"] = tool.Risk == ToolRisk.ReadOnly }
            };
            tools.Add(JsonSerializer.SerializeToNode(entry));
        }

        return new JsonObject { ["tools"] = tools, ["resultType"] = "complete" };
    }

    private async Task<JsonNode?> CallToolAsync(JsonNode? parameters, CancellationToken cancellationToken)
    {
        var name = (parameters?["name"] as JsonValue)?.TryGetValue<string>(out var found) == true ? found : null;
        if (string.IsNullOrEmpty(name))
        {
            throw new JsonRpcException(-32602, "缺少参数 name");
        }

        if (!_tools.TryGetValue(name, out var tool))
        {
            throw new JsonRpcException(-32602, $"Unknown tool: {name}");
        }

        var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
        ToolResult result;
        try
        {
            result = await tool.InvokeAsync(ToolArguments.Parse(arguments.ToJsonString()), _createContext(), cancellationToken);
        }
        catch (ToolArgumentException exception)
        {
            // Wrong arguments are reported as a tool error, so that the model reads the message and tries again.
            result = ToolResult.Fail(ToolErrorKind.InvalidArguments, exception.Message);
        }

        var text = result.Success ? result.Output : result.Error;
        var content = new CallToolResult
        {
            Content = [new McpContent { Type = "text", Text = text }],
            IsError = !result.Success
        };
        return JsonSerializer.SerializeToNode(content);
    }

    private static void RequireModernVersion(JsonNode? parameters)
    {
        var version = ReadVersion(parameters);
        if (version != McpMeta.ModernVersion)
        {
            throw UnsupportedVersion(version);
        }
    }

    /// <summary>
    /// Checks the version only when the request names one: older clients also send <c>_meta</c> (with a <c>progressToken</c>, for
    /// example) but no version in it, and they are served.
    /// </summary>
    private static void RequireModernVersionWhenGiven(JsonNode? parameters)
    {
        if (parameters?["_meta"] is JsonObject meta && meta.ContainsKey(McpMeta.ProtocolVersionKey))
        {
            RequireModernVersion(parameters);
        }
    }

    private static string? ReadVersion(JsonNode? parameters) =>
        parameters?["_meta"]?[McpMeta.ProtocolVersionKey] is JsonValue value && value.TryGetValue<string>(out var version) ? version : null;

    private static JsonRpcException UnsupportedVersion(string? requested) => new(
        UnsupportedVersionCode,
        $"Unsupported protocol version: {requested ?? "（没有给出）"}",
        new JsonObject { ["supported"] = new JsonArray(McpMeta.ModernVersion) });
}
