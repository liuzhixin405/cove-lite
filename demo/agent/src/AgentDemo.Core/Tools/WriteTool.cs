using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>The write tool behind <c>write_file</c>: creates or overwrites a file (and its missing directories) with the content.</summary>
public class WriteTool : ITool
{
    public string ActionType => "write";

    public bool Validate(AgentAction action)
    {
        return !string.IsNullOrEmpty(action.Path) && action.Content != null;
    }

    public async Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken cancellationToken = default)
    {
        if (!Validate(action))
        {
            return LegacyToolResults.Failure("Path and Content are required for write");
        }

        var path = action.Path!;
        var content = action.Content!;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(path, content, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return LegacyToolResults.Failure($"Write failed: {exception.Message}");
        }

        return LegacyToolResults.Success($"File written: {path} ({content.Length} chars)", path);
    }
}
