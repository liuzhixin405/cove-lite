using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Evaluation;

/// <summary>
/// Compares the tools a run called with the tools it should have called (chapter 19, trajectory evaluation).
/// <para>
/// Pairing used by <c>AnyOrderMatch</c>, <c>Precision</c> and <c>Recall</c>: for each expected call, in order, take the first real
/// call that is not yet used and <see cref="Matches"/>; the number of pairs is what the three methods count.
/// </para>
/// </summary>
public static class TrajectoryMatcher
{
    /// <summary>
    /// Whether the expected call <paramref name="expected"/> is met by the real call <paramref name="actual"/>: same tool name
    /// (ordinal), and when <c>expected.Arguments</c> is not null, every key of it appears in the real arguments
    /// (<c>ArgumentsJson</c>, a JSON object) with an equal value (<c>JsonNode.DeepEquals</c>). A real call whose arguments are not a JSON
    /// object never meets an expectation with arguments. Used by every method below.
    /// </summary>
    public static bool Matches(ExpectedToolCall expected, ToolCallRecord actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        if (!string.Equals(expected.Name, actual.Name, StringComparison.Ordinal))
        {
            return false;
        }

        if (expected.Arguments is null)
        {
            return true;
        }

        try
        {
            var parsed = JsonNode.Parse(actual.ArgumentsJson);
            if (parsed is not JsonObject actualObject)
            {
                return false;
            }

            foreach (var (key, expectedValue) in expected.Arguments)
            {
                if (!actualObject.TryGetPropertyValue(key, out var actualValue) ||
                    !JsonNode.DeepEquals(expectedValue, actualValue))
                {
                    return false;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The two lists have the same length and every pair matches.</summary>
    public static bool ExactMatch(IReadOnlyList<ExpectedToolCall> expected, IReadOnlyList<ToolCallRecord> actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        if (expected.Count != actual.Count)
        {
            return false;
        }

        for (int i = 0; i < expected.Count; i++)
        {
            if (!Matches(expected[i], actual[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The expected calls are a subsequence of the real calls: they appear in this order, other calls may be in between. An empty expectation is always met.</summary>
    public static bool InOrderMatch(IReadOnlyList<ExpectedToolCall> expected, IReadOnlyList<ToolCallRecord> actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        int next = 0;
        for (int i = 0; i < actual.Count && next < expected.Count; i++)
        {
            if (Matches(expected[next], actual[i]))
            {
                next++;
            }
        }

        return next == expected.Count;
    }

    /// <summary>
    /// Every expected call is matched by a different real call (counted as a multiset: expecting <c>read</c> twice needs two reads),
    /// in any order. An empty expectation is always met.
    /// </summary>
    public static bool AnyOrderMatch(IReadOnlyList<ExpectedToolCall> expected, IReadOnlyList<ToolCallRecord> actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        return CountPairs(expected, actual) == expected.Count;
    }

    /// <summary>
    /// Of the real calls, the share that is expected (each expected call can be used once). No real calls: 1 when nothing was
    /// expected either, otherwise 0.
    /// </summary>
    public static double Precision(IReadOnlyList<ExpectedToolCall> expected, IReadOnlyList<ToolCallRecord> actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        if (actual.Count == 0)
        {
            return expected.Count == 0 ? 1.0 : 0.0;
        }

        return (double)CountPairs(expected, actual) / actual.Count;
    }

    /// <summary>Of the expected calls, the share that was made (each real call can be used once). Nothing expected: 1.</summary>
    public static double Recall(IReadOnlyList<ExpectedToolCall> expected, IReadOnlyList<ToolCallRecord> actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        if (expected.Count == 0)
        {
            return 1.0;
        }

        return (double)CountPairs(expected, actual) / expected.Count;
    }

    /// <summary>Whether a real call to <paramref name="toolName"/> (ordinal) exists (chapter 19, single tool use).</summary>
    public static bool UsedTool(IReadOnlyList<ToolCallRecord> actual, string toolName)
    {
        ArgumentNullException.ThrowIfNull(actual);

        return actual.Any(call => string.Equals(call.Name, toolName, StringComparison.Ordinal));
    }

    /// <summary>
    /// Counts how many expected calls can be paired with distinct actual calls using <see cref="Matches"/>.
    /// For each expected call, in order, takes the first unused actual call that matches.
    /// </summary>
    private static int CountPairs(IReadOnlyList<ExpectedToolCall> expected, IReadOnlyList<ToolCallRecord> actual)
    {
        bool[] used = new bool[actual.Count];
        int pairs = 0;

        for (int i = 0; i < expected.Count; i++)
        {
            for (int j = 0; j < actual.Count; j++)
            {
                if (!used[j] && Matches(expected[i], actual[j]))
                {
                    used[j] = true;
                    pairs++;
                    break;
                }
            }
        }

        return pairs;
    }
}
