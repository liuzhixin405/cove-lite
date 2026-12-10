using AgentDemo.Core.Interfaces;
using AgentDemo.Core.Models;
using AgentDemo.Core.Services;
using Microsoft.Extensions.Logging;

namespace AgentDemo.Core.Engine;

/// <summary>
/// Manages context window budget, token estimation, and history compression.
/// </summary>
public class ContextManager
{
    private readonly IAgentModel? _model;
    private readonly AgentConfig _config;
    private readonly ILogger<ContextManager>? _logger;
    private int? _cachedContextWindow;

    public ContextManager(
        AgentConfig config,
        IAgentModel? model = null,
        ILogger<ContextManager>? logger = null)
    {
        _config = config;
        _model = model;
        _logger = logger;
    }

    /// <summary>
    /// Get the context window size from model info, falling back to config default.
    /// </summary>
    public async Task<int> GetContextWindowSizeAsync(CancellationToken ct = default)
    {
        if (_cachedContextWindow.HasValue)
            return _cachedContextWindow.Value;

        int? modelTokens = null;
        if (_model != null)
        {
            try
            {
                modelTokens = await _model.GetContextWindowTokensAsync(ct);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to get context window from model, using fallback");
            }
        }

        _cachedContextWindow = modelTokens ?? _config.ContextWindowTokens;
        return _cachedContextWindow.Value;
    }

    /// <summary>
    /// Estimate token count for a text string (rough approximation: ~4 chars per token).
    /// </summary>
    public int EstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        return text.Length / 4;
    }

    /// <summary>
    /// Estimate total token usage from prompt, conversation history, memory, and tool results.
    /// </summary>
    public int EstimateCurrentUsage(
        string prompt,
        string conversationHistory,
        string memoryContext,
        string toolResults)
    {
        int total = 0;
        total += EstimateTokens(prompt);
        total += EstimateTokens(conversationHistory);
        total += EstimateTokens(memoryContext);
        total += EstimateTokens(toolResults);
        return total;
    }

    /// <summary>
    /// Check if compression is needed based on current usage vs context window.
    /// </summary>
    public async Task<bool> NeedsCompressionAsync(
        string prompt,
        string conversationHistory,
        string memoryContext,
        string toolResults,
        CancellationToken ct = default)
    {
        var contextWindow = await GetContextWindowSizeAsync(ct);
        var currentUsage = EstimateCurrentUsage(prompt, conversationHistory, memoryContext, toolResults);
        var threshold = (int)(contextWindow * _config.CompressionThreshold);

        _logger?.LogDebug("Context usage: {Current}/{Window} (threshold: {Threshold})",
            currentUsage, contextWindow, threshold);

        return currentUsage >= threshold;
    }

    /// <summary>
    /// Check whether the conversation history alone has outgrown the budget.
    /// The transcript is what compression replaces, so the prompt and memory
    /// context do not trigger it (compressing them would free nothing).
    /// </summary>
    public async Task<bool> NeedsHistoryCompressionAsync(
        string conversationHistory,
        CancellationToken ct = default)
    {
        var contextWindow = await GetContextWindowSizeAsync(ct);
        var threshold = (int)(contextWindow * _config.CompressionThreshold);

        _logger?.LogDebug("Conversation history: {Current} tokens (threshold: {Threshold})",
            EstimateTokens(conversationHistory), threshold);

        return EstimateTokens(conversationHistory) >= threshold;
    }

    /// <summary>
    /// Compress conversation history by generating a summary via the model.
    /// Preserves: task goal, recent N turns, key step results, memory entries.
    /// </summary>
    public async Task<string> CompressHistoryAsync(
        string taskGoal,
        string fullHistory,
        ConversationHistory? conversationHistory,
        AgentMemory memory,
        int recentTurnsToKeep = 3,
        CancellationToken ct = default)
    {
        if (_model == null)
        {
            _logger?.LogWarning("No model available for compression, returning empty summary");
            return string.Empty;
        }

        var recentTurnsText = string.Empty;
        if (conversationHistory != null)
        {
            var recentTurns = conversationHistory.GetRecentTurns(recentTurnsToKeep);
            recentTurnsText = string.Join("\n", recentTurns.Select((t, i) =>
                $"Turn {i + 1}:\nUser: {t.UserInput}\nAgent: {t.AgentResponse}"));
        }

        var memoryContext = memory.BuildContextString(5);

        var compressionPrompt = $@"Summarize the following conversation history concisely. 
Preserve: the task goal, key decisions, important results, and any critical information.

Task Goal: {taskGoal}

Conversation History:
{fullHistory}

Recent Turns (to preserve verbatim):
{recentTurnsText}

Memory Entries:
{memoryContext}

Provide a concise summary that captures the essential context for continuing the task:";

        try
        {
            var summary = await _model.CompleteAsync(compressionPrompt, ct);
            _logger?.LogInformation("Context compression completed, summary length: {Length}", summary.Length);
            return summary;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to compress context via model");
            return string.Empty;
        }
    }
}
