using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>
/// The note tool behind <c>note</c>: the model writes a short note for itself. The note is not stored anywhere; it comes back as
/// the observation (<c>"Note recorded: ..."</c>) and so stays in the model's context for the rest of the run.
/// </summary>
public class NoteTool : ITool
{
    public string ActionType => "note";

    public bool Validate(AgentAction action)
    {
        return !string.IsNullOrEmpty(action.Content);
    }

    public Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken cancellationToken = default)
    {
        if (!Validate(action))
        {
            return Task.FromResult(LegacyToolResults.Failure("Content is required for note"));
        }

        return Task.FromResult(LegacyToolResults.Success($"Note recorded: {action.Content}"));
    }
}
