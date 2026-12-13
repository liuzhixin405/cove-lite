namespace AgentDemo.Core.Llm;

/// <summary>
/// A model that reports the token usage of every answered call to <c>recordUsage</c>, so calls made outside <c>AgentRuntime</c> (the
/// planner of a plan, for example) count against the same budget and total as the runs.
/// </summary>
public sealed class UsageRecordingChatModel : IChatModel
{
    private readonly IChatModel _inner;
    private readonly Action<TokenUsage> _recordUsage;

    public UsageRecordingChatModel(IChatModel inner, Action<TokenUsage> recordUsage)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(recordUsage);
        _inner = inner;
        _recordUsage = recordUsage;
    }

    /// <summary>The name of the wrapped model.</summary>
    public string Name => _inner.Name;

    /// <summary>Calls the wrapped model and records the usage of its answer; a failed call records nothing.</summary>
    public async Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        var response = await _inner.CompleteAsync(request, cancellationToken);
        _recordUsage(response.Usage);
        return response;
    }
}
