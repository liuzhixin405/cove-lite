using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Safety;

/// <summary>
/// The guards that sit around a tool call (chapter 18): the argument check of the <c>before_tool_callback</c> example, and the redaction of what a tool
/// returned. The check of the task and the cleaning of the final answer are done by the runtime itself
/// (<see cref="AgentRuntimeDependencies.InputGuard"/>, <see cref="AgentRuntimeDependencies.OutputGuard"/>).
/// </summary>
public sealed class SafetyHooks : IAgentHooks
{
    /// <summary>The name of the argument that names a user.</summary>
    public const string UserIdArgument = "user_id";

    /// <summary>The key of the shared state that holds the user of the session.</summary>
    public const string SessionUserKey = "user:id";

    /// <summary>What a call gets that names another user.</summary>
    public const string UserMismatchText = "user_id 与当前会话用户不一致";

    private readonly SafetyOptions _options;
    private readonly SensitiveDataRedactor _redactor;

    /// <summary>Creates the hooks.</summary>
    public SafetyHooks(SafetyOptions options, SensitiveDataRedactor redactor)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
    }

    /// <inheritdoc />
    public Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken) => Task.FromResult(request);

    /// <inheritdoc />
    public Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// When the arguments have a <c>user_id</c> and the shared state has <c>user:id</c> and they differ (ordinal comparison), the tool does not run: the
    /// result is <c>Fail(Blocked, UserMismatchText)</c>. Arguments that are not a JSON object, or without <c>user_id</c>, or a state without <c>user:id</c>, pass.
    /// </summary>
    public Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken)
    {
        var sessionUser = context.State.Get(SessionUserKey);
        if (sessionUser == null || !TryReadUserId(call.ArgumentsJson, out var requestedUser) || requestedUser == sessionUser)
        {
            return Task.FromResult<ToolResult?>(null);
        }

        return Task.FromResult<ToolResult?>(ToolResult.Fail(ToolErrorKind.Blocked, UserMismatchText));
    }

    /// <summary>
    /// With <see cref="SafetyOptions.RedactToolOutputForModel"/> on, the output and the error text of the result are redacted before the model sees them;
    /// otherwise the result is returned as it is (the trace gets the redacted text from the tracer of the executor).
    /// </summary>
    public Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken)
    {
        if (!_options.RedactToolOutputForModel)
        {
            return Task.FromResult(result);
        }

        var output = _redactor.Redact(result.Output).Text;
        var error = result.Error == null ? null : _redactor.Redact(result.Error).Text;
        return Task.FromResult(result with { Output = output, Error = error });
    }

    private static bool TryReadUserId(string argumentsJson, out string userId)
    {
        userId = "";
        try
        {
            if (JsonNode.Parse(argumentsJson) is JsonObject arguments
                && arguments[UserIdArgument] is JsonValue value
                && value.TryGetValue<string>(out var text))
            {
                userId = text;
                return true;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Arguments that are not JSON are the executor's business.
        }

        return false;
    }
}
