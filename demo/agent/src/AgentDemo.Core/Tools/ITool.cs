namespace AgentDemo.Core.Tools;

/// <summary>
/// Interface for agent tools. system.
/// Each tool implements a specific action type.
/// </summary>
public interface ITool
{
    /// <summary>The action type this tool handles.</summary>
    string ActionType { get; }
    
    /// <summary>Execute the tool with the given action.</summary>
    Task<Models.ActionResult> ExecuteAsync(Models.AgentAction action, CancellationToken ct = default);
    
    /// <summary>Validate the action parameters before execution.</summary>
    bool Validate(Models.AgentAction action);
}
