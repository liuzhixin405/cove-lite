namespace AgentDemo.Core.Models;

/// <summary>
/// Represents an action the agent can perform. types.
/// </summary>
public class AgentAction
{
    /// <summary>Action type identifier.</summary>
    public string Type { get; set; } = string.Empty;
    
    /// <summary>File path (for file operations).</summary>
    public string? Path { get; set; }
    
    /// <summary>Content for write operations.</summary>
    public string? Content { get; set; }
    
    /// <summary>Search pattern (for search operations).</summary>
    public string? Pattern { get; set; }
    
    /// <summary>Start line for read operations.</summary>
    public int? StartLine { get; set; }
    
    /// <summary>Number of lines for read operations.</summary>
    public int? LineCount { get; set; }
    
    /// <summary>Additional parameters.</summary>
    public Dictionary<string, object> Parameters { get; set; } = new();
}

/// <summary>
/// Result of an action execution.
/// </summary>
public class ActionResult
{
    /// <summary>Whether the action succeeded.</summary>
    public bool Success { get; set; }
    
    /// <summary>Output from the action.</summary>
    public string? Output { get; set; }
    
    /// <summary>Error message if failed.</summary>
    public string? Error { get; set; }
    
    /// <summary>Files affected by the action.</summary>
    public List<string> AffectedFiles { get; set; } = new();
}