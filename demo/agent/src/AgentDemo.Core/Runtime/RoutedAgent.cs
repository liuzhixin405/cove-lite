using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Routing;

namespace AgentDemo.Core.Runtime;

/// <summary>
/// The front door of the agent (chapter 2, routing): picks a route for the task, then runs it the way the route says
/// — one ReAct run with the route's tools and model tier, a plan, or a question back to the user.
/// </summary>
public sealed class RoutedAgent
{
    /// <summary>Agent name in the trace events.</summary>
    public const string TraceAgentName = "router";

    /// <summary>The answer when a task is too vague to start.</summary>
    public const string ClarifyAnswer = "这个请求还不够具体，我没有开始。请说明你想让我读取、修改还是规划什么，涉及哪些文件。";

    private readonly AgentRuntimeDependencies _dependencies;
    private readonly IRouter _router;
    private readonly AgentRuntime _runtime;
    private readonly PlanRunner _planRunner;

    /// <summary>Creates the agent.</summary>
    /// <param name="dependencies">Configuration (routes and their targets), trace and clock.</param>
    /// <param name="router">Chooses the route of a task.</param>
    /// <param name="runtime">Runs the tasks of the <see cref="RouteMode.Run"/> routes.</param>
    /// <param name="planRunner">Runs the tasks of the <see cref="RouteMode.Plan"/> routes.</param>
    public RoutedAgent(AgentRuntimeDependencies dependencies, IRouter router, AgentRuntime runtime, PlanRunner planRunner)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(planRunner);
        _dependencies = dependencies;
        _router = router;
        _runtime = runtime;
        _planRunner = planRunner;
    }

    /// <summary>
    /// Routes and runs the task. Writes one <see cref="TraceKinds.Route"/> event first. A route without an entry in
    /// <c>Routing.Targets</c> gives <see cref="RunStatus.Failed"/> with the reason <c>unknown_route: &lt;name&gt;</c>.
    /// </summary>
    public async Task<RunResult> RunAsync(RunRequest request, CancellationToken cancellationToken)
    {
        var routing = _dependencies.Options.Routing;

        // One id for the routing step: its guard decision, its route event and the parent_run_id of the run it starts.
        var routeRunId = Guid.NewGuid().ToString("N")[..12];

        // The router (an LLM router, for example) is the first model to see the task: the input guard comes before it, and the
        // run that the route starts does not check the same task again.
        var screeningTracer = new RunTracer(_dependencies.Trace, _dependencies.Time, routeRunId, TraceAgentName);
        GuardVerdict? inputVerdict;
        try
        {
            inputVerdict = request.InputAlreadyChecked
                ? null
                : await InputGuardStep.CheckAsync(_dependencies, screeningTracer, request.Task, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new RunResult { RunId = routeRunId, Status = RunStatus.Cancelled, StopReason = "cancelled" };
        }

        if (inputVerdict is { Allowed: false })
        {
            return new RunResult { RunId = routeRunId, Status = RunStatus.Blocked, StopReason = inputVerdict.Reason, TaskRefused = true };
        }

        RouteDecision decision;
        try
        {
            decision = await _router.RouteAsync(request.Task, cancellationToken)
                ?? new RouteDecision(routing.FallbackRoute, RouteSources.Fallback, "没有路由器给出结果");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new RunResult { RunId = routeRunId, Status = RunStatus.Cancelled, StopReason = "cancelled" };
        }

        var targets = routing.ResolveTargets();
        targets.TryGetValue(decision.Route, out var target);
        // The route event and the run it starts share this id: the started run has it as its parent_run_id. The routing call counts
        // against the budget of the task, which the started run then uses.
        var budget = request.Budget ?? _dependencies.CreateBudget();
        budget.RecordModelCall(decision.Usage);
        WriteRouteTrace(decision, target, routeRunId);

        if (target == null)
        {
            return new RunResult
            {
                RunId = routeRunId,
                Status = RunStatus.Failed,
                StopReason = $"unknown_route: {decision.Route}",
                Usage = decision.Usage
            };
        }

        var unknownTools = FindUnknownTools(target);
        if (unknownTools.Count > 0)
        {
            return new RunResult
            {
                RunId = routeRunId,
                Status = RunStatus.Failed,
                StopReason = $"invalid_route_config: route {decision.Route} lists tools that are not registered: {string.Join(", ", unknownTools)}",
                Usage = decision.Usage
            };
        }

        var routedRequest = ApplyTarget(request, target, routeRunId, budget);
        var result = target.Mode switch
        {
            RouteMode.Plan => await _planRunner.RunAsync(routedRequest, cancellationToken),
            RouteMode.Clarify => new RunResult
            {
                RunId = routeRunId,
                Status = RunStatus.Escalated,
                FinalAnswer = ClarifyAnswer,
                StopReason = "clarify"
            },
            _ => await _runtime.RunAsync(routedRequest, cancellationToken)
        };

        // The tokens of the task include the routing call.
        return result with { Usage = result.Usage.Add(decision.Usage) };
    }

    /// <summary>Names in the route's tool list that the tool registry does not have (a typo in appsettings.json).</summary>
    private List<string> FindUnknownTools(RouteTargetOptions target)
    {
        if (target.Tools == null)
        {
            return [];
        }

        return target.Tools.Where(name => !_dependencies.Tools.TryGet(name, out _)).ToList();
    }

    /// <summary>
    /// Limits the request to the route's tools (never more than the caller allowed), sets its model tier, makes the routing
    /// decision its parent in the trace and gives it the budget that already counts the routing call.
    /// </summary>
    private static RunRequest ApplyTarget(RunRequest request, RouteTargetOptions target, string routeRunId, IRunBudget budget)
    {
        return request with
        {
            AllowedTools = IntersectTools(request.AllowedTools, target.Tools),
            ModelTier = target.Tier ?? request.ModelTier,
            ParentRunId = routeRunId,
            InputAlreadyChecked = true,
            Budget = budget
        };
    }

    /// <summary>The tools allowed by both lists; <c>null</c> means "all tools" and does not limit.</summary>
    private static IReadOnlyList<string>? IntersectTools(IReadOnlyList<string>? requested, IReadOnlyList<string>? routed)
    {
        if (requested == null)
        {
            return routed;
        }

        if (routed == null)
        {
            return requested;
        }

        return requested.Where(routed.Contains).ToArray();
    }

    private void WriteRouteTrace(RouteDecision decision, RouteTargetOptions? target, string routeRunId)
    {
        var tracer = new RunTracer(_dependencies.Trace, _dependencies.Time, routeRunId, TraceAgentName);
        tracer.Write(TraceKinds.Route, new JsonObject
        {
            ["route"] = decision.Route,
            ["source"] = decision.Source,
            ["reason"] = decision.Reason,
            ["mode"] = target?.Mode.ToString(),
            ["tier"] = target?.Tier,
            ["tools"] = target?.Tools == null ? null : new JsonArray(target.Tools.Select(name => (JsonNode?)name).ToArray())
        });
    }
}
