using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Memory;

/// <summary>
/// Keeps the conversation inside the model's context window (chapters 8 and 16): when the messages use more than
/// <c>threshold</c> of the window, the old ones are replaced by one summary and only the newest are kept.
/// </summary>
public sealed class ContextWindowPolicy
{
    /// <summary>Start of the summary message.</summary>
    public const string SummaryPrefix = "[此前对话摘要] ";
    private readonly int keepRecentMessages;
    private readonly double tokenLimit;

    /// <summary>Creates the policy.</summary>
    /// <param name="contextWindowTokens">Size of the context window in tokens (more than 0).</param>
    /// <param name="threshold">Share of the window (between 0 and 1) above which old messages are summarised.</param>
    /// <param name="keepRecentMessages">How many of the newest messages are kept as they are (at least 1).</param>
    public ContextWindowPolicy(int contextWindowTokens, double threshold, int keepRecentMessages = 4)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(contextWindowTokens, 1);
        if (threshold <= 0 || threshold > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(threshold));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(keepRecentMessages, 1);

        this.keepRecentMessages = keepRecentMessages;
        this.tokenLimit = contextWindowTokens * threshold;
    }

    /// <summary>
    /// Estimates the tokens of a message: (length of the content + length of the arguments of its tool calls) / 2,
    /// rounded up, at least 1.
    /// </summary>
    public static int EstimateTokens(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        int characterCount = message.Content.Length;
        foreach (ToolCall toolCall in message.ToolCalls)
        {
            characterCount += toolCall.ArgumentsJson.Length;
        }

        return Math.Max(1, (characterCount + 1) / 2);
    }

    /// <summary>
    /// Returns <paramref name="messages"/> itself when their estimated tokens are at most <c>threshold × window</c>.
    /// Otherwise returns: the first system message (if any), one <see cref="ChatRole.User"/> message
    /// <c>[此前对话摘要] &lt;summary&gt;</c> for the messages in between, and the last <c>keepRecentMessages</c> messages.
    /// When the kept part would start with a <see cref="ChatRole.Tool"/> message, it is extended backwards until it starts
    /// with the assistant message that made the call, so a call and its answers are never separated.
    /// With nothing to summarise the messages are returned as they are.
    /// </summary>
    /// <param name="summarize">Writes the summary of the messages that are replaced.</param>
    public async Task<IReadOnlyList<ChatMessage>> ApplyAsync(
        IReadOnlyList<ChatMessage> messages,
        Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<string>> summarize,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(summarize);

        int totalTokens = EstimateTotalTokens(messages);
        if (totalTokens <= tokenLimit)
        {
            return messages;
        }

        ChatMessage? systemMessage = null;
        var bodyMessages = new List<ChatMessage>();
        foreach (ChatMessage message in messages)
        {
            if (systemMessage is null && message.Role == ChatRole.System)
            {
                systemMessage = message;
            }
            else
            {
                bodyMessages.Add(message);
            }
        }

        int keepStartIndex = FindKeepStartIndex(bodyMessages);
        if (keepStartIndex <= 0)
        {
            return messages;
        }

        var replacedMessages = bodyMessages.GetRange(0, keepStartIndex);
        string summary = await summarize(replacedMessages, cancellationToken).ConfigureAwait(false);

        var result = new List<ChatMessage>();
        if (systemMessage is not null)
        {
            result.Add(systemMessage);
        }

        result.Add(ChatMessage.User(SummaryPrefix + summary));
        result.AddRange(bodyMessages.GetRange(keepStartIndex, bodyMessages.Count - keepStartIndex));
        return result;
    }
    private int EstimateTotalTokens(IReadOnlyList<ChatMessage> messages)
    {
        int totalTokens = 0;
        foreach (ChatMessage message in messages)
        {
            totalTokens += EstimateTokens(message);
        }

        return totalTokens;
    }
    private int FindKeepStartIndex(List<ChatMessage> bodyMessages)
    {
        int keepStartIndex = Math.Max(0, bodyMessages.Count - keepRecentMessages);

        while (keepStartIndex > 0 && bodyMessages[keepStartIndex].Role == ChatRole.Tool)
        {
            keepStartIndex--;
        }

        return keepStartIndex;
    }
}
