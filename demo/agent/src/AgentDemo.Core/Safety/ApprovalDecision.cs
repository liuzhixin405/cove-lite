namespace AgentDemo.Core.Safety;

/// <summary>What the approval policy decides for a tool call.</summary>
public enum ApprovalDecision
{
    /// <summary>Run without asking.</summary>
    Allow,

    /// <summary>Ask the user first.</summary>
    Ask,

    /// <summary>Refuse without asking.</summary>
    Deny
}
