using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Resources;

/// <summary>What a run has used so far.</summary>
/// <param name="TotalTokens">Prompt and completion tokens of all model calls.</param>
/// <param name="ToolCalls">Number of tool calls.</param>
/// <param name="Elapsed">Time since the tracker was created.</param>
/// <param name="CostUnits">Sum of tokens ÷ 1000 × the cost per 1000 tokens of the profile each call used.</param>
public sealed record BudgetSnapshot(int TotalTokens, int ToolCalls, TimeSpan Elapsed, decimal CostUnits);

/// <summary>Counts tokens, tool calls, time and cost of a run and says when a limit is reached (chapter 16, resource budgets).</summary>
public sealed class BudgetTracker : IRunBudget
{
    /// <summary>Reason when the token limit is reached.</summary>
    public const string TokensReason = "tokens";

    /// <summary>Reason when the tool call limit is reached.</summary>
    public const string ToolCallsReason = "tool_calls";

    /// <summary>Reason when the time limit is reached.</summary>
    public const string WallClockReason = "wall_clock";

    /// <summary>Reason when the cost limit is reached.</summary>
    public const string CostReason = "cost";

    /// <summary>Creates the tracker; the clock starts now.</summary>
    /// <param name="options">The limits; a limit of 0 means no limit.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="costPer1kTokensByProfile">Cost units per 1000 tokens by profile name.</param>
    public BudgetTracker(BudgetOptions options, TimeProvider timeProvider, IReadOnlyDictionary<string, decimal> costPer1kTokensByProfile)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(costPer1kTokensByProfile);
        _options = options;
        _timeProvider = timeProvider;
        _startedAt = timeProvider.GetUtcNow();
        _prices = new Dictionary<string, decimal>(costPer1kTokensByProfile);
    }

    /// <summary>Records the tokens of one call; no profile is known, so no cost is added.</summary>
    public void RecordModelCall(TokenUsage usage)
    {
        lock (_gate)
        {
            _totalTokens += usage.PromptTokens + usage.CompletionTokens;
        }
    }

    /// <summary>
    /// Records the tokens of one call and adds their cost: <c>(prompt + completion) ÷ 1000 × costPer1k[profileName]</c>;
    /// a profile that is not in the dictionary costs nothing.
    /// </summary>
    public void RecordModelCall(TokenUsage usage, string profileName)
    {
        lock (_gate)
        {
            long tokens = usage.PromptTokens + usage.CompletionTokens;
            _totalTokens += tokens;
            if (_prices.TryGetValue(profileName, out decimal price))
            {
                _costUnits += tokens / 1000m * price;
            }
        }
    }

    /// <summary>Records one tool call.</summary>
    public void RecordToolCall()
    {
        lock (_gate)
        {
            _toolCalls++;
        }
    }

    /// <summary>
    /// Reports the first limit that is reached, checked in the order tokens, tool calls, wall clock, cost. A limit is reached
    /// when the value is at least the limit (<c>MaxTotalTokens</c>, <c>MaxToolCalls</c>, <c>MaxWallClockSeconds</c>,
    /// <c>MaxCostUnits</c>); a limit of 0 (or below) is never reached. The reason is one of the four <c>...Reason</c> constants.
    /// </summary>
    public BudgetStatus Check()
    {
        lock (_gate)
        {
            if (IsReached(_totalTokens, _options.MaxTotalTokens))
            {
                return new BudgetStatus(true, TokensReason);
            }

            if (IsReached(_toolCalls, _options.MaxToolCalls))
            {
                return new BudgetStatus(true, ToolCallsReason);
            }

            TimeSpan elapsed = _timeProvider.GetUtcNow() - _startedAt;
            if (_options.MaxWallClockSeconds > 0 && elapsed >= TimeSpan.FromSeconds(_options.MaxWallClockSeconds))
            {
                return new BudgetStatus(true, WallClockReason);
            }

            if (_options.MaxCostUnits > 0 && _costUnits >= _options.MaxCostUnits)
            {
                return new BudgetStatus(true, CostReason);
            }

            return new BudgetStatus(false, null);
        }
    }

    /// <summary>The usage so far.</summary>
    public BudgetSnapshot Snapshot()
    {
        lock (_gate)
        {
            TimeSpan elapsed = _timeProvider.GetUtcNow() - _startedAt;
            return new BudgetSnapshot(
                (int)Math.Min(_totalTokens, int.MaxValue),
                _toolCalls,
                elapsed,
                _costUnits);
        }
    }

    private readonly BudgetOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly DateTimeOffset _startedAt;
    private readonly Dictionary<string, decimal> _prices;
    private readonly object _gate = new();
    private long _totalTokens;
    private int _toolCalls;
    private decimal _costUnits;

    private static bool IsReached(long used, int limit)
    {
        return limit > 0 && used >= limit;
    }
}
