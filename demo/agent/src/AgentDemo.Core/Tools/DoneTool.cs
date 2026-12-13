using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>
/// Done tool - signals the agent loop to stop.
/// Agent tool action.
/// </summary>
public class DoneTool : ITool
{
    public string ActionType => "done";

    public bool Validate(AgentAction action)
    {
        // Done action has no required parameters
        return true;
    }

    public Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken ct = default)
    {
        return Task.FromResult(new ActionResult
        {
            Success = true,
            Output = action.Content ?? "Agent completed successfully.",
            AffectedFiles = new List<string>()
        });
    }
}
