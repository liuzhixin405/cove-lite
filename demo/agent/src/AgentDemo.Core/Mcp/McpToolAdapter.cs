using System.Text.Json.Nodes;
using AgentDemo.Core.Protocols;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Mcp;

/// <summary>A tool of an MCP server presented as a local tool (chapter 10: MCPToolset and <c>tool_filter</c>).</summary>
public sealed class McpToolAdapter : IAgentTool
{
    /// <summary>The longest tool name the models accept.</summary>
    public const int MaximumNameLength = 64;

    private readonly McpTool _tool;
    private readonly IMcpToolClient _client;

    /// <summary>Creates the adapter.</summary>
    public McpToolAdapter(string serverName, McpTool tool, IMcpToolClient client)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        _tool = tool ?? throw new ArgumentNullException(nameof(tool));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        Name = BuildName(serverName, tool.Name);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>The description of the tool; when it is empty the title; when that is empty too <c>MCP 工具 &lt;name&gt;</c>.</summary>
    public string Description => !string.IsNullOrWhiteSpace(_tool.Description)
        ? _tool.Description
        : !string.IsNullOrWhiteSpace(_tool.Title) ? _tool.Title : $"MCP 工具 {_tool.Name}";

    /// <inheritdoc />
    public JsonObject ParametersSchema => _tool.InputSchema;

    /// <summary><see cref="ToolRisk.ReadOnly"/> when <c>annotations.readOnlyHint</c> is <c>true</c>, otherwise <see cref="ToolRisk.External"/>.</summary>
    public ToolRisk Risk =>
        _tool.Annotations?["readOnlyHint"] is JsonValue hint && hint.TryGetValue<bool>(out var readOnly) && readOnly
            ? ToolRisk.ReadOnly
            : ToolRisk.External;

    /// <summary>
    /// <c>mcp__&lt;server&gt;__&lt;tool&gt;</c> in lower case; every character that is not <c>a-z</c>, <c>0-9</c> or <c>_</c> becomes <c>_</c>
    /// (after lower-casing, so <c>Add-Two</c> becomes <c>add_two</c>). A name longer than <see cref="MaximumNameLength"/> is cut to 58
    /// characters and the first six hexadecimal digits (lower case) of the SHA-256 of the original, unchanged
    /// <c>&lt;server&gt;__&lt;tool&gt;</c> text (UTF-8) are appended, so the result has exactly 64 characters. Example:
    /// <c>BuildName("calc","add")</c> is <c>mcp__calc__add</c>.
    /// </summary>
    public static string BuildName(string serverName, string toolName)
    {
        var original = serverName + "__" + toolName;
        var name = "mcp__" + new string(original.ToLowerInvariant().Select(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' ? character : '_').ToArray());
        if (name.Length <= MaximumNameLength)
        {
            return name;
        }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(original))).ToLowerInvariant()[..6];
        return name[..(MaximumNameLength - 6)] + hash;
    }

    /// <summary>
    /// Calls the tool with the arguments of the model (<c>arguments.Raw</c>, an object). A result with <c>isError</c> gives
    /// <c>ToolResult.Fail(ToolErrorKind.Failed, text)</c>; otherwise <c>Ok(text)</c>. The text is the <c>ToDisplayText()</c> of every content
    /// item, joined with line breaks (<c>\n</c>); no content gives an empty text. A <see cref="JsonRpcException"/> gives
    /// <c>Fail(Failed, "MCP 错误 &lt;code&gt;：&lt;message&gt;")</c>; a <see cref="TimeoutException"/> gives <c>Fail(Transient, "MCP 调用超时：&lt;message&gt;")</c>;
    /// a <see cref="McpProtocolException"/> gives <c>Fail(Failed, "MCP 协议错误：&lt;message&gt;")</c>. Cancellation is not caught.
    /// </summary>
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _client.CallToolAsync(_tool.Name, arguments.Raw, cancellationToken);
            var text = string.Join("\n", result.Content.Select(item => item.ToDisplayText()));
            return result.IsError ? ToolResult.Fail(ToolErrorKind.Failed, text) : ToolResult.Ok(text);
        }
        catch (JsonRpcException exception)
        {
            return ToolResult.Fail(ToolErrorKind.Failed, $"MCP 错误 {exception.Code}：{exception.Message}");
        }
        catch (TimeoutException exception)
        {
            return ToolResult.Fail(ToolErrorKind.Transient, $"MCP 调用超时：{exception.Message}");
        }
        catch (McpProtocolException exception)
        {
            return ToolResult.Fail(ToolErrorKind.Failed, $"MCP 协议错误：{exception.Message}");
        }
    }

    /// <summary>
    /// Lists the tools of the server and makes one adapter per tool. When <paramref name="toolFilter"/> is not null and not empty, only tools
    /// whose original name is in it are kept (ordinal comparison); the order of the server stays. A name that is already taken after
    /// <see cref="BuildName"/> (by an earlier tool, or by an earlier renamed one) gets the first free suffix <c>_2</c>, <c>_3</c>…; the
    /// name is cut before the suffix so that the whole stays within <see cref="MaximumNameLength"/>.
    /// </summary>
    public static async Task<IReadOnlyList<IAgentTool>> CreateAllAsync(
        string serverName,
        IMcpToolClient client,
        IReadOnlyList<string>? toolFilter,
        CancellationToken cancellationToken)
    {
        var tools = await client.ListToolsAsync(cancellationToken);
        var result = new List<IAgentTool>();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (toolFilter is { Count: > 0 } && !toolFilter.Contains(tool.Name, StringComparer.Ordinal))
            {
                continue;
            }

            var adapter = new McpToolAdapter(serverName, tool, client);
            var uniqueName = adapter.Name;
            var suffixNumber = 2;
            while (!usedNames.Add(uniqueName))
            {
                var suffix = "_" + suffixNumber;
                suffixNumber++;
                var keptLength = Math.Min(adapter.Name.Length, MaximumNameLength - suffix.Length);
                uniqueName = adapter.Name[..keptLength] + suffix;
            }

            result.Add(uniqueName == adapter.Name ? adapter : new RenamedTool(adapter, uniqueName));
        }

        return result;
    }

    private sealed class RenamedTool : IAgentTool
    {
        private readonly McpToolAdapter _inner;

        public RenamedTool(McpToolAdapter inner, string name)
        {
            _inner = inner;
            Name = name;
        }

        public string Name { get; }

        public string Description => _inner.Description;

        public JsonObject ParametersSchema => _inner.ParametersSchema;

        public ToolRisk Risk => _inner.Risk;

        public Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken) =>
            _inner.InvokeAsync(arguments, context, cancellationToken);
    }
}
