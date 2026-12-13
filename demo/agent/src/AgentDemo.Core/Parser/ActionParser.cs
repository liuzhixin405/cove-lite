using System.Text.Json;
using AgentDemo.Core.Models;

namespace AgentDemo.Core.Parser;

/// <summary>
/// Parses JSON action strings into AgentAction objects.
/// Action parsing layer.
/// </summary>
public static class ActionParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Parse a JSON string into an AgentAction.
    /// </summary>
    public static AgentAction Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ArgumentException("JSON string cannot be empty.", nameof(json));

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var action = new AgentAction();

            if (root.TryGetProperty("action", out var actionEl))
                action.Type = actionEl.GetString() ?? string.Empty;
            else if (root.TryGetProperty("type", out var typeEl))
                action.Type = typeEl.GetString() ?? string.Empty;

            if (root.TryGetProperty("path", out var pathEl))
                action.Path = pathEl.GetString();

            if (root.TryGetProperty("content", out var contentEl))
                action.Content = contentEl.GetString();

            if (root.TryGetProperty("pattern", out var patternEl))
                action.Pattern = patternEl.GetString();

            if (root.TryGetProperty("start", out var startEl) && startEl.TryGetInt32(out var start))
                action.StartLine = start;

            if (root.TryGetProperty("end", out var endEl) && endEl.TryGetInt32(out var end))
                action.Parameters["end"] = end;

            if (root.TryGetProperty("after", out var afterEl) && afterEl.TryGetInt32(out var after))
                action.Parameters["after"] = after;

            if (root.TryGetProperty("start", out var startEl2) && startEl2.TryGetInt32(out var startVal))
                action.Parameters["start"] = startVal;

            // Determine edit mode
            if (action.Type.Equals("edit", StringComparison.OrdinalIgnoreCase))
            {
                if (action.Parameters.ContainsKey("start") && action.Parameters.ContainsKey("end"))
                    action.Parameters["mode"] = "replace";
                else if (action.Parameters.ContainsKey("after"))
                    action.Parameters["mode"] = "insert";
            }

            // Parse line_count for read
            if (root.TryGetProperty("line_count", out var lcEl) && lcEl.TryGetInt32(out var lc))
                action.LineCount = lc;

            return action;
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid JSON action: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Try to parse a JSON string, returning false on failure.
    /// </summary>
    public static bool TryParse(string json, out AgentAction? action, out string? error)
    {
        try
        {
            action = Parse(json);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            action = null;
            error = ex.Message;
            return false;
        }
    }
}
