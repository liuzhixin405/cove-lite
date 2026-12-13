using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Runtime;

/// <summary>What the model asked for in one reply of the JSON action protocol.</summary>
/// <param name="ToolCalls">Tool calls to run this turn (empty when the reply is a final answer or could not be parsed).</param>
/// <param name="FinalAnswer">The final answer when the model said it is done; otherwise <c>null</c>.</param>
/// <param name="Thought">The optional <c>thought</c> field (the "thought" step of ReAct).</param>
/// <param name="ParseError">Message to send back to the model when the reply could not be understood; otherwise <c>null</c>.</param>
public sealed record ParsedAction(IReadOnlyList<ToolCall> ToolCalls, string? FinalAnswer, string? Thought, string? ParseError);

/// <summary>
/// Text protocol for models without native tool calls (chapters 5 and 17): the model writes JSON,
/// the agent runs the tool and replies with an observation message.
/// </summary>
public static class JsonActionProtocol
{
    /// <summary>The example appended to every parse error so the model knows the expected shape.</summary>
    public const string FormatExample = """{"tool":"read_file","arguments":{"path":"a.txt"}}""";

    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    private static readonly Dictionary<string, string> OldActionMap = new(StringComparer.Ordinal)
    {
        ["read"] = "read_file",
        ["write"] = "write_file",
        ["search"] = "search_files",
        ["note"] = "note"
    };

    /// <summary>
    /// Parses one model reply. Accepted shapes:
    /// <list type="bullet">
    /// <item>New format <c>{"tool":"read_file","arguments":{...}}</c> (missing <c>arguments</c> means <c>{}</c>).</item>
    /// <item>Old format <c>{"action":"read","path":"a.txt"}</c>, mapped to the new tool names.</item>
    /// <item>An array of either shape: several tool calls in one turn.</item>
    /// <item>Final answer: <c>{"action":"done","summary":"..."}</c> or <c>{"final_answer":"..."}</c>.</item>
    /// </list>
    /// </summary>
    /// <param name="modelText">The reply text; may contain explanations and code fences around the JSON.</param>
    /// <param name="newCallId">Creates the id for each tool call, in call order.</param>
    public static ParsedAction Parse(string modelText, Func<string> newCallId)
    {
        if (!JsonExtraction.TryExtract(modelText, out var node, out var error))
        {
            return MakeError(error);
        }

        try
        {
            return ParseNode(node!, newCallId);
        }
        catch (ParseException exception)
        {
            return MakeError(exception.Reason);
        }
    }

    /// <summary>The observation message for one tool result: <c>观察：[tool] &lt;result.ToObservation()&gt;</c>.</summary>
    public static string FormatObservation(string toolName, ToolResult result) =>
        $"观察：[{toolName}] {result.ToObservation()}";

    private static string? ReadString(JsonObject source, string propertyName)
    {
        if (!source.TryGetPropertyValue(propertyName, out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonValue value)
        {
            throw new ParseException($"字段 '{propertyName}' 应为字符串");
        }

        if (value.TryGetValue<string>(out var stringValue))
        {
            return stringValue;
        }

        throw new ParseException($"字段 '{propertyName}' 应为字符串");
    }

    private static ParsedAction MakeError(string reason) =>
        new([], null, null, $"解析失败：{reason}。请只输出一个 JSON 对象，例如 {FormatExample}");

    private static ParsedAction ParseNode(JsonNode node, Func<string> newCallId)
    {
        if (node is JsonArray array)
        {
            return ParseArray(array, newCallId);
        }

        if (node is not JsonObject jsonObject)
        {
            throw new ParseException("不是 JSON 对象");
        }

        return ParseObject(jsonObject, newCallId);
    }

    private static ParsedAction ParseArray(JsonArray array, Func<string> newCallId)
    {
        if (array.Count == 0)
        {
            throw new ParseException("数组为空");
        }

        var calls = new List<ToolCall>();
        string? thought = null;
        foreach (var element in array)
        {
            if (element is not JsonObject jsonObject)
            {
                throw new ParseException("数组元素不是 JSON 对象");
            }

            if (IsFinalAnswer(jsonObject))
            {
                throw new ParseException("数组中不允许结束标记");
            }

            var call = ParseCall(jsonObject, newCallId);
            thought ??= ReadString(jsonObject, "thought");

            calls.Add(call);
        }

        return new ParsedAction(calls, null, thought, null);
    }

    private static bool IsFinalAnswer(JsonObject jsonObject)
    {
        if (jsonObject.TryGetPropertyValue("final_answer", out _))
        {
            return true;
        }

        var actionValue = ReadString(jsonObject, "action");
        return actionValue is "done" or "final_answer";
    }

    private static ParsedAction ParseObject(JsonObject jsonObject, Func<string> newCallId)
    {
        var thought = ReadString(jsonObject, "thought");

        var finalAnswer = ReadString(jsonObject, "final_answer");
        if (finalAnswer is not null)
        {
            return new ParsedAction([], finalAnswer, thought, null);
        }

        var actionValue = ReadString(jsonObject, "action");
        if (actionValue is "done" or "final_answer")
        {
            var summary = ReadString(jsonObject, "summary") ?? string.Empty;
            return new ParsedAction([], summary, thought, null);
        }

        var call = ParseCall(jsonObject, newCallId);
        return new ParsedAction([call], null, thought, null);
    }

    private static ToolCall ParseCall(JsonObject jsonObject, Func<string> newCallId)
    {
        var toolName = ReadString(jsonObject, "tool");
        if (toolName is not null)
        {
            return ParseNewFormat(jsonObject, toolName, newCallId);
        }

        var actionValue = ReadString(jsonObject, "action");
        if (actionValue is not null)
        {
            return ParseOldFormat(jsonObject, actionValue, newCallId);
        }

        throw new ParseException("缺少 action 或 tool 字段");
    }

    private static ToolCall ParseNewFormat(JsonObject jsonObject, string toolName, Func<string> newCallId)
    {
        string argumentsJson = "{}";
        if (jsonObject.TryGetPropertyValue("arguments", out var argumentsNode))
        {
            if (argumentsNode is JsonObject argumentsObject)
            {
                argumentsJson = SerializeNode(argumentsObject);
            }
            else
            {
                throw new ParseException("arguments 不是 JSON 对象");
            }
        }

        return new ToolCall(newCallId(), toolName, argumentsJson);
    }

    private static ToolCall ParseOldFormat(JsonObject jsonObject, string actionName, Func<string> newCallId)
    {
        if (actionName == "edit")
        {
            return ParseOldEdit(jsonObject, newCallId);
        }

        if (!OldActionMap.TryGetValue(actionName, out var mappedName))
        {
            throw new ParseException($"未知 action: {actionName}");
        }

        var arguments = new JsonObject();
        foreach (var property in jsonObject)
        {
            if (property.Key is "action" or "thought")
            {
                continue;
            }

            if (mappedName == "read_file" && property.Key == "start")
            {
                arguments["start_line"] = property.Value?.DeepClone();
            }
            else
            {
                arguments[property.Key] = property.Value?.DeepClone();
            }
        }

        return new ToolCall(newCallId(), mappedName, SerializeNode(arguments));
    }

    private static ToolCall ParseOldEdit(JsonObject jsonObject, Func<string> newCallId)
    {
        var hasSearch = jsonObject.TryGetPropertyValue("search", out var searchNode);
        var hasReplace = jsonObject.TryGetPropertyValue("replace", out var replaceNode);
        var hasStart = jsonObject.TryGetPropertyValue("start", out _);
        var hasEnd = jsonObject.TryGetPropertyValue("end", out _);
        var hasAfter = jsonObject.TryGetPropertyValue("after", out _);

        if (hasSearch && hasReplace)
        {
            var arguments = new JsonObject();
            if (jsonObject.TryGetPropertyValue("path", out var pathNode))
            {
                arguments["path"] = pathNode?.DeepClone();
            }

            arguments["old"] = searchNode?.DeepClone();
            arguments["new"] = replaceNode?.DeepClone();
            return new ToolCall(newCallId(), "replace_text", SerializeNode(arguments));
        }

        if (hasStart || hasEnd || hasAfter)
        {
            var arguments = new JsonObject();
            foreach (var property in jsonObject)
            {
                if (property.Key is "action" or "thought")
                {
                    continue;
                }

                arguments[property.Key] = property.Value?.DeepClone();
            }

            return new ToolCall(newCallId(), "edit_lines", SerializeNode(arguments));
        }

        throw new ParseException("未知 action: edit");
    }

    private static string SerializeNode(JsonNode node)
    {
        var options = new JsonSerializerOptions { Encoder = Encoder };
        return node.ToJsonString(options);
    }

    private sealed class ParseException(string reason) : Exception(reason)
    {
        public string Reason { get; } = reason;
    }
}
