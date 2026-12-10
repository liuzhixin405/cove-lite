namespace AgentDemo.Core.Models;

/// <summary>
/// Represents an event in the agent's lifecycle.
/// </summary>
public class AgentEvent
{
    /// <summary>Event type.</summary>
    public string Type { get; set; } = string.Empty;
    
    /// <summary>Step number when event occurred.</summary>
    public int Step { get; set; }
    
    /// <summary>Event data.</summary>
    public Dictionary<string, object> Data { get; set; } = new();
    
    /// <summary>Timestamp of the event.</summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Event types for the agent.
/// </summary>
public static class EventTypes
{
    public const string StepStart = "step_start";
    public const string StepEnd = "step_end";
    public const string ActionStart = "action_start";
    public const string ActionEnd = "action_end";
    public const string ModelCall = "model_call";
    public const string ModelResponse = "model_response";
    public const string Error = "error";
    public const string Completion = "completion";
    public const string ContextCompression = "context_compression";
}