namespace AgentDemo.Core.Llm;

/// <summary>A chat model that turns a conversation into the next assistant message.</summary>
public interface IChatModel
{
    /// <summary>Display name of the model (profile name for real models).</summary>
    string Name { get; }

    /// <summary>Sends <paramref name="request"/> and returns the reply.</summary>
    /// <exception cref="ModelCallException">The call failed (HTTP error, timeout, no connection).</exception>
    Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken cancellationToken);
}
