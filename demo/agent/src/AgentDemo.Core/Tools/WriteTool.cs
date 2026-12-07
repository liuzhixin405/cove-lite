using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>
/// Write tool - creates or overwrites a file with content.
/// Agent tool action.
/// </summary>
public class WriteTool : ITool
{
    public string ActionType => "write";

    public bool Validate(AgentAction action)
    {
        return !string.IsNullOrEmpty(action.Path) && action.Content != null;
    }

    public async Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken ct = default)
    {
        if (!Validate(action))
            return new ActionResult { Success = false, Error = "Path and Content are required for write" };

        try
        {
            var dir = Path.GetDirectoryName(action.Path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            await File.WriteAllTextAsync(action.Path!, action.Content!, ct);

            return new ActionResult
            {
                Success = true,
                Output = $"File written: {action.Path} ({action.Content!.Length} chars)",
                AffectedFiles = new List<string> { action.Path! }
            };
        }
        catch (Exception ex)
        {
            return new ActionResult { Success = false, Error = $"Write failed: {ex.Message}" };
        }
    }
}
