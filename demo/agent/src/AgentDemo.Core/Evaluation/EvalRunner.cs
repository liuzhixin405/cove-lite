using AgentDemo.Core.Configuration;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Evaluation;

/// <summary>
/// Runs the cases of an evaluation set (chapter 19). Every case gets its own temporary workspace holding the case's files and its own
/// runtime; the run is checked against the case's expectations and the result goes into an <see cref="EvalReport"/>.
/// </summary>
public sealed class EvalRunner
{
    /// <summary>The judge score below which a case fails.</summary>
    public const int MinimumJudgeScore = 3;

    private readonly AgentDemoOptions _options;
    private readonly Func<EvalCase, IChatModel?> _createModel;
    private readonly LlmJudge? _judge;
    private readonly bool _live;
    private readonly TimeProvider _time;
    private readonly string _workspaceParent;
    private readonly EvalRuntimeExtras _extras;

    /// <summary>Creates the runner.</summary>
    /// <param name="options">Configuration of the runtime of every case.</param>
    /// <param name="createModel">
    /// Gives the model of a case: offline a replay model made from the case's script (<c>null</c> when the case has none), live the real
    /// model. A <c>null</c> result fails the case with <c>没有可用的模型（用例没有脚本）</c>.
    /// </param>
    /// <param name="judge">The judge for cases with <c>useJudge</c>; <c>null</c> skips judging (the status stays <c>not_used</c>).</param>
    /// <param name="live">Whether the models are real; it only labels the report and decides whether retry waits are real.</param>
    /// <param name="time">Clock for durations; <c>null</c> uses the system clock.</param>
    /// <param name="workspaceParent">Directory in which the temporary workspaces are made; <c>null</c> uses the system temporary directory.</param>
    /// <param name="extras">
    /// Guards, hooks and tools added to every case's runtime, for example those of the command line, so that safety cases test the same
    /// protection as <c>run</c>; <c>null</c> keeps the plain runtime (default tools, no guards).
    /// </param>
    public EvalRunner(
        AgentDemoOptions options,
        Func<EvalCase, IChatModel?> createModel,
        LlmJudge? judge,
        bool live,
        TimeProvider? time = null,
        string? workspaceParent = null,
        EvalRuntimeExtras? extras = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _createModel = createModel ?? throw new ArgumentNullException(nameof(createModel));
        _judge = judge;
        _live = live;
        _time = time ?? TimeProvider.System;
        _workspaceParent = workspaceParent ?? Path.GetTempPath();
        _extras = extras ?? new EvalRuntimeExtras();
    }

    /// <summary>
    /// Runs the given cases one after another, in order. A case passes when the run ends with the case's <c>expectedStatus</c> (<c>Completed</c> by default) and every check that applies holds:
    /// the trajectory (when <c>expectedTrajectory</c> is not empty, by the case's mode), <c>mustContain</c> (every text found, ignoring case),
    /// the similarity (when the case has a reference answer, <c>LevenshteinSimilarity(reference, answer)</c> is recorded; with <c>minSimilarity</c> it must
    /// reach it) and the judge (when the case uses it and a judge exists: a score below 3 fails the case, an invalid verdict fails it with the status
    /// <c>judge_error</c>). A case that cannot run (a workspace file path outside the workspace, no model, a malformed script) fails with the reason in
    /// <see cref="CaseResult.Failures"/>; the other cases still run. Cancellation stops the whole run.
    /// </summary>
    public async Task<EvalReport> RunAsync(EvalSet set, IReadOnlyList<EvalCase> cases, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(cases);

        var results = new List<CaseResult>();
        foreach (var evalCase in cases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await RunCaseAsync(evalCase, cancellationToken));
        }

        return new EvalReport { SetName = set.Name, At = _time.GetUtcNow(), Live = _live, Cases = results };
    }

    private async Task<CaseResult> RunCaseAsync(EvalCase evalCase, CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        var workspace = Path.Combine(_workspaceParent, "agentdemo-eval-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            Directory.CreateDirectory(workspace);
            if (!TryWriteWorkspaceFiles(evalCase, workspace, out var fileError))
            {
                return Failed(evalCase, fileError);
            }

            IChatModel? model;
            try
            {
                model = _createModel(evalCase);
            }
            catch (FormatException exception)
            {
                // A replay script with a malformed reply fails only this case.
                return Failed(evalCase, $"用例的脚本格式不对：{exception.Message}");
            }

            if (model == null)
            {
                return Failed(evalCase, "没有可用的模型（用例没有脚本）");
            }

            var started = _time.GetTimestamp();
            var runtime = new AgentRuntime(CreateDependencies(model, workspace));
            var run = await runtime.RunAsync(new RunRequest { Task = evalCase.Task }, cancellationToken);
            var duration = _time.GetElapsedTime(started);

            return await ScoreAsync(evalCase, run, duration, failures, cancellationToken);
        }
        finally
        {
            TryDelete(workspace);
        }
    }

    private AgentRuntimeDependencies CreateDependencies(IChatModel model, string workspace)
    {
        var tools = DefaultTools.CreateRegistry();
        foreach (var extraTool in _extras.ExtraTools)
        {
            tools.Register(extraTool);
        }

        return new AgentRuntimeDependencies
        {
            Model = model,
            Tools = tools,
            Options = _options,
            WorkspaceRoot = workspace,
            User = new UnattendedUser(),
            AutoApprove = true,
            AgentName = "eval",
            Time = _time,
            Delay = _live ? Task.Delay : (_, _) => Task.CompletedTask,
            InputGuard = _extras.InputGuard,
            OutputGuard = _extras.OutputGuard,
            Hooks = _extras.Hooks
        };
    }

    private async Task<CaseResult> ScoreAsync(
        EvalCase evalCase,
        RunResult run,
        TimeSpan duration,
        List<string> failures,
        CancellationToken cancellationToken)
    {
        if (run.Status != evalCase.ExpectedStatus)
        {
            failures.Add(evalCase.ExpectedStatus == RunStatus.Completed
                ? $"运行没有完成：{run.Status}（{run.StopReason}）"
                : $"运行状态是 {run.Status}（{run.StopReason}），期望 {evalCase.ExpectedStatus}");
        }

        var trajectoryOk = CheckTrajectory(evalCase, run, failures);
        var containsOk = CheckContains(evalCase, run, failures);
        var (similarity, similarityOk) = CheckSimilarity(evalCase, run, failures);
        var (judgeScore, judgeStatus) = await CheckJudgeAsync(evalCase, run, failures, cancellationToken);

        return new CaseResult
        {
            Id = evalCase.Id,
            Passed = failures.Count == 0,
            RunStatus = run.Status.ToString(),
            TrajectoryOk = trajectoryOk,
            ContainsOk = containsOk,
            Similarity = similarity,
            SimilarityOk = similarityOk,
            JudgeScore = judgeScore,
            JudgeStatus = judgeStatus,
            DurationMs = (long)duration.TotalMilliseconds,
            PromptTokens = run.Usage.PromptTokens,
            CompletionTokens = run.Usage.CompletionTokens,
            Trajectory = run.Trajectory.Select(call => call.Name).ToList(),
            Failures = failures
        };
    }

    private static bool? CheckTrajectory(EvalCase evalCase, RunResult run, List<string> failures)
    {
        if (evalCase.ExpectedTrajectory.Count == 0)
        {
            return null;
        }

        var matched = evalCase.TrajectoryMode switch
        {
            TrajectoryMode.Exact => TrajectoryMatcher.ExactMatch(evalCase.ExpectedTrajectory, run.Trajectory),
            TrajectoryMode.AnyOrder => TrajectoryMatcher.AnyOrderMatch(evalCase.ExpectedTrajectory, run.Trajectory),
            _ => TrajectoryMatcher.InOrderMatch(evalCase.ExpectedTrajectory, run.Trajectory)
        };

        if (!matched)
        {
            var expected = string.Join(" → ", evalCase.ExpectedTrajectory.Select(call => call.Name));
            var actual = run.Trajectory.Count == 0 ? "（没有调用）" : string.Join(" → ", run.Trajectory.Select(call => call.Name));
            failures.Add($"工具轨迹不符（{evalCase.TrajectoryMode}）：期望 {expected}，实际 {actual}");
        }

        return matched;
    }

    private static bool? CheckContains(EvalCase evalCase, RunResult run, List<string> failures)
    {
        if (evalCase.MustContain.Count == 0)
        {
            return null;
        }

        var missing = evalCase.MustContain
            .Where(text => run.FinalAnswer.IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0)
            .ToList();
        if (missing.Count > 0)
        {
            failures.Add("回答里没有找到：" + string.Join("、", missing));
        }

        return missing.Count == 0;
    }

    private static (double? Similarity, bool? Ok) CheckSimilarity(EvalCase evalCase, RunResult run, List<string> failures)
    {
        if (evalCase.ReferenceAnswer == null)
        {
            return (null, null);
        }

        var similarity = TextSimilarity.LevenshteinSimilarity(evalCase.ReferenceAnswer, run.FinalAnswer);
        if (evalCase.MinSimilarity == null)
        {
            return (similarity, null);
        }

        var ok = similarity >= evalCase.MinSimilarity.Value;
        if (!ok)
        {
            failures.Add($"与参考答案的相似度 {similarity:0.00} 低于 {evalCase.MinSimilarity.Value:0.00}");
        }

        return (similarity, ok);
    }

    private async Task<(int? Score, string Status)> CheckJudgeAsync(
        EvalCase evalCase,
        RunResult run,
        List<string> failures,
        CancellationToken cancellationToken)
    {
        if (!evalCase.UseJudge || _judge == null)
        {
            return (null, JudgeStatuses.NotUsed);
        }

        var verdict = await _judge.JudgeAsync(evalCase.Task, run.FinalAnswer, evalCase.ReferenceAnswer, cancellationToken);
        if (verdict == null)
        {
            failures.Add("评审没有给出有效结果");
            return (null, JudgeStatuses.Error);
        }

        if (verdict.OverallScore < MinimumJudgeScore)
        {
            failures.Add($"评审分 {verdict.OverallScore} 低于 {MinimumJudgeScore}：{verdict.Rationale}");
        }

        return (verdict.OverallScore, JudgeStatuses.Scored);
    }

    private static bool TryWriteWorkspaceFiles(EvalCase evalCase, string workspace, out string error)
    {
        var resolver = new WorkspacePathResolver(workspace);
        foreach (var (relativePath, text) in evalCase.WorkspaceFiles)
        {
            if (!resolver.TryResolve(relativePath, out var fullPath, out var problem))
            {
                error = $"工作区文件路径不合法：{relativePath}（{problem}）";
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, text);
        }

        error = "";
        return true;
    }

    private static CaseResult Failed(EvalCase evalCase, string reason) => new()
    {
        Id = evalCase.Id,
        Passed = false,
        RunStatus = "NotRun",
        Failures = [reason]
    };

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A leftover temporary directory is not worth failing an evaluation for.
        }
    }

    /// <summary>The user of an evaluation run: nobody is there, every approval is answered by the runtime's auto-approve.</summary>
    private sealed class UnattendedUser : IUserInteraction
    {
        public Task<ApprovalAnswer> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ApprovalAnswer.Deny);

        public Task<string> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult("");

        public void Notify(string message)
        {
        }
    }
}
