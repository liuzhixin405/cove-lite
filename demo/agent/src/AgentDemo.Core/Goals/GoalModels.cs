using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Goals;

/// <summary>How a success criterion is checked.</summary>
public enum CriterionKind
{
    /// <summary><see cref="SuccessCriterion.Target"/> is a workspace-relative path that must exist as a file.</summary>
    FileExists,

    /// <summary>The file at <see cref="SuccessCriterion.Target"/> must contain the text <see cref="SuccessCriterion.Expected"/> (case-sensitive).</summary>
    FileContains,

    /// <summary><see cref="SuccessCriterion.Target"/> is a command line (words separated by spaces, no shell) that must exit with 0.</summary>
    CommandSucceeds,

    /// <summary>A model decides whether the statement <see cref="SuccessCriterion.Expected"/> is true for the latest output.</summary>
    LlmJudge
}

/// <summary>One way to tell that a goal has been reached (chapter 11, SMART goals).</summary>
/// <param name="Name">Short name shown in feedback.</param>
/// <param name="Kind">How it is checked.</param>
/// <param name="Target">Path or command line, depending on <paramref name="Kind"/>; empty for <see cref="CriterionKind.LlmJudge"/>.</param>
/// <param name="Expected">Text that must be in the file, or the statement for the judge; empty otherwise.</param>
public sealed record SuccessCriterion(string Name, CriterionKind Kind, string Target = "", string Expected = "");

/// <summary>What is to be achieved and how it is checked.</summary>
/// <param name="Description">The goal in a sentence.</param>
/// <param name="Criteria">The criteria; all must hold.</param>
/// <param name="MaxIterations">Largest number of attempts (at least 1).</param>
public sealed record Goal(string Description, IReadOnlyList<SuccessCriterion> Criteria, int MaxIterations);

/// <summary>The outcome of checking a goal.</summary>
/// <param name="Met">Whether every criterion holds.</param>
/// <param name="Unmet">Names of the criteria that do not hold.</param>
/// <param name="Feedback">One line <c>- &lt;name&gt;：&lt;reason&gt;</c> per unmet criterion, joined with <c>\n</c>; empty when met.</param>
public sealed record GoalEvaluation(bool Met, IReadOnlyList<string> Unmet, string Feedback)
{
    /// <summary>The tokens the judge model used for this evaluation (zero without LLM-judged criteria).</summary>
    public TokenUsage Usage { get; init; } = TokenUsage.Zero;
}
