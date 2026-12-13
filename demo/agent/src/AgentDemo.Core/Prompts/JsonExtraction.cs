using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentDemo.Core.Prompts;

/// <summary>Finds and parses the JSON value inside a model reply (which may have prose or a code fence around it).</summary>
public static class JsonExtraction
{
    private static readonly Regex CodeFenceRegex = new(
        @"```(?:\w+)?\s*\n(.*?)```",
        RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>
    /// Extracts the first complete JSON object or array from <paramref name="text"/>.
    /// A Markdown code fence is preferred; otherwise brackets are matched from the first <c>{</c> or <c>[</c>,
    /// ignoring brackets inside strings.
    /// </summary>
    /// <param name="text">The model reply.</param>
    /// <param name="node">The parsed value when extraction succeeded; otherwise <c>null</c>.</param>
    /// <param name="error">Reason when extraction failed (<c>未找到 JSON</c> or <c>JSON 不完整</c>...); otherwise empty.</param>
    /// <returns><c>true</c> when a JSON value was found and parsed.</returns>
    public static bool TryExtract(string? text, out JsonNode? node, out string error)
    {
        node = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "未找到 JSON";
            return false;
        }

        // A fence is searched first; only a fence without any JSON falls back to the whole text (an incomplete value in the
        // fence is reported as incomplete).
        var outcome = SearchOutcome.NotFound;
        var candidate = string.Empty;
        var fence = CodeFenceRegex.Match(text);
        if (fence.Success)
        {
            outcome = FindFirstJson(fence.Groups[1].Value, out candidate);
        }

        if (outcome == SearchOutcome.NotFound)
        {
            outcome = FindFirstJson(text, out candidate);
        }

        if (outcome == SearchOutcome.Incomplete)
        {
            error = "JSON 不完整";
            return false;
        }

        if (outcome == SearchOutcome.NotFound)
        {
            error = "未找到 JSON";
            return false;
        }

        try
        {
            node = JsonNode.Parse(candidate);
            error = string.Empty;
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    /// <summary>
    /// Removes the outermost Markdown code fence (<c>```</c> or <c>```json</c>) and trims the result.
    /// Text without a fence is returned trimmed.
    /// </summary>
    public static string StripCodeFence(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var match = CodeFenceRegex.Match(text);
        return (match.Success ? match.Groups[1].Value : text).Trim();
    }

    /// <summary>What the search for the first JSON value of a text found.</summary>
    private enum SearchOutcome
    {
        /// <summary>A complete object or array; its text is in the out parameter.</summary>
        Found,

        /// <summary>No <c>{</c> or <c>[</c> at all.</summary>
        NotFound,

        /// <summary>An opening bracket whose closing bracket never comes.</summary>
        Incomplete
    }

    /// <summary>
    /// Finds the first complete JSON object or array of <paramref name="text"/> by matching brackets from the first <c>{</c> or
    /// <c>[</c>, ignoring brackets inside strings. <paramref name="json"/> is its text when found, empty otherwise.
    /// </summary>
    private static SearchOutcome FindFirstJson(string text, out string json)
    {
        json = string.Empty;
        int startIndex = -1;
        char openingBracket = '\0';

        for (int position = 0; position < text.Length; position++)
        {
            if (text[position] is '{' or '[')
            {
                startIndex = position;
                openingBracket = text[position];
                break;
            }
        }

        if (startIndex < 0)
        {
            return SearchOutcome.NotFound;
        }

        char closingBracket = openingBracket == '{' ? '}' : ']';
        int depth = 0;
        bool insideString = false;
        bool escaped = false;

        for (int position = startIndex; position < text.Length; position++)
        {
            char currentChar = text[position];

            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (currentChar == '\\' && insideString)
            {
                escaped = true;
                continue;
            }

            if (currentChar == '"')
            {
                insideString = !insideString;
                continue;
            }

            if (insideString)
            {
                continue;
            }

            if (currentChar == openingBracket)
            {
                depth++;
            }
            else if (currentChar == closingBracket)
            {
                depth--;
                if (depth == 0)
                {
                    json = text[startIndex..(position + 1)];
                    return SearchOutcome.Found;
                }
            }
        }

        return SearchOutcome.Incomplete;
    }
}
