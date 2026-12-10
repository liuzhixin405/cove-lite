namespace AgentDemo.Core.Services;

/// <summary>
/// Represents a single turn in the conversation (user input + agent response).
/// </summary>
public class ConversationTurn
{
    public string UserInput { get; init; } = string.Empty;
    public string AgentResponse { get; init; } = string.Empty;
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Manages conversation history across multiple turns and determines relevance.
/// </summary>
public class ConversationHistory
{
    private readonly List<ConversationTurn> _turns = new();

    /// <summary>
    /// Number of turns in history.
    /// </summary>
    public int Count => _turns.Count;

    /// <summary>
    /// Whether there is any history.
    /// </summary>
    public bool HasHistory => _turns.Count > 0;

    /// <summary>
    /// Add a new turn to the history.
    /// </summary>
    public void AddTurn(string userInput, string agentResponse)
    {
        _turns.Add(new ConversationTurn
        {
            UserInput = userInput,
            AgentResponse = agentResponse
        });
    }

    /// <summary>
    /// Clear all history.
    /// </summary>
    public void Clear()
    {
        _turns.Clear();
    }

    /// <summary>
    /// Replace the whole history with one compressed summary turn, so later
    /// prompts (and the context budget) work from the short summary instead of
    /// the full transcript.
    /// </summary>
    public void ReplaceWithSummary(string summary)
    {
        _turns.Clear();
        if (!string.IsNullOrWhiteSpace(summary))
        {
            _turns.Add(new ConversationTurn
            {
                UserInput = "[compressed conversation summary]",
                AgentResponse = summary
            });
        }
    }

    /// <summary>
    /// Get the last N turns (or all if fewer).
    /// </summary>
    public IReadOnlyList<ConversationTurn> GetRecentTurns(int count = 5)
    {
        return _turns.TakeLast(count).Reverse().ToList().AsReadOnly();
    }

    /// <summary>
    /// Build a history string for inclusion in prompts.
    /// </summary>
    public string BuildHistoryString(int maxTurns = 5)
    {
        var recent = GetRecentTurns(maxTurns);
        if (recent.Count == 0)
            return string.Empty;

        var parts = recent.Select((turn, i) => 
            $"Turn {i + 1}:\nUser: {turn.UserInput}\nAgent: {turn.AgentResponse}");
        return string.Join("\n\n", parts);
    }

    /// <summary>
    /// Determine if a new input is related to the conversation history.
    /// Uses keyword overlap and topic continuity heuristics.
    /// </summary>
    public bool IsRelated(string newInput)
    {
        if (!HasHistory)
            return false;

        var lastTurn = _turns[^1];
        var newWords = ExtractKeywords(newInput);
        var historyWords = ExtractKeywords(lastTurn.UserInput + " " + lastTurn.AgentResponse);

        if (newWords.Count == 0 || historyWords.Count == 0)
            return false;

        // Calculate overlap ratio
        var overlap = newWords.Intersect(historyWords).Count();
        var overlapRatio = (double)overlap / Math.Min(newWords.Count, historyWords.Count);

        // Also check for continuation indicators
        var hasContinuationIndicator = HasContinuationIndicator(newInput);

        // Related if: significant keyword overlap OR explicit continuation indicator
        return overlapRatio > 0.2 || hasContinuationIndicator;
    }

    private static HashSet<string> ExtractKeywords(string text)
    {
        // Simple keyword extraction: lowercase words, remove common stop words
        var stopWords = new HashSet<string>
        {
            "the", "a", "an", "is", "are", "was", "were", "be", "been", "have", "has", "had",
            "do", "does", "did", "will", "would", "could", "should", "may", "might", "can",
            "i", "you", "he", "she", "it", "we", "they", "me", "him", "her", "us", "them",
            "my", "your", "his", "its", "our", "their", "this", "that", "these", "those",
            "and", "or", "but", "in", "on", "at", "to", "for", "of", "with", "by", "from",
            "as", "so", "if", "then", "than", "what", "which", "who", "whom", "how", "when",
            "where", "why", "not", "no", "yes", "please", "help", "task", "action"
        };

        return text.ToLowerInvariant()
            .Split(new[] { ' ', '\t', '\n', '\r', '.', ',', '!', '?', ';', ':', '"', '\'', '(', ')', '[', ']', '{', '}' },
                StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 2 && !stopWords.Contains(w))
            .ToHashSet();
    }

    private static bool HasContinuationIndicator(string input)
    {
        var indicators = new[]
        {
            "continue", "next", "also", "additionally", "furthermore", "moreover",
            "then", "after that", "following", "previous", "earlier", "before",
            "same", "similar", "related", "about that", "regarding", "concerning",
            "and", "plus", "another", "one more", "again", "repeat"
        };

        var lower = input.ToLowerInvariant();
        return indicators.Any(ind => lower.Contains(ind));
    }
}
