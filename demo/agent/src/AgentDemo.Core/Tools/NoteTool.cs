using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>
/// Note tool - records notes/observations during agent execution.
/// Agent tool action.
/// </summary>
public class NoteTool : ITool
{
    private readonly List<string> _notes = new();

    public string ActionType => "note";

    public IReadOnlyList<string> Notes => _notes.AsReadOnly();

    public bool Validate(AgentAction action)
    {
        return !string.IsNullOrEmpty(action.Content);
    }

    public Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken ct = default)
    {
        if (!Validate(action))
            return Task.FromResult(new ActionResult { Success = false, Error = "Content is required for note" });

        var noteEntry = $"[{DateTime.UtcNow:HH:mm:ss}] {action.Content}";
        _notes.Add(noteEntry);

        return Task.FromResult(new ActionResult
        {
            Success = true,
            Output = $"Note recorded: {action.Content}",
            AffectedFiles = new List<string>()
        });
    }
}
