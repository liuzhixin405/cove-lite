using System.Text.RegularExpressions;
using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>
/// Search tool - searches for patterns in files.
/// Agent tool action.
/// </summary>
public class SearchTool : ITool
{
    public string ActionType => "search";

    public bool Validate(AgentAction action)
    {
        return !string.IsNullOrEmpty(action.Pattern);
    }

    public async Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken ct = default)
    {
        if (!Validate(action))
            return new ActionResult { Success = false, Error = "Pattern is required for search" };

        try
        {
            var searchPath = action.Path ?? ".";
            var results = new List<string>();

            if (Directory.Exists(searchPath))
            {
                var files = Directory.GetFiles(searchPath, "*.*", SearchOption.AllDirectories);
                foreach (var file in files.Take(100)) // Limit to 100 files
                {
                    ct.ThrowIfCancellationRequested();
                    var lines = await File.ReadAllLinesAsync(file, ct);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (Regex.IsMatch(lines[i], action.Pattern!))
                        {
                            results.Add($"{file}:{i + 1}: {lines[i]}");
                            if (results.Count >= 50) break; // Limit results
                        }
                    }
                    if (results.Count >= 50) break;
                }
            }
            else if (File.Exists(searchPath))
            {
                var lines = await File.ReadAllLinesAsync(searchPath, ct);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (Regex.IsMatch(lines[i], action.Pattern!))
                    {
                        results.Add($"{searchPath}:{i + 1}: {lines[i]}");
                    }
                }
            }

            return new ActionResult
            {
                Success = true,
                Output = results.Count > 0 ? string.Join("\n", results) : $"No matches found for pattern '{action.Pattern}'. The workspace may be empty or the pattern does not match any file content.",
                AffectedFiles = new List<string>()
            };
        }
        catch (Exception ex)
        {
            return new ActionResult { Success = false, Error = $"Search failed: {ex.Message}" };
        }
    }
}
