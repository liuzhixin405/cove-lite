namespace AgentDemo.Core.Prioritization;

/// <summary>How urgent a work item is.</summary>
public enum Priority
{
    /// <summary>Do first.</summary>
    P0,

    /// <summary>Normal.</summary>
    P1,

    /// <summary>When there is time.</summary>
    P2
}

/// <summary>Where a work item stands.</summary>
public enum WorkStatus
{
    /// <summary>Not started.</summary>
    Open,

    /// <summary>Being worked on.</summary>
    InProgress,

    /// <summary>Finished.</summary>
    Done
}

/// <summary>A task in the queue (chapter 20, prioritisation).</summary>
public sealed record WorkItem
{
    /// <summary>Id such as <c>TASK-001</c>.</summary>
    public required string Id { get; init; }

    /// <summary>What to do.</summary>
    public required string Description { get; init; }

    /// <summary>Urgency.</summary>
    public Priority Priority { get; init; } = Priority.P1;

    /// <summary>How much it matters, 1 (little) to 5 (a lot).</summary>
    public int Importance { get; init; } = 3;

    /// <summary>How much work it is, 1 (little) to 5 (a lot).</summary>
    public int Effort { get; init; } = 3;

    /// <summary>When it must be done, if there is a deadline.</summary>
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>Ids of the items that must be done first.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>Where it stands.</summary>
    public WorkStatus Status { get; init; } = WorkStatus.Open;

    /// <summary>Who does it.</summary>
    public string AssignedTo { get; init; } = "worker-a";
}
