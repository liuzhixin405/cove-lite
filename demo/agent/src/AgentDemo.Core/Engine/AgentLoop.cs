using Microsoft.Extensions.Logging;
using AgentDemo.Core.Models;
using AgentDemo.Core.Parser;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Engine;

/// <summary>
/// The core agent loop: parse action → validate → execute tool → check stop condition.
/// Implements the core agent loop: parse → validate → execute → stop.
/// </summary>
public class AgentLoop
{
    private readonly ToolRegistry _registry;
    private readonly ILogger<AgentLoop>? _logger;
    private readonly int _maxSteps;

    public AgentState State { get; private set; } = new();

    /// <summary>
    /// Callback for publishing agent events (step start/success/failure/completion).
    /// </summary>
    public Action<AgentEvent>? OnEvent { get; set; }

    public AgentLoop(ToolRegistry? registry = null, ILogger<AgentLoop>? logger = null, int maxSteps = 50)
    {
        _registry = registry ?? ToolRegistry.CreateDefault();
        _logger = logger;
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
    /// Run the agent loop, processing actions one at a time.
    /// Returns the final state.
    /// </summary>
    public async Task<AgentState> RunAsync(Func<CancellationToken, Task<string>> actionProvider, CancellationToken ct = default)
    {
        State = new AgentState { IsRunning = true, StartTime = DateTime.UtcNow };

        try
        {
            while (State.IsRunning && State.CurrentStep < _maxSteps)
            {
                State.CurrentStep++;
                PublishEvent(EventTypes.StepStart, State.CurrentStep);
                _logger?.LogInformation("Step {Step}: requesting action", State.CurrentStep);

                var json = await actionProvider(ct);
                if (string.IsNullOrWhiteSpace(json))
                {
                    _logger?.LogWarning("Empty action received, stopping.");
                    break;
                }

                var result = await ProcessActionAsync(json, ct);
                State.TotalActions++;

                _logger?.LogInformation("Step {Step}: action={Type}",
                    State.CurrentStep, result.GetType());

                if (result is ActionSuccess)
                {
                    PublishEvent(EventTypes.ActionEnd, State.CurrentStep, new Dictionary<string, object> { ["status"] = "success" });
                }
                else if (result is ActionFailure failure)
                {
                    PublishEvent(EventTypes.ActionEnd, State.CurrentStep, new Dictionary<string, object> { ["status"] = "failure", ["error"] = failure.Error });
                }
                else if (result is DoneResult done)
                {
                    PublishEvent(EventTypes.ActionEnd, State.CurrentStep, new Dictionary<string, object> { ["status"] = "done", ["output"] = done.Output ?? "" });
                    State.IsCompleted = true;
                    break;
                }

                PublishEvent(EventTypes.StepEnd, State.CurrentStep);
            }

            if (State.CurrentStep >= _maxSteps && !State.IsCompleted)
            {
                State.ErrorMessage = $"Max steps ({_maxSteps}) reached without completion.";
                _logger?.LogWarning("Agent stopped: {Message}", State.ErrorMessage);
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
            PublishEvent(EventTypes.Completion, State.CurrentStep, new Dictionary<string, object> { ["completed"] = State.IsCompleted });
        }

        return State;
    }

    /// <summary>
    /// Process a single action JSON string. Returns the result.
    /// </summary>
    public async Task<object> ProcessActionAsync(string json, CancellationToken ct = default)
    {
        if (!ActionParser.TryParse(json, out var action, out var parseError))
        {
            return new ActionFailure { Error = $"Parse error: {parseError}" };
        }

        if (string.IsNullOrEmpty(action!.Type))
        {
            return new ActionFailure { Error = "Action type is missing." };
        }

        if (!_registry.TryGet(action.Type, out var tool) || tool == null)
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
