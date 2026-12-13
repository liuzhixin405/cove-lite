using AgentDemo.Core.Hitl;

namespace AgentDemo.Tests.TestSupport;

/// <summary>A scripted user: approval and question answers are queued, defaults apply when the queues run out.</summary>
public sealed class FakeUserInteraction : IUserInteraction
{
    private readonly Queue<ApprovalAnswer> _approvalAnswers = new();
    private readonly Queue<string> _answers = new();
    private readonly object _questionsLock = new();
    private int _openQuestions;

    /// <summary>Answer used when the approval queue is empty.</summary>
    public ApprovalAnswer DefaultApproval { get; init; } = ApprovalAnswer.Allow;

    /// <summary>Answer used when the answer queue is empty.</summary>
    public string DefaultAnswer { get; init; } = "";

    /// <summary>Every approval request received.</summary>
    public List<ApprovalRequest> ApprovalRequests { get; } = [];

    /// <summary>Every question asked.</summary>
    public List<string> Questions { get; } = [];

    /// <summary>How long the user takes to answer a question (zero: at once).</summary>
    public TimeSpan AnswerDelay { get; init; }

    /// <summary>The most questions that were waiting for an answer at the same time.</summary>
    public int MostQuestionsAtOnce { get; private set; }

    /// <summary>Every message shown.</summary>
    public List<string> Notifications { get; } = [];

    /// <summary>Queues the answer to the next approval request.</summary>
    public FakeUserInteraction WillApprove(ApprovalAnswer answer)
    {
        _approvalAnswers.Enqueue(answer);
        return this;
    }

    /// <summary>Queues the answer to the next question.</summary>
    public FakeUserInteraction WillAnswer(string answer)
    {
        _answers.Enqueue(answer);
        return this;
    }

    /// <inheritdoc />
    public Task<ApprovalAnswer> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        ApprovalRequests.Add(request);
        return Task.FromResult(_approvalAnswers.Count > 0 ? _approvalAnswers.Dequeue() : DefaultApproval);
    }

    /// <inheritdoc />
    public async Task<string> AskAsync(string question, CancellationToken cancellationToken)
    {
        lock (_questionsLock)
        {
            Questions.Add(question);
            _openQuestions++;
            MostQuestionsAtOnce = Math.Max(MostQuestionsAtOnce, _openQuestions);
        }

        if (AnswerDelay > TimeSpan.Zero)
        {
            await Task.Delay(AnswerDelay, cancellationToken);
        }

        lock (_questionsLock)
        {
            _openQuestions--;
            return _answers.Count > 0 ? _answers.Dequeue() : DefaultAnswer;
        }
    }

    /// <inheritdoc />
    public void Notify(string message) => Notifications.Add(message);
}
