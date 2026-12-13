using System.Text;
using System.Text.Json.Nodes;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Resilience;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Core.Runtime;

/// <summary>
/// Runs one task: asks the model, runs the tools it asks for, tells it what happened, and repeats until the
/// model answers (the ReAct loop of chapters 1, 5 and 17 with the safeguards of chapters 12, 13, 16 and 18).
/// See 0001 section 4 for the flow.
/// </summary>
public sealed class AgentRuntime
{
    /// <summary>The last successful call of the tool <paramref name="toolName"/> among the calls of this turn, or <c>null</c>.</summary>
    private static ExecutedToolCall? FindSuccessfulCall(IReadOnlyList<ExecutedToolCall> executedCalls, string toolName) =>
        executedCalls.LastOrDefault(call => call.Call.Name == toolName && call.Result.Success);

    /// <summary>A string argument of a call; <c>null</c> when it is missing, not a string, or the arguments cannot be read.</summary>
    private static string? ReadStringArgument(string argumentsJson, string name)
    {
        try
        {
            if (JsonNode.Parse(argumentsJson) is JsonObject arguments
                && arguments[name] is JsonValue value
                && value.TryGetValue<string>(out var text))
            {
                return text;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // The tool already accepted the call, so its arguments were readable; this only guards against surprises.
        }

        return null;
    }

    /// <summary>The first line of the final answer of an escalated run: the handoff summary (AC-21).</summary>
    public const string HandoffHeading = "交接摘要";

    /// <summary>The words in the final answer of a run that its budget stopped (AC-26).</summary>
    public const string BudgetExhaustedText = "预算已用完";

    private const int MaxConsecutiveParseFailures = 3;
    private const int ObservationPreviewLength = 200;

    private readonly AgentRuntimeDependencies _dependencies;

    /// <summary>Creates a runtime; it keeps no state between runs, so one instance can run many tasks.</summary>
    public AgentRuntime(AgentRuntimeDependencies dependencies)
    {
        _dependencies = dependencies;
    }

    /// <summary>
    /// Runs the task. Returns a result for every outcome, including cancellation, model failures and unexpected
    /// exceptions from hooks, the user interaction or the file system (status <see cref="RunStatus.Failed"/>,
    /// reason <c>internal_error: …</c>), so the checkpoint is always settled and <c>run_end</c> is always written.
    /// It throws only when the request or the configuration is wrong, such as an unknown tool name in
    /// <see cref="RunRequest.AllowedTools"/> or a <c>Runtime.ModelRetry</c> value out of range.
    /// </summary>
    public async Task<RunResult> RunAsync(RunRequest request, CancellationToken cancellationToken)
    {
        // The run id comes first, so that a failure while preparing the extras is written into this run's trace.
        var runId = Guid.NewGuid().ToString("N")[..12];
        var run = CreateRun(request, await PrepareExtrasAsync(request, runId, cancellationToken), runId);
        run.Tracer.Write(TraceKinds.RunStart, new JsonObject { ["task"] = request.Task, ["parent_run_id"] = request.ParentRunId });

        RunResult result;
        try
        {
            result = await RunTurnsAsync(run, request, cancellationToken);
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
            var description = $"{exception.GetType().Name}: {exception.Message}";
            run.Tracer.Write(TraceKinds.Error, new JsonObject
            {
                ["event"] = "internal_error",
                ["message"] = description
            });
            result = run.Finish(RunStatus.Failed, "", $"internal_error: {description}");
        }

        result = await SettleCheckpointAsync(run, result);
        run.Tracer.Write(TraceKinds.RunEnd, new JsonObject
        {
            ["status"] = result.Status.ToString(),
            ["stop_reason"] = result.StopReason,
            ["turns"] = result.Turns,
            ["total_tokens"] = result.Usage.TotalTokens
        });
        return result;
    }

    /// <summary>
    /// The extras of the request, or those the provider makes for it. A provider that fails (a damaged memory file, a file it may not
    /// read, for example) does not stop the run: the run goes on without extras. When the run is cancelled meanwhile, there are no
    /// extras either, and the turn loop then ends the run as cancelled (with <c>run_end</c>).
    /// </summary>
    private async Task<PromptExtras?> PrepareExtrasAsync(RunRequest request, string runId, CancellationToken cancellationToken)
    {
        if (request.PromptExtras != null || _dependencies.ExtrasProvider == null)
        {
            return request.PromptExtras;
        }

        try
        {
            return await _dependencies.ExtrasProvider.PrepareAsync(request.Task, request.UserId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            // Every other failure, also a TaskCanceledException that is an HTTP timeout rather than the caller's cancellation.
            _dependencies.Trace.Write(new TraceEvent(
                _dependencies.Time.GetUtcNow(),
                runId,
                _dependencies.AgentName,
                TraceKinds.Error,
                new JsonObject { ["event"] = "extras_failed", ["message"] = exception.Message }));
            return null;
        }
    }

    private RunState CreateRun(RunRequest request, PromptExtras? extras, string runId)
    {
        var options = _dependencies.Options;
        var trace = _dependencies.Audit == null ? _dependencies.Trace : new AuditingTraceSink(_dependencies.Trace, _dependencies.Audit);
        var tracer = new RunTracer(trace, _dependencies.Time, runId, _dependencies.AgentName);

        var allowedTools = request.AllowedTools == null
            ? _dependencies.Tools
            : _dependencies.Tools.Subset(request.AllowedTools);

        var dataDirectory = Path.Combine(_dependencies.WorkspaceRoot, options.Memory.DataDirectoryName);
        var toolContext = new ToolContext
        {
            WorkspaceRoot = _dependencies.WorkspaceRoot,
            Paths = new WorkspacePathResolver(_dependencies.WorkspaceRoot, dataDirectory),
            RunId = runId,
            State = request.State ?? new SharedState(),
            User = _dependencies.User,
            Trace = _dependencies.Trace,
            DataDirectory = dataDirectory
        };

        var checkpoint = options.Runtime.RollbackOnFailure
            ? new FileCheckpoint(Path.Combine(toolContext.DataDirectory, "checkpoints", runId))
            : null;
        var budget = request.Budget ?? _dependencies.CreateBudget();
        var executor = new ToolExecutor(
            allowedTools,
            toolContext,
            _dependencies.Hooks,
            budget,
            new ApprovalPolicy(options.Approval, _dependencies.AutoApprove),
            checkpoint,
            tracer,
            _dependencies.Time,
            options.Runtime.MaxParallelReadOnlyTools);

        var retryPolicy = options.Runtime.ModelRetry.CreatePolicy(_dependencies.Delay, _dependencies.Random);

        return new RunState(allowedTools, executor, budget, checkpoint, retryPolicy, tracer)
        {
            RunId = runId,
            State = toolContext.State,
            Model = _dependencies.ResolveModel(request.ModelTier),
            Messages = BuildInitialMessages(request, extras, allowedTools, options.Runtime.ActionProtocol)
        };
    }

    private List<ChatMessage> BuildInitialMessages(
        RunRequest request,
        PromptExtras? extras,
        AgentToolRegistry allowedTools,
        ActionProtocolKind protocol)
    {
        var toolSection = protocol == ActionProtocolKind.NativeToolCalls
            ? "需要信息或要修改文件时，调用工具；不要凭空猜测文件内容。"
            : DescribeJsonProtocol(allowedTools);

        var systemPrompt = new SystemPromptBuilder()
            .WithRole(request.SystemPromptOverride ?? _dependencies.RoleAndGoal)
            .WithTools(toolSection)
            .WithConstraints(
            [
                "只在工作区内读写文件，不要访问工作区之外的路径。",
                "修改文件之前先读取它，确认现有内容。",
                "工具返回错误时，根据错误信息换一种做法，不要重复同样的调用。"
            ])
            .WithProcess(
            [
                "弄清任务要什么。",
                "用工具收集信息并完成修改。",
                "确认结果后给出最终答案；不需要再调用工具时直接回答。",
                .. extras?.ExtraProcessSteps ?? []
            ])
            .WithProjectInstructions(extras?.ProjectInstructions)
            .WithMemories(extras?.Memories ?? [])
            .WithExperiences(extras?.Experiences ?? [])
            .Build();

        var messages = new List<ChatMessage> { ChatMessage.System(systemPrompt) };
        messages.AddRange(request.PriorMessages);
        messages.Add(ChatMessage.User(request.Task));
        return messages;
    }

    private static string DescribeJsonProtocol(AgentToolRegistry allowedTools)
    {
        return "每次回复只输出一个 JSON 对象。调用工具：" + JsonActionProtocol.FormatExample
            + "；一次调用多个工具时输出这样的对象组成的数组；任务完成时：{\"final_answer\":\"你的答案\"}。\n"
            + "可用工具：\n" + allowedTools.RenderCatalogForJsonProtocol();
    }

    /// <summary>The turn loop: runs until the model answers or something stops the run.</summary>
    private async Task<RunResult> RunTurnsAsync(RunState run, RunRequest request, CancellationToken cancellationToken)
    {
        var inputVerdict = request.InputAlreadyChecked
            ? null
            : await InputGuardStep.CheckAsync(_dependencies, run.Tracer, request.Task, cancellationToken);
        if (inputVerdict is { Allowed: false })
        {
            return run.Finish(RunStatus.Blocked, "", inputVerdict.Reason) with { TaskRefused = true };
        }

        var maxTurns = _dependencies.Options.Runtime.MaxTurns;
        var protocol = _dependencies.Options.Runtime.ActionProtocol;
        var watchdog = new Watchdog();
        var consecutiveParseFailures = 0;

        for (var turn = 1; turn <= maxTurns; turn++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var budgetStatus = run.Budget.Check();
            if (budgetStatus.Exceeded)
            {
                run.Tracer.Write(TraceKinds.Budget, new JsonObject { ["exceeded"] = budgetStatus.Reason });
                var exhaustedAnswer = CleanFinalAnswer(run, BudgetExhaustedAnswer(run, budgetStatus.Reason));
                return run.Finish(RunStatus.BudgetExceeded, exhaustedAnswer, budgetStatus.Reason);
            }

            run.Turns = turn;
            var response = await CallModelAsync(run, protocol, cancellationToken);
            var action = ReadAction(response, protocol, turn);
            var toolCallsForHistory = protocol == ActionProtocolKind.NativeToolCalls ? action.ToolCalls : [];
            run.Messages.Add(ChatMessage.Assistant(response.Content, toolCallsForHistory));

            if (action.ParseError != null)
            {
                consecutiveParseFailures++;
                if (consecutiveParseFailures >= MaxConsecutiveParseFailures)
                {
                    return run.Finish(RunStatus.Failed, "", "parse_failures");
                }

                run.Messages.Add(ChatMessage.User(action.ParseError));
                continue;
            }

            consecutiveParseFailures = 0;
            if (action.ToolCalls.Count == 0)
            {
                return run.Finish(RunStatus.Completed, CleanFinalAnswer(run, action.FinalAnswer ?? response.Content), null);
            }

            var executedCalls = await run.Executor.ExecuteAsync(action.ToolCalls, cancellationToken);
            ReportResultsToModel(run, executedCalls, protocol);

            // A run ends through its own successful escalate or exit_loop call, not through the shared state: the state can be shared
            // with parallel branches and earlier runs, whose flags must not end this run.
            if (FindSuccessfulCall(executedCalls, "escalate") != null)
            {
                return FinishEscalated(run, request.Task, executedCalls);
            }

            var exitLoopCall = FindSuccessfulCall(executedCalls, "exit_loop");
            if (exitLoopCall != null)
            {
                var summary = ReadStringArgument(exitLoopCall.Call.ArgumentsJson, "summary");
                var answer = string.IsNullOrWhiteSpace(summary) ? ExitLoopTool.AnswerWithoutSummary : summary;
                return run.Finish(RunStatus.Completed, CleanFinalAnswer(run, answer), ExitLoopTool.StopReason);
            }

            if (_dependencies.Options.Runtime.RollbackOnFailure)
            {
                // Only a tool that ran and failed ends the run. Calls refused before running (denied by the user,
                // blocked, unknown tool, bad arguments) go back to the model as observations, as without rollback,
                // so one refusal does not undo the changes that were already approved.
                var failedCall = executedCalls.FirstOrDefault(call => call.WasRun && !call.Result.Success);
                if (failedCall != null)
                {
                    return run.Finish(RunStatus.Failed, "", $"tool_failed: {failedCall.Call.Name}");
                }
            }

            var decision = watchdog.ObserveTurn(
                executedCalls.Select(call => (call.Call.Name, call.CanonicalArguments, call.Result.Success)).ToList());
            if (decision.Verdict == WatchdogVerdict.Stop)
            {
                _dependencies.User.Notify(decision.Message ?? "");
                return run.Finish(RunStatus.StoppedByWatchdog, "", decision.Reason);
            }

            if (decision.Verdict == WatchdogVerdict.Warn)
            {
                run.Messages.Add(ChatMessage.User(decision.Message ?? ""));
            }
        }

        return run.Finish(RunStatus.Failed, "", "max_turns");
    }

    /// <summary>Lets the output guard clean the final answer (when there is one); what it changed is written to the trace.</summary>
    private string CleanFinalAnswer(RunState run, string answer)
    {
        if (_dependencies.OutputGuard == null)
        {
            return answer;
        }

        var cleaned = _dependencies.OutputGuard.Check(answer, run.Messages[0].Content);
        if (cleaned.Changed)
        {
            run.Tracer.Write(TraceKinds.GuardDecision, new JsonObject
            {
                ["event"] = "output_guard",
                ["actions"] = new JsonArray(cleaned.Actions.Select(action => (JsonNode?)JsonValue.Create(action)).ToArray())
            });
        }

        return cleaned.Text;
    }

    /// <summary>
    /// The model called the escalate tool: the run ends as handed over to a person (AC-21). The final answer is a handoff summary
    /// for that person: the task, what was done (every other tool call of the run with its outcome, and the model's own summary
    /// when it gave one) and the reason. Like every final answer it goes through the output guard: it repeats tool arguments and
    /// the model's own words.
    /// </summary>
    private RunResult FinishEscalated(RunState run, string task, IReadOnlyList<ExecutedToolCall> executedCalls)
    {
        var escalation = FindSuccessfulCall(executedCalls, "escalate");
        var reason = escalation == null ? null : ReadStringArgument(escalation.Call.ArgumentsJson, "reason");
        var modelSummary = escalation == null ? null : ReadStringArgument(escalation.Call.ArgumentsJson, "summary");

        var summary = new StringBuilder();
        summary.AppendLine(HandoffHeading);
        summary.AppendLine($"任务：{task}");
        summary.AppendLine("已做的事：");
        var earlierCalls = run.Trajectory.Where(record => record.Name != "escalate").ToList();
        if (earlierCalls.Count == 0 && string.IsNullOrWhiteSpace(modelSummary))
        {
            summary.AppendLine("- （还没有做任何操作）");
        }

        foreach (var record in earlierCalls)
        {
            summary.AppendLine($"- {record.Name} {record.ArgumentsJson}：{(record.Success ? "成功" : "失败")}");
        }

        if (!string.IsNullOrWhiteSpace(modelSummary))
        {
            summary.AppendLine($"- 智能体的总结：{modelSummary}");
        }

        summary.Append($"原因：{reason ?? "（没有说明）"}");
        var answer = CleanFinalAnswer(run, summary.ToString());

        run.Tracer.Write(TraceKinds.Escalation, new JsonObject { ["message"] = answer });
        return run.Finish(RunStatus.Escalated, answer, "escalated");
    }

    /// <summary>One model call with hooks, retry of transient errors, usage accounting and trace.</summary>
    private async Task<ChatResponse> CallModelAsync(RunState run, ActionProtocolKind protocol, CancellationToken cancellationToken)
    {
        var request = new ChatRequest
        {
            Messages = run.Messages.ToArray(),
            Tools = protocol == ActionProtocolKind.NativeToolCalls ? run.AllowedTools.GetSpecs() : []
        };
        request = await _dependencies.Hooks.BeforeModelAsync(request, cancellationToken);

        var response = await run.RetryPolicy.ExecuteAsync(
            token => run.Model.CompleteAsync(request, token),
            (retryNumber, exception) => run.Tracer.Write(TraceKinds.Retry, new JsonObject
            {
                ["retry"] = retryNumber,
                ["error"] = exception.Message
            }),
            cancellationToken);

        await _dependencies.Hooks.AfterModelAsync(response, cancellationToken);
        run.Budget.RecordModelCall(response.Usage);
        run.Usage = run.Usage.Add(response.Usage);
        var modelCallData = new JsonObject
        {
            ["model"] = response.ModelName,
            ["prompt_tokens"] = response.Usage.PromptTokens,
            ["completion_tokens"] = response.Usage.CompletionTokens,
            ["latency_ms"] = response.Latency.TotalMilliseconds,
            ["finish_reason"] = response.FinishReason
        };

        // AC-27: the thinking of a reasoning model goes into the trace, never into the history. ReasoningContent is not
        // copied into any message; an inline <think>…</think> block is removed from the content here.
        if (!string.IsNullOrWhiteSpace(response.ReasoningContent))
        {
            modelCallData["reasoning"] = response.ReasoningContent;
        }

        if (response.Content.Contains("<think", StringComparison.OrdinalIgnoreCase))
        {
            modelCallData["inline_thinking_removed"] = true;
            response = response with { Content = ReasoningText.StripThinking(response.Content) };
        }

        run.Tracer.Write(TraceKinds.ModelCall, modelCallData);
        return response;
    }

    /// <summary>What the model wants this turn, whichever protocol it speaks.</summary>
    private static ParsedAction ReadAction(ChatResponse response, ActionProtocolKind protocol, int turn)
    {
        if (protocol == ActionProtocolKind.NativeToolCalls)
        {
            return new ParsedAction(EnsureUniqueToolCallIds(response.ToolCalls, turn), null, null, null);
        }

        var callNumber = 0;
        return JsonActionProtocol.Parse(response.Content, () => $"call_{++callNumber}");
    }

    /// <summary>
    /// Tool messages are matched to their calls by id, so every call of a turn needs its own id. Servers normally
    /// send them; a missing or repeated id is replaced by <c>call_&lt;turn&gt;_&lt;position&gt;</c>.
    /// </summary>
    private static IReadOnlyList<ToolCall> EnsureUniqueToolCallIds(IReadOnlyList<ToolCall> toolCalls, int turn)
    {
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var callsWithUniqueIds = new List<ToolCall>(toolCalls.Count);
        for (var position = 0; position < toolCalls.Count; position++)
        {
            var call = toolCalls[position];
            if (string.IsNullOrWhiteSpace(call.Id) || usedIds.Contains(call.Id))
            {
                call = call with { Id = $"call_{turn}_{position + 1}" };
            }

            usedIds.Add(call.Id);
            callsWithUniqueIds.Add(call);
        }

        return callsWithUniqueIds;
    }

    /// <summary>
    /// The answer of a run stopped by its budget (AC-26): what the model already said (the last non-empty assistant text, if any)
    /// followed by <see cref="BudgetExhaustedText"/> and the reason, so the partial result is not lost.
    /// </summary>
    private static string BudgetExhaustedAnswer(RunState run, string? reason)
    {
        var notice = $"（{BudgetExhaustedText}：{reason}）";
        var partialResult = run.Messages
            .LastOrDefault(message => message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(message.Content))?
            .Content;
        return partialResult == null ? notice : $"{partialResult}\n\n{notice}";
    }

    /// <summary>Gives the model the results: tool messages (native) or "观察：…" user messages (JSON protocol).</summary>
    private static void ReportResultsToModel(RunState run, IReadOnlyList<ExecutedToolCall> executedCalls, ActionProtocolKind protocol)
    {
        foreach (var executedCall in executedCalls)
        {
            var observation = executedCall.Result.ToObservation();
            run.Trajectory.Add(new ToolCallRecord(
                executedCall.Call.Name,
                executedCall.Call.ArgumentsJson,
                executedCall.Result.Success,
                observation.Length <= ObservationPreviewLength ? observation : observation[..ObservationPreviewLength],
                executedCall.Duration));

            run.Messages.Add(protocol == ActionProtocolKind.NativeToolCalls
                ? ChatMessage.ToolResult(executedCall.Call.Id, observation)
                : ChatMessage.User(JsonActionProtocol.FormatObservation(executedCall.Call.Name, executedCall.Result)));
        }
    }

    /// <summary>
    /// Keeps the changed files when the run succeeded, restores them when it did not (if rollback is on).
    /// A file-system error here does not throw: it is traced and added to the stop reason.
    /// </summary>
    private static async Task<RunResult> SettleCheckpointAsync(RunState run, RunResult result)
    {
        if (run.Checkpoint == null)
        {
            return result;
        }

        try
        {
            if (result.Status is RunStatus.Completed or RunStatus.Escalated)
            {
                run.Checkpoint.Commit();
                return result;
            }

            var restoredFiles = await run.Checkpoint.RollbackAsync(CancellationToken.None);
            run.Checkpoint.Commit();
            return result with { RolledBackFiles = restoredFiles };
        }
        catch (Exception exception)
        {
            var description = $"checkpoint_failed: {exception.GetType().Name}: {exception.Message}";
            run.Tracer.Write(TraceKinds.Error, new JsonObject
            {
                ["event"] = "checkpoint_failed",
                ["message"] = description
            });
            var stopReason = result.StopReason == null ? description : $"{result.StopReason}; {description}";
            return result with { StopReason = stopReason };
        }
    }

    /// <summary>Everything that changes while one run is going on.</summary>
    private sealed class RunState
    {
        private const string UnansweredToolCallText = "运行已提前结束，没有这个调用的结果。";

        public RunState(
            AgentToolRegistry allowedTools,
            ToolExecutor executor,
            IRunBudget budget,
            FileCheckpoint? checkpoint,
            RetryPolicy retryPolicy,
            RunTracer tracer)
        {
            AllowedTools = allowedTools;
            Executor = executor;
            Budget = budget;
            Checkpoint = checkpoint;
            RetryPolicy = retryPolicy;
            Tracer = tracer;
        }

        public AgentToolRegistry AllowedTools { get; }

        /// <summary>The id of the run.</summary>
        public required string RunId { get; init; }

        /// <summary>The state shared with the tools of the run.</summary>
        public required SharedState State { get; init; }

        /// <summary>The model of this run (the default one, or the one of the tier the route asked for).</summary>
        public required IChatModel Model { get; init; }

        public ToolExecutor Executor { get; }

        public IRunBudget Budget { get; }

        public FileCheckpoint? Checkpoint { get; }

        public RetryPolicy RetryPolicy { get; }

        public RunTracer Tracer { get; }

        public List<ChatMessage> Messages { get; init; } = [];

        public List<ToolCallRecord> Trajectory { get; } = [];

        public TokenUsage Usage { get; set; } = TokenUsage.Zero;

        public int Turns { get; set; }

        public RunResult Finish(RunStatus status, string finalAnswer, string? stopReason)
        {
            AnswerUnansweredToolCalls();
            return new RunResult
            {
                RunId = RunId,
                Status = status,
                FinalAnswer = finalAnswer,
                StopReason = stopReason,
                Trajectory = Trajectory.ToArray(),
                Usage = Usage,
                Turns = Turns,
                Messages = Messages.ToArray()
            };
        }

        /// <summary>
        /// When the run ends while the tools of the last turn were running (cancellation, an exception), the last
        /// assistant message asks for calls that got no answer. Chat servers reject such a history, and callers may
        /// pass <see cref="RunResult.Messages"/> back as <see cref="RunRequest.PriorMessages"/>, so each missing
        /// answer is added as a tool message.
        /// </summary>
        private void AnswerUnansweredToolCalls()
        {
            var lastAssistantIndex = Messages.FindLastIndex(message => message.Role == ChatRole.Assistant);
            if (lastAssistantIndex < 0)
            {
                return;
            }

            var answeredCallIds = Messages
                .Skip(lastAssistantIndex + 1)
                .Where(message => message.Role == ChatRole.Tool)
                .Select(message => message.ToolCallId)
                .ToHashSet();

            foreach (var call in Messages[lastAssistantIndex].ToolCalls)
            {
                if (!answeredCallIds.Contains(call.Id))
                {
                    Messages.Add(ChatMessage.ToolResult(call.Id, UnansweredToolCallText));
                }
            }
        }
    }
}
