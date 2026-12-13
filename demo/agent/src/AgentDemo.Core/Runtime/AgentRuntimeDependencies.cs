using AgentDemo.Core.Configuration;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Runtime;

/// <summary>Everything an <see cref="AgentRuntime"/> needs from the outside.</summary>
public sealed class AgentRuntimeDependencies
{
    /// <summary>The model that answers.</summary>
    public required IChatModel Model { get; init; }

    /// <summary>
    /// Gives the model of a tier (<c>strong</c>, <c>fast</c>) or of a profile name (the command line accepts both); <c>null</c> when
    /// there is only <see cref="Model"/>.
    /// </summary>
    public Func<string, IChatModel>? ModelForTier { get; init; }

    /// <summary>All tools the agent may use.</summary>
    public required AgentToolRegistry Tools { get; init; }

    /// <summary>Configuration.</summary>
    public required AgentDemoOptions Options { get; init; }

    /// <summary>The workspace directory; tools may only touch files inside it.</summary>
    public required string WorkspaceRoot { get; init; }

    /// <summary>The person who approves risky calls and answers questions.</summary>
    public required IUserInteraction User { get; init; }

    /// <summary>Where trace events go.</summary>
    public ITraceSink Trace { get; init; } = NullTraceSink.Instance;

    /// <summary>Extension points around model and tool calls.</summary>
    public IAgentHooks Hooks { get; init; } = NoopHooks.Instance;

    /// <summary>Checks the task before the model sees it; <c>null</c> checks nothing.</summary>
    public IInputGuard? InputGuard { get; init; }

    /// <summary>Cleans the final answer; <c>null</c> returns the answer as the model wrote it.</summary>
    public OutputGuard? OutputGuard { get; init; }

    /// <summary>Also receives the approval, guard and escalation events of every run; <c>null</c> writes no audit log.</summary>
    public AuditLog? Audit { get; init; }

    /// <summary>Makes the <see cref="PromptExtras"/> of a run whose request has none; <c>null</c> adds nothing.</summary>
    public PromptExtrasProvider? ExtrasProvider { get; init; }

    /// <summary>
    /// Creates the budget of a run that was not given one (<see cref="RunRequest.Budget"/>). A budget is shared only on purpose: the
    /// steps of a plan and the run a router starts use the budget of their task; unrelated runs each create their own.
    /// </summary>
    public Func<IRunBudget> CreateBudget { get; init; } = () => new UnlimitedBudget();

    /// <summary>Turn every approval question into "allow" (rules that deny still apply).</summary>
    public bool AutoApprove { get; init; }

    /// <summary>Clock for timestamps and durations.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Waits between retries; tests pass a function that does not really wait.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>Source of the retry jitter.</summary>
    public Random Random { get; init; } = Random.Shared;

    /// <summary>Name written to trace events.</summary>
    public string AgentName { get; init; } = "agent";

    /// <summary>The role and goal at the top of the system prompt.</summary>
    public string RoleAndGoal { get; init; } =
        "你是一个在工作区内工作的编码助手。你通过工具读取、搜索和修改文件，完成用户交给你的任务，并给出清楚的最终答案。";

    /// <summary>The model for <paramref name="tier"/>, or <see cref="Model"/> when no tier is asked for or known.</summary>
    public IChatModel ResolveModel(string? tier)
    {
        if (tier == null || ModelForTier == null)
        {
            return Model;
        }

        return ModelForTier(tier);
    }
}
