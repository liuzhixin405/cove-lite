namespace AgentDemo.Core.Planning;

/// <summary>Progress of one plan step.</summary>
public enum PlanStepStatus
{
    /// <summary>Not started.</summary>
    Pending,

    /// <summary>Being worked on.</summary>
    InProgress,

    /// <summary>Finished successfully.</summary>
    Done,

    /// <summary>Tried and failed.</summary>
    Failed,

    /// <summary>Left out on purpose.</summary>
    Skipped
}

/// <summary>One step of a <see cref="Plan"/> (chapter 6).</summary>
public sealed class PlanStep
{
    /// <summary>Unique id within the plan, for example <c>1</c>.</summary>
    public required string Id { get; init; }

    /// <summary>What to do.</summary>
    public required string Description { get; init; }

    /// <summary>Ids of the steps that must be <see cref="PlanStepStatus.Done"/> before this one can start.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>The step's own acceptance criteria (the "sub-contract" of chapter 19); may be empty.</summary>
    public IReadOnlyList<string> AcceptanceCriteria { get; init; } = [];

    /// <summary>Current progress.</summary>
    public PlanStepStatus Status { get; set; } = PlanStepStatus.Pending;

    /// <summary>Result text once <see cref="PlanStepStatus.Done"/>.</summary>
    public string? Result { get; set; }

    /// <summary>Why the step failed once <see cref="PlanStepStatus.Failed"/>.</summary>
    public string? Error { get; set; }
}

/// <summary>A goal broken into ordered steps with dependencies (chapter 6, planning).</summary>
public sealed class Plan
{
    /// <summary>Creates a plan; the steps keep the given order.</summary>
    public Plan(string goal, IReadOnlyList<PlanStep> steps)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(steps);
        Goal = goal;
        Steps = steps.ToArray();
    }

    /// <summary>What the plan is for.</summary>
    public string Goal { get; }

    /// <summary>The steps, in plan order.</summary>
    public IReadOnlyList<PlanStep> Steps { get; }

    /// <summary><c>true</c> when every step is <see cref="PlanStepStatus.Done"/> or <see cref="PlanStepStatus.Skipped"/> (also for no steps).</summary>
    public bool IsComplete => Steps.All(step => step.Status is PlanStepStatus.Done or PlanStepStatus.Skipped);

    /// <summary>
    /// The <see cref="PlanStepStatus.Pending"/> steps whose dependencies are all <see cref="PlanStepStatus.Done"/>,
    /// in plan order.
    /// </summary>
    public IReadOnlyList<PlanStep> NextReadySteps()
    {
        var doneIds = Steps.Where(step => step.Status == PlanStepStatus.Done).Select(step => step.Id).ToHashSet();
        return Steps.Where(step => step.Status == PlanStepStatus.Pending && step.DependsOn.All(id => doneIds.Contains(id))).ToArray();
    }

    /// <summary>Marks a step done with its result; an unknown id throws <see cref="KeyNotFoundException"/>.</summary>
    public void MarkDone(string stepId, string result)
    {
        var step = FindStep(stepId);
        step.Status = PlanStepStatus.Done;
        step.Result = result;
        step.Error = null;
    }

    /// <summary>Marks a step failed with the reason; an unknown id throws <see cref="KeyNotFoundException"/>.</summary>
    public void MarkFailed(string stepId, string error)
    {
        var step = FindStep(stepId);
        step.Status = PlanStepStatus.Failed;
        step.Error = error;
    }

    /// <summary>
    /// A new plan with the same goal: the <see cref="PlanStepStatus.Done"/> steps of this plan (same order), followed by
    /// <paramref name="newSteps"/>. A new step whose id equals a kept step's id throws <see cref="ArgumentException"/>.
    /// </summary>
    public Plan ReplaceRemaining(IReadOnlyList<PlanStep> newSteps)
    {
        ArgumentNullException.ThrowIfNull(newSteps);
        var keptSteps = Steps.Where(step => step.Status == PlanStepStatus.Done).ToList();
        var keptIds = keptSteps.Select(step => step.Id).ToHashSet();
        foreach (var step in newSteps)
        {
            if (keptIds.Contains(step.Id))
            {
                throw new ArgumentException($"新步骤 id 与已完成的步骤重复：{step.Id}");
            }
        }
        return new Plan(Goal, [.. keptSteps, .. newSteps]);
    }

    /// <summary>
    /// The plan as text for the model, lines joined with <c>\n</c> and no newline at the end:
    /// <code>
    /// 目标：&lt;goal&gt;
    /// [x] 1. 读需求
    /// [ ] 2. 写代码（依赖：1）
    /// [!] 3. 跑测试（依赖：1, 2）（失败：编译错误）
    /// [-] 4. 写文档
    /// </code>
    /// Markers: Done <c>[x]</c>, Pending and InProgress <c>[ ]</c>, Failed <c>[!]</c>, Skipped <c>[-]</c>.
    /// The dependency part appears only when there are dependencies (ids joined with <c>", "</c>); the failure part
    /// only for a failed step with an error.
    /// </summary>
    public string Render()
    {
        var lines = new List<string> { $"目标：{Goal}" };
        foreach (var step in Steps)
        {
            var marker = step.Status switch
            {
                PlanStepStatus.Done => "[x]",
                PlanStepStatus.Failed => "[!]",
                PlanStepStatus.Skipped => "[-]",
                _ => "[ ]"
            };
            var line = $"{marker} {step.Id}. {step.Description}";
            if (step.DependsOn.Count > 0)
            {
                line += $"（依赖：{string.Join(", ", step.DependsOn)}）";
            }
            if (step.Status == PlanStepStatus.Failed && step.Error != null)
            {
                line += $"（失败：{step.Error}）";
            }
            lines.Add(line);
        }
        return string.Join("\n", lines);
    }

    private PlanStep FindStep(string stepId)
    {
        return Steps.FirstOrDefault(step => step.Id == stepId)
            ?? throw new KeyNotFoundException($"计划中没有步骤 {stepId}");
    }
}
