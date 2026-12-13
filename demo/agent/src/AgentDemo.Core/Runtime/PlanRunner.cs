using System.Text;
using System.Text.Json.Nodes;
using AgentDemo.Core.Goals;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Planning;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Runtime;

/// <summary>
/// Plan-and-execute (chapter 6): the model writes a plan, the user approves it, and each step runs as its own
/// <see cref="AgentRuntime"/> run that sees the plan and the results so far. When a step fails, the unfinished part
/// of the plan is rewritten (at most <c>Runtime.MaxReplans</c> times).
/// </summary>
public sealed class PlanRunner
{
    /// <summary>Agent name in the trace events.</summary>
    public const string TraceAgentName = "plan_runner";

    /// <summary>Longest result of an earlier step that is repeated in the prompt of a later step.</summary>
    private const int MaxResultCharactersInPrompt = 800;

    private readonly AgentRuntimeDependencies _dependencies;
    private readonly AgentRuntime _runtime;
    private readonly PromptLibrary _prompts;
    private readonly GoalMonitor? _stepAcceptance;

    /// <summary>Creates the runner.</summary>
    /// <param name="dependencies">Model, options, user, trace; the same ones the step runs use.</param>
    /// <param name="runtime">Runs one step.</param>
    /// <param name="prompts">Supplies the <c>planner</c> and <c>replanner</c> templates.</param>
    /// <param name="stepAcceptance">
    /// Checks the acceptance criteria of a step (the sub-contract of chapter 19) with its LLM judge; <c>null</c> only puts the
    /// criteria into the step prompt and does not check them.
    /// </param>
    public PlanRunner(AgentRuntimeDependencies dependencies, AgentRuntime runtime, PromptLibrary prompts, GoalMonitor? stepAcceptance = null)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(prompts);
        _dependencies = dependencies;
        _runtime = runtime;
        _prompts = prompts;
        _stepAcceptance = stepAcceptance;
    }

    /// <summary>
    /// Plans and runs <paramref name="request"/>. The result is <see cref="RunStatus.Completed"/> when every step
    /// is done, <see cref="RunStatus.Cancelled"/> when the user rejects the plan or the caller cancels, and
    /// <see cref="RunStatus.Failed"/> when a step keeps failing after the allowed re-plans. A step that ends
    /// <see cref="RunStatus.Escalated"/>, <see cref="RunStatus.Blocked"/> or <see cref="RunStatus.BudgetExceeded"/>
    /// stops the whole plan with that status. With a step-acceptance monitor, a completed step that has acceptance criteria is
    /// checked; when the check fails the step is done once more with the feedback, and when that also fails the step counts
    /// as failed (reason <c>acceptance_failed: …</c>), which leads to a re-plan like any other step failure.
    /// </summary>
    public async Task<RunResult> RunAsync(RunRequest request, CancellationToken cancellationToken)
    {
        var run = new PlanRun(request, _dependencies, TraceAgentName);
        run.Tracer.Write(TraceKinds.RunStart, new JsonObject
        {
            ["task"] = request.Task,
            ["mode"] = "plan",
            ["parent_run_id"] = request.ParentRunId
        });

        RunResult result;
        try
        {
            result = await RunPlanAsync(run, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = run.Finish(RunStatus.Cancelled, "", "cancelled");
        }
        catch (ModelCallException exception)
        {
            run.Tracer.Write(TraceKinds.Error, new JsonObject { ["message"] = exception.Message });
            result = run.Finish(RunStatus.Failed, "", $"model_error: {exception.Message}");
        }
        catch (Exception exception)
        {
            // A missing prompt file, a broken hook or a replay script that ran out must still end the run properly.
            var description = $"{exception.GetType().Name}: {exception.Message}";
            run.Tracer.Write(TraceKinds.Error, new JsonObject { ["event"] = "internal_error", ["message"] = description });
            result = run.Finish(RunStatus.Failed, "", $"internal_error: {description}");
        }

        run.Tracer.Write(TraceKinds.RunEnd, new JsonObject
        {
            ["status"] = result.Status.ToString(),
            ["stop_reason"] = result.StopReason,
            ["turns"] = result.Turns,
            ["total_tokens"] = result.Usage.TotalTokens
        });
        return result;
    }

    private async Task<RunResult> RunPlanAsync(PlanRun run, CancellationToken cancellationToken)
    {
        var request = run.Request;

        // The planner is the first model to see the task, before any step run with its own input check.
        var inputVerdict = request.InputAlreadyChecked
            ? null
            : await InputGuardStep.CheckAsync(_dependencies, run.Tracer, request.Task, cancellationToken);
        if (inputVerdict is { Allowed: false })
        {
            return run.Finish(RunStatus.Blocked, "", inputVerdict.Reason) with { TaskRefused = true };
        }
        // The planner is outside AgentRuntime, which retries only its own calls; without this one 503 would end the plan. Its tokens
        // count against the budget of the plan and are part of the plan's usage.
        var countedPlannerModel = new UsageRecordingChatModel(_dependencies.ResolveModel(request.ModelTier), run.RecordHelperCall);
        var plannerModel = new RetryingChatModel(
            countedPlannerModel,
            _dependencies.Options.Runtime.ModelRetry.CreatePolicy(_dependencies.Delay, _dependencies.Random));
        var planner = new LlmPlanner(plannerModel, _prompts, _dependencies.Trace, run.RunId);
        var plan = await planner.CreatePlanAsync(request.Task, [], cancellationToken);

        if (!await IsPlanApprovedAsync(plan, run, cancellationToken))
        {
            return run.Finish(RunStatus.Cancelled, "", "plan_denied");
        }

        var replansDone = 0;
        while (!plan.IsComplete)
        {
            var step = plan.NextReadySteps().FirstOrDefault();
            if (step == null)
            {
                return run.Finish(RunStatus.Failed, "", "plan_stuck: no step is ready but the plan is not complete");
            }

            step.Status = PlanStepStatus.InProgress;
            var outcome = await RunStepAsync(run, BuildStepRequest(request, plan, step, run.RunId, run.Budget), step, cancellationToken);
            if (outcome.Kind == StepOutcomeKind.Done)
            {
                plan.MarkDone(step.Id, outcome.Result.FinalAnswer);
                run.WritePlanEvent("step_done", step.Id);
                continue;
            }

            if (outcome.Kind == StepOutcomeKind.StopsThePlan)
            {
                // Cancelled, Escalated, Blocked and BudgetExceeded are not step failures that a new plan could fix.
                return run.Finish(outcome.Result.Status, outcome.Result.FinalAnswer, $"step_{step.Id}: {outcome.Result.StopReason}");
            }

            var failureReason = outcome.FailureReason!;
            plan.MarkFailed(step.Id, failureReason);
            run.WritePlanEvent("step_failed", step.Id, failureReason);

            if (replansDone >= _dependencies.Options.Runtime.MaxReplans)
            {
                return run.Finish(RunStatus.Failed, "", $"replans_exhausted: step {step.Id} failed: {failureReason}");
            }

            replansDone++;
            plan = await planner.ReplanAsync(plan, step.Id, failureReason, cancellationToken);
            _dependencies.User.Notify("计划已调整：\n" + plan.Render());
        }

        return run.Finish(RunStatus.Completed, SummarizeResults(plan), null);
    }

    /// <summary>
    /// Runs one step and decides what it means for the plan. A completed step with acceptance criteria is checked by the
    /// step-acceptance monitor (each criterion is a statement for its LLM judge); when the check fails, the step runs once more
    /// with the feedback and the earlier result and is checked again. A step that still does not pass counts as failed.
    /// </summary>
    private async Task<StepOutcome> RunStepAsync(PlanRun run, RunRequest stepRequest, PlanStep step, CancellationToken cancellationToken)
    {
        var firstResult = await _runtime.RunAsync(stepRequest, cancellationToken);
        run.AddStepResult(firstResult);
        if (firstResult.Status != RunStatus.Completed || _stepAcceptance == null || step.AcceptanceCriteria.Count == 0)
        {
            return StepOutcome.From(firstResult);
        }

        var criteria = step.AcceptanceCriteria
            .Select(criterion => new SuccessCriterion(criterion, CriterionKind.LlmJudge, Expected: criterion))
            .ToList();
        var goal = new Goal(step.Description, criteria, MaxIterations: 1);
        var firstEvaluation = await _stepAcceptance.EvaluateAsync(goal, firstResult.FinalAnswer, cancellationToken);
        RecordAcceptanceUsage(run, firstEvaluation);
        if (firstEvaluation.Met)
        {
            run.WritePlanEvent("step_accepted", step.Id);
            return StepOutcome.From(firstResult);
        }

        run.WritePlanEvent("step_rejected", step.Id, firstEvaluation.Feedback);
        var retryRequest = stepRequest with
        {
            Task = stepRequest.Task
                + "\n\n上一次的结果没有通过验收。\n"
                + $"{GoalDrivenLoop.UnmetHeading}\n{firstEvaluation.Feedback}\n"
                + $"{GoalDrivenLoop.PreviousOutputHeading}\n{Shorten(firstResult.FinalAnswer)}"
        };
        var retryResult = await _runtime.RunAsync(retryRequest, cancellationToken);
        run.AddStepResult(retryResult);
        if (retryResult.Status != RunStatus.Completed)
        {
            return StepOutcome.From(retryResult);
        }

        var retryEvaluation = await _stepAcceptance.EvaluateAsync(goal, retryResult.FinalAnswer, cancellationToken);
        RecordAcceptanceUsage(run, retryEvaluation);
        if (retryEvaluation.Met)
        {
            run.WritePlanEvent("step_accepted", step.Id);
            return StepOutcome.From(retryResult);
        }

        run.WritePlanEvent("step_rejected", step.Id, retryEvaluation.Feedback);
        return new StepOutcome(StepOutcomeKind.Failed, retryResult, $"acceptance_failed: {string.Join("、", retryEvaluation.Unmet)}");
    }

    /// <summary>
    /// Counts the judge's work of a step acceptance in the plan's budget and usage: one model call when it used tokens (an
    /// acceptance with only file or command criteria made no model call).
    /// </summary>
    private static void RecordAcceptanceUsage(PlanRun run, GoalEvaluation evaluation)
    {
        if (evaluation.Usage.TotalTokens > 0)
        {
            run.RecordHelperCall(evaluation.Usage);
        }
    }

    /// <summary>
    /// The question that shows <paramref name="plan"/> to the user and asks whether it may run (also used by the <c>plan</c>
    /// command). The plan's text goes through <paramref name="outputGuard"/> when there is one.
    /// </summary>
    public static ApprovalRequest CreateApprovalRequest(Plan plan, OutputGuard? outputGuard)
    {
        ArgumentNullException.ThrowIfNull(plan);

        // The plan is model output shown to the user: it goes through the output guard like an answer.
        string Clean(string text) => outputGuard?.Check(text, systemPrompt: null).Text ?? text;
        return new ApprovalRequest(
            ToolName: "plan",
            Risk: ToolRisk.Write,
            Summary: "按下面的计划执行？\n" + Clean(plan.Render()),
            ArgumentsJson: new JsonObject { ["goal"] = Clean(plan.Goal) }.ToJsonString());
    }

    /// <summary>Shows the plan to the user (unless approvals are switched off) and returns whether it may run.</summary>
    private async Task<bool> IsPlanApprovedAsync(Plan plan, PlanRun run, CancellationToken cancellationToken)
    {
        if (_dependencies.AutoApprove)
        {
            run.WritePlanEvent("plan_approved", stepId: null, detail: "auto_approve");
            return true;
        }

        var answer = await _dependencies.User.RequestApprovalAsync(CreateApprovalRequest(plan, _dependencies.OutputGuard), cancellationToken);

        var approved = answer != ApprovalAnswer.Deny;
        run.WritePlanEvent(approved ? "plan_approved" : "plan_denied", stepId: null);
        return approved;
    }

    /// <summary>The task of one step run: the whole plan, what is done so far, and the one step to do now.</summary>
    private static RunRequest BuildStepRequest(RunRequest request, Plan plan, PlanStep step, string planRunId, IRunBudget planBudget)
    {
        var prompt = new StringBuilder();
        prompt.Append("总目标：").Append(plan.Goal).Append("\n\n");
        prompt.Append("计划（[x] 已完成，[ ] 未开始）：\n").Append(plan.Render()).Append("\n\n");

        var doneSteps = plan.Steps.Where(other => other.Status == PlanStepStatus.Done).ToList();
        if (doneSteps.Count > 0)
        {
            prompt.Append("已完成步骤的结果：\n");
            foreach (var doneStep in doneSteps)
            {
                prompt.Append($"- {doneStep.Id}. {doneStep.Description}：{Shorten(doneStep.Result)}\n");
            }

            prompt.Append('\n');
        }

        prompt.Append($"现在只做步骤 {step.Id}：{step.Description}\n");
        if (step.AcceptanceCriteria.Count > 0)
        {
            prompt.Append("验收标准：\n");
            foreach (var criterion in step.AcceptanceCriteria)
            {
                prompt.Append($"- {criterion}\n");
            }
        }

        var stepTask = prompt.ToString() + "做完后用一两句话说明结果，不要去做其它步骤。";

        // Everything else of the request (session, tools, tier, earlier chat messages) applies to every step; the step run points
        // back to the plan run in the trace.
        return request with { Task = stepTask, ParentRunId = planRunId, Budget = planBudget };
    }

    private static string Shorten(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        return text.Length <= MaxResultCharactersInPrompt ? text : text[..MaxResultCharactersInPrompt] + "…";
    }

    /// <summary>The final answer of a finished plan: one line per step with its result.</summary>
    private static string SummarizeResults(Plan plan)
    {
        var lines = plan.Steps.Select(step => $"{step.Id}. {step.Description}：{step.Result}");
        return string.Join("\n", lines);
    }

    private enum StepOutcomeKind
    {
        /// <summary>The step is done (and accepted, when it has criteria and a monitor).</summary>
        Done,

        /// <summary>The step failed in a way a new plan may fix: re-plan.</summary>
        Failed,

        /// <summary>The step ended in a way no new plan can fix (cancelled, escalated, blocked, out of budget): stop.</summary>
        StopsThePlan
    }

    /// <summary>What a step run means for the plan; <paramref name="FailureReason"/> is set for <see cref="StepOutcomeKind.Failed"/>.</summary>
    private sealed record StepOutcome(StepOutcomeKind Kind, RunResult Result, string? FailureReason)
    {
        public static StepOutcome From(RunResult result) => result.Status switch
        {
            RunStatus.Completed => new StepOutcome(StepOutcomeKind.Done, result, null),
            RunStatus.Failed or RunStatus.StoppedByWatchdog => new StepOutcome(StepOutcomeKind.Failed, result, $"{result.Status}: {result.StopReason}"),
            _ => new StepOutcome(StepOutcomeKind.StopsThePlan, result, null)
        };
    }

    /// <summary>Everything that changes while one plan is going on: trace, and the sums over all step runs.</summary>
    private sealed class PlanRun
    {
        private readonly List<ToolCallRecord> _trajectory = [];
        private readonly List<string> _rolledBackFiles = [];
        private TokenUsage _usage = TokenUsage.Zero;
        private int _turns;

        public PlanRun(RunRequest request, AgentRuntimeDependencies dependencies, string agentName)
        {
            Request = request;
            RunId = Guid.NewGuid().ToString("N")[..12];
            Tracer = new RunTracer(dependencies.Trace, dependencies.Time, RunId, agentName);
            Budget = request.Budget ?? dependencies.CreateBudget();
        }

        /// <summary>The one budget of the whole plan: the planner's calls and every step run count against it.</summary>
        public IRunBudget Budget { get; }

        /// <summary>
        /// Counts a model call that is not a step run (the planner, the replanner, the judge of the step acceptance) as one model
        /// call in the budget and adds its tokens to the usage of the plan.
        /// </summary>
        public void RecordHelperCall(TokenUsage usage)
        {
            Budget.RecordModelCall(usage);
            _usage = _usage.Add(usage);
        }

        public RunRequest Request { get; }

        public string RunId { get; }

        public RunTracer Tracer { get; }

        public void AddStepResult(RunResult stepResult)
        {
            _trajectory.AddRange(stepResult.Trajectory);
            _rolledBackFiles.AddRange(stepResult.RolledBackFiles);
            _usage = _usage.Add(stepResult.Usage);
            _turns += stepResult.Turns;
        }

        public void WritePlanEvent(string eventName, string? stepId, string? detail = null)
        {
            var data = new JsonObject { ["event"] = eventName };
            if (stepId != null)
            {
                data["step"] = stepId;
            }

            if (detail != null)
            {
                data["detail"] = detail;
            }

            Tracer.Write(TraceKinds.Plan, data);
        }

        public RunResult Finish(RunStatus status, string finalAnswer, string? stopReason)
        {
            return new RunResult
            {
                RunId = RunId,
                Status = status,
                FinalAnswer = finalAnswer,
                StopReason = stopReason,
                Trajectory = _trajectory.ToArray(),
                Usage = _usage,
                Turns = _turns,
                RolledBackFiles = _rolledBackFiles.ToArray()
            };
        }
    }
}
