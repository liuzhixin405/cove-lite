using System.Text.Json.Nodes;

namespace AgentDemo.Core.Llm;

/// <summary>Role of a chat message, matching the OpenAI-compatible wire format.</summary>
public enum ChatRole
{
    /// <summary>Instructions that frame the whole conversation.</summary>
    System,

    /// <summary>A message from the user (or an observation in the JSON action protocol).</summary>
    User,

    /// <summary>A reply from the model, possibly with tool calls.</summary>
    Assistant,

    /// <summary>The result of one tool call, sent back to the model.</summary>
    Tool
}

/// <summary>One tool call requested by the model.</summary>
/// <param name="Id">Identifier that ties the tool result message to this call.</param>
/// <param name="Name">Name of the tool to run.</param>
/// <param name="ArgumentsJson">Arguments as a JSON object string (may be empty for no arguments).</param>
public sealed record ToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>A single message in a conversation.</summary>
public sealed record ChatMessage(ChatRole Role, string Content)
{
    /// <summary>Tool calls requested by an assistant message.</summary>
    public IReadOnlyList<ToolCall> ToolCalls { get; init; } = [];

    /// <summary>For <see cref="ChatRole.Tool"/> messages: the id of the call this answers.</summary>
    public string? ToolCallId { get; init; }

    /// <summary>Creates a system message.</summary>
    public static ChatMessage System(string content) => new(ChatRole.System, content);

    /// <summary>Creates a user message.</summary>
    public static ChatMessage User(string content) => new(ChatRole.User, content);

    /// <summary>Creates an assistant message, optionally with tool calls.</summary>
    public static ChatMessage Assistant(string content, IReadOnlyList<ToolCall>? toolCalls = null) =>
        new(ChatRole.Assistant, content) { ToolCalls = toolCalls ?? [] };

    /// <summary>Creates the tool message that answers <paramref name="toolCallId"/>.</summary>
    public static ChatMessage ToolResult(string toolCallId, string content) =>
        new(ChatRole.Tool, content) { ToolCallId = toolCallId };
}

/// <summary>Description of a tool that is offered to the model.</summary>
/// <param name="Name">Tool name (only <c>[a-z0-9_]</c>, at most 64 characters).</param>
/// <param name="Description">What the tool does and when to use it.</param>
/// <param name="ParametersSchema">JSON Schema (subset) of the arguments object.</param>
public sealed record ToolSpec(string Name, string Description, JsonObject ParametersSchema);

/// <summary>A request to a chat model.</summary>
public sealed record ChatRequest
{
    /// <summary>The conversation so far.</summary>
    public required IReadOnlyList<ChatMessage> Messages { get; init; }

    /// <summary>Tools the model may call (native function calling). Empty for plain text.</summary>
    public IReadOnlyList<ToolSpec> Tools { get; init; } = [];

    /// <summary>Sampling temperature; <c>null</c> uses the profile default.</summary>
    public double? Temperature { get; init; }

    /// <summary>Maximum completion tokens; <c>null</c> uses the profile default.</summary>
    public int? MaxTokens { get; init; }

    /// <summary>Asks for a JSON object reply (<c>response_format: {"type":"json_object"}</c>).</summary>
    public bool JsonMode { get; init; }

    /// <summary>Name of the model profile to use; <c>null</c> means the default profile.</summary>
    public string? ProfileName { get; init; }
}

/// <summary>Token counts reported by the model server.</summary>
/// <param name="PromptTokens">Tokens in the prompt.</param>
/// <param name="CompletionTokens">Tokens generated.</param>
public sealed record TokenUsage(int PromptTokens, int CompletionTokens)
{
    /// <summary>No tokens used.</summary>
    public static TokenUsage Zero { get; } = new(0, 0);

    /// <summary>Prompt plus completion tokens.</summary>
    public int TotalTokens => PromptTokens + CompletionTokens;

    /// <summary>Returns the sum of this usage and <paramref name="other"/>.</summary>
    public TokenUsage Add(TokenUsage other) =>
        new(PromptTokens + other.PromptTokens, CompletionTokens + other.CompletionTokens);
}

/// <summary>A reply from a chat model.</summary>
public sealed record ChatResponse
{
    /// <summary>The visible text of the reply.</summary>
    public string Content { get; init; } = "";

    /// <summary>The model's thinking text, when the server reports it separately.</summary>
    public string? ReasoningContent { get; init; }

    /// <summary>Tool calls requested by the model.</summary>
    public IReadOnlyList<ToolCall> ToolCalls { get; init; } = [];

    /// <summary>Why generation stopped (<c>stop</c>, <c>tool_calls</c>, <c>length</c>, ...).</summary>
    public string FinishReason { get; init; } = "stop";

    /// <summary>Token usage of this call.</summary>
    public TokenUsage Usage { get; init; } = TokenUsage.Zero;

    /// <summary>Wall-clock duration of the call.</summary>
    public TimeSpan Latency { get; init; }

    /// <summary>Name of the model or profile that produced the reply.</summary>
    public string ModelName { get; init; } = "";
}
