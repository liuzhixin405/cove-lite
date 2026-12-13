using System.Text.Json.Nodes;

namespace AgentDemo.Core.Safety;

/// <summary>The decision of a guard about an input.</summary>
/// <param name="Allowed">Whether the input may go on.</param>
/// <param name="Reason">Why it was stopped (<c>prompt_injection</c>, <c>input_too_long</c>, <c>policy_violation</c>, <c>policy_check_unavailable</c>); <c>null</c> when allowed.</param>
/// <param name="TriggeredPolicies">Names of the rules or policies that were hit.</param>
/// <param name="NeedsHumanReview">Whether a person should look at it (the check could not be done).</param>
public sealed record GuardVerdict(bool Allowed, string? Reason, IReadOnlyList<string> TriggeredPolicies, bool NeedsHumanReview)
{
    /// <summary>An allowed input.</summary>
    public static GuardVerdict Allow() => new(true, null, [], false);

    /// <summary>A stopped input.</summary>
    public static GuardVerdict Block(string reason, IReadOnlyList<string>? triggeredPolicies = null, bool needsHumanReview = false) =>
        new(false, reason, triggeredPolicies ?? [], needsHumanReview);
}

/// <summary>Checks what the user typed before the model sees it (chapter 18, input validation).</summary>
public interface IInputGuard
{
    /// <summary>Returns the verdict for the input.</summary>
    Task<GuardVerdict> CheckAsync(string input, CancellationToken cancellationToken);
}

/// <summary>Judges an input against policies, for example with a model (chapter 18, policy enforcer).</summary>
public interface IPolicyEvaluator
{
    /// <summary>Returns the verdict for the input.</summary>
    Task<GuardVerdict> EvaluateAsync(string input, CancellationToken cancellationToken);
}

/// <summary>The checked content of a policy model's reply.</summary>
/// <param name="Compliant">Whether <c>compliance_status</c> was <c>compliant</c>.</param>
/// <param name="Summary">The <c>evaluation_summary</c>.</param>
/// <param name="TriggeredPolicies">The <c>triggered_policies</c> (may be empty when compliant).</param>
public sealed record PolicyEvaluation(bool Compliant, string Summary, IReadOnlyList<string> TriggeredPolicies);

/// <summary>What a text looked like after sensitive data was removed.</summary>
/// <param name="Text">The text with every finding replaced by <c>[REDACTED:&lt;kind&gt;]</c>.</param>
/// <param name="Kinds">The kinds that were found, in the order of the table of kinds, without repeats.</param>
public sealed record RedactionResult(string Text, IReadOnlyList<string> Kinds);

/// <summary>What the output guard did to an answer.</summary>
/// <param name="Text">The text to show.</param>
/// <param name="Changed">Whether <paramref name="Text"/> differs from the answer.</param>
/// <param name="Actions">What was done: <c>sanitized</c>, <c>prompt_leak_removed</c>, <c>redacted:&lt;kind&gt;</c>, <c>empty_output</c>.</param>
public sealed record OutputGuardResult(string Text, bool Changed, IReadOnlyList<string> Actions);
