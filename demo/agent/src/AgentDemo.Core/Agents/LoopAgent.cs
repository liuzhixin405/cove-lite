namespace AgentDemo.Core.Agents;

using System.Globalization;
using AgentDemo.Core.Llm;

/// <summary>
/// Runs its body agents again and again until one escalates or the iteration limit is reached (chapter 7, loop;
/// ADK LoopAgent). Typical body: a worker followed by a checker that escalates when the work is good enough.
/// </summary>
public sealed class LoopAgent : IAgent
{
    /// <summary>The state key that holds the number of the current iteration, starting at 1.</summary>
    public const string IterationStateKey = "loop:iteration";

    private readonly string _name;
    private readonly string _description;
    private readonly IAgent[] _body;
    private readonly int _maxIterations;

    /// <summary>Creates the agent; no body agents throws <see cref="ArgumentException"/>, fewer than 1 iteration <see cref="ArgumentOutOfRangeException"/>.</summary>
    /// <param name="name">Unique name (not blank).</param>
    /// <param name="description">What the agent does (not blank).</param>
    /// <param name="body">The agents run in order in every iteration.</param>
    /// <param name="maxIterations">Largest number of iterations.</param>
    public LoopAgent(string name, string description, IReadOnlyList<IAgent> body, int maxIterations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(body);
        if (body.Count == 0)
        {
            throw new ArgumentException("At least one body agent is required.", nameof(body));
        }
        if (maxIterations < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxIterations), "Must be at least 1.");
        }
        _name = name;
        _description = description;
        _body = body.ToArray();
        _maxIterations = maxIterations;
    }

    /// <inheritdoc />
    public string Name => _name;

    /// <inheritdoc />
    public string Description => _description;

    /// <summary>
    /// Runs iterations 1 to <c>maxIterations</c>. Before each, <see cref="IterationStateKey"/> in the shared state is set to the
    /// iteration number. Every body agent gets <c>context.WithInput(...)</c> with the input of this agent in the first
    /// iteration and the output of the last agent of the previous iteration afterwards; inside an iteration each agent gets
    /// the output of the one before. When an agent returns <see cref="AgentOutcome.Escalate"/>, the rest of the iteration is
    /// skipped and the loop ends successfully (the escalation is not passed on). A failing agent ends the loop with
    /// <c>Success = false</c>, <c>Error = "&lt;name&gt; 失败：&lt;error&gt;"</c>. When the limit is reached the outcome is a
    /// success whose output is the output of the last agent that ran. Tokens of all agents are added up.
    /// </summary>
    public async Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var input = context.Input;
        var usage = TokenUsage.Zero;
        var lastOutput = "";

        for (var iteration = 1; iteration <= _maxIterations; iteration++)
        {
            context.State.Set(IterationStateKey, iteration.ToString(CultureInfo.InvariantCulture));
            var result = await RunIterationAsync(context, input, usage, lastOutput, cancellationToken);
            usage = result.Usage;
            lastOutput = result.LastOutput;
            if (result.Final != null)
            {
                return result.Final;
            }
            input = lastOutput;
        }

        return new AgentOutcome(true, lastOutput) { Usage = usage };
    }

    private async Task<IterationResult> RunIterationAsync(
        AgentContext context, string input, TokenUsage usage, string lastOutput, CancellationToken cancellationToken)
    {
        foreach (var agent in _body)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = await agent.RunAsync(context.WithInput(input), cancellationToken);
            usage = Add(usage, outcome.Usage);

            if (!outcome.Success)
            {
                return new IterationResult(
                    new AgentOutcome(false, "") { Error = $"{agent.Name} 失败：{outcome.Error ?? outcome.Output}", Usage = usage },
                    lastOutput, usage);
            }

            lastOutput = outcome.Output;
            input = outcome.Output;

            if (outcome.Escalate)
            {
                return new IterationResult(new AgentOutcome(true, lastOutput) { Usage = usage }, lastOutput, usage);
            }
        }

        return new IterationResult(null, lastOutput, usage);
    }

    private static TokenUsage Add(TokenUsage left, TokenUsage right) =>
        new(left.PromptTokens + right.PromptTokens, left.CompletionTokens + right.CompletionTokens);

    private sealed record IterationResult(AgentOutcome? Final, string LastOutput, TokenUsage Usage);
}
