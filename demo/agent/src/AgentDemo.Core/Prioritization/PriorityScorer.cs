namespace AgentDemo.Core.Prioritization;

/// <summary>Works out how much a task should be done first (chapter 20).</summary>
public static class PriorityScorer
{
    /// <summary>Words that make a task <see cref="Priority.P0"/>.</summary>
    public static readonly IReadOnlyList<string> UrgentKeywords = ["紧急", "ASAP", "关键", "urgent", "critical"];

    /// <summary>Words that make a task <see cref="Priority.P2"/>.</summary>
    public static readonly IReadOnlyList<string> LowKeywords = ["有空", "以后再说", "低优先级", "someday", "low priority"];

    /// <summary>
    /// <see cref="Priority.P0"/> when the description contains an urgent keyword (ignoring case); otherwise
    /// <see cref="Priority.P2"/> when it contains a low keyword; otherwise <see cref="Priority.P1"/>. Urgent wins over low.
    /// </summary>
    public static Priority InferPriority(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return Priority.P1;
        }

        if (UrgentKeywords.Any(keyword => description.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
        {
            return Priority.P0;
        }

        if (LowKeywords.Any(keyword => description.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
        {
            return Priority.P2;
        }

        return Priority.P1;
    }

    /// <summary>
    /// The score of an item: base of the priority (P0 100, P1 50, P2 10) + importance × 5 + (number of items in
    /// <paramref name="all"/> that are not done and list this item in <c>DependsOn</c>) × 8 − effort × 2 + deadline bonus
    /// (a deadline at or before <paramref name="now"/> 40; within 24 hours 30; within 72 hours 10; later or none 0).
    /// </summary>
    public static double Score(WorkItem item, IReadOnlyCollection<WorkItem> all, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(all);

        double baseScore = item.Priority switch
        {
            Priority.P0 => 100,
            Priority.P1 => 50,
            Priority.P2 => 10,
            _ => 0
        };

        int dependents = all.Count(other => other.Status != WorkStatus.Done && other.DependsOn.Contains(item.Id, StringComparer.Ordinal));

        double deadlineBonus = 0;
        if (item.Deadline.HasValue)
        {
            TimeSpan remaining = item.Deadline.Value - now;
            if (remaining <= TimeSpan.Zero)
            {
                deadlineBonus = 40;
            }
            else if (remaining <= TimeSpan.FromHours(24))
            {
                deadlineBonus = 30;
            }
            else if (remaining <= TimeSpan.FromHours(72))
            {
                deadlineBonus = 10;
            }
        }

        return baseScore + item.Importance * 5 + dependents * 8 - item.Effort * 2 + deadlineBonus;
    }
}
