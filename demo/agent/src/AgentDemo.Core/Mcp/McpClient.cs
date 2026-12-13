using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Protocols;

namespace AgentDemo.Core.Mcp;

/// <summary>The server answered in a way the client cannot continue with (no common protocol version, a page cursor that loops, a broken result).</summary>
public sealed class McpProtocolException : Exception
{
    /// <summary>Creates the exception.</summary>
    public McpProtocolException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// An MCP client on one <see cref="JsonRpcConnection"/> (chapter 10). It speaks both protocol generations: it first asks
/// <c>server/discover</c> (modern, stateless: every request carries its version and client information in <c>params._meta</c>) and falls
/// back to the <c>initialize</c> handshake of the legacy generation when the server does not know the modern one.
/// </summary>
public sealed class McpClient : IMcpToolClient, IAsyncDisposable
{
    /// <summary>JSON-RPC error code of a server that does not support the requested protocol version.</summary>
    public const int UnsupportedVersionCode = -32022;

    private const int MaximumPages = 100;
    private static readonly string[] ClientVersions = [McpMeta.ModernVersion];

    private readonly JsonRpcConnection _connection;
    private readonly string _clientName;
    private readonly string _clientVersion;
    private readonly TimeSpan _requestTimeout;
    private string? _modernVersion;

    /// <summary>Creates the client. The connection must be started (<c>JsonRpcConnection.Start</c>).</summary>
    /// <param name="connection">The connection to the server.</param>
    /// <param name="clientName">Sent to the server as the client's name.</param>
    /// <param name="clientVersion">Sent to the server as the client's version.</param>
    /// <param name="requestTimeout">How long to wait for each answer (30 seconds in the application).</param>
    public McpClient(JsonRpcConnection connection, string clientName, string clientVersion, TimeSpan requestTimeout)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _clientName = clientName ?? throw new ArgumentNullException(nameof(clientName));
        _clientVersion = clientVersion ?? throw new ArgumentNullException(nameof(clientVersion));
        _requestTimeout = requestTimeout;
    }

    /// <summary>Whether the modern handshake was used. Only valid after <see cref="ConnectAsync"/>.</summary>
    public bool IsModern => _modernVersion != null;

    /// <summary>The protocol version in use; empty before <see cref="ConnectAsync"/>.</summary>
    public string NegotiatedVersion { get; private set; } = "";

    /// <summary>The server's name and version, when it said them.</summary>
    public (string Name, string Version)? ServerInfo { get; private set; }

    /// <summary>The server's hints for the model about how to use it.</summary>
    public string? Instructions { get; private set; }

    /// <summary>
    /// Agrees on a protocol version. 1. <c>server/discover</c> with the modern version in <c>params._meta</c>. A result that lists
    /// <see cref="McpMeta.ModernVersion"/> in <c>supportedVersions</c> means modern. 2. The error <c>-32022</c> with
    /// <c>data.supported</c>: the first listed version the client also supports is tried once more (no fallback to <c>initialize</c>;
    /// no common version throws <see cref="McpProtocolException"/>). 3. Any other error, a timeout, or a result without the modern version:
    /// the legacy handshake, <c>initialize</c> (<see cref="McpMeta.LegacyVersion"/>) and then the notification <c>notifications/initialized</c>.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var version = McpMeta.ModernVersion;
        var retried = false;
        while (true)
        {
            try
            {
                var node = await _connection.SendRequestAsync("server/discover", BuildParameters(version), _requestTimeout, cancellationToken);
                var discovered = Deserialize<DiscoverResult>(node, "server/discover");
                if (!discovered.SupportedVersions.Contains(version))
                {
                    break;
                }

                _modernVersion = version;
                NegotiatedVersion = version;
                ServerInfo = discovered.GetServerInfo();
                Instructions = discovered.Instructions;
                return;
            }
            catch (JsonRpcException exception) when (exception.Code == UnsupportedVersionCode)
            {
                if (retried)
                {
                    throw new McpProtocolException("服务器在重试后仍然不接受 MCP 协议版本 " + version, exception);
                }

                retried = true;
                version = PickCommonVersion(exception) ?? throw new McpProtocolException(
                    "服务器和客户端没有共同支持的 MCP 协议版本：" + (exception.ErrorData?.ToJsonString() ?? "（没有给出）"), exception);
            }
            catch (Exception exception) when (exception is JsonRpcException or TimeoutException)
            {
                break;
            }
        }

        await ConnectLegacyAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken cancellationToken)
    {
        var tools = new List<McpTool>();
        await foreach (var page in ReadPagesAsync<ListToolsResult>("tools/list", page => page.NextCursor, cancellationToken))
        {
            tools.AddRange(page.Tools);
        }

        return tools;
    }

    /// <inheritdoc />
    public async Task<CallToolResult> CallToolAsync(string toolName, JsonObject arguments, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(arguments);

        var parameters = new JsonObject { ["name"] = toolName, ["arguments"] = arguments.DeepClone() };
        AddMeta(parameters);
        var node = await _connection.SendRequestAsync("tools/call", parameters, _requestTimeout, cancellationToken);
        return Deserialize<CallToolResult>(node, "tools/call");
    }

    /// <summary>All resources of the server (every page).</summary>
    public async Task<IReadOnlyList<McpResource>> ListResourcesAsync(CancellationToken cancellationToken)
    {
        var resources = new List<McpResource>();
        await foreach (var page in ReadPagesAsync<ListResourcesResult>("resources/list", page => page.NextCursor, cancellationToken))
        {
            resources.AddRange(page.Resources);
        }

        return resources;
    }

    /// <summary>Reads one resource.</summary>
    public async Task<ReadResourceResult> ReadResourceAsync(string uri, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);

        var parameters = new JsonObject { ["uri"] = uri };
        AddMeta(parameters);
        var node = await _connection.SendRequestAsync("resources/read", parameters, _requestTimeout, cancellationToken);
        return Deserialize<ReadResourceResult>(node, "resources/read");
    }

    /// <summary>All prompts of the server (every page).</summary>
    public async Task<IReadOnlyList<McpPrompt>> ListPromptsAsync(CancellationToken cancellationToken)
    {
        var prompts = new List<McpPrompt>();
        await foreach (var page in ReadPagesAsync<ListPromptsResult>("prompts/list", page => page.NextCursor, cancellationToken))
        {
            prompts.AddRange(page.Prompts);
        }

        return prompts;
    }

    /// <summary>Gets the messages of one prompt.</summary>
    public async Task<GetPromptResult> GetPromptAsync(string name, IReadOnlyDictionary<string, string>? arguments, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var parameters = new JsonObject { ["name"] = name };
        if (arguments is { Count: > 0 })
        {
            var values = new JsonObject();
            foreach (var (key, value) in arguments)
            {
                values[key] = value;
            }

            parameters["arguments"] = values;
        }

        AddMeta(parameters);
        var node = await _connection.SendRequestAsync("prompts/get", parameters, _requestTimeout, cancellationToken);
        return Deserialize<GetPromptResult>(node, "prompts/get");
    }

    /// <summary>Disposes the connection (the streams and the server process belong to whoever created them).</summary>
    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private async Task ConnectLegacyAsync(CancellationToken cancellationToken)
    {
        var parameters = new InitializeParams
        {
            ProtocolVersion = McpMeta.LegacyVersion,
            ClientInfo = new McpImplementation { Name = _clientName, Version = _clientVersion }
        };
        var node = await _connection.SendRequestAsync(
            "initialize", JsonSerializer.SerializeToNode(parameters), _requestTimeout, cancellationToken);
        var result = Deserialize<InitializeResult>(node, "initialize");

        await _connection.SendNotificationAsync("notifications/initialized", null, cancellationToken);

        _modernVersion = null;
        NegotiatedVersion = result.ProtocolVersion;
        ServerInfo = string.IsNullOrEmpty(result.ServerInfo.Name) ? null : (result.ServerInfo.Name, result.ServerInfo.Version);
        Instructions = result.Instructions;
    }

    private async IAsyncEnumerable<TPage> ReadPagesAsync<TPage>(
        string method,
        Func<TPage, string?> nextCursor,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var pageNumber = 0; pageNumber < MaximumPages; pageNumber++)
        {
            var parameters = new JsonObject();
            if (cursor != null)
            {
                parameters["cursor"] = cursor;
            }

            AddMeta(parameters);
            var node = await _connection.SendRequestAsync(method, parameters, _requestTimeout, cancellationToken);
            var page = Deserialize<TPage>(node, method);
            yield return page;

            cursor = nextCursor(page);
            if (string.IsNullOrEmpty(cursor))
            {
                yield break;
            }

            if (!seen.Add(cursor))
            {
                throw new McpProtocolException($"{method} 的分页游标重复：{cursor}");
            }
        }

        throw new McpProtocolException($"{method} 的页数超过 {MaximumPages}");
    }

    /// <summary>The parameters of <c>server/discover</c>: the request <c>_meta</c> with the protocol version to try.</summary>
    private JsonObject BuildParameters(string version)
    {
        var parameters = new JsonObject();

        var meta = McpMeta.BuildRequestMeta(_clientName, _clientVersion);
        meta[McpMeta.ProtocolVersionKey] = version;
        parameters["_meta"] = meta;
        return parameters;
    }

    private void AddMeta(JsonObject parameters)
    {
        if (_modernVersion != null)
        {
            var meta = McpMeta.BuildRequestMeta(_clientName, _clientVersion);
            meta[McpMeta.ProtocolVersionKey] = _modernVersion;
            parameters["_meta"] = meta;
        }
    }

    private static string? PickCommonVersion(JsonRpcException exception)
    {
        if (exception.ErrorData?["supported"] is not JsonArray supported)
        {
            return null;
        }

        return supported
            .Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null)
            .FirstOrDefault(text => text != null && ClientVersions.Contains(text));
    }

    private static T Deserialize<T>(JsonNode? node, string method)
    {
        try
        {
            return node.Deserialize<T>() ?? throw new McpProtocolException($"{method} 的结果是空的");
        }
        catch (JsonException exception)
        {
            throw new McpProtocolException($"{method} 的结果格式不对：{exception.Message}", exception);
        }
    }
}
