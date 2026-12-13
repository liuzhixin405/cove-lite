using AgentDemo.Core.Agents;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Runtime;

/// <summary>How a run ended.</summary>
public enum RunStatus
{
    /// <summary>The model gave a final answer.</summary>
    Completed,

    /// <summary>The run could not continue (model error, too many unparsable replies, too many turns, a failed tool in rollback mode).</summary>
    Failed,

    /// <summary>A budget limit was hit; the result holds what was done so far.</summary>
    BudgetExceeded,

    /// <summary>The agent handed the task to a human.</summary>
    Escalated,

    /// <summary>The caller cancelled the run.</summary>
    Cancelled,

    /// <summary>The watchdog saw a loop or a stall.</summary>
    StoppedByWatchdog,

    /// <summary>A guardrail refused the task.</summary>
    Blocked
}

/// <summary>What to run.</summary>
public sealed record RunRequest
{
    /// <summary>The task in the user's words.</summary>
    public required string Task { get; init; }

    /// <summary>Session the run belongs to.</summary>
    public string SessionId { get; init; } = "default";

    /// <summary>User the run belongs to.</summary>
    public string UserId { get; init; } = "local";

    /// <summary>Names of the tools the run may use (least privilege); <c>null</c> means all registered tools.</summary>
    public IReadOnlyList<string>? AllowedTools { get; init; }

    /// <summary>Replaces the default role text of the system prompt (used by sub-agents).</summary>
    public string? SystemPromptOverride { get; init; }

    /// <summary>Earlier messages of the conversation, placed between the system prompt and the task.</summary>
    public IReadOnlyList<ChatMessage> PriorMessages { get; init; } = [];

    /// <summary>
    /// Model for this run: a tier (<c>strong</c> or <c>fast</c>, chosen by routing) or a profile name (chosen by the model
    /// selector of the command line); <see cref="AgentRuntimeDependencies.ModelForTier"/> resolves it. <c>null</c> uses the default model.
    /// </summary>
    public string? ModelTier { get; init; }

    /// <summary>
    /// The run id of what started this run: the routing decision of <c>RoutedAgent</c>, or the plan of <c>PlanRunner</c> for each
    /// step. Written into the <c>run_start</c> event as <c>parent_run_id</c>, so the trace of one task can be followed across runs.
    /// <c>null</c> for a run that nothing else started.
    /// </summary>
    public string? ParentRunId { get; init; }

    /// <summary>
    /// <c>true</c> when the caller already put this very task through the input guard (<see cref="RoutedAgent"/> before it routes):
    /// the run then does not ask the guard a second time, which would double the cost of an LLM policy check. A plan still
    /// checks its steps, whose text the planner wrote.
    /// </summary>
    public bool InputAlreadyChecked { get; init; }

    /// <summary>
    /// A budget the run shares with its caller instead of getting a fresh one from <see cref="AgentRuntimeDependencies.CreateBudget"/>:
    /// <c>PlanRunner</c> gives every step the budget of the plan and <c>RoutedAgent</c> the one that also counts the routing call, so
    /// one task has one limit in total. <c>null</c> gives the run its own budget.
    /// </summary>
    public IRunBudget? Budget { get; init; }

    /// <summary>
    /// State shared with the calling agent: the tools of the run see it as <see cref="ToolContext.State"/>.
    /// <c>null</c> gives the run its own empty state.
    /// </summary>
    public SharedState? State { get; init; }

    /// <summary>
    /// Sections added to the system prompt: project instructions, memories, experiences, extra process steps. <c>null</c> lets the runtime ask
    /// <see cref="AgentRuntimeDependencies.ExtrasProvider"/> (when there is one).
    /// </summary>
    public PromptExtras? PromptExtras { get; init; }
}

/// <summary>What is added to the system prompt besides the role, tools, constraints and process (0001 section 4: project instructions, memories, experiences).</summary>
public sealed record PromptExtras
{
    /// <summary>Text of the project instruction file; <c>null</c> when there is none.</summary>
    public string? ProjectInstructions { get; init; }

    /// <summary>Long-term memories recalled for the task, one text each.</summary>
    public IReadOnlyList<string> Memories { get; init; } = [];

    /// <summary>Texts of similar earlier runs.</summary>
    public IReadOnlyList<string> Experiences { get; init; } = [];

    /// <summary>Steps added to the end of the process section (for example the step-by-step guidance of chain-of-thought).</summary>
    public IReadOnlyList<string> ExtraProcessSteps { get; init; } = [];
}

/// <summary>One tool call of a run, for the trajectory.</summary>
/// <param name="Name">Tool name.</param>
/// <param name="ArgumentsJson">Arguments as the model wrote them.</param>
/// <param name="Success">Whether the tool succeeded.</param>
/// <param name="ObservationPreview">The first characters of the observation sent back to the model.</param>
/// <param name="Duration">How long the call took (zero when it was rejected before running).</param>
public sealed record ToolCallRecord(string Name, string ArgumentsJson, bool Success, string ObservationPreview, TimeSpan Duration);

/// <summary>What a run produced.</summary>
public sealed record RunResult
{
    /// <summary>The id of the run, as written in its trace events.</summary>
    public string RunId { get; init; } = "";

    /// <summary>How the run ended.</summary>
    public required RunStatus Status { get; init; }

    /// <summary>The final answer (empty when the run did not complete).</summary>
    public string FinalAnswer { get; init; } = "";

    /// <summary>Short machine-readable reason when the run did not complete, for example <c>repeated_call</c>.</summary>
    public string? StopReason { get; init; }

    /// <summary>All tool calls in the order they were made.</summary>
    public IReadOnlyList<ToolCallRecord> Trajectory { get; init; } = [];

    /// <summary>Tokens used by all model calls.</summary>
    public TokenUsage Usage { get; init; } = TokenUsage.Zero;

    /// <summary>Number of model turns.</summary>
    public int Turns { get; init; }

    /// <summary>The whole conversation including the system prompt.</summary>
    public IReadOnlyList<ChatMessage> Messages { get; init; } = [];

    /// <summary>Files that were restored or deleted because the run failed and rollback is on.</summary>
    public IReadOnlyList<string> RolledBackFiles { get; init; } = [];

    /// <summary>
    /// Whether the input guard refused the task of this run itself (then <see cref="Status"/> is <see cref="RunStatus.Blocked"/>).
    /// <c>false</c> for a plan that stopped as Blocked because the guard refused one of its steps: the user's task was allowed.
    /// </summary>
    public bool TaskRefused { get; init; }
}

/// <summary>Extension points around model and tool calls (guardrails, redaction, personalisation).</summary>
public interface IAgentHooks
{
    /// <summary>Called before every model call; may return a changed request.</summary>
    Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken);

    /// <summary>Called after every model call.</summary>
    Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken);

    /// <summary>Called before a tool runs; a non-null result is used instead of running the tool.</summary>
    Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken);

    /// <summary>Called with every tool result before the model sees it; may return a changed result.</summary>
    Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken);
}

/// <summary>Hooks that do nothing.</summary>
public sealed class NoopHooks : IAgentHooks
{
    /// <summary>The shared instance.</summary>
    public static NoopHooks Instance { get; } = new();

    /// <inheritdoc />
    public Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(request);

    /// <inheritdoc />
    public Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <inheritdoc />
    public Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult<ToolResult?>(null);

    /// <inheritdoc />
    public Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken) =>
        Task.FromResult(result);
}

/// <summary>Result of a budget check.</summary>
/// <param name="Exceeded">Whether a limit was reached.</param>
/// <param name="Reason">Which limit, for example <c>max_tokens</c>; <c>null</c> when nothing was exceeded.</param>
public sealed record BudgetStatus(bool Exceeded, string? Reason);

/// <summary>Counts what one run uses and says when it must stop.</summary>
public interface IRunBudget
{
    /// <summary>Records the tokens of one model call.</summary>
    void RecordModelCall(TokenUsage usage);

    /// <summary>Records one tool call.</summary>
    void RecordToolCall();

    /// <summary>Whether a limit has been reached.</summary>
    BudgetStatus Check();
}

/// <summary>A budget without limits.</summary>
public sealed class UnlimitedBudget : IRunBudget
{
    /// <inheritdoc />
    public void RecordModelCall(TokenUsage usage)
    {
    }

    /// <inheritdoc />
    public void RecordToolCall()
    {
    }

    /// <inheritdoc />
    public BudgetStatus Check() => new(false, null);
}
