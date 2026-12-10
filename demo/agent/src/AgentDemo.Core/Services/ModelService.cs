using AgentDemo.Core.Interfaces;
using AgentDemo.Core.Models;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

namespace AgentDemo.Core.Services;

/// <summary>
/// Implementation of LLM model interaction using Microsoft Semantic Kernel.
/// Replaces manual HttpClient calls with SK's IChatCompletionService.
/// </summary>
public class ModelService : IAgentModel
{
    private readonly AgentConfig _config;
    private readonly IChatCompletionService _chatService;

    public ModelService(AgentConfig config)
    {
        _config = config;

        var builder = Kernel.CreateBuilder();
        builder.AddOpenAIChatCompletion(
            modelId: config.ModelName,
            apiKey: string.IsNullOrWhiteSpace(config.ApiKey) ? "not-needed" : config.ApiKey,
            endpoint: new Uri(config.BaseUrl)
        );

        var kernel = builder.Build();
        _chatService = kernel.GetRequiredService<IChatCompletionService>();
    }

    public async Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken = default)
    {
        return await CompleteAsync(prompt, null, cancellationToken);
    }

    public async Task<string> CompleteAsync(string prompt, string? history, CancellationToken cancellationToken = default)
    {
        try
        {
            var chatHistory = new ChatHistory();
            
            // Add conversation history if provided
            if (!string.IsNullOrWhiteSpace(history))
            {
                chatHistory.AddUserMessage($"Previous conversation context:\n{history}\n\n---\nCurrent task:");
                chatHistory.AddAssistantMessage("I understand. I will consider the previous context when responding to the current task.");
            }
            
            chatHistory.AddUserMessage(prompt);

            var result = await _chatService.GetChatMessageContentAsync(
                chatHistory,
                kernel: null,
                cancellationToken: cancellationToken);

            return result.Content ?? string.Empty;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Model call timed out after {_config.ModelTimeoutSeconds}s.");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Model call failed: {ex.Message}", ex);
        }
    }

    public async Task<T> CompleteStructuredAsync<T>(string prompt, CancellationToken cancellationToken = default) where T : class
    {
        var response = await CompleteAsync(prompt, cancellationToken);
        return System.Text.Json.JsonSerializer.Deserialize<T>(response)
            ?? throw new InvalidOperationException("Failed to deserialize model response");
    }

    public async Task<bool> IsAvailableAsync()
    {
        try
        {
            var chatHistory = new ChatHistory();
            chatHistory.AddUserMessage("ping");
            await _chatService.GetChatMessageContentAsync(
                chatHistory,
                kernel: null,
                cancellationToken: CancellationToken.None);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<int?> GetContextWindowTokensAsync(CancellationToken cancellationToken = default)
    {
        // Placeholder - real implementation would query the model API
        // e.g., GET /v1/models or use model-specific metadata
        return null;
    }
}