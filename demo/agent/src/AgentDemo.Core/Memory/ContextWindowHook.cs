using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Memory;

/// <summary>Keeps every model request inside the context window (chapters 8 and 16): old messages are summarised by <see cref="ContextWindowPolicy"/> before the call.</summary>
public sealed class ContextWindowHook : IAgentHooks
{
    private readonly ContextWindowPolicy _policy;
    private readonly Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<string>> _summarize;

    /// <summary>Creates the hook.</summary>
    /// <param name="policy">Decides when and how to shorten.</param>
    /// <param name="summarize">Writes the summary of the messages that are replaced (the caller uses the fast model).</param>
    public ContextWindowHook(ContextWindowPolicy policy, Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<string>> summarize)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _summarize = summarize ?? throw new ArgumentNullException(nameof(summarize));
    }

    /// <summary>Replaces the messages of the request by what <see cref="ContextWindowPolicy.ApplyAsync"/> returns.</summary>
    public async Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        var messages = await _policy.ApplyAsync(request.Messages, _summarize, cancellationToken);
        return ReferenceEquals(messages, request.Messages) ? request : request with { Messages = messages };
    }

    /// <inheritdoc />
    public Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult<ToolResult?>(null);

    /// <inheritdoc />
    public Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken) => Task.FromResult(result);

    /// <summary>
    /// A summary function that asks <paramref name="model"/> (<c>请把下面的对话压缩成一段摘要，保留事实、决定和未完成的事。</c> as system message, the messages as
    /// <c>角色：内容</c> lines as user message) and returns its trimmed answer.
    /// </summary>
    public static Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<string>> SummarizerFor(IChatModel model) =>
        async (messages, cancellationToken) =>
        {
            var transcript = string.Join("\n", messages.Select(message => $"{message.Role}：{message.Content}"));
            var response = await model.CompleteAsync(
                new ChatRequest
                {
                    Messages =
                    [
                        ChatMessage.System("请把下面的对话压缩成一段摘要，保留事实、决定和未完成的事。"),
                        ChatMessage.User(transcript)
                    ]
                },
                cancellationToken);
            return response.Content.Trim();
        };
}
