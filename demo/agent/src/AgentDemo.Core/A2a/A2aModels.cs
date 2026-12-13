using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentDemo.Core.A2a;

/// <summary>Constants of the A2A protocol version this project speaks (chapter 15, A2A v1.0).</summary>
public static class A2aProtocol
{
    /// <summary>The protocol version.</summary>
    public const string Version = "1.0";

    /// <summary>Where a server publishes its agent card.</summary>
    public const string WellKnownCardPath = "/.well-known/agent-card.json";

    /// <summary>The binding this project offers and uses.</summary>
    public const string JsonRpcBinding = "JSONRPC";
}

/// <summary>HTTP header names of A2A.</summary>
public static class A2aHeaders
{
    /// <summary>The protocol version a request is written for.</summary>
    public const string Version = "A2A-Version";

    /// <summary>The API key of the project's simple authentication.</summary>
    public const string ApiKey = "X-API-Key";
}

/// <summary>JSON-RPC method names of A2A.</summary>
public static class A2aMethods
{
    /// <summary>Sends a message.</summary>
    public const string SendMessage = "SendMessage";

    /// <summary>Sends a message and streams the answer (not offered here).</summary>
    public const string SendStreamingMessage = "SendStreamingMessage";

    /// <summary>Reads a task.</summary>
    public const string GetTask = "GetTask";

    /// <summary>Lists tasks.</summary>
    public const string ListTasks = "ListTasks";

    /// <summary>Cancels a task.</summary>
    public const string CancelTask = "CancelTask";

    /// <summary>Follows a task as a stream (not offered here).</summary>
    public const string SubscribeToTask = "SubscribeToTask";

    /// <summary>Reads the extended agent card (not offered here).</summary>
    public const string GetExtendedAgentCard = "GetExtendedAgentCard";
}

/// <summary>Error codes of A2A and of JSON-RPC.</summary>
public static class A2aErrorCodes
{
    /// <summary>No task has this id.</summary>
    public const int TaskNotFound = -32001;

    /// <summary>The task is in a state that cannot be cancelled.</summary>
    public const int TaskNotCancelable = -32002;

    /// <summary>Push notifications are not offered.</summary>
    public const int PushNotificationNotSupported = -32003;

    /// <summary>The operation is not offered, or the task has ended.</summary>
    public const int UnsupportedOperation = -32004;

    /// <summary>The media type is not accepted.</summary>
    public const int ContentTypeNotSupported = -32005;

    /// <summary>The agent's answer is not valid.</summary>
    public const int InvalidAgentResponse = -32006;

    /// <summary>There is no extended agent card.</summary>
    public const int ExtendedAgentCardNotConfigured = -32007;

    /// <summary>A required extension is missing.</summary>
    public const int ExtensionSupportRequired = -32008;

    /// <summary>The protocol version is not supported.</summary>
    public const int VersionNotSupported = -32009;

    /// <summary>The JSON could not be parsed.</summary>
    public const int ParseError = -32700;

    /// <summary>The request is not a valid JSON-RPC request.</summary>
    public const int InvalidRequest = -32600;

    /// <summary>The method does not exist.</summary>
    public const int MethodNotFound = -32601;

    /// <summary>The parameters are not valid.</summary>
    public const int InvalidParams = -32602;

    /// <summary>The server failed.</summary>
    public const int InternalError = -32603;
}

/// <summary>A protocol error that server and client share.</summary>
public sealed class A2aException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="code">A JSON-RPC or A2A error code; the client uses the negative HTTP status for an HTTP failure.</param>
    /// <param name="message">What went wrong.</param>
    public A2aException(int code, string message)
        : base(message)
    {
        Code = code;
    }

    /// <summary>The error code.</summary>
    public int Code { get; }
}

/// <summary>The states of a task.</summary>
[JsonConverter(typeof(A2aTaskStateJsonConverter))]
public enum A2aTaskState
{
    /// <summary><c>TASK_STATE_UNSPECIFIED</c>.</summary>
    Unspecified,

    /// <summary><c>TASK_STATE_SUBMITTED</c>.</summary>
    Submitted,

    /// <summary><c>TASK_STATE_WORKING</c>.</summary>
    Working,

    /// <summary><c>TASK_STATE_COMPLETED</c>.</summary>
    Completed,

    /// <summary><c>TASK_STATE_FAILED</c>.</summary>
    Failed,

    /// <summary><c>TASK_STATE_CANCELED</c>.</summary>
    Canceled,

    /// <summary><c>TASK_STATE_INPUT_REQUIRED</c>.</summary>
    InputRequired,

    /// <summary><c>TASK_STATE_REJECTED</c>.</summary>
    Rejected,

    /// <summary><c>TASK_STATE_AUTH_REQUIRED</c>.</summary>
    AuthRequired
}

/// <summary>Who wrote a message.</summary>
[JsonConverter(typeof(A2aRoleJsonConverter))]
public enum A2aRole
{
    /// <summary><c>ROLE_UNSPECIFIED</c>.</summary>
    Unspecified,

    /// <summary><c>ROLE_USER</c>.</summary>
    User,

    /// <summary><c>ROLE_AGENT</c>.</summary>
    Agent
}

/// <summary>Reads and writes <see cref="A2aTaskState"/> as the protocol's <c>TASK_STATE_*</c> text.</summary>
public sealed class A2aTaskStateJsonConverter : JsonConverter<A2aTaskState>
{
    /// <summary>The protocol text of every state.</summary>
    private static readonly Dictionary<string, A2aTaskState> Map = new()
    {
            ["TASK_STATE_UNSPECIFIED"] = A2aTaskState.Unspecified,
            ["TASK_STATE_SUBMITTED"] = A2aTaskState.Submitted,
            ["TASK_STATE_WORKING"] = A2aTaskState.Working,
            ["TASK_STATE_COMPLETED"] = A2aTaskState.Completed,
            ["TASK_STATE_FAILED"] = A2aTaskState.Failed,
            ["TASK_STATE_CANCELED"] = A2aTaskState.Canceled,
            ["TASK_STATE_INPUT_REQUIRED"] = A2aTaskState.InputRequired,
            ["TASK_STATE_REJECTED"] = A2aTaskState.Rejected,
            ["TASK_STATE_AUTH_REQUIRED"] = A2aTaskState.AuthRequired
    };

    /// <summary>
    /// Reads the text. The nine values are <c>TASK_STATE_UNSPECIFIED</c>, <c>TASK_STATE_SUBMITTED</c>, <c>TASK_STATE_WORKING</c>,
    /// <c>TASK_STATE_COMPLETED</c>, <c>TASK_STATE_FAILED</c>, <c>TASK_STATE_CANCELED</c>, <c>TASK_STATE_INPUT_REQUIRED</c>,
    /// <c>TASK_STATE_REJECTED</c>, <c>TASK_STATE_AUTH_REQUIRED</c> (case-sensitive). A text that is not one of them, or a token that is not a string,
    /// throws <see cref="JsonException"/> whose message contains the text.
    /// </summary>
    public override A2aTaskState Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("任务状态必须是字符串");
        }
        var text = reader.GetString()!;
        return Map.TryGetValue(text, out var state) ? state : throw new JsonException($"未知的任务状态：{text}");
    }

    /// <summary>Writes the text of <paramref name="value"/>; a value outside the enum throws <see cref="JsonException"/>.</summary>
    public override void Write(Utf8JsonWriter writer, A2aTaskState value, JsonSerializerOptions options)
    {
        var pair = Map.FirstOrDefault(item => item.Value == value);
        if (pair.Key == null)
        {
            throw new JsonException($"未知的任务状态：{value}");
        }
        writer.WriteStringValue(pair.Key);
    }
}

/// <summary>Reads and writes <see cref="A2aRole"/> as <c>ROLE_UNSPECIFIED</c>, <c>ROLE_USER</c> or <c>ROLE_AGENT</c>.</summary>
public sealed class A2aRoleJsonConverter : JsonConverter<A2aRole>
{
    /// <summary>Reads the text (case-sensitive); anything else throws <see cref="JsonException"/> whose message contains the text.</summary>
    public override A2aRole Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("角色必须是字符串");
        }
        var text = reader.GetString();
        return text switch { "ROLE_UNSPECIFIED" => A2aRole.Unspecified, "ROLE_USER" => A2aRole.User, "ROLE_AGENT" => A2aRole.Agent, _ => throw new JsonException($"未知的角色：{text}") };
    }

    /// <summary>Writes the text of <paramref name="value"/>; a value outside the enum throws <see cref="JsonException"/>.</summary>
    public override void Write(Utf8JsonWriter writer, A2aRole value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch { A2aRole.Unspecified => "ROLE_UNSPECIFIED", A2aRole.User => "ROLE_USER", A2aRole.Agent => "ROLE_AGENT", _ => throw new JsonException($"未知的角色：{value}") });
    }
}

/// <summary>Which states end a task and which wait for the caller.</summary>
public static class A2aTaskStates
{
    /// <summary>True for <c>Completed</c>, <c>Failed</c>, <c>Canceled</c> and <c>Rejected</c>.</summary>
    public static bool IsTerminal(A2aTaskState state) => state is A2aTaskState.Completed or A2aTaskState.Failed or A2aTaskState.Canceled or A2aTaskState.Rejected;

    /// <summary>True for <c>InputRequired</c> and <c>AuthRequired</c>.</summary>
    public static bool IsInterrupted(A2aTaskState state) => state is A2aTaskState.InputRequired or A2aTaskState.AuthRequired;
}

/// <summary>A piece of a message or an artifact. Exactly one of <see cref="Text"/>, <see cref="Raw"/>, <see cref="Url"/>, <see cref="Data"/> is set.</summary>
public sealed class A2aPart
{
    /// <summary>Text content.</summary>
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    /// <summary>Binary content as base64.</summary>
    [JsonPropertyName("raw")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Raw { get; set; }

    /// <summary>Content at an address.</summary>
    [JsonPropertyName("url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Url { get; set; }

    /// <summary>Structured content.</summary>
    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonNode? Data { get; set; }

    /// <summary>Extra information.</summary>
    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Metadata { get; set; }

    /// <summary>File name of binary or addressed content.</summary>
    [JsonPropertyName("filename")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Filename { get; set; }

    /// <summary>Media type of the content.</summary>
    [JsonPropertyName("mediaType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MediaType { get; set; }

    /// <summary>A part that holds <paramref name="text"/> and nothing else.</summary>
    public static A2aPart FromText(string text) => new() { Text = text };

    /// <summary>
    /// Null when exactly one of text, raw, url and data is set; otherwise
    /// <c>Part 必须且只能包含 text、raw、url、data 其中之一，实际包含 N 个</c> (N is how many are set; an empty string counts as set, a JSON null as not set).
    /// </summary>
    public string? Validate()
    {
        var count = (Text != null ? 1 : 0) + (Raw != null ? 1 : 0) + (Url != null ? 1 : 0) + (Data != null ? 1 : 0);
        return count == 1 ? null : $"Part 必须且只能包含 text、raw、url、data 其中之一，实际包含 {count} 个";
    }
}

/// <summary>One message.</summary>
public sealed class A2aMessage
{
    /// <summary>Unique id, made by the sender.</summary>
    [JsonPropertyName("messageId")]
    public string MessageId { get; set; } = "";

    /// <summary>The conversation this message belongs to.</summary>
    [JsonPropertyName("contextId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContextId { get; set; }

    /// <summary>The task this message belongs to.</summary>
    [JsonPropertyName("taskId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TaskId { get; set; }

    /// <summary>Who wrote it.</summary>
    [JsonPropertyName("role")]
    public A2aRole Role { get; set; } = A2aRole.User;

    /// <summary>The content.</summary>
    [JsonPropertyName("parts")]
    public List<A2aPart> Parts { get; set; } = [];

    /// <summary>Extra information.</summary>
    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Metadata { get; set; }

    /// <summary>Extensions the message uses.</summary>
    [JsonPropertyName("extensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Extensions { get; set; }

    /// <summary>Tasks this message refers to.</summary>
    [JsonPropertyName("referenceTaskIds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ReferenceTaskIds { get; set; }
}

/// <summary>The status of a task.</summary>
public sealed class A2aTaskStatus
{
    /// <summary>The state.</summary>
    [JsonPropertyName("state")]
    public A2aTaskState State { get; set; } = A2aTaskState.Submitted;

    /// <summary>A message that explains the state.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public A2aMessage? Message { get; set; }

    /// <summary>When the state was entered.</summary>
    [JsonPropertyName("timestamp")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Timestamp { get; set; }
}

/// <summary>A result of a task.</summary>
public sealed class Artifact
{
    /// <summary>Unique id inside the task.</summary>
    [JsonPropertyName("artifactId")]
    public string ArtifactId { get; set; } = "";

    /// <summary>Short name.</summary>
    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary>What the artifact is.</summary>
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>The content.</summary>
    [JsonPropertyName("parts")]
    public List<A2aPart> Parts { get; set; } = [];

    /// <summary>Extra information.</summary>
    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Metadata { get; set; }

    /// <summary>Extensions the artifact uses.</summary>
    [JsonPropertyName("extensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Extensions { get; set; }
}

/// <summary>A task: one unit of work with a life cycle.</summary>
public sealed class A2aTask
{
    /// <summary>Unique id, made by the server.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>The conversation the task belongs to.</summary>
    [JsonPropertyName("contextId")]
    public string ContextId { get; set; } = "";

    /// <summary>The current status.</summary>
    [JsonPropertyName("status")]
    public A2aTaskStatus Status { get; set; } = new();

    /// <summary>The results.</summary>
    [JsonPropertyName("artifacts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Artifact>? Artifacts { get; set; }

    /// <summary>The messages of the conversation about this task.</summary>
    [JsonPropertyName("history")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<A2aMessage>? History { get; set; }

    /// <summary>Extra information.</summary>
    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Metadata { get; set; }
}

/// <summary>Options of one <c>SendMessage</c>.</summary>
public sealed class SendMessageConfiguration
{
    /// <summary>Media types the caller accepts.</summary>
    [JsonPropertyName("acceptedOutputModes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? AcceptedOutputModes { get; set; }

    /// <summary>How many history messages to return.</summary>
    [JsonPropertyName("historyLength")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HistoryLength { get; set; }

    /// <summary>True to get the task back at once instead of waiting for the end.</summary>
    [JsonPropertyName("returnImmediately")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReturnImmediately { get; set; }
}

/// <summary>The parameters of <c>SendMessage</c>.</summary>
public sealed class SendMessageRequest
{
    /// <summary>The message.</summary>
    [JsonPropertyName("message")]
    public A2aMessage Message { get; set; } = new();

    /// <summary>The options.</summary>
    [JsonPropertyName("configuration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SendMessageConfiguration? Configuration { get; set; }

    /// <summary>Extra information.</summary>
    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Metadata { get; set; }
}

/// <summary>The result of <c>SendMessage</c>: a task, or a message.</summary>
public sealed class SendMessageResponse
{
    /// <summary>The task the message started or continued.</summary>
    [JsonPropertyName("task")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public A2aTask? Task { get; set; }

    /// <summary>A direct answer.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public A2aMessage? Message { get; set; }

    /// <summary>Null when exactly one of <see cref="Task"/> and <see cref="Message"/> is set; otherwise <c>SendMessageResponse 必须且只能包含 task、message 其中之一</c>.</summary>
    public string? Validate() => (Task != null) ^ (Message != null) ? null : "SendMessageResponse 必须且只能包含 task、message 其中之一";
}

/// <summary>The parameters of <c>GetTask</c>.</summary>
public sealed class GetTaskRequest
{
    /// <summary>Tenant, when the server has several.</summary>
    [JsonPropertyName("tenant")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tenant { get; set; }

    /// <summary>The task id.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>How many history messages to return.</summary>
    [JsonPropertyName("historyLength")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HistoryLength { get; set; }
}

/// <summary>The parameters of <c>ListTasks</c>.</summary>
public sealed class ListTasksRequest
{
    /// <summary>Tenant, when the server has several.</summary>
    [JsonPropertyName("tenant")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tenant { get; set; }

    /// <summary>Only tasks of this conversation.</summary>
    [JsonPropertyName("contextId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContextId { get; set; }

    /// <summary>Only tasks in this state.</summary>
    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public A2aTaskState? Status { get; set; }

    /// <summary>Page size (1 to 100, default 50).</summary>
    [JsonPropertyName("pageSize")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PageSize { get; set; }

    /// <summary>The token of the page to read.</summary>
    [JsonPropertyName("pageToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PageToken { get; set; }

    /// <summary>How many history messages to return per task.</summary>
    [JsonPropertyName("historyLength")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HistoryLength { get; set; }

    /// <summary>Only tasks whose state changed at or after this time.</summary>
    [JsonPropertyName("statusTimestampAfter")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? StatusTimestampAfter { get; set; }

    /// <summary>Whether the tasks carry their artifacts.</summary>
    [JsonPropertyName("includeArtifacts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IncludeArtifacts { get; set; }
}

/// <summary>The result of <c>ListTasks</c>.</summary>
public sealed class ListTasksResponse
{
    /// <summary>The tasks of this page.</summary>
    [JsonPropertyName("tasks")]
    public List<A2aTask> Tasks { get; set; } = [];

    /// <summary>The token of the next page; the empty string on the last page.</summary>
    [JsonPropertyName("nextPageToken")]
    public string NextPageToken { get; set; } = "";

    /// <summary>The page size used.</summary>
    [JsonPropertyName("pageSize")]
    public int PageSize { get; set; }

    /// <summary>How many tasks match, over all pages.</summary>
    [JsonPropertyName("totalSize")]
    public int TotalSize { get; set; }
}

/// <summary>The parameters of <c>CancelTask</c>.</summary>
public sealed class CancelTaskRequest
{
    /// <summary>Tenant, when the server has several.</summary>
    [JsonPropertyName("tenant")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tenant { get; set; }

    /// <summary>The task id.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>Extra information.</summary>
    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Metadata { get; set; }
}

/// <summary>One way to reach an agent.</summary>
public sealed class AgentInterface
{
    /// <summary>The address.</summary>
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    /// <summary>The binding, for example <c>JSONRPC</c>.</summary>
    [JsonPropertyName("protocolBinding")]
    public string ProtocolBinding { get; set; } = "";

    /// <summary>The protocol version.</summary>
    [JsonPropertyName("protocolVersion")]
    public string ProtocolVersion { get; set; } = "";

    /// <summary>The tenant.</summary>
    [JsonPropertyName("tenant")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tenant { get; set; }
}

/// <summary>The organisation behind an agent.</summary>
public sealed class AgentProvider
{
    /// <summary>The name.</summary>
    [JsonPropertyName("organization")]
    public string Organization { get; set; } = "";

    /// <summary>The web address.</summary>
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";
}

/// <summary>What an agent supports.</summary>
public sealed class AgentCapabilities
{
    /// <summary>Whether streaming is offered.</summary>
    [JsonPropertyName("streaming")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Streaming { get; set; }

    /// <summary>Whether push notifications are offered.</summary>
    [JsonPropertyName("pushNotifications")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PushNotifications { get; set; }

    /// <summary>The extensions that are offered.</summary>
    [JsonPropertyName("extensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonArray? Extensions { get; set; }

    /// <summary>Whether an extended agent card exists.</summary>
    [JsonPropertyName("extendedAgentCard")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ExtendedAgentCard { get; set; }
}

/// <summary>One thing an agent can do.</summary>
public sealed class AgentSkill
{
    /// <summary>Unique id on the agent.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>Short name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>What the skill does.</summary>
    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    /// <summary>Keywords.</summary>
    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = [];

    /// <summary>Example requests.</summary>
    [JsonPropertyName("examples")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Examples { get; set; }

    /// <summary>Media types the skill accepts.</summary>
    [JsonPropertyName("inputModes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? InputModes { get; set; }

    /// <summary>Media types the skill returns.</summary>
    [JsonPropertyName("outputModes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? OutputModes { get; set; }

    /// <summary>Security requirements of this skill.</summary>
    [JsonPropertyName("securityRequirements")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonArray? SecurityRequirements { get; set; }
}

/// <summary>The public description of an agent, published at <see cref="A2aProtocol.WellKnownCardPath"/>.</summary>
public sealed class AgentCard
{
    /// <summary>The name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>What the agent does.</summary>
    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    /// <summary>The ways to reach the agent.</summary>
    [JsonPropertyName("supportedInterfaces")]
    public List<AgentInterface> SupportedInterfaces { get; set; } = [];

    /// <summary>Who runs the agent.</summary>
    [JsonPropertyName("provider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentProvider? Provider { get; set; }

    /// <summary>The agent's version.</summary>
    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    /// <summary>Where the documentation is.</summary>
    [JsonPropertyName("documentationUrl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DocumentationUrl { get; set; }

    /// <summary>What the agent supports.</summary>
    [JsonPropertyName("capabilities")]
    public AgentCapabilities Capabilities { get; set; } = new();

    /// <summary>The ways to authenticate, by name.</summary>
    [JsonPropertyName("securitySchemes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonObject>? SecuritySchemes { get; set; }

    /// <summary>Which schemes a caller must use.</summary>
    [JsonPropertyName("securityRequirements")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonArray? SecurityRequirements { get; set; }

    /// <summary>Media types accepted by default.</summary>
    [JsonPropertyName("defaultInputModes")]
    public List<string> DefaultInputModes { get; set; } = [];

    /// <summary>Media types returned by default.</summary>
    [JsonPropertyName("defaultOutputModes")]
    public List<string> DefaultOutputModes { get; set; } = [];

    /// <summary>The skills.</summary>
    [JsonPropertyName("skills")]
    public List<AgentSkill> Skills { get; set; } = [];

    /// <summary>Signatures of the card (this project does not sign).</summary>
    [JsonPropertyName("signatures")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonArray? Signatures { get; set; }

    /// <summary>An icon.</summary>
    [JsonPropertyName("iconUrl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IconUrl { get; set; }
}
