using AgentDemo.Core.Models;

namespace AgentDemo.Core.Engine;

/// <summary>
/// Implements the Planning pattern: decompose a task into steps before execution.
/// </summary>
public class Planner
{
    /// <summary>
    /// Create a plan from a task description and optional LLM-generated steps.
    /// </summary>
    public AgentPlan CreatePlan(string taskDescription, IEnumerable<string>? stepDescriptions = null)
    {
        var plan = new AgentPlan { TaskDescription = taskDescription };

        if (stepDescriptions != null)
        {
            int i = 0;
            foreach (var desc in stepDescriptions)
            {
                plan.Steps.Add(new PlanStep { Index = i++, Description = desc });
            }
        }
        else
        {
            // Default: single-step plan
            plan.Steps.Add(new PlanStep { Index = 0, Description = taskDescription });
        }

        return plan;
    }

    /// <summary>
    /// Mark the current step as in-progress.
    /// </summary>
    public void StartCurrentStep(AgentPlan plan)
    {
        if (!plan.IsCompleted)
            plan.Steps[plan.CurrentStepIndex].Status = StepStatus.InProgress;
    }

    /// <summary>
    /// Mark the current step as completed and advance.
    /// </summary>
    public void CompleteCurrentStep(AgentPlan plan, string? result = null)
    {
        if (!plan.IsCompleted)
        {
            var step = plan.Steps[plan.CurrentStepIndex];
            step.Status = StepStatus.Completed;
            step.Result = result;
            plan.CurrentStepIndex++;
        }
    }

    /// <summary>
    /// Mark the current step as failed and advance.
    /// </summary>
    public void FailCurrentStep(AgentPlan plan, string error)
    {
        if (!plan.IsCompleted)
        {
            var step = plan.Steps[plan.CurrentStepIndex];
            step.Status = StepStatus.Failed;
            step.Result = error;
            plan.CurrentStepIndex++;
        }
    }
}
