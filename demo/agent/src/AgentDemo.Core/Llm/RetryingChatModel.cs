using AgentDemo.Core.Resilience;

namespace AgentDemo.Core.Llm;

/// <summary>
/// A model whose calls go through a <see cref="RetryPolicy"/> (chapter 12). For the callers outside <c>AgentRuntime</c> (planner,
/// router, critic, memory extraction, policy check and the like): the runtime retries its own model calls, so its model must not be
/// wrapped as well, or the attempts would multiply.
/// </summary>
public sealed class RetryingChatModel : IChatModel
{
    private readonly IChatModel _inner;
    private readonly RetryPolicy _retryPolicy;

    public RetryingChatModel(IChatModel inner, RetryPolicy retryPolicy)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(retryPolicy);
        _inner = inner;
        _retryPolicy = retryPolicy;
    }

    /// <summary>The name of the wrapped model.</summary>
    public string Name => _inner.Name;

    /// <summary>Calls the wrapped model; transient failures are retried as the policy says, the last failure is thrown.</summary>
    public Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        return _retryPolicy.ExecuteAsync(token => _inner.CompleteAsync(request, token), onRetry: null, cancellationToken);
    }
}
