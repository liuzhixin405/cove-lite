using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Hitl;

/// <summary>The user's answer to an approval request.</summary>
public enum ApprovalAnswer
{
    /// <summary>Allow this call only.</summary>
    Allow,

    /// <summary>Refuse this call.</summary>
    Deny,

    /// <summary>Allow this call and all later calls of the same tool in this run.</summary>
    AllowAlways
}

/// <summary>What the user is asked to approve.</summary>
/// <param name="ToolName">Tool that wants to run.</param>
/// <param name="Risk">Risk class of the tool.</param>
/// <param name="Summary">Short human-readable description of the call.</param>
/// <param name="ArgumentsJson">The call arguments.</param>
public sealed record ApprovalRequest(string ToolName, ToolRisk Risk, string Summary, string ArgumentsJson);

/// <summary>The channel between the agent and the human (console, test double, ...).</summary>
public interface IUserInteraction
{
    /// <summary>Asks whether a risky tool call may run.</summary>
    Task<ApprovalAnswer> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken);

    /// <summary>Asks the user a free-form question and returns the answer.</summary>
    Task<string> AskAsync(string question, CancellationToken cancellationToken);

    /// <summary>Shows an informational message.</summary>
    void Notify(string message);
}
