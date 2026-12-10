namespace AgentDemo.Core.Models;

/// <summary>
/// Represents a plan with steps to accomplish a task.
/// Implements the Planning pattern from Agentic Design Patterns.
/// </summary>
public class AgentPlan
{
    public string TaskDescription { get; set; } = string.Empty;
    public List<PlanStep> Steps { get; set; } = new();
    public int CurrentStepIndex { get; set; }
    public bool IsCompleted => CurrentStepIndex >= Steps.Count;

    public PlanStep? CurrentStep =>
        CurrentStepIndex >= 0 && CurrentStepIndex < Steps.Count ? Steps[CurrentStepIndex] : null;
}

public class PlanStep
{
    public int Index { get; set; }
    public string Description { get; set; } = string.Empty;
    public StepStatus Status { get; set; } = StepStatus.Pending;
    public string? Result { get; set; }
}

public enum StepStatus
{
    Pending,
    InProgress,
    Completed,
    Failed
}
