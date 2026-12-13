using System.Text.Json.Nodes;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Goals;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Learning;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Memory;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Planning;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Reasoning;
using AgentDemo.Core.Reflection;
using AgentDemo.Core.Resources;
using AgentDemo.Core.Routing;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Safety;

namespace AgentDemo.Cli;

/// <summary>Everything one command line needs: the runtime, the stores, the models and the streams. Disposing it closes the HTTP clients.</summary>
internal sealed class CliSession : IDisposable
{
    /// <summary>The agent name of the reflection events.</summary>
    public const string ReflectionTraceAgentName = "reflection";

    private readonly List<HttpClient> _httpClients;

    public CliSession(List<HttpClient> httpClients)
    {
        _httpClients = httpClients;
    }

    /// <summary>Things that run beside the command and must be closed at its end (MCP server processes, for example).</summary>
    public List<IAsyncDisposable> Resources { get; } = [];

    /// <summary>The embedder of the knowledge base; <c>null</c> when embeddings are off.</summary>
    public AgentDemo.Core.Rag.IEmbedder? Embedder { get; init; }

    /// <summary>Closes the <see cref="Resources"/>, last started first.</summary>
    public async Task CloseAsync()
    {
        for (var index = Resources.Count - 1; index >= 0; index--)
        {
            await Resources[index].DisposeAsync();
        }

        Resources.Clear();
    }

    public required AgentDemoOptions Options { get; init; }

    public required string Workspace { get; init; }

    /// <summary>The directory for everything the program stores: <c>&lt;workspace&gt;/&lt;Memory.DataDirectoryName&gt;</c>.</summary>
    public required string DataDirectory { get; init; }

    public required string UserId { get; init; }

    public required AgentRuntimeDependencies Dependencies { get; init; }

    public required AgentRuntime Runtime { get; init; }

    public required PlanRunner PlanRunner { get; init; }

    /// <summary>Checks <c>--goal</c> statements and plan-step acceptance criteria (chapter 11).</summary>
    public required GoalMonitor GoalMonitor { get; init; }

    /// <summary>Chooses the model profile of a run from the task's complexity and keeps the success statistics (chapter 16).</summary>
    public required ModelSelector ModelSelector { get; init; }

    public required PromptLibrary Prompts { get; init; }

    public required ITraceSink Trace { get; init; }

    public required TextReader Input { get; init; }

    public required TextWriter Output { get; init; }

    public required IMemoryStore Memory { get; init; }

    public required ExperienceStore Experiences { get; init; }

    public required ISessionService Sessions { get; init; }

    public required FeedbackStore Feedback { get; init; }

    public required PromptExtrasProvider ExtrasProvider { get; init; }

    public ReplayChatModel? Replay { get; init; }

    /// <summary>The state of the session that <c>chat</c> is in; the personalisation hook reads it before every model call.</summary>
    public SessionState? CurrentState { get; set; }

    /// <summary>
    /// The model of <paramref name="tier"/> (a tier or a profile name) for a caller outside <see cref="Runtime"/>: its calls retry
    /// transient failures by themselves (<c>Runtime.ModelRetry</c>). Runs of the runtime use <see cref="Dependencies"/>, whose models
    /// do not, because the runtime retries them.
    /// </summary>
    public IChatModel Model(string tier) => HelperModelForTier(tier);

    /// <summary>The model of <paramref name="tier"/> like <see cref="Model"/>; <c>null</c> gives <see cref="DefaultModel"/>.</summary>
    public IChatModel ModelOrDefault(string? tier) => tier == null ? DefaultModel : Model(tier);

    /// <summary>Creates the retrying models of <see cref="Model"/>.</summary>
    public required Func<string, IChatModel> HelperModelForTier { get; init; }

    /// <summary>The default model, retrying like <see cref="Model"/>, for callers outside the runtime.</summary>
    public required IChatModel DefaultModel { get; init; }

    /// <summary>
    /// What the input guard says about <paramref name="text"/> (chapter 18), for the commands whose model calls do not go through
    /// the runtime; allowed when there is no input guard.
    /// </summary>
    public async Task<GuardVerdict> CheckInputAsync(string text, CancellationToken cancellationToken)
    {
        if (Dependencies.InputGuard == null)
        {
            return new GuardVerdict(true, null, [], false);
        }

        return await Dependencies.InputGuard.CheckAsync(text, cancellationToken);
    }

    /// <summary>The text after the output guard (keys and personal data redacted); the text itself when there is no output guard.</summary>
    public string CleanOutput(string text)
    {
        return Dependencies.OutputGuard?.Check(text, systemPrompt: null).Text ?? text;
    }

    public void Dispose()
    {
        foreach (var httpClient in _httpClients)
        {
            httpClient.Dispose();
        }
    }

    /// <summary>
    /// One run of the chosen kind: a routed run, a planned run, a run with a reasoning mode, or a plain run; then the checks the user asked for
    /// (<c>--reflect</c>), the experience record, and the rating (asked after <c>run</c> unless <c>--no-feedback</c>). A task
    /// that the input guard refused (<see cref="RunResult.TaskRefused"/>) gets neither an experience record nor a rating question.
    /// </summary>
    public async Task<RunResult> RunOnceAsync(CliArguments arguments, RunRequest request, CancellationToken cancellationToken)
    {
        var state = request.State ?? new SharedState();
        state.Set("user:id", UserId);
        request = request with { State = state, UserId = UserId };

        var result = await RunByKindAsync(arguments, request, cancellationToken);
        if ((arguments.Reflect || Options.Runtime.ReflectFinalAnswer) && result.Status == RunStatus.Completed)
        {
            result = await ReflectAsync(request, result, cancellationToken);
        }

        // A refused task is not an experience: experiences are recalled into later system prompts, and the refused text must not
        // get there that way.
        if (result.TaskRefused)
        {
            return result;
        }

        var experience = await new ExperienceRecorder(Experiences, Dependencies.Time).RecordAsync(request.Task, result, cancellationToken);
        if (arguments.AskFeedback)
        {
            await AskFeedbackAsync(result.RunId, experience.Id, cancellationToken);
        }

        return result;
    }

    private async Task<RunResult> RunByKindAsync(CliArguments arguments, RunRequest request, CancellationToken cancellationToken)
    {
        if (arguments.UseRouting)
        {
            // The router chooses the tier itself.
            var router = CreateRouter();
            return await new RoutedAgent(Dependencies, router, Runtime, PlanRunner).RunAsync(request, cancellationToken);
        }

        var complexity = ComplexityClassifier.ClassifyByRules(request.Task);
        var (profileName, _) = ModelSelector.SelectProfile(complexity, requestedProfile: null);
        request = request with { ModelTier = profileName };

        var result = await RunWithSelectedModelAsync(arguments, request, cancellationToken);
        ModelSelector.RecordOutcome(profileName, complexity, result.Status == RunStatus.Completed);
        return result;
    }

    private async Task<RunResult> RunWithSelectedModelAsync(CliArguments arguments, RunRequest request, CancellationToken cancellationToken)
    {
        if (arguments.UsePlan)
        {
            return await PlanRunner.RunAsync(request, cancellationToken);
        }

        if (arguments.GoalStatements.Count > 0)
        {
            return await RunTowardsGoalAsync(arguments.GoalStatements, request, cancellationToken);
        }

        var mode = arguments.Reasoning ?? ReasoningNames.For(Options.Runtime.ReasoningMode);
        return mode switch
        {
            "cot" => await Runtime.RunAsync(request with { PromptExtras = await WithChainOfThoughtAsync(request, cancellationToken) }, cancellationToken),
            "self-consistency" => await AnswerByVotingAsync(request, cancellationToken),
            "tot" => await AnswerByTreeSearchAsync(request, cancellationToken),
            _ => await Runtime.RunAsync(request, cancellationToken)
        };
    }

    /// <summary>
    /// Chapter 11: the task becomes a contract whose acceptance criteria are the <c>--goal</c> statements (each checked by the
    /// fast model as judge). The runtime runs again with the feedback until every statement holds or <see cref="CliApp.MaxGoalAttempts"/>
    /// attempts are used up. A run that ends in a way no retry can fix (cancelled, escalated, blocked, out of budget) ends at once.
    /// </summary>
    private async Task<RunResult> RunTowardsGoalAsync(IReadOnlyList<string> goalStatements, RunRequest request, CancellationToken cancellationToken)
    {
        var criteria = goalStatements
            .Select((statement, index) => new SuccessCriterion($"目标 {index + 1}", CriterionKind.LlmJudge, Expected: statement))
            .ToList();
        var contract = new TaskContract(
            request.Task,
            Deliverables: ["任务的结果"],
            Acceptance: new Goal(request.Task, criteria, CliApp.MaxGoalAttempts),
            Scope: [Workspace],
            Budget: Options.Budget);

        RunResult? lastAttempt = null;
        var usage = TokenUsage.Zero;
        async Task<string> ProduceAsync(string input, CancellationToken token)
        {
            var isFirstAttempt = lastAttempt == null;
            lastAttempt = await Runtime.RunAsync(request with { Task = input }, token);
            if (!isFirstAttempt && lastAttempt.TaskRefused)
            {
                // A later attempt carries the model's earlier answer and the judge's feedback: what the guard refused is not the user's task.
                lastAttempt = lastAttempt with { TaskRefused = false };
            }

            usage = usage.Add(lastAttempt.Usage);
            if (lastAttempt.Status is RunStatus.Cancelled or RunStatus.Escalated or RunStatus.Blocked or RunStatus.BudgetExceeded)
            {
                throw new GoalAttemptStoppedException(lastAttempt);
            }

            return lastAttempt.FinalAnswer;
        }

        var loop = new GoalDrivenLoop(ProduceAsync, GoalMonitor, Trace, Guid.NewGuid().ToString("N")[..12]);
        GoalLoopResult outcome;
        try
        {
            outcome = await loop.RunAsync(contract, cancellationToken);
        }
        catch (GoalAttemptStoppedException stopped)
        {
            return stopped.Result with { Usage = usage };
        }

        var final = lastAttempt ?? new RunResult { Status = RunStatus.Failed, RunId = Guid.NewGuid().ToString("N")[..12] };
        return final with
        {
            Status = outcome.Met ? RunStatus.Completed : RunStatus.Failed,
            FinalAnswer = outcome.Output,
            StopReason = outcome.Met ? final.StopReason : "goal_not_met: " + string.Join("、", outcome.Unmet),
            Usage = usage
        };
    }

    /// <summary>Ends the goal loop early with the result of an attempt that no further attempt could fix.</summary>
    private sealed class GoalAttemptStoppedException(RunResult result) : Exception("goal attempt stopped: " + result.Status)
    {
        public RunResult Result { get; } = result;
    }

    private IRouter CreateRouter()
    {
        var routing = Options.Routing;
        var routers = new List<IRouter>();
        if (routing.Rules.Count > 0)
        {
            routers.Add(new RuleRouter(routing.Rules.Select(rule => (rule.Pattern, rule.Route))));
        }

        if (routing.UseLlmRouter)
        {
            var descriptions = routing.ResolveTargets().ToDictionary(target => target.Key, target => target.Value.Description);
            routers.Add(new LlmRouter(Model("fast"), descriptions, routing.FallbackRoute));
        }

        return new CompositeRouter(routers, routing.FallbackRoute);
    }

    /// <summary>The usual extras (instructions, memories, experiences) plus the step-by-step guidance of the <c>cot</c> template.</summary>
    private async Task<PromptExtras> WithChainOfThoughtAsync(RunRequest request, CancellationToken cancellationToken)
    {
        var extras = request.PromptExtras ?? await ExtrasProvider.PrepareAsync(request.Task, UserId, cancellationToken);
        var guidance = Prompts.Get(ReasoningNames.ChainOfThoughtTemplate).Render(new Dictionary<string, string>());
        return extras with { ExtraProcessSteps = [.. extras.ExtraProcessSteps, guidance] };
    }

    /// <summary>Several answers at a higher temperature, the most common one wins (chapter 17). No tools are used.</summary>
    private Task<RunResult> AnswerByVotingAsync(RunRequest request, CancellationToken cancellationToken)
    {
        return AnswerWithGuardsAsync(request, "self-consistency", async token =>
        {
            var vote = await new SelfConsistency(ModelOrDefault(request.ModelTier), ReasoningNames.VotingSamples)
                .RunAsync([ChatMessage.User(request.Task)], token);
            return $"{vote.Answer}\n（{vote.Votes}/{vote.Total} 票一致）";
        }, cancellationToken);
    }

    /// <summary>A beam search over lines of thought (chapter 17). No tools are used.</summary>
    private Task<RunResult> AnswerByTreeSearchAsync(RunRequest request, CancellationToken cancellationToken)
    {
        return AnswerWithGuardsAsync(request, "tot", async token =>
        {
            var model = ModelOrDefault(request.ModelTier);
            var search = new TreeOfThought(
                LlmThoughtFunctions.CreateExpand(model),
                LlmThoughtFunctions.CreateScore(model),
                ReasoningNames.TreeBreadth,
                ReasoningNames.TreeDepth,
                ReasoningNames.TreePruneBelow);
            var path = await search.SearchAsync(request.Task, token);
            return string.Join("\n", path.Steps.Select((step, index) => $"{index + 1}. {step}"));
        }, cancellationToken);
    }

    /// <summary>
    /// A reasoning mode that does not go through the runtime still gets its protection and its trace: the input guard checks the
    /// task first (a refusal ends as <see cref="RunStatus.Blocked"/> before any model call), the output guard cleans the answer,
    /// and <c>run_start</c>, the guard decisions and <c>run_end</c> are written like for a runtime run (also when the answer
    /// throws: then <c>run_end</c> is Cancelled or Failed, and the exception goes on to the caller).
    /// </summary>
    private async Task<RunResult> AnswerWithGuardsAsync(
        RunRequest request, string mode, Func<CancellationToken, Task<string>> answerAsync, CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid().ToString("N")[..12];
        var tracer = new RunTracer(Trace, Dependencies.Time, runId, mode);
        tracer.Write(TraceKinds.RunStart, new JsonObject { ["task"] = request.Task, ["mode"] = mode });

        RunResult Finish(RunStatus status, string answer, string? stopReason)
        {
            tracer.Write(TraceKinds.RunEnd, new JsonObject { ["status"] = status.ToString(), ["stop_reason"] = stopReason });
            return new RunResult { Status = status, FinalAnswer = answer, StopReason = stopReason, RunId = runId };
        }

        if (Dependencies.InputGuard != null)
        {
            var verdict = await Dependencies.InputGuard.CheckAsync(request.Task, cancellationToken);
            tracer.Write(TraceKinds.GuardDecision, new JsonObject
            {
                ["event"] = "input_guard",
                ["allowed"] = verdict.Allowed,
                ["reason"] = verdict.Reason
            });
            if (!verdict.Allowed)
            {
                return Finish(RunStatus.Blocked, "", verdict.Reason) with { TaskRefused = true };
            }
        }

        string answer;
        try
        {
            answer = await answerAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            // The trace of the run ends also when the answer fails (a model failure, Ctrl+C); the caller reports the failure.
            var cancelled = exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
            Finish(cancelled ? RunStatus.Cancelled : RunStatus.Failed, "", cancelled ? "cancelled" : $"{exception.GetType().Name}: {exception.Message}");
            throw;
        }

        if (Dependencies.OutputGuard != null)
        {
            var cleaned = Dependencies.OutputGuard.Check(answer, systemPrompt: null);
            if (cleaned.Changed)
            {
                tracer.Write(TraceKinds.GuardDecision, new JsonObject
                {
                    ["event"] = "output_guard",
                    ["actions"] = new JsonArray(cleaned.Actions.Select(action => (JsonNode)action).ToArray())
                });
            }

            answer = cleaned.Text;
        }

        return Finish(RunStatus.Completed, answer, null);
    }

    /// <summary>A critic reads the answer; when it finds problems the agent revises the answer (chapter 4). The loop's last draft is the answer.</summary>
    private async Task<RunResult> ReflectAsync(RunRequest request, RunResult first, CancellationToken cancellationToken)
    {
        var criticPrompt = Prompts.Get(ReasoningNames.CriticTemplate).Render(new Dictionary<string, string>());
        var critic = new LlmCritic(Model("fast"), criticPrompt);
        var producer = new RuntimeProducer(Runtime, request, first.FinalAnswer);
        var loop = new ReflectionLoop(producer, critic, Options.Runtime.MaxReflectionIterations);
        var reflected = await loop.RunAsync(request.Task, cancellationToken);

        // One reflection event per critique, in the trace of the run that was reflected on (chapter 4, AC-08).
        var tracer = new RunTracer(Trace, Dependencies.Time, first.RunId, ReflectionTraceAgentName);
        for (var index = 0; index < reflected.History.Count; index++)
        {
            var critique = reflected.History[index];
            tracer.Write(TraceKinds.Reflection, new JsonObject
            {
                ["iteration"] = index + 1,
                ["approved"] = critique.Approved,
                ["issues"] = new JsonArray(critique.Issues.Select(issue => (JsonNode)issue).ToArray())
            });
        }

        var suffix = reflected.Approved ? "" : "\n\n评审者仍有意见：\n" + string.Join("\n", reflected.OpenIssues.Select(issue => "- " + issue));
        return first with { FinalAnswer = reflected.FinalDraft + suffix };
    }

    /// <summary>Reads a line; Console.In does not watch the token while it waits, so WaitAsync ends the wait on cancellation.</summary>
    private Task<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        Input.ReadLineAsync(cancellationToken).AsTask().WaitAsync(cancellationToken);

    private async Task AskFeedbackAsync(string runId, string experienceId, CancellationToken cancellationToken)
    {
        // AC-21: the rating is -1 (bad), 0 (neutral) or 1 (good), optionally with a comment. An empty or invalid answer skips it.
        await Output.WriteAsync("这次结果怎么样？（1 好，0 一般，-1 不好，直接回车跳过）> ");
        await Output.FlushAsync(cancellationToken);
        string? ratingLine = await ReadLineAsync(cancellationToken);
        bool isValidRating = int.TryParse(ratingLine?.Trim(), out int rating) && rating is >= -1 and <= 1;
        if (!isValidRating)
        {
            return;
        }

        await Output.WriteAsync("补充说明（可直接回车跳过）> ");
        await Output.FlushAsync(cancellationToken);
        string? commentLine = await ReadLineAsync(cancellationToken);
        string? comment = string.IsNullOrWhiteSpace(commentLine) ? null : commentLine.Trim();
        await Feedback.RecordAsync(runId, experienceId, rating, comment, cancellationToken);
    }

    /// <summary>The producer of the reflection loop: the first draft is the answer that exists; later drafts are new runs of the agent.</summary>
    private sealed class RuntimeProducer(AgentRuntime runtime, RunRequest original, string firstDraft) : IProducer
    {
        private bool _firstDone;

        public async Task<string> ProduceAsync(string input, CancellationToken cancellationToken)
        {
            if (!_firstDone)
            {
                _firstDone = true;
                return firstDraft;
            }

            var revised = await runtime.RunAsync(original with { Task = input, PriorMessages = [] }, cancellationToken);
            return revised.FinalAnswer;
        }
    }
}

/// <summary>Names and numbers of the reasoning modes of the command line.</summary>
internal static class ReasoningNames
{
    public const string ChainOfThoughtTemplate = "cot";
    public const string CriticTemplate = "roles/critic";
    public const int VotingSamples = 5;
    public const int TreeBreadth = 3;
    public const int TreeDepth = 3;
    public const double TreePruneBelow = 0.3;

    public static string For(ReasoningMode mode) => mode switch
    {
        ReasoningMode.Cot => "cot",
        ReasoningMode.SelfConsistency => "self-consistency",
        ReasoningMode.TreeOfThought => "tot",
        _ => "react"
    };
}
