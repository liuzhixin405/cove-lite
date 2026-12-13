using System.Text;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Core.Agents;

/// <summary>What defines an <see cref="LlmAgent"/> (chapter 7: CrewAI role / goal / backstory, ADK <c>output_key</c>).</summary>
public sealed record LlmAgentOptions
{
    /// <summary>Unique name.</summary>
    public required string Name { get; init; }

    /// <summary>What the agent is good at (read by supervisors).</summary>
    public required string Description { get; init; }

    /// <summary>Role, goal and backstory in one text; it replaces the default role of the system prompt.</summary>
    public required string RolePrompt { get; init; }

    /// <summary>Tools this agent may use (least privilege); <c>null</c> means all tools of the runtime.</summary>
    public IReadOnlyList<string>? AllowedTools { get; init; }

    /// <summary>When set, the final answer is stored in the shared state under this key.</summary>
    public string? OutputKey { get; init; }

    /// <summary>Keys of the shared state whose values are added to the task as material.</summary>
    public IReadOnlyList<string> InputKeys { get; init; } = [];

    /// <summary>Model tier (<c>strong</c> or <c>fast</c>); <c>null</c> uses the default model.</summary>
    public string? ModelTier { get; init; }

    /// <summary>The user the agent works for (<see cref="Runtime.RunRequest.UserId"/>: whose memories and personal settings apply).</summary>
    public string UserId { get; init; } = "local";
}

/// <summary>Runs one task with the <see cref="AgentRuntime"/> turn loop and presents it as an <see cref="IAgent"/>.</summary>
public sealed class LlmAgent : IAgent
{
    private readonly LlmAgentOptions _options;
    private readonly AgentRuntime _runtime;

    /// <summary>
    /// Creates the agent. Give each agent its own runtime built with <c>AgentRuntimeDependencies.AgentName</c> set to the
    /// agent's name, so the trace shows who did what.
    /// </summary>
    public LlmAgent(LlmAgentOptions options, AgentRuntime runtime)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    /// <inheritdoc />
    public string Name => _options.Name;

    /// <inheritdoc />
    public string Description => _options.Description;

    /// <summary>
    /// Runs the task. The task text is the input; for each key of <see cref="LlmAgentOptions.InputKeys"/> that has a value in
    /// the shared state, the text <c>\n\n参考资料 [&lt;key&gt;]：\n&lt;value&gt;</c> follows (keys without a value are left out).
    /// The run shares <c>context.State</c> with the caller. <c>Completed</c> gives a successful outcome and (with an
    /// <c>OutputKey</c>) stores the answer, with <c>Escalate = true</c> when the run was ended by <c>exit_loop</c> (so an enclosing
    /// loop stops successfully); <c>Escalated</c> gives <c>Success = false</c>, <c>Escalate = true</c>; every other
    /// status gives <c>Success = false</c> with the error <c>&lt;status&gt;: &lt;stop reason&gt;</c>. The usage is the run's usage.
    /// </summary>
    public async Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var request = new RunRequest
        {
            Task = BuildTask(context),
            AllowedTools = _options.AllowedTools,
            SystemPromptOverride = _options.RolePrompt,
            ModelTier = _options.ModelTier,
            State = context.State,
            UserId = _options.UserId
        };

        var result = await _runtime.RunAsync(request, cancellationToken);
        return ToOutcome(result, context.State);
    }

    private string BuildTask(AgentContext context)
    {
        var task = new StringBuilder(context.Input);
        foreach (var key in _options.InputKeys)
        {
            var value = context.State.Get(key);
            if (!string.IsNullOrEmpty(value))
            {
                task.Append("\n\n参考资料 [").Append(key).Append("]：\n").Append(value);
            }
        }

        return task.ToString();
    }

    private AgentOutcome ToOutcome(RunResult result, SharedState state)
    {
        switch (result.Status)
        {
            case RunStatus.Completed:
                if (_options.OutputKey != null)
                {
                    state.Set(_options.OutputKey, result.FinalAnswer);
                }

                // The model called exit_loop: the work is done and the enclosing loop should stop.
                var endsTheLoop = result.StopReason == ExitLoopTool.StopReason;
                return new AgentOutcome(true, result.FinalAnswer) { Usage = result.Usage, Escalate = endsTheLoop };

            case RunStatus.Escalated:
                return new AgentOutcome(false, result.FinalAnswer)
                {
                    Escalate = true,
                    Error = $"{result.Status}: {result.StopReason}",
                    Usage = result.Usage
                };

            default:
                return new AgentOutcome(false, result.FinalAnswer)
                {
                    Error = $"{result.Status}: {result.StopReason}",
                    Usage = result.Usage
                };
        }
    }
}
