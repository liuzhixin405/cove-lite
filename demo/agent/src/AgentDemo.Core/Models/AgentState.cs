namespace AgentDemo.Core.Models;

/// <summary>
/// Represents the current state of the agent.
/// </summary>
public class AgentState
{
    /// <summary>Unique session identifier.</summary>
    public string SessionId { get; set; } = Guid.NewGuid().ToString();
    
    /// <summary>Current step number.</summary>
    public int CurrentStep { get; set; }
    
    /// <summary>Total actions executed.</summary>
    public int TotalActions { get; set; }
    
    /// <summary>Whether the agent is currently running.</summary>
    public bool IsRunning { get; set; }
    
    /// <summary>Whether the agent has completed successfully.</summary>
    public bool IsCompleted { get; set; }
    
    /// <summary>Error message if the agent failed.</summary>
    public string? ErrorMessage { get; set; }
    
    /// <summary>Timestamp when the session started.</summary>
    public DateTime StartTime { get; set; } = DateTime.UtcNow;
    
    /// <summary>Timestamp when the session ended.</summary>
    public DateTime? EndTime { get; set; }
}