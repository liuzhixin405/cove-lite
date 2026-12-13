using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.Llm;

/// <summary>Thrown by <see cref="ReplayChatModel"/> when the run asks for more replies than the script has.</summary>
public sealed class ReplayScriptExhaustedException : Exception
{
    /// <summary>Creates the exception with the fixed message <c>回放脚本已用完</c>.</summary>
    public ReplayScriptExhaustedException()
        : base("回放脚本已用完")
    {
    }
}

/// <summary>
/// A chat model that plays back replies from a script file, for runs that must not need a real model
/// (<c>--model-script</c>). The script is a JSON array with one entry per model call:
/// <c>{"content":"text"}</c>, <c>{"tool_calls":[{"id":"c1","name":"read_file","arguments":{"path":"a.txt"}}]}</c>
/// or <c>{"error":503}</c> (a failed call with that HTTP status). When the script runs out the model throws
/// <see cref="ReplayScriptExhaustedException"/> and <see cref="IsExhausted"/> becomes <c>true</c>.
/// </summary>
public sealed class ReplayChatModel : IChatModel
{
    private readonly object _gate = new();
    private readonly Queue<JsonObject> _replies;

    private ReplayChatModel(IEnumerable<JsonObject> replies)
    {
        _replies = new Queue<JsonObject>(replies);
    }

    /// <inheritdoc />
    public string Name => "replay";

    /// <summary><c>true</c> once a call found the script empty.</summary>
    public bool IsExhausted { get; private set; }

    /// <summary>Reads the script from a file.</summary>
    public static ReplayChatModel FromFile(string path) => FromJson(File.ReadAllText(path));

    /// <summary>
    /// Reads the script from JSON text; a malformed script throws <see cref="FormatException"/> (also an <c>error</c> that is not a
    /// number, such as <c>"503"</c>).
    /// </summary>
    public static ReplayChatModel FromJson(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new FormatException($"回放脚本不是合法的 JSON：{exception.Message}", exception);
        }

        if (root is not JsonArray entries)
        {
            throw new FormatException("回放脚本必须是 JSON 数组，每个元素对应一次模型调用");
        }

        var replies = new List<JsonObject>();
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index] is not JsonObject entry)
            {
                throw new FormatException($"回放脚本第 {index + 1} 项不是对象");
            }

            // An error that is not a number (for example "503" in quotes) would otherwise be read as an empty reply.
            var hasNumericError = entry["error"] is JsonValue errorValue && errorValue.TryGetValue<int>(out _);
            if (entry.ContainsKey("error") && !hasNumericError)
            {
                throw new FormatException($"回放脚本第 {index + 1} 项的 error 必须是数字形式的 HTTP 状态码，例如 {{\"error\":503}}");
            }

            replies.Add(entry);
        }

        return new ReplayChatModel(replies);
    }

    /// <inheritdoc />
    public Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        JsonObject entry;
        lock (_gate)
        {
            if (_replies.Count == 0)
            {
                IsExhausted = true;
                throw new ReplayScriptExhaustedException();
            }

            entry = _replies.Dequeue();
        }

        return Task.FromResult(ToResponse(entry));
    }

    private static ChatResponse ToResponse(JsonObject entry)
    {
        if (entry["error"] is JsonValue errorValue && errorValue.TryGetValue<int>(out var statusCode))
        {
            throw new ModelCallException($"HTTP {statusCode}", statusCode);
        }

        var toolCalls = new List<ToolCall>();
        if (entry["tool_calls"] is JsonArray callNodes)
        {
            for (var index = 0; index < callNodes.Count; index++)
            {
                toolCalls.Add(ToToolCall(callNodes[index], index));
            }
        }

        return new ChatResponse
        {
            Content = entry["content"]?.GetValue<string>() ?? "",
            ToolCalls = toolCalls,
            FinishReason = toolCalls.Count > 0 ? "tool_calls" : "stop",
            ModelName = "replay"
        };
    }

    private static ToolCall ToToolCall(JsonNode? callNode, int index)
    {
        if (callNode is not JsonObject call || call["name"]?.GetValue<string>() is not { } name)
        {
            throw new FormatException($"回放脚本的 tool_calls 第 {index + 1} 项缺少 name");
        }

        var id = call["id"]?.GetValue<string>() ?? $"call_{index + 1}";
        var arguments = call["arguments"] switch
        {
            null => "{}",
            JsonValue text when text.TryGetValue<string>(out var json) => json,
            JsonNode node => node.ToJsonString()
        };
        return new ToolCall(id, name, arguments);
    }
}
