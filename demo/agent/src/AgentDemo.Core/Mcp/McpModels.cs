using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentDemo.Core.Mcp;

/// <summary>Names and values the MCP specification fixes for the <c>_meta</c> of a request (chapter 10).</summary>
public static class McpMeta
{
    /// <summary>The protocol version of the request.</summary>
    public const string ProtocolVersionKey = "io.modelcontextprotocol/protocolVersion";

    /// <summary>What the client can do.</summary>
    public const string ClientCapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";

    /// <summary>Name and version of the client program.</summary>
    public const string ClientInfoKey = "io.modelcontextprotocol/clientInfo";

    /// <summary>Name and version of the server program (in the <c>_meta</c> of a discover result).</summary>
    public const string ServerInfoKey = "io.modelcontextprotocol/serverInfo";

    /// <summary>The newer protocol generation (stateless; <c>server/discover</c>).</summary>
    public const string ModernVersion = "2026-07-28";

    /// <summary>The older protocol generation (<c>initialize</c> handshake).</summary>
    public const string LegacyVersion = "2025-11-25";

    /// <summary>
    /// The <c>_meta</c> object a modern request carries:
    /// <c>{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":…,"version":…}}</c>.
    /// The keys come in this order. Every call returns a new object.
    /// </summary>
    public static JsonObject BuildRequestMeta(string clientName, string clientVersion) => new()
    {
        [ProtocolVersionKey] = ModernVersion,
        [ClientCapabilitiesKey] = new JsonObject(),
        [ClientInfoKey] = new JsonObject { ["name"] = clientName, ["version"] = clientVersion }
    };
}

/// <summary>One item of the content of a tool result.</summary>
public sealed class McpContent
{
    /// <summary><c>text</c>, <c>image</c>, <c>audio</c>, <c>resource_link</c> or <c>resource</c>.</summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "text";

    /// <summary>The text of a <c>text</c> item.</summary>
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    /// <summary>The media type of an image, audio or resource.</summary>
    [JsonPropertyName("mimeType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MimeType { get; set; }

    /// <summary>Base64 data of an image or audio item.</summary>
    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Data { get; set; }

    /// <summary>The address of a resource or resource link.</summary>
    [JsonPropertyName("uri")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Uri { get; set; }

    /// <summary>
    /// What the model gets to see: for <c>text</c> the <see cref="Text"/> (an empty text when it is null); for every other type
    /// <c>[&lt;type&gt; &lt;uri&gt;]</c>, with the media type in place of the address when there is no address, and nothing after the type when
    /// there is neither. Examples: <c>{"type":"image","mimeType":"image/png"}</c> gives <c>[image image/png]</c>; <c>{"type":"audio"}</c> gives <c>[audio]</c>.
    /// </summary>
    public string ToDisplayText()
    {
        if (Type == "text")
        {
            return Text ?? "";
        }

        var where = Uri ?? MimeType;
        return where == null ? $"[{Type}]" : $"[{Type} {where}]";
    }
}

/// <summary>A tool of an MCP server.</summary>
public sealed class McpTool
{
    /// <summary>Unique name on the server.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>Display title.</summary>
    [JsonPropertyName("title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }

    /// <summary>What the tool does.</summary>
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>JSON schema of the arguments.</summary>
    [JsonPropertyName("inputSchema")]
    public JsonObject InputSchema { get; set; } = new();

    /// <summary>JSON schema of the structured result.</summary>
    [JsonPropertyName("outputSchema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? OutputSchema { get; set; }

    /// <summary>Hints such as <c>readOnlyHint</c>.</summary>
    [JsonPropertyName("annotations")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Annotations { get; set; }
}

/// <summary>The result of <c>tools/list</c>.</summary>
public sealed class ListToolsResult
{
    /// <summary>The tools of this page.</summary>
    [JsonPropertyName("tools")]
    public List<McpTool> Tools { get; set; } = [];

    /// <summary>Where the next page starts; absent on the last page.</summary>
    [JsonPropertyName("nextCursor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; set; }

    /// <summary><c>complete</c> or <c>incomplete</c> (modern servers); absent for older servers.</summary>
    [JsonPropertyName("resultType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResultType { get; set; }

    /// <summary>How long the list may be cached, in milliseconds.</summary>
    [JsonPropertyName("ttlMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TtlMs { get; set; }

    /// <summary>Who may cache the list.</summary>
    [JsonPropertyName("cacheScope")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CacheScope { get; set; }

    /// <summary><see cref="ResultType"/>, or <c>complete</c> when it is null or empty (older servers do not send it).</summary>
    [JsonIgnore]
    public string EffectiveResultType => string.IsNullOrEmpty(ResultType) ? "complete" : ResultType;
}

/// <summary>The parameters of <c>tools/call</c>.</summary>
public sealed class CallToolParams
{
    /// <summary>The tool name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>The arguments.</summary>
    [JsonPropertyName("arguments")]
    public JsonObject Arguments { get; set; } = new();

    /// <summary>The request metadata (modern servers).</summary>
    [JsonPropertyName("_meta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Meta { get; set; }
}

/// <summary>The result of <c>tools/call</c>.</summary>
public sealed class CallToolResult
{
    /// <summary>The content items.</summary>
    [JsonPropertyName("content")]
    public List<McpContent> Content { get; set; } = [];

    /// <summary>The result as structured data.</summary>
    [JsonPropertyName("structuredContent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? StructuredContent { get; set; }

    /// <summary>True when the tool ran but reports a failure; the text is in <see cref="Content"/>.</summary>
    [JsonPropertyName("isError")]
    public bool IsError { get; set; }

    /// <summary><c>complete</c> or <c>incomplete</c> (modern servers); absent for older servers.</summary>
    [JsonPropertyName("resultType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResultType { get; set; }

    /// <summary><see cref="ResultType"/>, or <c>complete</c> when it is null or empty.</summary>
    [JsonIgnore]
    public string EffectiveResultType => string.IsNullOrEmpty(ResultType) ? "complete" : ResultType;
}

/// <summary>The result of <c>server/discover</c> (modern servers).</summary>
public sealed class DiscoverResult
{
    /// <summary>Always <c>complete</c>.</summary>
    [JsonPropertyName("resultType")]
    public string ResultType { get; set; } = "complete";

    /// <summary>The protocol versions the server speaks.</summary>
    [JsonPropertyName("supportedVersions")]
    public List<string> SupportedVersions { get; set; } = [];

    /// <summary>What the server can do.</summary>
    [JsonPropertyName("capabilities")]
    public JsonObject Capabilities { get; set; } = new();

    /// <summary>Hints for the model about how to use the server.</summary>
    [JsonPropertyName("instructions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Instructions { get; set; }

    /// <summary>How long the answer may be cached, in milliseconds.</summary>
    [JsonPropertyName("ttlMs")]
    public long TtlMs { get; set; }

    /// <summary>Who may cache the answer.</summary>
    [JsonPropertyName("cacheScope")]
    public string CacheScope { get; set; } = "private";

    /// <summary>Metadata; the server program is in <see cref="McpMeta.ServerInfoKey"/>.</summary>
    [JsonPropertyName("_meta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Meta { get; set; }

    /// <summary>
    /// Name and version from <c>_meta[ServerInfoKey]</c>. <c>null</c> when <c>_meta</c> or the entry is missing or has no string
    /// <c>name</c>; a missing <c>version</c> is an empty string.
    /// </summary>
    public (string Name, string Version)? GetServerInfo()
    {
        if (Meta?[McpMeta.ServerInfoKey] is not JsonObject info || info["name"] is not JsonValue name || !name.TryGetValue<string>(out var text))
        {
            return null;
        }

        var version = info["version"] is JsonValue found && found.TryGetValue<string>(out var versionText) ? versionText : "";
        return (text, version);
    }
}

/// <summary>Name and version of a program in the legacy handshake.</summary>
public sealed class McpImplementation
{
    /// <summary>The program name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>The program version.</summary>
    [JsonPropertyName("version")]
    public string Version { get; set; } = "";
}

/// <summary>The parameters of <c>initialize</c> (legacy servers).</summary>
public sealed class InitializeParams
{
    /// <summary>The version the client asks for.</summary>
    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; set; } = McpMeta.LegacyVersion;

    /// <summary>What the client can do.</summary>
    [JsonPropertyName("capabilities")]
    public JsonObject Capabilities { get; set; } = new();

    /// <summary>The client program.</summary>
    [JsonPropertyName("clientInfo")]
    public McpImplementation ClientInfo { get; set; } = new();
}

/// <summary>The result of <c>initialize</c> (legacy servers).</summary>
public sealed class InitializeResult
{
    /// <summary>The version the server chose.</summary>
    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; set; } = "";

    /// <summary>What the server can do.</summary>
    [JsonPropertyName("capabilities")]
    public JsonObject Capabilities { get; set; } = new();

    /// <summary>The server program.</summary>
    [JsonPropertyName("serverInfo")]
    public McpImplementation ServerInfo { get; set; } = new();

    /// <summary>Hints for the model about how to use the server.</summary>
    [JsonPropertyName("instructions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Instructions { get; set; }
}

/// <summary>A resource of an MCP server.</summary>
public sealed class McpResource
{
    /// <summary>The address.</summary>
    [JsonPropertyName("uri")]
    public string Uri { get; set; } = "";

    /// <summary>The name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>Display title.</summary>
    [JsonPropertyName("title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }

    /// <summary>What the resource is.</summary>
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>The media type.</summary>
    [JsonPropertyName("mimeType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MimeType { get; set; }
}

/// <summary>The result of <c>resources/list</c>.</summary>
public sealed class ListResourcesResult
{
    /// <summary>The resources of this page.</summary>
    [JsonPropertyName("resources")]
    public List<McpResource> Resources { get; set; } = [];

    /// <summary>Where the next page starts; absent on the last page.</summary>
    [JsonPropertyName("nextCursor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; set; }
}

/// <summary>The content of a resource.</summary>
public sealed class McpResourceContents
{
    /// <summary>The address.</summary>
    [JsonPropertyName("uri")]
    public string Uri { get; set; } = "";

    /// <summary>The media type.</summary>
    [JsonPropertyName("mimeType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MimeType { get; set; }

    /// <summary>The text of a text resource.</summary>
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    /// <summary>Base64 data of a binary resource.</summary>
    [JsonPropertyName("blob")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Blob { get; set; }
}

/// <summary>The result of <c>resources/read</c>.</summary>
public sealed class ReadResourceResult
{
    /// <summary>The contents.</summary>
    [JsonPropertyName("contents")]
    public List<McpResourceContents> Contents { get; set; } = [];
}

/// <summary>A prompt template of an MCP server.</summary>
public sealed class McpPrompt
{
    /// <summary>The name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>Display title.</summary>
    [JsonPropertyName("title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }

    /// <summary>What the prompt is for.</summary>
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>The arguments of the template.</summary>
    [JsonPropertyName("arguments")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonArray? Arguments { get; set; }
}

/// <summary>The result of <c>prompts/list</c>.</summary>
public sealed class ListPromptsResult
{
    /// <summary>The prompts of this page.</summary>
    [JsonPropertyName("prompts")]
    public List<McpPrompt> Prompts { get; set; } = [];

    /// <summary>Where the next page starts; absent on the last page.</summary>
    [JsonPropertyName("nextCursor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; set; }
}

/// <summary>One message of a prompt.</summary>
public sealed class McpPromptMessage
{
    /// <summary><c>user</c> or <c>assistant</c>.</summary>
    [JsonPropertyName("role")]
    public string Role { get; set; } = "user";

    /// <summary>The content.</summary>
    [JsonPropertyName("content")]
    public McpContent Content { get; set; } = new();
}

/// <summary>The result of <c>prompts/get</c>.</summary>
public sealed class GetPromptResult
{
    /// <summary>What the prompt is for.</summary>
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>The messages.</summary>
    [JsonPropertyName("messages")]
    public List<McpPromptMessage> Messages { get; set; } = [];
}
