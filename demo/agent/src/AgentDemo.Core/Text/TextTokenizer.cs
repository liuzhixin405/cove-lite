namespace AgentDemo.Core.Text;

/// <summary>
/// Splits text into search tokens for Latin and CJK text. Shared by BM25 retrieval,
/// memory search and text similarity metrics.
/// </summary>
public static class TextTokenizer
{
    /// <summary>
    /// Returns all tokens in order of appearance, duplicates included.
    /// Latin letters and digits form lower-case words; CJK characters form overlapping two-character pairs
    /// (a single CJK character on its own becomes a one-character token); everything else separates tokens.
    /// </summary>
    /// <param name="text">Text to split; <c>null</c> or empty gives an empty list.</param>
    public static IReadOnlyList<string> Tokenize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<string>();
        }

        var tokens = new List<string>();
        var latinSegment = new List<char>();
        var cjkSegment = new List<char>();

        void FlushLatin()
        {
            if (latinSegment.Count > 0)
            {
                tokens.Add(new string(latinSegment.ToArray()).ToLowerInvariant());
                latinSegment.Clear();
            }
        }

        void FlushCjk()
        {
            if (cjkSegment.Count == 1)
            {
                tokens.Add(cjkSegment[0].ToString());
            }
            else if (cjkSegment.Count > 1)
            {
                for (var i = 0; i < cjkSegment.Count - 1; i++)
                {
                    tokens.Add(new string(new[] { cjkSegment[i], cjkSegment[i + 1] }));
                }
            }
            cjkSegment.Clear();
        }

        foreach (var character in text)
        {
            if (IsLatinOrDigit(character))
            {
                FlushCjk();
                latinSegment.Add(character);
            }
            else if (IsCjk(character))
            {
                FlushLatin();
                cjkSegment.Add(character);
            }
            else
            {
                FlushLatin();
                FlushCjk();
            }
        }

        FlushLatin();
        FlushCjk();

        return tokens;
    }

    /// <summary>Returns the distinct tokens of <paramref name="text"/>.</summary>
    public static IReadOnlySet<string> UniqueTokens(string? text) =>
        new HashSet<string>(Tokenize(text));

    private static bool IsLatinOrDigit(char character) =>
        (character >= 'A' && character <= 'Z') ||
        (character >= 'a' && character <= 'z') ||
        (character >= '0' && character <= '9');

    private static bool IsCjk(char character) =>
        (character >= '\u4E00' && character <= '\u9FFF') ||
        (character >= '\u3400' && character <= '\u4DBF');
}
