using System.Text;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.Tools.Builtin;

/// <summary>
/// Replaces one exact piece of text in a file (safer for models than editing by line numbers). The model may write the line
/// breaks of <c>old</c> as <c>\n</c> or <c>\r\n</c>: <c>old</c> is looked for as written, with every line break as <c>\n</c>
/// and with every line break as <c>\r\n</c>. The line breaks of <c>new</c> follow the text found: they become <c>\r\n</c> or
/// <c>\n</c> when the found text uses only that one, stay as written when it mixes both, and when <c>old</c> has no line break
/// they get the line ending of the line the text was found in. Everything outside the replaced text stays byte for byte as it
/// was, also in a file that mixes both line endings; a UTF-8 byte order mark is kept.
/// </summary>
public sealed class ReplaceTextTool : IAgentTool
{
    /// <inheritdoc />
    public string Name => "replace_text";

    /// <inheritdoc />
    public string Description =>
        "Replaces the text 'old' with 'new' in a file. 'old' must occur exactly once; include enough surrounding text to make it unique.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "path":{"type":"string","description":"workspace-relative file path"},
          "old":{"type":"string","description":"exact text to replace (must occur exactly once)"},
          "new":{"type":"string","description":"replacement text"}},
         "required":["path","old","new"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.Write;

    /// <inheritdoc />
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var path = arguments.GetRequiredString("path");
        var oldText = arguments.GetRequiredString("old");
        var newText = arguments.GetRequiredString("new");

        if (!context.Paths.TryResolve(path, out var fullPath, out var error))
        {
            return ToolResult.Fail(ToolErrorKind.PermissionDenied, error);
        }

        if (string.IsNullOrEmpty(oldText))
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "old 不能为空");
        }

        if (!File.Exists(fullPath))
        {
            return ToolResult.Fail(ToolErrorKind.NotFound, $"文件不存在: {path}");
        }

        var (content, hasBom) = await ReadTextAsync(fullPath, cancellationToken);
        var matches = FindMatches(content, oldText);
        var count = matches.Count;
        if (count == 0)
        {
            return ToolResult.Fail(ToolErrorKind.NotFound, "old 在文件中未找到");
        }

        if (count > 1)
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, $"old 在文件中出现了 {count} 次，请包含更多上下文使它唯一");
        }

        var found = matches[0];
        // The text found decides the line breaks of new; a text without any takes them from the line it is in.
        var lineEnding = found.Text.Contains('\n')
            ? LineEndingOf(found.Text)
            : LineEndingAround(content, found.Position);
        var replacement = lineEnding == null ? newText : WithLineEnding(newText, lineEnding);
        var finalContent = string.Concat(content.AsSpan(0, found.Position), replacement, content.AsSpan(found.Position + found.Text.Length));

        await WriteTextAsync(fullPath, finalContent, hasBom, cancellationToken);

        var relativePath = context.Paths.ToRelative(fullPath);
        return ToolResult.Ok($"已替换 {relativePath} 中的 1 处文本", [relativePath]);
    }

    private static async Task<(string Text, bool HasBom)> ReadTextAsync(string fullPath, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = new UTF8Encoding(false).GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
        return (text, hasBom);
    }

    private static async Task WriteTextAsync(string fullPath, string text, bool hasBom, CancellationToken cancellationToken)
    {
        var textBytes = new UTF8Encoding(false).GetBytes(text);
        if (hasBom)
        {
            var bom = new byte[] { 0xEF, 0xBB, 0xBF };
            var allBytes = new byte[bom.Length + textBytes.Length];
            bom.CopyTo(allBytes, 0);
            textBytes.CopyTo(allBytes, bom.Length);
            await File.WriteAllBytesAsync(fullPath, allBytes, cancellationToken);
        }
        else
        {
            await File.WriteAllBytesAsync(fullPath, textBytes, cancellationToken);
        }
    }

    /// <summary>
    /// The places where <paramref name="oldText"/> occurs, as written, with every line break as <c>\n</c> or with every line break
    /// as <c>\r\n</c>; each match with the text found there.
    /// </summary>
    private static List<(int Position, string Text)> FindMatches(string content, string oldText)
    {
        var withUnixBreaks = oldText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var spellings = new List<string> { oldText, withUnixBreaks, withUnixBreaks.Replace("\n", "\r\n", StringComparison.Ordinal) }
            .Distinct(StringComparer.Ordinal);
        var matches = new List<(int Position, string Text)>();
        foreach (var spelling in spellings)
        {
            foreach (var position in FindOccurrences(content, spelling))
            {
                // A text that starts with a bare \n also occurs inside a \r\n of the file; that is not a match.
                var isInsideWindowsLineBreak = spelling.StartsWith('\n') && position > 0 && content[position - 1] == '\r';
                var isSamePlace = matches.Any(match => match.Position == position);
                if (!isInsideWindowsLineBreak && !isSamePlace)
                {
                    matches.Add((position, spelling));
                }
            }
        }

        return matches;
    }

    /// <summary><c>\r\n</c> or <c>\n</c> when <paramref name="text"/> uses only that line break; <c>null</c> when it mixes both.</summary>
    private static string? LineEndingOf(string text)
    {
        var windowsBreaks = CountOccurrences(text, "\r\n");
        var allBreaks = text.Count(character => character == '\n');
        if (windowsBreaks == allBreaks)
        {
            return "\r\n";
        }

        return windowsBreaks == 0 ? "\n" : null;
    }

    /// <summary>
    /// The line ending of the line that contains <paramref name="position"/>; for a last line without one, the ending of the line
    /// before; <c>null</c> for a file without line breaks.
    /// </summary>
    private static string? LineEndingAround(string content, int position)
    {
        var nextBreak = content.IndexOf('\n', position);
        if (nextBreak < 0 && position > 0)
        {
            nextBreak = content.LastIndexOf('\n', position - 1);
        }

        if (nextBreak < 0)
        {
            return null;
        }

        return nextBreak > 0 && content[nextBreak - 1] == '\r' ? "\r\n" : "\n";
    }

    /// <summary><paramref name="text"/> with every line break (<c>\r\n</c> or <c>\n</c>) written as <paramref name="lineEnding"/>.</summary>
    private static string WithLineEnding(string text, string lineEnding) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", lineEnding, StringComparison.Ordinal);

    private static int CountOccurrences(string text, string value) => FindOccurrences(text, value).Count;

    /// <summary>The start positions of the non-overlapping occurrences of <paramref name="value"/>, from the start of the text.</summary>
    private static List<int> FindOccurrences(string content, string value)
    {
        var positions = new List<int>();
        var index = content.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            positions.Add(index);
            index = content.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return positions;
    }
}
