using Microsoft.Extensions.Logging;
using AgentDemo.Core.Models;
using AgentDemo.Core.Parser;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Services;

namespace AgentDemo.Core.Engine;

/// <summary>
/// The core agent loop integrating all Agentic Design Patterns:
/// Planning, Routing, Tool Use, Reflection, Guardrails, Memory.
/// </summary>
public class AgentLoop
{
    private readonly ToolRegistry _registry;
    private readonly ILogger<AgentLoop>? _logger;
    private readonly Planner _planner;
    private readonly Router _router;
    private readonly Reflector _reflector;
    private readonly Guardrails _guardrails;
    private readonly AgentMemory _memory;
    private readonly ContextManager? _contextManager;
    private readonly ConversationHistory? _conversationHistory;
    private readonly int _maxSteps;
    private bool _compressionFailed;

    public AgentState State { get; private set; } = new();
    public AgentPlan? CurrentPlan { get; private set; }
    public string CurrentRoute { get; private set; } = string.Empty;
    public string CurrentMemoryContext { get; private set; } = string.Empty;
    public string CurrentPlanContext { get; private set; } = string.Empty;

    /// <summary>Callback for publishing agent events.</summary>
    public Action<AgentEvent>? OnEvent { get; set; }

    public AgentLoop(
        ToolRegistry? registry = null,
        ILogger<AgentLoop>? logger = null,
        Planner? planner = null,
        Router? router = null,
        Reflector? reflector = null,
        Guardrails? guardrails = null,
        AgentMemory? memory = null,
        ContextManager? contextManager = null,
        ConversationHistory? conversationHistory = null,
        int maxSteps = 50)
    {
        _registry = registry ?? ToolRegistry.CreateDefault();
        _logger = logger;
        _planner = planner ?? new Planner();
        _router = router ?? new Router();
        _reflector = reflector ?? new Reflector();
        _guardrails = guardrails ?? new Guardrails();
        _memory = memory ?? new AgentMemory();
        _contextManager = contextManager;
        _conversationHistory = conversationHistory;
        _maxSteps = maxSteps;
    }
    private void PublishEvent(string type, int step, Dictionary<string, object>? data = null)
    {
        OnEvent?.Invoke(new AgentEvent
        {
            Type = type,
            Step = step,
            Data = data ?? new Dictionary<string, object>(),
            Timestamp = DateTime.UtcNow
        });
    }

    /// <summary>
    /// Run the agent loop with Planning, Routing, Guardrails, Reflection, and Memory.
    /// </summary>
    public async Task<AgentState> RunAsync(
        Func<CancellationToken, Task<string>> actionProvider,
        string? taskDescription = null,
        CancellationToken ct = default)
    {
        State = new AgentState { IsRunning = true, StartTime = DateTime.UtcNow };

        // Planning pattern: create plan if task description provided
        if (!string.IsNullOrWhiteSpace(taskDescription))
        {
            CurrentPlan = _planner.CreatePlan(taskDescription);
            _logger?.LogInformation("Plan created with {Count} steps", CurrentPlan.Steps.Count);
        }

        // Routing pattern: classify the task
        var route = _router.Route(taskDescription ?? "");
        _logger?.LogInformation("Task routed to: {Route}", route);

        // Guardrails: check input (only if task description provided)
        if (!string.IsNullOrWhiteSpace(taskDescription))
        {
            var inputCheck = _guardrails.CheckInput(taskDescription);
            if (!inputCheck.Passed)
            {
                State.ErrorMessage = $"Input guardrail failed: {inputCheck.Reason}";
                State.IsRunning = false;
                _logger?.LogWarning("Input guardrail blocked: {Reason}", inputCheck.Reason);
                return State;
            }
        }

        try
        {
            while (State.IsRunning)
            {
                State.CurrentStep++;
                if (State.CurrentStep > _maxSteps)
                {
                    _logger?.LogWarning("Max steps ({MaxSteps}) reached, stopping agent loop.", _maxSteps);
                    State.IsRunning = false;
                    break;
                }
                PublishEvent(EventTypes.StepStart, State.CurrentStep);

                // Update plan progress
                if (CurrentPlan != null && !CurrentPlan.IsCompleted)
                    _planner.StartCurrentStep(CurrentPlan);

                _logger?.LogInformation("Step {Step}: requesting action", State.CurrentStep);

                // Memory pattern: retrieve relevant context for this step
                var memoryContext = _memory.BuildContextString(maxEntries: 10);
                var planContext = CurrentPlan != null && !CurrentPlan.IsCompleted
                    ? $"\nCurrent plan step: {CurrentPlan.CurrentStep?.Description ?? "N/A"}"
                    : "";
                var routeContext = $"\nTask route: {route}";

                // Expose context for CLI to use in prompts
                CurrentRoute = route;
                CurrentMemoryContext = memoryContext;
                CurrentPlanContext = planContext;

                // Context budget check: compress the conversation history when it
                // outgrows the model window. The summary replaces the history, so the
                // next step starts from the short version instead of compressing the
                // same transcript again.
                if (_contextManager != null && !_compressionFailed && _conversationHistory is { HasHistory: true })
                {
                    var conversationHistoryStr = _conversationHistory.BuildHistoryString();
                    var needsCompression = await _contextManager.NeedsHistoryCompressionAsync(
                        conversationHistoryStr, ct);

                    if (needsCompression)
                    {
                        var tokensBefore = _contextManager.EstimateTokens(conversationHistoryStr);

                        var summary = await _contextManager.CompressHistoryAsync(
                            taskDescription ?? "", conversationHistoryStr, _conversationHistory, _memory, ct: ct);

                        if (string.IsNullOrWhiteSpace(summary))
                        {
                            // Compression produced nothing; keep the history and stop
                            // asking the model once per step for a summary it will not give.
                            _compressionFailed = true;
                            _logger?.LogWarning("Context compression returned an empty summary, keeping the full history.");
                        }
                        else
                        {
                            _conversationHistory.ReplaceWithSummary(summary);
                            _memory.Store("context_summary", summary, "summary");

                            var tokensAfter = _contextManager.EstimateTokens(summary);

                            PublishEvent(EventTypes.ContextCompression, State.CurrentStep, new Dictionary<string, object>
                            {
                                ["tokensBefore"] = tokensBefore,
                                ["tokensAfter"] = tokensAfter,
                                ["summaryLength"] = summary.Length
                            });

                            _logger?.LogInformation("Context compressed: {Before} -> {After} tokens", tokensBefore, tokensAfter);
                        }
                    }
                }

                var json = await actionProvider(ct);
                if (string.IsNullOrWhiteSpace(json))
                {
                    _logger?.LogWarning("Empty action received, stopping.");
                    break;
                }

                // Guardrails: check output
                var outputCheck = _guardrails.CheckOutput(json);
                if (!outputCheck.Passed)
                {
                    _logger?.LogWarning("Output guardrail blocked: {Reason}", outputCheck.Reason);
                    PublishEvent(EventTypes.ActionEnd, State.CurrentStep,
                        new Dictionary<string, object> { ["status"] = "blocked", ["error"] = outputCheck.Reason ?? "" });
                    continue;
                }

                var result = await ProcessActionAsync(json, ct);
                State.TotalActions++;

                // Memory pattern: store action result
                _memory.Store($"step_{State.CurrentStep}", json, "action");

                if (result is ActionSuccess success)
                {
                    // Reflection pattern: evaluate result
                    var reflection = _reflector.Reflect(
                        new AgentAction { Type = "unknown" }, success.Result, State.CurrentStep);

                    PublishEvent(EventTypes.ActionEnd, State.CurrentStep,
                        new Dictionary<string, object> { ["status"] = "success", ["output"] = success.Result.Output ?? "" });

                    if (CurrentPlan != null && !CurrentPlan.IsCompleted)
                        _planner.CompleteCurrentStep(CurrentPlan, success.Result.Output);
                }
                else if (result is ActionFailure failure)
                {
                    // Reflection pattern: decide retry
                    var reflection = _reflector.Reflect(
                        new AgentAction { Type = "unknown" },
                        new ActionResult { Success = false, Error = failure.Error }, State.CurrentStep);

                    PublishEvent(EventTypes.ActionEnd, State.CurrentStep,
                        new Dictionary<string, object> { ["status"] = "failure", ["error"] = failure.Error });

                    if (CurrentPlan != null && !CurrentPlan.IsCompleted)
                        _planner.FailCurrentStep(CurrentPlan, failure.Error);

                    // Reflection-driven retry: if reflector says retry, continue loop
                    if (reflection.ShouldRetry)
                    {
                        _logger?.LogInformation("Reflector suggests retry at step {Step}", State.CurrentStep);
                        continue;
                    }
                }
                else if (result is DoneResult done)
                {
                    PublishEvent(EventTypes.ActionEnd, State.CurrentStep,
                        new Dictionary<string, object> { ["status"] = "done", ["output"] = done.Output ?? "" });
                    PublishEvent(EventTypes.StepEnd, State.CurrentStep);
                    State.IsCompleted = true;
                    break;
                }

                PublishEvent(EventTypes.StepEnd, State.CurrentStep);
            }
        }
        catch (OperationCanceledException)
        {
            State.ErrorMessage = "Agent loop cancelled.";
            _logger?.LogWarning("Agent loop cancelled.");
        }
        catch (Exception ex)
        {
            State.ErrorMessage = ex.Message;
            _logger?.LogError(ex, "Agent loop error");
        }
        finally
        {
            State.IsRunning = false;
            State.EndTime = DateTime.UtcNow;
        }

        PublishEvent(EventTypes.Completion, State.CurrentStep, new Dictionary<string, object> { ["completed"] = State.IsCompleted });
        return State;
    }

    /// <summary>
    /// Process a single action JSON string with Guardrails validation.
    /// </summary>
    public async Task<object> ProcessActionAsync(string json, CancellationToken ct = default)
    {
        if (!ActionParser.TryParse(json, out var action, out var parseError))
        {
            return new ActionFailure { Error = $"Parse error: {parseError}" };
        }

        // Guardrails pattern: validate before execution
        var guardResult = _guardrails.Validate(action!);
        if (!guardResult.Passed)
        {
            return new ActionFailure { Error = $"Guardrail blocked: {guardResult.Reason}" };
        }

        if (!_registry.TryGet(action!.Type, out var tool) || tool == null)
        {
            return new ActionFailure { Error = $"Unknown action type: {action.Type}" };
        }

        if (!tool.Validate(action))
        {
            return new ActionFailure { Error = $"Validation failed for action: {action.Type}" };
        }

        var result = await tool.ExecuteAsync(action, ct);

        if (action.Type.Equals("done", StringComparison.OrdinalIgnoreCase))
        {
            return new DoneResult { Output = result.Output };
        }

        return new ActionSuccess { Result = result };
    }
}

/// <summary>Marker for successful action execution.</summary>
public class ActionSuccess
{
    public ActionResult Result { get; init; } = new();
}

/// <summary>Marker for failed action execution.</summary>
public class ActionFailure
{
    public string Error { get; init; } = string.Empty;
}

/// <summary>Marker for the done/stop action.</summary>
public class DoneResult
{
    public string? Output { get; init; }
}
