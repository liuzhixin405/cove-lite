using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;

namespace AgentDemo.Core.Exploration;

/// <summary>Reviews ideas with several reviewer roles (chapter 21, reflection agent; Agent Laboratory, several reviewers with JSON scores).</summary>
public sealed class IdeaReviewer
{
    /// <summary>The three roles used when none are given: a strict referee, an engineer who cares about feasibility, a researcher who looks for novelty.</summary>
    public static IReadOnlyList<(string Name, string Persona)> DefaultReviewers { get; } =
    [
        ("严格的审稿人", "你是一位严格的审稿人，习惯质疑论证是否严密，指出逻辑漏洞、缺少证据和过度乐观的地方。"),
        ("务实的工程师", "你是一位注重可行性的工程师，关心这个想法能否在合理的时间、成本和数据条件下做出来。"),
        ("新颖性研究者", "你是一位关注新颖性的研究者，熟悉已有工作，判断这个想法与已有方法相比是否真的不同。")
    ];

    private readonly IReadOnlyList<(string Name, string Persona)> _reviewers;
    private readonly StructuredOutputRunner _runner;

    /// <summary>Creates the reviewer.</summary>
    /// <param name="model">Writes the reviews.</param>
    /// <param name="reviewers">The reviewer roles (at least one).</param>
    /// <param name="maxAttempts">How many times one role may try before it is skipped (the first try counts).</param>
    public IdeaReviewer(IChatModel model, IReadOnlyList<(string Name, string Persona)> reviewers, int maxAttempts = 3)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(reviewers);
        if (reviewers.Count == 0)
        {
            throw new ArgumentException("至少需要一个评审角色", nameof(reviewers));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        _reviewers = reviewers;
        _runner = new StructuredOutputRunner(model, maxAttempts);
    }

    /// <summary>
    /// Asks every reviewer role for a review of <paramref name="idea"/>: <c>_runner.RunAsync&lt;ReviewReply&gt;(BuildMessages(...), Validate, ct)</c>. A role whose
    /// replies are all invalid (<see cref="StructuredOutputException"/>) is skipped. The reviews of the other roles are stored in
    /// <c>idea.Reviews</c> (the old ones are replaced) and returned, in the order of the roles, as <see cref="IdeaReview"/> (<c>Reviewer</c> = role name,
    /// <c>Summary</c> trimmed, a missing summary becomes an empty text). When no role gave a review, <c>idea.Status</c> becomes
    /// <see cref="IdeaStatus.ReviewFailed"/> and the result is empty. A cancelled token throws <see cref="OperationCanceledException"/>; a
    /// <see cref="ModelCallException"/> is not caught.
    /// </summary>
    public async Task<IReadOnlyList<IdeaReview>> ReviewAsync(Idea idea, string problem, CancellationToken cancellationToken)
    {
        var reviews = new List<IdeaReview>();
        foreach (var (name, persona) in _reviewers)
        {
            try
            {
                var reply = await _runner.RunAsync<ReviewReply>(BuildMessages(persona, idea, problem), Validate, cancellationToken);
                reviews.Add(new IdeaReview(name, reply.Novelty, reply.Correctness, reply.Quality, reply.Summary?.Trim() ?? ""));
            }
            catch (StructuredOutputException)
            {
                // This role could not give a valid review; the other roles still count.
            }
        }

        idea.Reviews = reviews;
        if (reviews.Count == 0)
        {
            idea.Status = IdeaStatus.ReviewFailed;
        }

        return reviews;
    }

    private static IReadOnlyList<ChatMessage> BuildMessages(string persona, Idea idea, string problem) =>
    [
        ChatMessage.System(persona),
        ChatMessage.User(
            $"问题：{problem}\n\n候选想法：{idea.Text}\n\n"
            + "请从新颖性、正确性、质量三方面评审这个想法，每项打 1 到 10 分的整数。"
            + "只输出 JSON，格式：{\"novelty\":8,\"correctness\":7,\"quality\":6,\"summary\":\"一两句理由\"}")
    ];

    private static IReadOnlyList<string> Validate(ReviewReply reply)
    {
        var errors = new List<string>();
        CheckScore("novelty", reply.Novelty, errors);
        CheckScore("correctness", reply.Correctness, errors);
        CheckScore("quality", reply.Quality, errors);
        return errors;
    }

    private static void CheckScore(string field, int score, List<string> errors)
    {
        if (score is < 1 or > 10)
        {
            errors.Add($"{field} 必须是 1 到 10 的整数");
        }
    }

    private sealed record ReviewReply(int Novelty, int Correctness, int Quality, string? Summary);
}
