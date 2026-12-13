using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Agents;

/// <summary>The result of running an agent.</summary>
/// <param name="Success">Whether the agent finished its work.</param>
/// <param name="Output">The agent's output text (or a short explanation on failure).</param>
public sealed record AgentOutcome(bool Success, string Output)
{
    /// <summary>Asks an enclosing loop to stop early (ADK's escalate).</summary>
    public bool Escalate { get; init; }

    /// <summary>Error description when <see cref="Success"/> is <c>false</c>.</summary>
    public string? Error { get; init; }

    /// <summary>Tokens used by this agent and everything it called.</summary>
    public TokenUsage Usage { get; init; } = TokenUsage.Zero;
}
