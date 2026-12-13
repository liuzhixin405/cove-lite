using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Goals;

/// <summary>A formal agreement about a piece of work (chapter 19, the contractor model).</summary>
/// <param name="Objective">What is to be done.</param>
/// <param name="Deliverables">What must be handed over.</param>
/// <param name="Acceptance">The goal that decides whether the work is accepted.</param>
/// <param name="Scope">What may be touched (files, directories, systems).</param>
/// <param name="Budget">The limits of the work.</param>
public sealed record TaskContract(
    string Objective,
    IReadOnlyList<string> Deliverables,
    Goal Acceptance,
    IReadOnlyList<string> Scope,
    BudgetOptions Budget)
{
    /// <summary>
    /// The questions that must be answered before work can start; empty when the contract is complete. One question each
    /// (in this order) for: a blank objective <c>请确认：任务目标是什么</c>; no deliverable <c>请确认：需要交付哪些成果</c>; no acceptance
    /// criterion <c>请确认：用什么标准验收</c>; an empty scope <c>请确认：任务可以涉及哪些文件或系统</c>.
    /// </summary>
    public IReadOnlyList<string> Negotiate()
    {
        var questions = new List<string>();
        if (string.IsNullOrWhiteSpace(Objective))
        {
            questions.Add("请确认：任务目标是什么");
        }
        if (Deliverables.Count == 0)
        {
            questions.Add("请确认：需要交付哪些成果");
        }
        if (Acceptance.Criteria.Count == 0)
        {
            questions.Add("请确认：用什么标准验收");
        }
        if (Scope.Count == 0)
        {
            questions.Add("请确认：任务可以涉及哪些文件或系统");
        }
        return questions;
    }

    /// <summary>
    /// The contract as text for the worker: <c>目标：&lt;Objective&gt;</c>, then <c>可交付物：</c> and one <c>- …</c> line per deliverable,
    /// <c>范围：</c> and one <c>- …</c> line per scope entry, <c>验收标准：</c> and one <c>- &lt;name&gt;</c> line per criterion
    /// (<c>- &lt;name&gt;：&lt;Expected or Target, whichever is not empty&gt;</c>, just the name when both are empty); lines joined with <c>\n</c>.
    /// </summary>
    public string Describe()
    {
        var lines = new List<string>();
        lines.Add($"目标：{Objective}");
        lines.Add("可交付物：");
        foreach (var deliverable in Deliverables)
        {
            lines.Add($"- {deliverable}");
        }
        lines.Add("范围：");
        foreach (var scopeEntry in Scope)
        {
            lines.Add($"- {scopeEntry}");
        }
        lines.Add("验收标准：");
        foreach (var criterion in Acceptance.Criteria)
        {
            var description = !string.IsNullOrEmpty(criterion.Expected) ? criterion.Expected : criterion.Target;
            lines.Add(string.IsNullOrEmpty(description) ? $"- {criterion.Name}" : $"- {criterion.Name}：{description}");
        }
        return string.Join("\n", lines);
    }
}

/// <summary>The result of a goal-driven run.</summary>
/// <param name="Met">Whether the acceptance criteria were met.</param>
/// <param name="Output">The delivered result when met; otherwise <c>未通过验收：</c> followed by the last output.</param>
/// <param name="Iterations">How many attempts were made.</param>
/// <param name="Unmet">Names of the criteria that still did not hold after the last attempt.</param>
public sealed record GoalLoopResult(bool Met, string Output, int Iterations, IReadOnlyList<string> Unmet);

/// <summary>Produces a result again and again until the goal monitor accepts it or the attempts run out (chapter 11).</summary>
public sealed class GoalDrivenLoop
{
    /// <summary>Start of <see cref="GoalLoopResult.Output"/> when the work was not accepted.</summary>
    public const string NotAcceptedPrefix = "未通过验收：";

    /// <summary>The heading before the feedback in the input of later attempts.</summary>
    public const string UnmetHeading = "未满足：";

    /// <summary>The heading before the previous output in the input of later attempts.</summary>
    public const string PreviousOutputHeading = "上一轮输出：";

    /// <summary>Creates the loop.</summary>
    /// <param name="produce">Does the work: gets the input text, returns the output text.</param>
    /// <param name="monitor">Checks the output.</param>
    /// <param name="trace">Receives <see cref="TraceKinds.Reflection"/> events and, at the end, <see cref="TraceKinds.Escalation"/>.</param>
    /// <param name="runId">Run id for the trace events.</param>
    public GoalDrivenLoop(Func<string, CancellationToken, Task<string>> produce, GoalMonitor monitor, ITraceSink trace, string runId)
    {
        _produce = produce ?? throw new ArgumentNullException(nameof(produce));
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _trace = trace ?? throw new ArgumentNullException(nameof(trace));
        if (string.IsNullOrWhiteSpace(runId))
        {
            throw new ArgumentException("Run id must not be empty.", nameof(runId));
        }
        _runId = runId;
        _tracer = new RunTracer(_trace, TimeProvider.System, _runId, "goal_loop");
    }

    /// <summary>
    /// A contract with open questions (<see cref="TaskContract.Negotiate"/>) is not started: the result is
    /// <c>Met = false</c>, <c>Iterations = 0</c>, <c>Output = "合约不完整：" + the questions joined with "；"</c>, <c>Unmet</c> = the questions;
    /// <c>produce</c> is not called. Otherwise attempt n (1 to <c>Acceptance.MaxIterations</c>): the input is
    /// <see cref="TaskContract.Describe"/> for n = 1, and for n ≥ 2 that text, a blank line, <see cref="PreviousOutputHeading"/> and
    /// the previous output, a blank line, <see cref="UnmetHeading"/> and the feedback of the last evaluation (lines
    /// separated by <c>\n</c>, the headings each followed by a line break). After each attempt the monitor checks the output
    /// (<c>Acceptance</c>) and a <see cref="TraceKinds.Reflection"/> event with <c>Data["iteration"]</c>, <c>Data["met"]</c> and
    /// <c>Data["unmet"]</c> is written. When met the loop ends with <c>Met = true</c>, the output as it is and the iteration
    /// number. When the attempts run out a <see cref="TraceKinds.Escalation"/> event (<c>Data["reason"] = "goal_not_met"</c>,
    /// <c>Data["unmet"]</c>) is written and the result is <c>Met = false</c>, <c>Output = NotAcceptedPrefix + the last output</c>,
    /// <c>Iterations = MaxIterations</c>, <c>Unmet</c> of the last evaluation. Exceptions are not caught.
    /// </summary>
    public async Task<GoalLoopResult> RunAsync(TaskContract contract, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contract);

        var questions = contract.Negotiate();
        if (questions.Count > 0)
        {
            return new GoalLoopResult(false, "合约不完整：" + string.Join("；", questions), 0, questions);
        }

        var maxIterations = Math.Max(1, contract.Acceptance.MaxIterations);
        string lastOutput = "";
        GoalEvaluation lastEvaluation = null!;

        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var input = BuildInput(contract, iteration, lastOutput, lastEvaluation);
            lastOutput = await _produce(input, cancellationToken);
            lastEvaluation = await _monitor.EvaluateAsync(contract.Acceptance, lastOutput, cancellationToken);

            WriteReflectionEvent(iteration, lastEvaluation);

            if (lastEvaluation.Met)
            {
                return new GoalLoopResult(true, lastOutput, iteration, Array.Empty<string>());
            }
        }

        WriteEscalationEvent(lastEvaluation);
        return new GoalLoopResult(false, NotAcceptedPrefix + lastOutput, maxIterations, lastEvaluation.Unmet);
    }

    private static string BuildInput(TaskContract contract, int iteration, string lastOutput, GoalEvaluation lastEvaluation)
    {
        if (iteration == 1)
        {
            return contract.Describe();
        }
        return contract.Describe() + "\n\n" + PreviousOutputHeading + "\n" + lastOutput + "\n\n" + UnmetHeading + "\n" + lastEvaluation.Feedback;
    }

    private void WriteReflectionEvent(int iteration, GoalEvaluation evaluation)
    {
        var unmetArray = new JsonArray();
        foreach (var name in evaluation.Unmet)
        {
            unmetArray.Add(JsonValue.Create(name));
        }
        var data = new JsonObject
        {
            ["iteration"] = iteration,
            ["met"] = evaluation.Met,
            ["unmet"] = unmetArray
        };
        _tracer.Write(TraceKinds.Reflection, data);
    }

    private void WriteEscalationEvent(GoalEvaluation evaluation)
    {
        var unmetArray = new JsonArray();
        foreach (var name in evaluation.Unmet)
        {
            unmetArray.Add(JsonValue.Create(name));
        }
        var data = new JsonObject
        {
            ["reason"] = "goal_not_met",
            ["unmet"] = unmetArray
        };
        _tracer.Write(TraceKinds.Escalation, data);
    }

    private readonly Func<string, CancellationToken, Task<string>> _produce;
    private readonly GoalMonitor _monitor;
    private readonly ITraceSink _trace;
    private readonly string _runId;
    private readonly RunTracer _tracer;
}
