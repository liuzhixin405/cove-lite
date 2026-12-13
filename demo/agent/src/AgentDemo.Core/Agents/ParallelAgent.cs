using System.Text;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Workflows;

namespace AgentDemo.Core.Agents;

/// <summary>
/// Runs several agents on the same input at the same time (chapter 3, parallelisation; ADK ParallelAgent) and, if there is a
/// merger agent, lets it combine the results. Each branch's output is written to the shared state under the branch's name.
/// </summary>
public sealed class ParallelAgent : IAgent
{
    /// <summary>The sentence at the end of the merger's input; it keeps the merger from adding knowledge of its own.</summary>
    public const string MergerRule = "只能使用上面提供的结果，不要引入外部知识。";

    /// <summary>What the merger input shows for a failed branch is "（失败：&lt;error&gt;）".</summary>
    public const string FailedPrefix = "（失败：";

    private readonly IReadOnlyList<IAgent> _branches;
    private readonly int _maxConcurrency;
    private readonly IAgent? _merger;
    private readonly TimeSpan? _branchTimeout;

    /// <summary>Creates the agent.</summary>
    /// <param name="name">Unique name (not blank).</param>
    /// <param name="description">What the agent does (not blank).</param>
    /// <param name="branches">The agents to run at the same time (at least one, names unique).</param>
    /// <param name="maxConcurrency">Largest number of branches running at once.</param>
    /// <param name="merger">Combines the branch results; <c>null</c> to return them as lines.</param>
    /// <param name="branchTimeout">Time limit of each branch; <c>null</c> for none.</param>
    public ParallelAgent(
        string name,
        string description,
        IReadOnlyList<IAgent> branches,
        int maxConcurrency,
        IAgent? merger = null,
        TimeSpan? branchTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(branches);
        if (branches.Count == 0)
        {
            throw new ArgumentException("至少需要一个分支", nameof(branches));
        }

        if (branches.Select(branch => branch.Name).Distinct(StringComparer.Ordinal).Count() != branches.Count)
        {
            throw new ArgumentException("分支名字不能重复", nameof(branches));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        Name = name;
        Description = description;
        _branches = branches.ToArray();
        _maxConcurrency = maxConcurrency;
        _merger = merger;
        _branchTimeout = branchTimeout;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public string Description { get; }

    /// <summary>
    /// Runs the branches (each with <c>context.WithInput(context.Input)</c>) and writes every successful branch's output to the
    /// state under its name. A failed branch does not stop the others. With no merger the output is one line
    /// <c>[name] output</c> per branch in the order given (a failed branch shows <c>（失败：error）</c>); with a merger the output is
    /// the merger's, and the merger's input is the original input, the lines of the branches and <see cref="MergerRule"/>.
    /// When every branch fails the outcome is a failure (<c>所有分支都失败</c>). Tokens of all agents are added up.
    /// </summary>
    public async Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var outcomes = new Dictionary<string, AgentOutcome>(StringComparer.Ordinal);
        var work = _branches.Select(branch => (branch.Name, (Func<CancellationToken, Task<string>>)(async token =>
        {
            var outcome = await branch.RunAsync(context.WithInput(context.Input), token);
            lock (outcomes)
            {
                outcomes[branch.Name] = outcome;
            }

            if (!outcome.Success)
            {
                // ParallelRunner turns an exception into a failed branch result carrying this message.
                throw new InvalidOperationException(outcome.Error ?? outcome.Output);
            }

            return outcome.Output;
        }))).ToList();

        var results = await ParallelRunner.RunAsync(work, _maxConcurrency, _branchTimeout, cancellationToken);
        foreach (var result in results.Where(result => result.Success))
        {
            context.State.Set(result.Key, result.Output);
        }

        var usage = SumUsage(outcomes.Values);
        if (results.All(result => !result.Success))
        {
            return new AgentOutcome(false, "") { Error = "所有分支都失败", Usage = usage };
        }

        var lines = string.Join("\n", results.Select(DescribeBranch));
        if (_merger == null)
        {
            return new AgentOutcome(true, lines) { Usage = usage };
        }

        var mergerInput = new StringBuilder()
            .Append(context.Input).Append("\n\n以下是各分支的结果：\n").Append(lines).Append('\n').Append(MergerRule)
            .ToString();
        var merged = await _merger.RunAsync(context.WithInput(mergerInput), cancellationToken);
        return merged with { Usage = Add(usage, merged.Usage) };
    }

    private static string DescribeBranch(BranchResult result) =>
        result.Success ? $"[{result.Key}] {result.Output}" : $"[{result.Key}] {FailedPrefix}{result.Error}）";

    private static TokenUsage SumUsage(IEnumerable<AgentOutcome> outcomes) =>
        outcomes.Aggregate(TokenUsage.Zero, (sum, outcome) => Add(sum, outcome.Usage));

    private static TokenUsage Add(TokenUsage left, TokenUsage right) =>
        new(left.PromptTokens + right.PromptTokens, left.CompletionTokens + right.CompletionTokens);
}
