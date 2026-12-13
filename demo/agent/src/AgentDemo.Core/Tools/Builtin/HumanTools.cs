using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.Tools.Builtin;

/// <summary><c>ask_user {"question"}</c>: asks the person at the keyboard (chapter 13, request missing data).</summary>
public sealed class AskUserTool : IAgentTool
{
    /// <summary>What the model gets when the answer is empty.</summary>
    public const string NoAnswerText = "（用户没有回答）";

    /// <summary>The name of the tool.</summary>
    public const string ToolName = "ask_user";

    /// <inheritdoc />
    public string Name => ToolName;

    /// <inheritdoc />
    public string Description => "Asks the user a question when something needed is missing, and returns the answer.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{"question":{"type":"string","description":"what to ask"}},"required":["question"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.ReadOnly;

    /// <summary>
    /// Asks <c>context.User.AskAsync(question)</c>. The answer, trimmed, is the result; an empty answer gives
    /// <see cref="NoAnswerText"/>. A blank question is <c>InvalidArguments</c>; a missing one is not caught (<c>GetRequiredString</c> throws <see cref="ToolArgumentException"/>, which the runtime converts).
    /// </summary>
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var question = arguments.GetRequiredString("question");

        if (string.IsNullOrWhiteSpace(question))
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "question 不能为空");
        }

        var answer = await context.User.AskAsync(question, cancellationToken);
        var trimmed = answer?.Trim();

        return string.IsNullOrEmpty(trimmed)
            ? ToolResult.Ok(NoAnswerText)
            : ToolResult.Ok(trimmed);
    }
}

/// <summary><c>escalate {"reason","summary"}</c>: hands the task over to a person (chapter 13, escalation policy).</summary>
public sealed class EscalateTool : IAgentTool
{
    private readonly TimeProvider _timeProvider;
    private static readonly object _lock = new();

    /// <summary>The file name inside the data directory.</summary>
    public const string FileName = "escalations.jsonl";

    /// <summary>The state key set to <c>"true"</c> by a successful call (card L-58); the runtime ends the run on the call itself.</summary>
    public const string EscalatedStateKey = "temp:escalated";

    /// <summary>Creates the tool; <paramref name="timeProvider"/> gives the time of the entry.</summary>
    public EscalateTool(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <inheritdoc />
    public string Name => "escalate";

    /// <inheritdoc />
    public string Description => "Hands the task over to a human when you cannot go on (missing permission, unclear goal, risk).";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "reason":{"type":"string","description":"why a human is needed"},
          "summary":{"type":"string","description":"optional: what was done so far"}},
         "required":["reason"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.ReadOnly;

    /// <summary>
    /// Appends one line of JSON <c>{"at","reason","summary"}</c> (no BOM, <c>\n</c> at the end, non-ASCII text not escaped) to
    /// <c>&lt;context.DataDirectory&gt;/escalations.jsonl</c> (the directory is created) under a lock, sets the state key
    /// <see cref="EscalatedStateKey"/> to the text <c>"true"</c> (<c>context.State.Set</c>, for callers that watch the state; the
    /// runtime itself ends the run on the successful call, so a flag of another run sharing the state does not end it) and returns
    /// <c>Ok("已升级给人工处理：&lt;reason&gt;")</c>.
    /// A blank reason is <c>InvalidArguments</c> (a missing one throws <see cref="ToolArgumentException"/> from <c>GetRequiredString</c>, not caught); a missing summary is stored as an empty string.
    /// </summary>
    public Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var reason = arguments.GetRequiredString("reason");

        if (string.IsNullOrWhiteSpace(reason))
        {
            return Task.FromResult(ToolResult.Fail(ToolErrorKind.InvalidArguments, "reason 不能为空"));
        }

        var summary = arguments.GetOptionalString("summary") ?? "";

        var entry = new JsonObject
        {
            ["at"] = _timeProvider.GetUtcNow().ToString("O"),
            ["reason"] = reason,
            ["summary"] = summary
        };

        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var line = entry.ToJsonString(options);

        lock (_lock)
        {
            Directory.CreateDirectory(context.DataDirectory);
            File.AppendAllText(Path.Combine(context.DataDirectory, FileName), line + "\n", new UTF8Encoding(false));
        }

        context.State.Set(EscalatedStateKey, "true");

        return Task.FromResult(ToolResult.Ok($"已升级给人工处理：{reason}"));
    }
}
