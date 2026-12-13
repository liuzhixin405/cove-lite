using AgentDemo.Core.Text;

namespace AgentDemo.Core.Evaluation;

/// <summary>Text metrics for evaluation (chapter 19: exact match, edit distance, token overlap, keyword coverage).</summary>
public static class TextSimilarity
{
    /// <summary>
    /// Whether the two texts are equal after trimming white space at both ends, ignoring case (ordinal, invariant).
    /// <c>null</c> counts as an empty text.
    /// </summary>
    public static bool ExactMatch(string? expected, string? actual)
    {
        return string.Equals((expected ?? "").Trim(), (actual ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The number of single-character insertions, deletions and replacements that turn <paramref name="a"/> into <paramref name="b"/>.
    /// Characters are UTF-16 code units, case counts. Uses two rows instead of a full table. <c>null</c> counts as empty.
    /// <c>LevenshteinDistance("kitten","sitting") == 3</c>.
    /// </summary>
    public static int LevenshteinDistance(string? a, string? b)
    {
        string source = a ?? "";
        string target = b ?? "";
        int[] previous = new int[target.Length + 1];
        int[] current = new int[target.Length + 1];
        for (int j = 0; j <= target.Length; j++)
        {
            previous[j] = j;
        }
        for (int i = 1; i <= source.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= target.Length; j++)
            {
                int cost = source[i - 1] == target[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[target.Length];
    }

    /// <summary>
    /// <c>1 - distance / max(length of a, length of b)</c>. Two empty texts give 1; one empty and one not gives 0.
    /// </summary>
    public static double LevenshteinSimilarity(string? a, string? b)
    {
        int longest = Math.Max((a ?? "").Length, (b ?? "").Length);
        if (longest == 0)
        {
            return 1;
        }
        return 1.0 - (double)LevenshteinDistance(a, b) / longest;
    }

    /// <summary>
    /// Size of the intersection divided by the size of the union of <c>TextTokenizer.UniqueTokens(a)</c> and
    /// <c>TextTokenizer.UniqueTokens(b)</c>. Two texts without tokens give 1; one with and one without gives 0.
    /// <c>Jaccard("a b c","b c d") == 0.5</c>.
    /// </summary>
    public static double Jaccard(string? a, string? b)
    {
        IReadOnlySet<string> left = TextTokenizer.UniqueTokens(a);
        IReadOnlySet<string> right = TextTokenizer.UniqueTokens(b);
        if (left.Count == 0 && right.Count == 0)
        {
            return 1;
        }
        int intersectionCount = left.Count(right.Contains);
        return (double)intersectionCount / (left.Count + right.Count - intersectionCount);
    }

    /// <summary>
    /// The share of <paramref name="keywords"/> that occur in <paramref name="actual"/> (ignoring case, as substrings). An empty
    /// keyword list gives 1; a blank keyword counts as found. <c>null</c> <paramref name="actual"/> counts as empty.
    /// </summary>
    public static double KeywordCoverage(IReadOnlyList<string> keywords, string? actual)
    {
        if (keywords.Count == 0)
        {
            return 1;
        }
        string text = actual ?? "";
        int foundCount = 0;
        foreach (string keyword in keywords)
        {
            if (string.IsNullOrWhiteSpace(keyword) || text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                foundCount++;
            }
        }
        return (double)foundCount / keywords.Count;
    }
}
