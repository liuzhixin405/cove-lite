using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Planning;

/// <summary>
/// Asks the model for a plan and for a new plan after a step failed (chapter 6). The reply must be plan JSON
/// (see <see cref="PlanParser"/>); after one retry that still fails, a one-step plan is used instead.
/// </summary>
public sealed class LlmPlanner
{
    /// <summary>Name of the prompt template that creates a plan; variables <c>goal</c> and <c>constraints</c>.</summary>
    public const string PlannerTemplateName = "planner";

    /// <summary>
    /// Name of the prompt template that replans; variables <c>goal</c>, <c>constraints</c>, <c>plan</c> and <c>failure</c>.
    /// </summary>
    public const string ReplannerTemplateName = "replanner";

    /// <summary>Agent name in the trace events.</summary>
    public const string TraceAgentName = "planner";

    private readonly IChatModel _model;
    private readonly PromptLibrary _prompts;
    private readonly RunTracer _tracer;
    private readonly List<string> _constraints = [];

    /// <summary>Creates the planner for one run.</summary>
    /// <param name="model">Model that writes the plans.</param>
    /// <param name="prompts">Supplies the <c>planner</c> and <c>replanner</c> templates.</param>
    /// <param name="trace">Receives the <see cref="TraceKinds.Plan"/> events.</param>
    /// <param name="runId">Run id written into the trace events.</param>
    public LlmPlanner(IChatModel model, PromptLibrary prompts, ITraceSink trace, string runId)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(trace);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        _model = model;
        _prompts = prompts;
        _tracer = new RunTracer(trace, TimeProvider.System, runId, TraceAgentName);
    }

    /// <summary>
    /// Creates a plan for <paramref name="goal"/>. The constraints are remembered: <see cref="ReplanAsync"/> adds to them.
    /// </summary>
    public async Task<Plan> CreatePlanAsync(string goal, IReadOnlyList<string> constraints, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(constraints);
        _constraints.Clear();
        _constraints.AddRange(constraints);
        var template = _prompts.Get(PlannerTemplateName);
        var variables = new Dictionary<string, string> { ["goal"] = goal, ["constraints"] = FormatConstraints() };
        var messages = new List<ChatMessage> { new(ChatRole.User, template.Render(variables)) };
        var (parsedPlan, exceptionMessage) = await TryRequestPlanAsync(
            messages,
            node => ParsePlan(node, goal, completedStepIds: []),
            cancellationToken);
        if (parsedPlan is null)
        {
            var fallback = new Plan(goal, [new PlanStep { Id = "1", Description = goal }]);
            _tracer.Write(TraceKinds.Plan, new JsonObject { ["event"] = "plan_fallback", ["error"] = exceptionMessage });
            return fallback;
        }
        _tracer.Write(TraceKinds.Plan, new JsonObject { ["event"] = "plan_created", ["steps"] = parsedPlan.Steps.Count });
        return parsedPlan;
    }

    /// <summary>
    /// Replaces the unfinished steps of <paramref name="current"/> after step <paramref name="failedStepId"/> failed;
    /// the finished steps are kept, and <c>步骤 &lt;id&gt; 失败：&lt;原因&gt;</c> is added to the constraints.
    /// </summary>
    public async Task<Plan> ReplanAsync(Plan current, string failedStepId, string failureReason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(failedStepId);
        ArgumentNullException.ThrowIfNull(failureReason);
        var failureMessage = $"步骤 {failedStepId} 失败：{failureReason}";
        _constraints.Add(failureMessage);
        var completedStepIds = current.Steps.Where(step => step.Status == PlanStepStatus.Done).Select(step => step.Id).ToList();
        var template = _prompts.Get(ReplannerTemplateName);
        var variables = new Dictionary<string, string>
        {
            ["goal"] = current.Goal,
            ["constraints"] = FormatConstraints(),
            ["plan"] = current.Render(),
            ["failure"] = failureMessage
        };
        var messages = new List<ChatMessage> { new(ChatRole.User, template.Render(variables)) };
        var (parsedPlan, exceptionMessage) = await TryRequestPlanAsync(
            messages,
            node => ParsePlan(node, current.Goal, completedStepIds),
            cancellationToken);
        if (parsedPlan is null)
        {
            var fallbackId = GetUniqueFallbackId(current);
            var fallbackStep = new PlanStep { Id = fallbackId, Description = $"完成剩余工作：{current.Goal}" };
            var result = current.ReplaceRemaining([fallbackStep]);
            _tracer.Write(TraceKinds.Plan, new JsonObject { ["event"] = "plan_fallback", ["error"] = exceptionMessage });
            return result;
        }
        var replanned = current.ReplaceRemaining(parsedPlan.Steps);
        _tracer.Write(TraceKinds.Plan, new JsonObject { ["event"] = "replanned", ["failed_step"] = failedStepId, ["steps"] = replanned.Steps.Count });
        return replanned;
    }

    /// <summary>Reads one model reply as a plan: the plan, or the reason it cannot be used.</summary>
    private static (Plan? Plan, string? Error) ParsePlan(JsonNode node, string goal, IReadOnlyCollection<string> completedStepIds)
    {
        if (PlanParser.TryParse(node, goal, completedStepIds, out var plan, out var parseError))
        {
            return (plan, null);
        }

        return (null, parseError);
    }

    /// <summary>
    /// Asks the model for plan JSON, retrying once with the parse error.
    /// Returns the plan, or <c>null</c> with the message of the <see cref="StructuredOutputException"/> when both attempts failed.
    /// </summary>
    private async Task<(Plan? Plan, string? ExceptionMessage)> TryRequestPlanAsync(
        List<ChatMessage> messages,
        Func<JsonNode, (Plan? Plan, string? Error)> parse,
        CancellationToken cancellationToken)
    {
        Plan? parsedPlan = null;
        string? exceptionMessage = null;
        try
        {
            var runner = new StructuredOutputRunner(_model, maxAttempts: 2);
            await runner.RunAsync<JsonNode>(messages, node =>
            {
                var (plan, parseError) = parse(node);
                if (plan is not null)
                {
                    parsedPlan = plan;
                    return [];
                }

                return [parseError!];
            }, cancellationToken);
        }
        catch (StructuredOutputException exception)
        {
            exceptionMessage = exception.Message;
        }

        return (parsedPlan, exceptionMessage);
    }

    private string FormatConstraints()
    {
        return _constraints.Count == 0 ? "（无）" : string.Join("\n", _constraints.Select(constraint => $"- {constraint}"));
    }

    private static string GetUniqueFallbackId(Plan current)
    {
        var existingIds = current.Steps.Select(step => step.Id).ToHashSet();
        if (!existingIds.Contains("fallback"))
        {
            return "fallback";
        }
        for (int suffix = 2; ; suffix++)
        {
            var id = $"fallback-{suffix}";
            if (!existingIds.Contains(id))
            {
                return id;
            }
        }
    }
}
