using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>
/// The read tool behind <c>read_file</c>: reads a text file, optionally the lines from <see cref="AgentAction.StartLine"/>
/// (1-based) on, at most <see cref="AgentAction.LineCount"/> of them, and prefixes each line with its number (<c>"3: text"</c>).
/// An empty file gives an empty output.
/// </summary>
public class ReadTool : ITool
{
    public string ActionType => "read";

    public bool Validate(AgentAction action)
    {
        return !string.IsNullOrEmpty(action.Path);
    }

    public async Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken cancellationToken = default)
    {
        if (!Validate(action))
        {
            return LegacyToolResults.Failure("Path is required for read");
        }

        if (!File.Exists(action.Path))
        {
            return LegacyToolResults.Failure($"File not found: {action.Path}");
        }

        string[] lines;
        try
        {
            lines = await File.ReadAllLinesAsync(action.Path, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return LegacyToolResults.Failure($"Read failed: {exception.Message}");
        }

        if (lines.Length == 0)
        {
            return LegacyToolResults.Success("");
        }

        var startLine = Math.Max(action.StartLine ?? 1, 1);
        if (startLine > lines.Length)
        {
            return LegacyToolResults.Failure($"StartLine {startLine} exceeds file length {lines.Length}");
        }

        var lineCount = action.LineCount ?? lines.Length;
        var numberedLines = lines
            .Skip(startLine - 1)
            .Take(lineCount)
            .Select((line, offset) => $"{startLine + offset}: {line}");
        return LegacyToolResults.Success(string.Join("\n", numberedLines));
    }
}
