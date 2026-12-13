using AgentDemo.Core.Observability;

namespace AgentDemo.Core.Agents;

/// <summary>What an agent receives when it runs.</summary>
public sealed class AgentContext
{
    /// <summary>The task or message for this agent.</summary>
    public required string Input { get; init; }

    /// <summary>State shared by all agents of the run.</summary>
    public required SharedState State { get; init; }

    /// <summary>Where trace events are written.</summary>
    public required ITraceSink Trace { get; init; }

    /// <summary>Nesting depth; a run is refused when it exceeds the configured maximum.</summary>
    public int Depth { get; init; }

    /// <summary>
    /// Returns a context for a nested agent: same state and trace, new input, depth increased by one.
    /// </summary>
    public AgentContext WithInput(string input) => new()
    {
        Input = input,
        State = State,
        Trace = Trace,
        Depth = Depth + 1
    };
}
