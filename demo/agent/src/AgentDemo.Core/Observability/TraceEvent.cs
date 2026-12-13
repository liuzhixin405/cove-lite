using System.Text.Json.Nodes;

namespace AgentDemo.Core.Observability;

/// <summary>One structured event of a run.</summary>
/// <param name="Timestamp">When the event happened.</param>
/// <param name="RunId">Run the event belongs to.</param>
/// <param name="Agent">Name of the agent that produced it.</param>
/// <param name="Kind">One of <see cref="TraceKinds"/>.</param>
/// <param name="Data">Event details.</param>
public sealed record TraceEvent(DateTimeOffset Timestamp, string RunId, string Agent, string Kind, JsonObject Data);

/// <summary>
/// Event kinds. Finer distinctions go into <c>Data["event"]</c>, for example a <see cref="Plan"/> event
/// with <c>event = plan_fallback</c> or a <see cref="Retry"/> event with <c>event = model_fallback</c>.
/// </summary>
public static class TraceKinds
{
    /// <summary>A run started.</summary>
    public const string RunStart = "run_start";

    /// <summary>A run ended.</summary>
    public const string RunEnd = "run_end";

    /// <summary>A model call finished (latency, tokens).</summary>
    public const string ModelCall = "model_call";

    /// <summary>A tool call was requested.</summary>
    public const string ToolCall = "tool_call";

    /// <summary>A tool call finished.</summary>
    public const string ToolResult = "tool_result";

    /// <summary>A guardrail made a decision.</summary>
    public const string GuardDecision = "guard_decision";

    /// <summary>The user was asked for approval.</summary>
    public const string Approval = "approval";

    /// <summary>A plan was created, changed or fell back.</summary>
    public const string Plan = "plan";

    /// <summary>A routing decision was made.</summary>
    public const string Route = "route";

    /// <summary>A reflection or critique round happened.</summary>
    public const string Reflection = "reflection";

    /// <summary>Budget usage or a budget limit was reached.</summary>
    public const string Budget = "budget";

    /// <summary>A retry or a model fallback happened.</summary>
    public const string Retry = "retry";

    /// <summary>An error occurred.</summary>
    public const string Error = "error";

    /// <summary>Memory was read, written or failed to extract.</summary>
    public const string Memory = "memory";

    /// <summary>The run was handed over to a human.</summary>
    public const string Escalation = "escalation";
}
