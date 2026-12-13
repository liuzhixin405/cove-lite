using AgentDemo.Core.Evaluation;

namespace AgentDemo.Core.Exploration;

/// <summary>Merges ideas that say nearly the same (chapter 21, proximity clustering).</summary>
public static class IdeaDeduplicator
{
    /// <summary>
    /// Looks at the ideas whose status is <see cref="IdeaStatus.Active"/> (the others are ignored). They are visited best first: higher
    /// <see cref="Idea.Rating"/> first, equal ratings by <see cref="Idea.Id"/> (ordinal). An idea whose <see cref="TextSimilarity.Jaccard"/> similarity to
    /// an idea that was kept is at least <paramref name="threshold"/> is merged: <c>Status = Merged</c>, <c>MergedInto</c> = the Id of the first such kept idea
    /// (in visiting order); every other idea is kept. Returns the kept ideas ordered by <see cref="Idea.Id"/> (ordinal).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="threshold"/> is not between 0 and 1.</exception>
    public static IReadOnlyList<Idea> Deduplicate(IReadOnlyList<Idea> ideas, double threshold = 0.8)
    {
        if (threshold < 0 || threshold > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "threshold must be between 0 and 1");
        }

        var visiting = ideas
            .Where(idea => idea.Status == IdeaStatus.Active)
            .OrderByDescending(idea => idea.Rating)
            .ThenBy(idea => idea.Id, StringComparer.Ordinal);

        var kept = new List<Idea>();
        foreach (var idea in visiting)
        {
            var twin = kept.FirstOrDefault(other => TextSimilarity.Jaccard(other.Text, idea.Text) >= threshold);
            if (twin == null)
            {
                kept.Add(idea);
            }
            else
            {
                idea.Status = IdeaStatus.Merged;
                idea.MergedInto = twin.Id;
            }
        }

        return kept.OrderBy(idea => idea.Id, StringComparer.Ordinal).ToList();
    }
}
