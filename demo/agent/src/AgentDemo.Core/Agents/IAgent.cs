namespace AgentDemo.Core.Agents;

/// <summary>A unit of work that takes a task and produces an outcome (LLM agent, function, or a composition).</summary>
public interface IAgent
{
    /// <summary>Unique, human-readable name.</summary>
    string Name { get; }

    /// <summary>What the agent is good at; used by supervisors to choose agents.</summary>
    string Description { get; }

    /// <summary>Runs the agent.</summary>
    Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken);
}
