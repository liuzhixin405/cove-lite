using System.Text.Json.Nodes;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Safety;

namespace AgentDemo.Core.Runtime;

/// <summary>
/// The input guard check (chapter 18) with its trace event, shared by every way in which a task reaches a model first: the runtime,
/// the planner of <see cref="PlanRunner"/> and the router of <see cref="RoutedAgent"/>.
/// </summary>
public static class InputGuardStep
{
    /// <summary>
    /// Asks the input guard of <paramref name="dependencies"/> about <paramref name="task"/> and writes the decision as a
    /// <c>guard_decision</c> event (<c>event = input_guard</c>, <c>allowed</c>, <c>reason</c>, <c>policies</c>,
    /// <c>needs_human_review</c>) through <paramref name="tracer"/>; <c>null</c> when there is no input guard.
    /// </summary>
    public static async Task<GuardVerdict?> CheckAsync(
        AgentRuntimeDependencies dependencies, RunTracer tracer, string task, CancellationToken cancellationToken)
    {
        if (dependencies.InputGuard == null)
        {
            return null;
        }

        var verdict = await dependencies.InputGuard.CheckAsync(task, cancellationToken);
        tracer.Write(TraceKinds.GuardDecision, new JsonObject
        {
            ["event"] = "input_guard",
            ["allowed"] = verdict.Allowed,
            ["reason"] = verdict.Reason,
            ["policies"] = new JsonArray(verdict.TriggeredPolicies.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
            ["needs_human_review"] = verdict.NeedsHumanReview
        });
        return verdict;
    }
}
