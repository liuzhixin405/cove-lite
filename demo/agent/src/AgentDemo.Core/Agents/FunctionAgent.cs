namespace AgentDemo.Core.Agents;

/// <summary>An agent written in code instead of asked from a model (parsing, formatting, glue between agents).</summary>
public sealed class FunctionAgent : IAgent
{
    private readonly string _name;
    private readonly string _description;
    private readonly Func<AgentContext, CancellationToken, Task<AgentOutcome>> _run;

    /// <summary>Creates the agent.</summary>
    /// <param name="name">Unique name (not blank).</param>
    /// <param name="description">What the agent does (not blank).</param>
    /// <param name="run">The work; its outcome is the outcome of the agent.</param>
    public FunctionAgent(string name, string description, Func<AgentContext, CancellationToken, Task<AgentOutcome>> run)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(run);
        _name = name;
        _description = description;
        _run = run;
    }

    /// <inheritdoc />
    public string Name => _name;

    /// <inheritdoc />
    public string Description => _description;

    /// <inheritdoc />
    public Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _run(context, cancellationToken);
    }
}
