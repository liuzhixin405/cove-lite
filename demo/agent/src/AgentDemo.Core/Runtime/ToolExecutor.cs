using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Resilience;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Core.Runtime;

/// <summary>A tool call after it was handled, with the result the model will see.</summary>
/// <param name="Call">The call as the model made it.</param>
/// <param name="Result">What the model gets back.</param>
/// <param name="Duration">How long running the tool took (zero when the call was rejected).</param>
/// <param name="CanonicalArguments">The arguments with sorted keys, so equal calls compare equal.</param>
/// <param name="WasRun">
/// <c>true</c> when the tool itself ran; <c>false</c> when a check refused the call before it ran
/// (unknown tool, bad arguments, failed before, intercepted by a hook, not approved).
/// </param>
public sealed record ExecutedToolCall(ToolCall Call, ToolResult Result, TimeSpan Duration, string CanonicalArguments, bool WasRun);

/// <summary>
/// Handles the tool calls of one model turn (chapters 5, 12, 13, 18).
/// </summary>
/// <remarks>
/// Every call goes through these steps in order; the first step that refuses ends the call with an error result:
/// <list type="number">
/// <item>The tool exists and the run may use it.</item>
/// <item>The arguments are valid JSON and match the tool's schema.</item>
/// <item>The same call has not failed before in this run.</item>
/// <item>The <see cref="IAgentHooks.BeforeToolAsync"/> hook does not intercept it.</item>
/// <item>The approval policy allows it, or the user approves it.</item>
/// <item>For write tools, the target file is saved in the checkpoint.</item>
/// </list>
/// Calls that passed run in order, except that consecutive read-only calls run at the same time
/// (at most <see cref="RuntimeOptions.MaxParallelReadOnlyTools"/>). Only the tools themselves run at the same time:
/// the <see cref="IAgentHooks.AfterToolAsync"/> hook, the budget and the trace are handled afterwards, one call at a
/// time in call order, so hooks and budgets need not be thread-safe. Results always come back in call order.
/// </remarks>
public sealed class ToolExecutor
{
    private const int ApprovalSummaryMaxLength = 200;

    private readonly AgentToolRegistry _tools;
    private readonly ToolContext _context;
    private readonly IAgentHooks _hooks;
    private readonly IRunBudget _budget;
    private readonly ApprovalPolicy _approvalPolicy;
    private readonly FailedCallLedger _failedCalls;
    private readonly FileCheckpoint? _checkpoint;
    private readonly RunTracer _tracer;
    private readonly TimeProvider _time;
    private readonly int _maxParallelReadOnlyTools;

    /// <summary>Creates the executor of one run.</summary>
    /// <param name="tools">The tools this run may use (already limited to the allowed ones).</param>
    /// <param name="context">Context handed to every tool.</param>
    /// <param name="hooks">Hooks around tool calls.</param>
    /// <param name="budget">Counts tool calls.</param>
    /// <param name="approvalPolicy">Decides which calls need approval.</param>
    /// <param name="checkpoint">Backs up files before write tools run; <c>null</c> when rollback is off.</param>
    /// <param name="tracer">Trace writer of the run.</param>
    /// <param name="time">Clock for durations.</param>
    /// <param name="maxParallelReadOnlyTools">Upper limit for read-only calls that run at the same time (at least 1).</param>
    public ToolExecutor(
        AgentToolRegistry tools,
        ToolContext context,
        IAgentHooks hooks,
        IRunBudget budget,
        ApprovalPolicy approvalPolicy,
        FileCheckpoint? checkpoint,
        RunTracer tracer,
        TimeProvider time,
        int maxParallelReadOnlyTools)
    {
        _tools = tools;
        _context = context;
        _hooks = hooks;
        _budget = budget;
        _approvalPolicy = approvalPolicy;
        _failedCalls = new FailedCallLedger();
        _checkpoint = checkpoint;
        _tracer = tracer;
        _time = time;
        _maxParallelReadOnlyTools = Math.Max(1, maxParallelReadOnlyTools);
    }

    /// <summary>Handles all calls of one turn and returns one result per call, in call order.</summary>
    public async Task<IReadOnlyList<ExecutedToolCall>> ExecuteAsync(
        IReadOnlyList<ToolCall> calls,
        CancellationToken cancellationToken)
    {
        var preparedCalls = new List<PreparedCall>();
        foreach (var call in calls)
        {
            preparedCalls.Add(await PrepareAsync(call, cancellationToken));
        }

        var executedCalls = new List<ExecutedToolCall>();
        var index = 0;
        while (index < preparedCalls.Count)
        {
            var batchLength = CountReadOnlyRunnableCallsFrom(preparedCalls, index);
            if (batchLength > 0)
            {
                var batch = preparedCalls.GetRange(index, batchLength);
                executedCalls.AddRange(await RunReadOnlyBatchAsync(batch, cancellationToken));
                index += batchLength;
            }
            else
            {
                executedCalls.Add(await RunSingleAsync(preparedCalls[index], cancellationToken));
                index++;
            }
        }

        RememberFailures(executedCalls);
        return executedCalls;
    }

    private static int CountReadOnlyRunnableCallsFrom(List<PreparedCall> preparedCalls, int startIndex)
    {
        var count = 0;
        while (startIndex + count < preparedCalls.Count && preparedCalls[startIndex + count].IsReadOnlyAndRunnable)
        {
            count++;
        }

        return count;
    }

    /// <summary>Runs the checks before a call; the result is either something to run or a rejection.</summary>
    private async Task<PreparedCall> PrepareAsync(ToolCall call, CancellationToken cancellationToken)
    {
        if (!_tools.TryGet(call.Name, out var tool))
        {
            return Rejected(call, call.ArgumentsJson, ToolResult.Fail(ToolErrorKind.NotFound, DescribeUnknownTool(call.Name)));
        }

        ToolArguments arguments;
        try
        {
            arguments = ToolArguments.Parse(call.ArgumentsJson);
        }
        catch (ToolArgumentException exception)
        {
            return Rejected(call, call.ArgumentsJson, ToolResult.Fail(ToolErrorKind.InvalidArguments, exception.Message));
        }

        var canonicalArguments = arguments.ToCanonicalJson();
        var schemaErrors = arguments.Validate(tool.ParametersSchema);
        if (schemaErrors.Count > 0)
        {
            var message = string.Join("；", schemaErrors);
            return Rejected(call, canonicalArguments, ToolResult.Fail(ToolErrorKind.InvalidArguments, message));
        }

        var previousError = _failedCalls.GetPreviousError(call.Name, canonicalArguments);
        if (previousError != null)
        {
            var message = $"此调用已失败过：{previousError}。请换一种方式，不要重复同样的调用。";
            return Rejected(call, canonicalArguments, ToolResult.Fail(ToolErrorKind.Blocked, message));
        }

        var intercepted = await _hooks.BeforeToolAsync(call, _context, cancellationToken);
        if (intercepted != null)
        {
            return Rejected(call, canonicalArguments, intercepted);
        }

        var refusal = await AskForApprovalIfNeededAsync(tool, canonicalArguments, arguments, cancellationToken);
        if (refusal != null)
        {
            return Rejected(call, canonicalArguments, refusal);
        }

        await SaveCheckpointIfWriteToolAsync(tool, arguments, cancellationToken);
        return new PreparedCall(call, canonicalArguments, tool, arguments, null);
    }

    private static string DescribeUnknownTool(string name)
    {
        return $"未知工具 '{name}'。";
    }

    private static PreparedCall Rejected(ToolCall call, string canonicalArguments, ToolResult rejection)
    {
        return new PreparedCall(call, canonicalArguments, null, null, rejection);
    }

    /// <summary>Returns <c>null</c> when the call may run, otherwise the error result to give the model.</summary>
    private async Task<ToolResult?> AskForApprovalIfNeededAsync(
        IAgentTool tool,
        string canonicalArguments,
        ToolArguments arguments,
        CancellationToken cancellationToken)
    {
        var decision = _approvalPolicy.Decide(tool.Name, tool.Risk, arguments);
        if (decision == ApprovalDecision.Deny)
        {
            WriteApprovalTrace(tool, decision, answer: null);
            return ToolResult.Fail(ToolErrorKind.Blocked, $"工具 '{tool.Name}' 被审批规则禁止。");
        }

        if (decision == ApprovalDecision.Allow)
        {
            return null;
        }

        var summary = $"{tool.Name} {canonicalArguments}";
        if (summary.Length > ApprovalSummaryMaxLength)
        {
            summary = summary[..ApprovalSummaryMaxLength] + "…";
        }

        var request = new ApprovalRequest(tool.Name, tool.Risk, summary, canonicalArguments);
        var answer = await _context.User.RequestApprovalAsync(request, cancellationToken);
        WriteApprovalTrace(tool, decision, answer);

        switch (answer)
        {
            case ApprovalAnswer.Deny:
                return ToolResult.Fail(ToolErrorKind.DeniedByUser, "用户拒绝了这次操作。");
            case ApprovalAnswer.AllowAlways:
                _approvalPolicy.RememberAllowAlways(tool.Name);
                return null;
            default:
                return null;
        }
    }

    private void WriteApprovalTrace(IAgentTool tool, ApprovalDecision decision, ApprovalAnswer? answer)
    {
        _tracer.Write(TraceKinds.Approval, new JsonObject
        {
            ["tool"] = tool.Name,
            ["policy_decision"] = decision.ToString(),
            ["user_answer"] = answer?.ToString()
        });
    }

    /// <summary>Write tools name their target in the <c>path</c> argument; save that file before the tool changes it.</summary>
    private async Task SaveCheckpointIfWriteToolAsync(
        IAgentTool tool,
        ToolArguments arguments,
        CancellationToken cancellationToken)
    {
        if (_checkpoint == null || tool.Risk != ToolRisk.Write)
        {
            return;
        }

        var path = arguments.GetOptionalString("path");
        if (path != null && _context.Paths.TryResolve(path, out var fullPath, out _))
        {
            await _checkpoint.SaveBeforeWriteAsync(fullPath, cancellationToken);
        }
    }

    /// <summary>
    /// Runs consecutive read-only calls at the same time, then finishes them one by one in call order
    /// (see the remarks of <see cref="ToolExecutor"/>).
    /// </summary>
    private async Task<IReadOnlyList<ExecutedToolCall>> RunReadOnlyBatchAsync(
        List<PreparedCall> batch,
        CancellationToken cancellationToken)
    {
        foreach (var preparedCall in batch)
        {
            WriteToolCallTrace(preparedCall);
        }

        using var limiter = new SemaphoreSlim(_maxParallelReadOnlyTools);

        async Task<ToolOutcome> InvokeLimitedAsync(PreparedCall preparedCall)
        {
            await limiter.WaitAsync(cancellationToken);
            try
            {
                return await InvokeAndTimeAsync(preparedCall, cancellationToken);
            }
            finally
            {
                limiter.Release();
            }
        }

        var outcomes = await Task.WhenAll(batch.Select(InvokeLimitedAsync));

        var executedCalls = new List<ExecutedToolCall>(batch.Count);
        for (var position = 0; position < batch.Count; position++)
        {
            executedCalls.Add(await FinishCallAsync(batch[position], outcomes[position], cancellationToken));
        }

        return executedCalls;
    }

    /// <summary>Runs one prepared call (or reports its rejection), applies the after-hook and writes the trace.</summary>
    private async Task<ExecutedToolCall> RunSingleAsync(PreparedCall preparedCall, CancellationToken cancellationToken)
    {
        WriteToolCallTrace(preparedCall);
        var outcome = await InvokeAndTimeAsync(preparedCall, cancellationToken);
        return await FinishCallAsync(preparedCall, outcome, cancellationToken);
    }

    private void WriteToolCallTrace(PreparedCall preparedCall)
    {
        _tracer.Write(TraceKinds.ToolCall, new JsonObject
        {
            ["tool"] = preparedCall.Call.Name,
            ["arguments"] = preparedCall.CanonicalArguments
        });
    }

    /// <summary>Runs the tool and measures how long it took; a rejected call gives its rejection and zero time.</summary>
    private async Task<ToolOutcome> InvokeAndTimeAsync(PreparedCall preparedCall, CancellationToken cancellationToken)
    {
        if (preparedCall.Rejection != null)
        {
            return new ToolOutcome(preparedCall.Rejection, TimeSpan.Zero);
        }

        var startTimestamp = _time.GetTimestamp();
        var result = await InvokeToolAsync(preparedCall, cancellationToken);
        return new ToolOutcome(result, _time.GetElapsedTime(startTimestamp));
    }

    /// <summary>The steps after a call that must not run at the same time: after-hook, budget and trace.</summary>
    private async Task<ExecutedToolCall> FinishCallAsync(
        PreparedCall preparedCall,
        ToolOutcome outcome,
        CancellationToken cancellationToken)
    {
        var call = preparedCall.Call;
        var result = await _hooks.AfterToolAsync(call, outcome.Result, cancellationToken);
        _budget.RecordToolCall();
        _tracer.Write(TraceKinds.ToolResult, new JsonObject
        {
            ["tool"] = call.Name,
            ["success"] = result.Success,
            ["error_kind"] = result.ErrorKind.ToString(),
            ["duration_ms"] = outcome.Duration.TotalMilliseconds
        });

        var wasRun = preparedCall.Rejection == null;
        return new ExecutedToolCall(call, result, outcome.Duration, preparedCall.CanonicalArguments, wasRun);
    }

    private async Task<ToolResult> InvokeToolAsync(PreparedCall preparedCall, CancellationToken cancellationToken)
    {
        try
        {
            return await preparedCall.Tool!.InvokeAsync(preparedCall.Arguments!, _context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            // The run was not cancelled, so the tool gave up on its own (usually an internal timeout):
            // trying again later may work, so it is transient and not remembered as a failed call.
            return ToolResult.Fail(ToolErrorKind.Transient, $"工具超时或被内部取消：{exception.Message}");
        }
        catch (Exception exception)
        {
            var kind = ErrorClassifier.Classify(exception) == ErrorCategory.Transient
                ? ToolErrorKind.Transient
                : ToolErrorKind.Failed;
            return ToolResult.Fail(kind, $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>Remembers calls that failed for good, so the same call is not run again. Done in call order, after all calls ran.</summary>
    private void RememberFailures(IReadOnlyList<ExecutedToolCall> executedCalls)
    {
        foreach (var executedCall in executedCalls)
        {
            var result = executedCall.Result;
            if (!result.Success && IsWorthRemembering(result.ErrorKind))
            {
                _failedCalls.RecordFailure(executedCall.Call.Name, executedCall.CanonicalArguments, result.Error ?? "");
            }
        }
    }

    /// <summary>A failure that may go away on its own, or that came from the user or the ledger itself, is not remembered.</summary>
    private static bool IsWorthRemembering(ToolErrorKind kind)
    {
        return kind is not (ToolErrorKind.Transient or ToolErrorKind.DeniedByUser or ToolErrorKind.Blocked);
    }

    /// <summary>A call after the checks: either ready to run (<see cref="Tool"/> is set) or rejected (<see cref="Rejection"/> is set).</summary>
    private sealed record PreparedCall(
        ToolCall Call,
        string CanonicalArguments,
        IAgentTool? Tool,
        ToolArguments? Arguments,
        ToolResult? Rejection)
    {
        /// <summary>
        /// Whether the call may run at the same time as its read-only neighbours: read-only and not rejected. <c>ask_user</c> is
        /// read-only but talks to the one person at the console, so two questions in one turn are asked one after the other.
        /// </summary>
        public bool IsReadOnlyAndRunnable => Rejection == null && Tool is { Risk: ToolRisk.ReadOnly } && Tool.Name != AskUserTool.ToolName;
    }

    /// <summary>What running one tool gave, before the after-hook.</summary>
    private readonly record struct ToolOutcome(ToolResult Result, TimeSpan Duration);
}
