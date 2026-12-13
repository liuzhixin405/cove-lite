using System.Text;
using System.Text.RegularExpressions;

namespace AgentDemo.Core.Llm;

/// <summary>Helpers for the text of reasoning models (chapter 17): thinking, final answers, comparing answers.</summary>
public static class ReasoningText
{
    private static readonly Regex ClosedBlock = new Regex("<think>.*?</think>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex OpenBlock = new Regex("<think>.*$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] AnswerMarkers = ["最终答案：", "最终答案:", "答案：", "答案:", "Final Answer:"];

    private static readonly char[] TrailingPunctuation = ['。', '.', '!', '！', '?', '？', ',', '，', ';', '；'];

    /// <summary>
    /// Removes every <c>&lt;think&gt;…&lt;/think&gt;</c> block (the tag names ignore case; the block may span lines). A
    /// <c>&lt;think&gt;</c> without a closing tag removes everything from it to the end. The result is trimmed. <c>null</c> gives
    /// an empty string.
    /// </summary>
    public static string StripThinking(string? content)
    {
        if (content is null)
        {
            return "";
        }

        string result = ClosedBlock.Replace(content, "");
        result = OpenBlock.Replace(result, "");
        return result.Trim();
    }

    /// <summary>
    /// The final answer of a reply: the text after the last of the markers <c>最终答案：</c>, <c>最终答案:</c>, <c>答案：</c>, <c>答案:</c>,
    /// <c>Final Answer:</c> (the English one ignores case), trimmed, up to the end of the text; without a marker the last line
    /// that is not blank, trimmed. Thinking is not removed first. Empty text gives an empty string.
    /// </summary>
    public static string ExtractFinalAnswer(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return "";
        }

        int bestEnd = -1;
        foreach (string marker in AnswerMarkers)
        {
            int position = content.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (position >= 0)
            {
                int end = position + marker.Length;
                if (end > bestEnd)
                {
                    bestEnd = end;
                }
            }
        }

        if (bestEnd >= 0)
        {
            return content[bestEnd..].Trim();
        }

        string[] lines = content.Split('\n');
        for (int lineIndex = lines.Length - 1; lineIndex >= 0; lineIndex--)
        {
            string trimmed = lines[lineIndex].Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return "";
    }

    /// <summary>
    /// A form of an answer that can be compared: trimmed; sentence-ending punctuation at the end removed (any run of
    /// <c>。 . ! ！ ? ？ , ， ; ；</c>, also with spaces between); full-width digits <c>０</c>–<c>９</c> turned into <c>0</c>–<c>9</c>;
    /// lower case (invariant culture). <c>null</c> gives an empty string.
    /// </summary>
    public static string NormalizeAnswer(string? answer)
    {
        if (answer is null)
        {
            return "";
        }

        var builder = new StringBuilder(answer.Length);
        foreach (char character in answer)
        {
            if (character >= '\uFF10' && character <= '\uFF19')
            {
                builder.Append((char)('0' + (character - '\uFF10')));
            }
            else
            {
                builder.Append(character);
            }
        }

        string result = builder.ToString();
        while (result.Length > 0 && (result[^1] == ' ' || result[^1] == '\t' || Array.IndexOf(TrailingPunctuation, result[^1]) >= 0))
        {
            result = result[..^1];
        }

        result = result.Trim();
        return result.ToLowerInvariant();
    }
}
