using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Memory;

/// <summary>
/// Tells the model who it is talking to (chapter 13, the <c>before_model</c> callback of the personalisation example): the values <c>user:name</c>,
/// <c>user:preferences</c> and <c>user:language</c> of the session state are added to the system message before every model call.
/// </summary>
public sealed class PersonalizationHook : IAgentHooks
{
    /// <summary>The first line of the added text.</summary>
    public const string Heading = "用户信息：";

    private static readonly (string Key, string Label)[] Fields =
    [
        ("user:name", "姓名"),
        ("user:preferences", "偏好"),
        ("user:language", "语言")
    ];

    private readonly Func<SessionState?> _currentState;

    /// <summary>Creates the hook; <paramref name="currentState"/> gives the state of the session at the time of each call (it may return <c>null</c>).</summary>
    public PersonalizationHook(Func<SessionState?> currentState)
    {
        _currentState = currentState ?? throw new ArgumentNullException(nameof(currentState));
    }

    /// <summary>
    /// Appends <c>\n\n用户信息：</c> and one line <c>- 姓名：…</c>, <c>- 偏好：…</c>, <c>- 语言：…</c> per value that is set (not blank) to the first system
    /// message. Without a system message, or without any of the values, the request is returned as it is.
    /// </summary>
    public Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        var state = _currentState();
        var systemIndex = request.Messages.ToList().FindIndex(message => message.Role == ChatRole.System);
        if (state == null || systemIndex < 0)
        {
            return Task.FromResult(request);
        }

        var lines = Fields
            .Select(field => (field.Label, Value: state.Get(field.Key)))
            .Where(field => !string.IsNullOrWhiteSpace(field.Value))
            .Select(field => $"- {field.Label}：{field.Value!.Trim()}")
            .ToList();
        if (lines.Count == 0)
        {
            return Task.FromResult(request);
        }

        var messages = request.Messages.ToList();
        messages[systemIndex] = ChatMessage.System(messages[systemIndex].Content + "\n\n" + Heading + "\n" + string.Join("\n", lines));
        return Task.FromResult(request with { Messages = messages });
    }

    /// <inheritdoc />
    public Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult<ToolResult?>(null);

    /// <inheritdoc />
    public Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken) => Task.FromResult(result);
}
