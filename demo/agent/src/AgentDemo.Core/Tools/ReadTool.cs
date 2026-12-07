using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>
/// Read tool - reads file content with optional line range.
/// Agent tool action.
/// </summary>
public class ReadTool : ITool
{
    public string ActionType => "read";

    public bool Validate(AgentAction action)
    {
        return !string.IsNullOrEmpty(action.Path);
    }

    public async Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken ct = default)
    {
        if (!Validate(action))
            return new ActionResult { Success = false, Error = "Path is required for read" };

        try
        {
            if (!File.Exists(action.Path))
                return new ActionResult { Success = false, Error = $"File not found: {action.Path}" };

            var lines = await File.ReadAllLinesAsync(action.Path, ct);
            var startLine = action.StartLine ?? 1;
            var lineCount = action.LineCount ?? lines.Length;

            if (startLine < 1) startLine = 1;
            if (startLine > lines.Length)
                return new ActionResult { Success = false, Error = $"StartLine {startLine} exceeds file length {lines.Length}" };

            var selectedLines = lines
                .Skip(startLine - 1)
                .Take(lineCount)
                .Select((line, idx) => $"{startLine + idx}: {line}");

            return new ActionResult
            {
                Success = true,
                Output = string.Join("\n", selectedLines),
                AffectedFiles = new List<string>()
            };
        }
        catch (Exception ex)
        {
            return new ActionResult { Success = false, Error = $"Read failed: {ex.Message}" };
        }
    }
}
