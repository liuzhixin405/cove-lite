using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>
/// Edit tool - performs line-based edits on files.
/// Agent tool action. with replace_lines and insert_lines.
/// </summary>
public class EditTool : ITool
{
    public string ActionType => "edit";

    public bool Validate(AgentAction action)
    {
        if (string.IsNullOrEmpty(action.Path) || action.Content == null)
            return false;

        // Must have edit mode in Parameters
        if (!action.Parameters.ContainsKey("mode"))
            return false;

        var mode = action.Parameters["mode"].ToString();
        return mode switch
        {
            "replace" => action.Parameters.ContainsKey("start") && action.Parameters.ContainsKey("end"),
            "insert" => action.Parameters.ContainsKey("after"),
            _ => false
        };
    }

    public async Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken ct = default)
    {
        if (!Validate(action))
            return new ActionResult { Success = false, Error = "Invalid edit parameters. Required: path, content, mode (replace|insert), and appropriate line numbers." };

        try
        {
            if (!File.Exists(action.Path))
                return new ActionResult { Success = false, Error = $"File not found: {action.Path}" };

            var lines = (await File.ReadAllLinesAsync(action.Path, ct)).ToList();
            var mode = action.Parameters["mode"].ToString();

            if (mode == "replace")
            {
                var start = Convert.ToInt32(action.Parameters["start"]);
                var end = Convert.ToInt32(action.Parameters["end"]);

                if (start < 1 || end > lines.Count || start > end)
                    return new ActionResult { Success = false, Error = $"Invalid range: {start}-{end} (file has {lines.Count} lines)" };

                var newLines = action.Content!.Split('\n').ToList();
                lines.RemoveRange(start - 1, end - start + 1);
                lines.InsertRange(start - 1, newLines);
            }
            else if (mode == "insert")
            {
                var after = Convert.ToInt32(action.Parameters["after"]);

                if (after < 0 || after > lines.Count)
                    return new ActionResult { Success = false, Error = $"Invalid insert position: {after} (file has {lines.Count} lines)" };

                var newLines = action.Content!.Split('\n').ToList();
                lines.InsertRange(after, newLines);
            }

            await File.WriteAllLinesAsync(action.Path!, lines, ct);

            return new ActionResult
            {
                Success = true,
                Output = $"Edit applied: {mode} at lines {action.Parameters.GetValueOrDefault("start")}-{action.Parameters.GetValueOrDefault("end")} in {action.Path}",
                AffectedFiles = new List<string> { action.Path! }
            };
        }
        catch (Exception ex)
        {
            return new ActionResult { Success = false, Error = $"Edit failed: {ex.Message}" };
        }
    }
}
