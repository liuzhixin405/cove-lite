namespace AgentDemo.Core.Interfaces;

/// <summary>
/// Interface for LLM model interaction. trait.
/// </summary>
public interface IAgentModel
{
    /// <summary>
    /// Send a prompt to the model and get a response.
    /// </summary>
    /// <param name="prompt">The prompt to send.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Model response.</returns>
    Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Send a prompt with conversation history to the model and get a response.
    /// </summary>
    /// <param name="prompt">The prompt to send.</param>
    /// <param name="history">Optional conversation history string to include in context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Model response.</returns>
    Task<string> CompleteAsync(string prompt, string? history, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Send a structured prompt and get a structured response.
    /// </summary>
    /// <typeparam name="T">Response type.</typeparam>
    /// <param name="prompt">The prompt to send.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured model response.</returns>
    Task<T> CompleteStructuredAsync<T>(string prompt, CancellationToken cancellationToken = default) where T : class;
    
    /// <summary>
    /// Check if the model is available.
    /// </summary>
    /// <returns>True if available.</returns>
    Task<bool> IsAvailableAsync();

    /// <summary>
    /// Get the context window size (max tokens) for the current model.
    /// </summary>
    /// <returns>Context window size in tokens, or null if unavailable.</returns>
    Task<int?> GetContextWindowTokensAsync(CancellationToken cancellationToken = default);
}