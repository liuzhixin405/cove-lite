using System.Text;
using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>
/// The edit tool behind <c>edit_lines</c>: replaces the lines <c>start..end</c> (1-based, inclusive; mode <c>replace</c>) or inserts
/// after line <c>after</c> (0 = at the top; mode <c>insert</c>). The rest of the file stays byte for byte as it was: every untouched
/// line keeps its own line ending, a missing final newline stays missing, and a UTF-8 byte order mark is kept. The new lines get
/// the line ending most lines of the file use (<c>\n</c> for a file without line endings). A final line ending of the content
/// does not add an empty line, and an empty content in mode <c>replace</c> deletes the lines.
/// </summary>
public class EditTool : ITool
{
    private static readonly byte[] Utf8ByteOrderMark = [0xEF, 0xBB, 0xBF];

    public string ActionType => "edit";

    public bool Validate(AgentAction action)
    {
        if (string.IsNullOrEmpty(action.Path) || action.Content == null)
        {
            return false;
        }

        if (!action.Parameters.TryGetValue("mode", out var mode))
        {
            return false;
        }

        return mode.ToString() switch
        {
            "replace" => action.Parameters.ContainsKey("start") && action.Parameters.ContainsKey("end"),
            "insert" => action.Parameters.ContainsKey("after"),
            _ => false
        };
    }

    public async Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken cancellationToken = default)
    {
        if (!Validate(action))
        {
            return LegacyToolResults.Failure(
                "Invalid edit parameters. Required: path, content, mode (replace|insert), and appropriate line numbers.");
        }

        var path = action.Path!;
        if (!File.Exists(path))
        {
            return LegacyToolResults.Failure($"File not found: {path}");
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            var hasByteOrderMark = bytes.AsSpan().StartsWith(Utf8ByteOrderMark);
            var text = Encoding.UTF8.GetString(bytes, hasByteOrderMark ? Utf8ByteOrderMark.Length : 0, bytes.Length - (hasByteOrderMark ? Utf8ByteOrderMark.Length : 0));
            var lines = SplitKeepingLineEndings(text);
            var newLineEnding = MainLineEnding(lines);
            var newLines = SplitKeepingLineEndings(action.Content!)
                .Select(line => new FileLine(line.Text, newLineEnding))
                .ToList();

            var mode = action.Parameters["mode"].ToString();
            string description;
            if (mode == "replace")
            {
                var start = Convert.ToInt32(action.Parameters["start"]);
                var end = Convert.ToInt32(action.Parameters["end"]);
                if (start < 1 || end > lines.Count || start > end)
                {
                    return LegacyToolResults.Failure($"Invalid range: {start}-{end} (file has {lines.Count} lines)");
                }

                // The last replaced line keeps its ending, so a file without a final newline still has none.
                var lastEnding = lines[end - 1].Ending;
                if (newLines.Count > 0)
                {
                    newLines[^1] = newLines[^1] with { Ending = lastEnding };
                }

                var deletesLastLines = newLines.Count == 0 && end == lines.Count;
                lines.RemoveRange(start - 1, end - start + 1);
                lines.InsertRange(start - 1, newLines);
                if (deletesLastLines && lastEnding.Length == 0 && lines.Count > 0)
                {
                    // The deleted last line had no newline; the line that is last now loses its own, so the file still ends without one.
                    lines[^1] = lines[^1] with { Ending = "" };
                }
                description = $"replace at lines {start}-{end}";
            }
            else
            {
                var after = Convert.ToInt32(action.Parameters["after"]);
                if (after < 0 || after > lines.Count)
                {
                    return LegacyToolResults.Failure($"Invalid insert position: {after} (file has {lines.Count} lines)");
                }

                if (newLines.Count > 0 && after == lines.Count && after > 0 && lines[^1].Ending.Length == 0)
                {
                    // Inserting after a last line without a newline: that line gets one, and the inserted lines end like it did.
                    // Inserting nothing leaves the file as it is.
                    lines[^1] = lines[^1] with { Ending = newLineEnding };
                    newLines[^1] = newLines[^1] with { Ending = "" };
                }

                lines.InsertRange(after, newLines);
                description = $"insert after line {after}";
            }

            var newText = string.Concat(lines.Select(line => line.Text + line.Ending));
            var newBytes = Encoding.UTF8.GetBytes(newText);
            await using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                if (hasByteOrderMark)
                {
                    await stream.WriteAsync(Utf8ByteOrderMark, cancellationToken);
                }

                await stream.WriteAsync(newBytes, cancellationToken);
            }

            return LegacyToolResults.Success($"Edit applied: {description} in {path}", path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or InvalidCastException or OverflowException)
        {
            return LegacyToolResults.Failure($"Edit failed: {exception.Message}");
        }
    }

    /// <summary>A line of text and the line ending after it (<c>""</c> for a last line without one).</summary>
    private sealed record FileLine(string Text, string Ending);

    /// <summary>Splits after every <c>\r\n</c> or <c>\n</c>; a text that ends with a line ending has no empty last line.</summary>
    private static List<FileLine> SplitKeepingLineEndings(string text)
    {
        var lines = new List<FileLine>();
        var lineStart = 0;
        for (var position = 0; position < text.Length; position++)
        {
            if (text[position] != '\n')
            {
                continue;
            }

            var hasCarriageReturn = position > lineStart && text[position - 1] == '\r';
            var textEnd = hasCarriageReturn ? position - 1 : position;
            lines.Add(new FileLine(text[lineStart..textEnd], hasCarriageReturn ? "\r\n" : "\n"));
            lineStart = position + 1;
        }

        if (lineStart < text.Length)
        {
            lines.Add(new FileLine(text[lineStart..], ""));
        }

        return lines;
    }

    /// <summary>The line ending most lines use; <c>\n</c> when there are as many of each, or none.</summary>
    private static string MainLineEnding(IReadOnlyList<FileLine> lines)
    {
        var windowsEndings = lines.Count(line => line.Ending == "\r\n");
        var unixEndings = lines.Count(line => line.Ending == "\n");
        return windowsEndings > unixEndings ? "\r\n" : "\n";
    }
}
