using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Reasoning;

/// <summary>The best path a tree search found.</summary>
/// <param name="Steps">The thoughts of the path, first to last.</param>
/// <param name="Score">The score of the whole path (0 to 1).</param>
/// <param name="Expansions">How many times candidates were asked for (the root counts).</param>
public sealed record ThoughtPath(IReadOnlyList<string> Steps, double Score, int Expansions);

/// <summary>
/// Searches several lines of thought level by level and keeps only the best (chapter 17, tree of thought): a beam search.
/// </summary>
public sealed class TreeOfThought
{
    /// <summary>
    /// Creates the search.
    /// </summary>
    /// <param name="expand">Gives up to <c>branches</c> candidate next thoughts for a path text.</param>
    /// <param name="score">Rates a path text from 0 to 1.</param>
    /// <param name="breadth">How many paths are kept per level, and how many candidates are asked for (at least 1).</param>
    /// <param name="depth">How many levels are searched (at least 1).</param>
    /// <param name="pruneBelow">Paths with a lower score are not expanded further.</param>
    public TreeOfThought(
        Func<string, int, CancellationToken, Task<IReadOnlyList<string>>> expand,
        Func<string, CancellationToken, Task<double>> score,
        int breadth,
        int depth,
        double pruneBelow)
    {
        ArgumentNullException.ThrowIfNull(expand);
        ArgumentNullException.ThrowIfNull(score);
        ArgumentOutOfRangeException.ThrowIfLessThan(breadth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        _expand = expand;
        _score = score;
        _breadth = breadth;
        _depth = depth;
        _pruneBelow = pruneBelow;
    }

    /// <summary>
    /// The path text is the problem, and below it each step of the path on its own line (<c>problem</c> alone for the root).
    /// Level 1 expands the root; each later level expands every path that was kept. For each path, at most
    /// <c>breadth</c> candidates are taken (the first ones); each candidate makes a new path that is scored. After a level the
    /// paths with a score below <c>pruneBelow</c> are dropped, then the <c>breadth</c> best (equal scores: the one generated
    /// first) are kept for the next level, ordered best first (that is the order in which they are expanded). The search ends after <c>depth</c> levels or when no path is kept. The result is the
    /// best path of the last level that kept any; when every path of some level was pruned, it is the best path scored so far
    /// (equal scores: the one generated first). A problem for which the root gives no candidate returns a path
    /// with no steps and score 0.
    /// </summary>
    public async Task<ThoughtPath> SearchAsync(string problem, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(problem);
        var frontier = new List<Node> { new Node([], 0, -1) };
        Node? best = null;
        Node? lastLevelBest = null;
        int expansions = 0;
        int order = 0;
        for (int level = 1; level <= _depth; level++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (generated, expansionCount) = await ExpandAndScoreLevelAsync(problem, frontier, order, cancellationToken);
            expansions += expansionCount;
            order += generated.Count;
            foreach (var node in generated)
            {
                if (best is null || node.Score > best.Score)
                {
                    best = node;
                }
            }
            var kept = generated
                .Where(node => node.Score >= _pruneBelow)
                .OrderByDescending(node => node.Score)
                .ThenBy(node => node.Order)
                .Take(_breadth)
                .ToList();
            if (kept.Count == 0)
            {
                break;
            }
            frontier = kept;
            lastLevelBest = kept[0];
        }
        var result = lastLevelBest ?? best;
        return result is not null
            ? new ThoughtPath(result.Steps, result.Score, expansions)
            : new ThoughtPath([], 0, expansions);
    }

    private readonly Func<string, int, CancellationToken, Task<IReadOnlyList<string>>> _expand;
    private readonly Func<string, CancellationToken, Task<double>> _score;
    private readonly int _breadth;
    private readonly int _depth;
    private readonly double _pruneBelow;

    private record Node(IReadOnlyList<string> Steps, double Score, int Order);

    private static string PathText(string problem, IReadOnlyList<string> steps)
    {
        return steps.Count == 0 ? problem : problem + "\n" + string.Join("\n", steps);
    }

    private async Task<(List<Node> Generated, int ExpansionCount)> ExpandAndScoreLevelAsync(
        string problem, IReadOnlyList<Node> frontier, int startOrder, CancellationToken cancellationToken)
    {
        var generated = new List<Node>();
        int expansions = 0;
        int order = startOrder;
        foreach (var node in frontier)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = await _expand(PathText(problem, node.Steps), _breadth, cancellationToken);
            expansions++;
            foreach (var candidate in candidates.Take(_breadth))
            {
                var steps = node.Steps.Append(candidate).ToList();
                var score = await _score(PathText(problem, steps), cancellationToken);
                generated.Add(new Node(steps, score, order++));
            }
        }
        return (generated, expansions);
    }
}

/// <summary>Model-based <c>expand</c> and <c>score</c> functions for <see cref="TreeOfThought"/>.</summary>
public static class LlmThoughtFunctions
{
    /// <summary>
    /// An expand function: one call (<c>JsonMode</c>, temperature 0.8) with the user message
    /// <c>问题与已有思路：\n&lt;path text&gt;\n\n请给出 &lt;branches&gt; 个不同的下一步思路，只输出 JSON：{"thoughts":["…"]}</c>; the strings of
    /// <c>thoughts</c> (trimmed, blank ones dropped) are the candidates; a reply that cannot be read gives no candidates.
    /// </summary>
    public static Func<string, int, CancellationToken, Task<IReadOnlyList<string>>> CreateExpand(IChatModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return async (pathText, branches, cancellationToken) =>
        {
            var request = new ChatRequest
            {
                Messages = [ChatMessage.User($"问题与已有思路：\n{pathText}\n\n请给出 {branches} 个不同的下一步思路，只输出 JSON：{{\"thoughts\":[\"…\"]}}")],
                JsonMode = true,
                Temperature = 0.8
            };
            var response = await model.CompleteAsync(request, cancellationToken);
            try
            {
                var node = JsonNode.Parse(response.Content);
                if (node is not JsonObject reply || reply["thoughts"] is not JsonArray array)
                {
                    return Array.Empty<string>();
                }
                return array
                    .OfType<JsonValue>()
                    .Select(item => item.GetValue<string>().Trim())
                    .Where(text => text.Length > 0)
                    .ToList();
            }
            catch
            {
                return Array.Empty<string>();
            }
        };
    }

    /// <summary>
    /// A score function: one call (temperature 0) with the user message
    /// <c>请给下面的思路打分，0 表示毫无希望，1 表示几乎已解决。只回答一个 0 到 1 之间的数字。\n&lt;path text&gt;</c>; the first number in the reply
    /// (after removing thinking) is the score, limited to 0–1; no number gives 0.
    /// </summary>
    public static Func<string, CancellationToken, Task<double>> CreateScore(IChatModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return async (pathText, cancellationToken) =>
        {
            var request = new ChatRequest
            {
                Messages = [ChatMessage.User($"请给下面的思路打分，0 表示毫无希望，1 表示几乎已解决。只回答一个 0 到 1 之间的数字。\n{pathText}")],
                Temperature = 0
            };
            var response = await model.CompleteAsync(request, cancellationToken);
            var text = ReasoningText.StripThinking(response.Content);
            var match = Regex.Match(text, "[0-9]+(?:\\.[0-9]+)?");
            if (!match.Success)
            {
                return 0.0;
            }
            var value = double.Parse(match.Value, CultureInfo.InvariantCulture);
            return Math.Clamp(value, 0.0, 1.0);
        };
    }
}
