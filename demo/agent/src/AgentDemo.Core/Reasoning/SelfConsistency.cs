using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Reasoning;

/// <summary>The result of a vote.</summary>
/// <param name="Answer">The winning answer in the form of its first occurrence (extracted, not normalised).</param>
/// <param name="Votes">How many samples gave it (compared in normalised form).</param>
/// <param name="Total">How many samples were drawn.</param>
/// <param name="AllAnswers">The extracted answer of every sample, in order (empty text when none could be read).</param>
public sealed record VoteResult(string Answer, int Votes, int Total, IReadOnlyList<string> AllAnswers);

/// <summary>
/// Asks the same question several times and takes the most common answer (chapter 17, self-consistency; appendix A, the
/// temperature must be above 0 so the samples differ).
/// </summary>
public sealed class SelfConsistency
{
    private readonly IChatModel _model;
    private readonly int _samples;
    private readonly double _temperature;
    /// <summary>Creates the voter; fewer than 1 sample or a negative temperature throws <see cref="ArgumentOutOfRangeException"/>.</summary>
    public SelfConsistency(IChatModel model, int samples, double temperature = 0.8)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        if (samples < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(samples));
        }

        if (temperature < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(temperature));
        }

        _samples = samples;
        _temperature = temperature;
    }

    /// <summary>
    /// Calls the model <c>samples</c> times, one after the other, each with <paramref name="messages"/> and the temperature of
    /// the voter. Every reply's answer is <c>ReasoningText.ExtractFinalAnswer(ReasoningText.StripThinking(content))</c>;
    /// answers are compared as <c>ReasoningText.NormalizeAnswer(answer)</c>; an answer that is empty after normalising does not
    /// vote. The most common answer wins; on a tie the one that appeared first. When nobody could vote throws
    /// <see cref="InvalidOperationException"/> with the message <c>没有可投票的答案</c>. Model failures are not caught.
    /// </summary>
    public async Task<VoteResult> RunAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        if (messages is null)
        {
            throw new ArgumentNullException(nameof(messages));
        }

        var allAnswers = new List<string>();
        var voteCounts = new Dictionary<string, (string FirstForm, int Votes, int FirstIndex)>(StringComparer.Ordinal);

        for (int sampleIndex = 0; sampleIndex < _samples; sampleIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ChatResponse response = await _model.CompleteAsync(
                new ChatRequest { Messages = messages, Temperature = _temperature }, cancellationToken);

            string answer = ReasoningText.ExtractFinalAnswer(ReasoningText.StripThinking(response.Content));
            string normalized = ReasoningText.NormalizeAnswer(answer);
            allAnswers.Add(answer);

            if (!string.IsNullOrEmpty(normalized))
            {
                if (voteCounts.TryGetValue(normalized, out (string FirstForm, int Votes, int FirstIndex) existing))
                {
                    voteCounts[normalized] = (existing.FirstForm, existing.Votes + 1, existing.FirstIndex);
                }
                else
                {
                    voteCounts[normalized] = (answer, 1, sampleIndex);
                }
            }
        }

        if (voteCounts.Count == 0)
        {
            throw new InvalidOperationException("没有可投票的答案");
        }

        string winnerForm = string.Empty;
        int winnerVotes = 0;
        int winnerIndex = int.MaxValue;

        foreach (KeyValuePair<string, (string FirstForm, int Votes, int FirstIndex)> entry in voteCounts)
        {
            if (entry.Value.Votes > winnerVotes || (entry.Value.Votes == winnerVotes && entry.Value.FirstIndex < winnerIndex))
            {
                winnerForm = entry.Value.FirstForm;
                winnerVotes = entry.Value.Votes;
                winnerIndex = entry.Value.FirstIndex;
            }
        }

        return new VoteResult(winnerForm, winnerVotes, _samples, allAnswers);
    }
}

/// <summary>
/// Asks for the general principle first and then answers the question with it (chapter 17 and appendix A, step-back prompting).
/// </summary>
public sealed class StepBackPrompting
{
    private readonly IChatModel _model;

    /// <summary>Creates the technique.</summary>
    public StepBackPrompting(IChatModel model)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
    }

    /// <summary>
    /// Two model calls, temperature 0. The first has the single user message
    /// <c>回答这个问题之前，先说明解决这类问题需要用到的一般原理或概念：&lt;question&gt;</c>. The second has the single user message
    /// <c>一般原理：\n&lt;the first answer&gt;\n\n请运用上面的原理回答原问题：&lt;question&gt;</c>. Both answers have their thinking removed
    /// (<c>ReasoningText.StripThinking</c>). Returns the principle (first answer) and the answer (second).
    /// </summary>
    public async Task<(string Principle, string Answer)> RunAsync(string question, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            throw new ArgumentException(null, nameof(question));
        }

        ChatResponse principleResponse = await _model.CompleteAsync(
            new ChatRequest
            {
                Messages = [ChatMessage.User($"回答这个问题之前，先说明解决这类问题需要用到的一般原理或概念：{question}")],
                Temperature = 0
            }, cancellationToken);

        string principle = ReasoningText.StripThinking(principleResponse.Content);

        ChatResponse answerResponse = await _model.CompleteAsync(
            new ChatRequest
            {
                Messages = [ChatMessage.User($"一般原理：\n{principle}\n\n请运用上面的原理回答原问题：{question}")],
                Temperature = 0
            }, cancellationToken);

        string answer = ReasoningText.StripThinking(answerResponse.Content);

        return (principle, answer);
    }
}
