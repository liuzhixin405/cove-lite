namespace AgentDemo.Core.Agents;

using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Runtime;

/// <summary>
/// Runs its sub-agents one after another (chapter 7, sequential hand-off). The agents share the run's
/// <see cref="SharedState"/>, so one can leave its result there (for example under its output key) for the next to read.
/// </summary>
public sealed class SequentialAgent : IAgent
{
    private readonly string _name;
    private readonly string _description;
    private readonly IAgent[] _subAgents;
    private readonly bool _passOutputAsNextInput;

    /// <summary>Creates the agent; no sub-agents throws <see cref="ArgumentException"/>.</summary>
    /// <param name="name">Unique name (not blank).</param>
    /// <param name="description">What the agent does (not blank).</param>
    /// <param name="subAgents">The agents to run, in order.</param>
    /// <param name="passOutputAsNextInput">
    /// <c>true</c>: each agent gets the output of the one before as its input (the first gets the input of this agent).
    /// <c>false</c>: every agent gets the input of this agent.
    /// </param>
    public SequentialAgent(string name, string description, IReadOnlyList<IAgent> subAgents, bool passOutputAsNextInput = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(subAgents);
        if (subAgents.Count == 0)
        {
            throw new ArgumentException("At least one sub-agent is required.", nameof(subAgents));
        }
        _name = name;
        _description = description;
        _subAgents = subAgents.ToArray();
        _passOutputAsNextInput = passOutputAsNextInput;
    }

    /// <inheritdoc />
    public string Name => _name;

    /// <inheritdoc />
    public string Description => _description;

    /// <summary>
    /// Runs the sub-agents in order, each with <c>context.WithInput(input)</c>. The outcome is the last agent's output with
    /// the tokens of all agents added up. A failing sub-agent ends the run at once with
    /// <c>Success = false</c>, <c>Error = "&lt;name&gt; 失败：&lt;error&gt;"</c>; a sub-agent that returns
    /// <see cref="AgentOutcome.Escalate"/> ends the run successfully (the rest do not run) and passes the escalation on, so an
    /// enclosing <see cref="LoopAgent"/> sees it. Around every sub-agent a <c>run_start</c> and a <c>run_end</c> trace event
    /// is written with the sub-agent's name in the <c>Agent</c> field.
    /// </summary>
    public async Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid().ToString("N")[..12];
        var input = context.Input;
        var usage = TokenUsage.Zero;
        var lastOutput = "";

        foreach (var subAgent in _subAgents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = await RunSubAgentAsync(context, subAgent, input, runId, cancellationToken);
            usage = Add(usage, outcome.Usage);

            if (!outcome.Success)
            {
                return new AgentOutcome(false, "") { Error = $"{subAgent.Name} 失败：{outcome.Error ?? outcome.Output}", Usage = usage };
            }

            lastOutput = outcome.Output;
            if (_passOutputAsNextInput)
            {
                input = outcome.Output;
            }

            if (outcome.Escalate)
            {
                return new AgentOutcome(true, lastOutput) { Escalate = true, Usage = usage };
            }
        }

        return new AgentOutcome(true, lastOutput) { Usage = usage };
    }

    private async Task<AgentOutcome> RunSubAgentAsync(AgentContext context, IAgent subAgent, string input, string runId, CancellationToken cancellationToken)
    {
        var tracer = new RunTracer(context.Trace, TimeProvider.System, runId, subAgent.Name);
        tracer.Write(TraceKinds.RunStart, new JsonObject { ["input"] = input });
        var outcome = await subAgent.RunAsync(context.WithInput(input), cancellationToken);
        var endData = new JsonObject { ["success"] = outcome.Success };
        if (outcome.Error != null)
        {
            endData["error"] = outcome.Error;
        }
        tracer.Write(TraceKinds.RunEnd, endData);
        return outcome;
    }

    private static TokenUsage Add(TokenUsage left, TokenUsage right) =>
        new(left.PromptTokens + right.PromptTokens, left.CompletionTokens + right.CompletionTokens);
}
