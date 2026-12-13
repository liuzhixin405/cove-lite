using System.Text.Json.Nodes;
using AgentDemo.Cli.Commands;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Learning;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Resilience;
using AgentDemo.Core.Resources;
using AgentDemo.Core.Memory;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Planning;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Rag;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Cli;

/// <summary>Runs the command line: reads the arguments, builds the agent and runs the chosen command.</summary>
public sealed class CliApp
{
    /// <summary>Exit code of a run that finished its task.</summary>
    public const int ExitSuccess = 0;

    /// <summary>Exit code of a run that did not finish its task (failed, stopped, cancelled, handed back).</summary>
    public const int ExitTaskNotCompleted = 1;

    /// <summary>Exit code when the <c>--model-script</c> ran out before the run ended.</summary>
    public const int ExitReplayScriptExhausted = 2;

    /// <summary>Exit code for a wrong command line or an unusable script file.</summary>
    public const int ExitUsageError = 64;

    /// <summary>The text that a chat session keeps instead of a line that the input guard refused.</summary>
    public const string BlockedChatLineText = "（这一行被输入防护拦截，内容没有保存）";

    /// <summary>The file in the workspace that <c>research</c> writes its report to without <c>--output</c> (AC-38).</summary>
    public const string ResearchReportFileName = "report.md";

    /// <summary>The heading of the critic's remarks that <c>research</c> adds to a report the critic did not approve.</summary>
    public const string ResearchCriticRemarksHeading = "评审意见：";

    /// <summary>Largest number of attempts of <c>run --goal</c>.</summary>
    public const int MaxGoalAttempts = 3;

    /// <summary>The directory of the trace files inside the data directory.</summary>
    public const string TraceDirectoryName = "traces";

    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly AgentDemoOptions _options;
    private readonly string _promptsDirectory;
    private readonly ITraceSink? _trace;

    /// <summary>Creates the application.</summary>
    /// <param name="input">Where the user types (answers and chat lines).</param>
    /// <param name="output">Where everything is shown.</param>
    /// <param name="options">The configuration (appsettings.json).</param>
    /// <param name="promptsDirectory">Directory with the prompt templates (<c>planner.md</c>, <c>roles/</c> and the others).</param>
    /// <param name="trace">
    /// Receives the trace events; <c>null</c> writes one file per run, <c>&lt;workspace&gt;/.agent/traces/&lt;runId&gt;.jsonl</c> (AC-34), and shows one
    /// warning when that directory cannot be written.
    /// </param>
    public CliApp(TextReader input, TextWriter output, AgentDemoOptions options, string promptsDirectory, ITraceSink? trace = null)
    {
        _input = input;
        _output = output;
        _options = options;
        _promptsDirectory = promptsDirectory;
        _trace = trace;
    }

    /// <summary>Runs the command line and returns the exit code.</summary>
    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            await _output.WriteLineAsync(CliArguments.Usage);
            return ExitSuccess;
        }

        if (!CliArguments.TryParse(args, out var arguments, out var error))
        {
            await _output.WriteLineAsync(error);
            await _output.WriteLineAsync(CliArguments.Usage);
            return ExitUsageError;
        }

        using var session = CreateSession(arguments!, out var sessionError);
        if (session == null)
        {
            await _output.WriteLineAsync(sessionError);
            return ExitUsageError;
        }

        int exitCode;
        try
        {
            exitCode = await RunCommandAsync(session, arguments!, cancellationToken);
        }
        finally
        {
            await session.CloseAsync();
        }

        if (session.Replay is { IsExhausted: true })
        {
            await _output.WriteLineAsync("回放脚本已用完，运行没有结束");
            return ExitReplayScriptExhausted;
        }

        return exitCode;
    }

    /// <summary>
    /// Registers the external tools (MCP servers, remote agents) and runs the chosen command; failures outside the agent run
    /// itself, also while registering (Ctrl+C while an MCP server starts, for example), become exit codes and a message.
    /// </summary>
    private async Task<int> RunCommandAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        try
        {
            await ExternalTools.RegisterAsync(session, arguments, cancellationToken);
            return arguments.Command switch
            {
                "run" => await RunTaskAsync(session, arguments, cancellationToken),
                "plan" => await ShowPlanAsync(session, arguments, cancellationToken),
                "team" => await TeamCommand.RunAsync(session, arguments, cancellationToken),
                "research" => await ResearchCommand.RunAsync(session, arguments, cancellationToken),
                "kb" => await KnowledgeCommand.RunAsync(session, arguments, cancellationToken),
                "eval" => await EvalCommand.RunAsync(session, arguments, cancellationToken),
                "explore" => await ExploreCommand.RunAsync(session, arguments, cancellationToken),
                "review" => await ReviewCommand.RunAsync(session, arguments, cancellationToken),
                "a2a" => await A2aCommand.RunAsync(session, arguments, cancellationToken),
                "mcp" => await McpCommand.RunAsync(session, arguments, cancellationToken),
                "memory" => await MemoryCommand.RunAsync(session, arguments, cancellationToken),
                "tasks" => await TasksCommand.RunAsync(session, arguments, cancellationToken),
                _ => await ChatAsync(session, arguments, cancellationToken)
            };
        }
        catch (ReplayScriptExhaustedException)
        {
            // RunAsync reports it through session.Replay.IsExhausted.
            return ExitReplayScriptExhausted;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _output.WriteLineAsync("已取消");
            return ExitTaskNotCompleted;
        }
        catch (ModelCallException exception)
        {
            await _output.WriteLineAsync($"模型调用失败：{exception.Message}");
            return ExitTaskNotCompleted;
        }
        catch (StructuredOutputException exception)
        {
            // The model's reply still had the wrong shape after the allowed corrections (a review, a plan, a research query).
            await _output.WriteLineAsync($"模型的回复不符合要求：{exception.Message}");
            return ExitTaskNotCompleted;
        }
    }

    private async Task<int> RunTaskAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        var request = new RunRequest { Task = arguments.Task! };
        var result = await session.RunOnceAsync(arguments, request, cancellationToken);
        await ShowResultAsync(result);
        return result.Status == RunStatus.Completed ? ExitSuccess : ExitTaskNotCompleted;
    }

    /// <summary>
    /// The <c>plan</c> command: writes the plan with the model that <c>run</c> would choose for the task, shows it and asks for
    /// approval (<c>--auto-approve</c> approves without asking), but runs nothing. The task goes through the input guard first
    /// (a refusal is exit code 1 without any model call), and the plan shown goes through the output guard.
    /// </summary>
    private async Task<int> ShowPlanAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        var task = arguments.Task!;
        var verdict = await session.CheckInputAsync(task, cancellationToken);
        if (!verdict.Allowed)
        {
            await _output.WriteLineAsync($"输入被拦截：{verdict.Reason}");
            return ExitTaskNotCompleted;
        }

        var complexity = ComplexityClassifier.ClassifyByRules(task);
        var (profileName, _) = session.ModelSelector.SelectProfile(complexity, requestedProfile: null);
        var planner = new LlmPlanner(session.Model(profileName), session.Prompts, session.Trace, Guid.NewGuid().ToString("N")[..12]);
        var plan = await planner.CreatePlanAsync(task, [], cancellationToken);

        bool approved;
        if (arguments.AutoApprove)
        {
            await _output.WriteLineAsync(session.CleanOutput(plan.Render()));
            approved = true;
        }
        else
        {
            var approvalRequest = PlanRunner.CreateApprovalRequest(plan, session.Dependencies.OutputGuard);
            var answer = await session.Dependencies.User.RequestApprovalAsync(approvalRequest, cancellationToken);
            approved = answer != ApprovalAnswer.Deny;
        }

        await _output.WriteLineAsync(approved
            ? "计划已批准。用 run \"<任务>\" --plan 按计划执行。"
            : "计划已拒绝，没有执行任何步骤。");
        return approved ? ExitSuccess : ExitTaskNotCompleted;
    }

    /// <summary>
    /// The <c>chat</c> command: one task per line, each run seeing the earlier ones. The conversation is kept in a session on disk
    /// (<c>--session</c> continues an earlier one); when the chat ends, the long-term facts of the conversation are stored.
    /// </summary>
    private async Task<int> ChatAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        var chat = await ChatSession.OpenAsync(session, arguments.SessionId, cancellationToken);
        if (chat == null)
        {
            await _output.WriteLineAsync($"没有这个会话：{arguments.SessionId}");
            return ExitUsageError;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            await _output.WriteAsync("> ");
            await _output.FlushAsync(cancellationToken);
            // Console.In does not watch the token while it waits for a line; WaitAsync lets Ctrl+C end the wait at once.
            var line = await _input.ReadLineAsync(cancellationToken).AsTask().WaitAsync(cancellationToken);
            if (line == null || line.Trim().ToLowerInvariant() is "exit" or "quit")
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var result = await chat.RunTurnAsync(arguments, line, cancellationToken);
            await ShowResultAsync(result);

            if (session.Replay is { IsExhausted: true })
            {
                break;
            }
        }

        // A cancelled chat is not finished: no memory extraction (its model call would be cancelled too), and the exit code says so.
        cancellationToken.ThrowIfCancellationRequested();
        await chat.FinishAsync(cancellationToken);
        return ExitSuccess;
    }

    private async Task ShowResultAsync(RunResult result)
    {
        await _output.WriteLineAsync(result.FinalAnswer);
        var reason = result.StopReason == null ? "" : $"，原因：{result.StopReason}";
        await _output.WriteLineAsync($"[状态：{result.Status}{reason}；回合 {result.Turns}；token {result.Usage.TotalTokens}]");
        if (result.RolledBackFiles.Count > 0)
        {
            await _output.WriteLineAsync("已回滚的文件：" + string.Join("、", result.RolledBackFiles));
        }
    }

    /// <summary>
    /// Checks the settings that would otherwise fail late or quietly do the wrong thing: the data directory must be one plain
    /// directory name (an empty name, <c>"."</c> or <c>"..."</c> would make the whole workspace the protected data directory), and every remote
    /// agent needs a name and an absolute http or https address. Returns the first problem, or <c>null</c>.
    /// </summary>
    internal static string? FindConfigurationProblem(AgentDemoOptions options)
    {
        // Windows drops dots and spaces at the end of a name, so "..." or ". " would be the workspace itself.
        var dataDirectoryName = options.Memory.DataDirectoryName;
        var isPlainName = !string.IsNullOrWhiteSpace(dataDirectoryName)
            && !dataDirectoryName.EndsWith('.')
            && !dataDirectoryName.EndsWith(' ')
            && dataDirectoryName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && dataDirectoryName.IndexOfAny(['/', '\\', ':']) < 0
            && !WorkspacePathResolver.IsReservedDeviceName(dataDirectoryName);
        if (!isPlainName)
        {
            return $"Memory.DataDirectoryName 必须是一个普通的目录名（不能为空，不能以点或空格结尾，不能含路径分隔符，不能是 CON、NUL 这样的设备名），现在是 \"{dataDirectoryName}\"";
        }

        foreach (var remote in options.A2a.RemoteAgents)
        {
            if (string.IsNullOrWhiteSpace(remote.Name))
            {
                return $"A2a.RemoteAgents 里有一项没有 Name（CardUrl 为 \"{remote.CardUrl}\"）";
            }

            var isHttpAddress = Uri.TryCreate(remote.CardUrl, UriKind.Absolute, out var cardAddress)
                && (cardAddress.Scheme == Uri.UriSchemeHttp || cardAddress.Scheme == Uri.UriSchemeHttps);
            if (!isHttpAddress)
            {
                return $"远程智能体 {remote.Name} 的 CardUrl 必须是 http 或 https 的绝对地址，现在是 \"{remote.CardUrl}\"";
            }
        }

        return null;
    }

    private CliSession? CreateSession(CliArguments arguments, out string error)
    {
        error = "";
        var options = _options;
        if (arguments.Protocol != null)
        {
            // The configuration object is shared with the caller; the chosen protocol is set on it for this run.
            options.Runtime.ActionProtocol = arguments.Protocol == "json"
                ? ActionProtocolKind.JsonAction
                : ActionProtocolKind.NativeToolCalls;
        }

        var workspace = Path.GetFullPath(arguments.Workspace ?? Directory.GetCurrentDirectory());
        if (!Directory.Exists(workspace))
        {
            error = $"工作目录不存在：{workspace}";
            return null;
        }

        var configurationProblem = FindConfigurationProblem(options);
        if (configurationProblem != null)
        {
            error = $"配置有误：{configurationProblem}";
            return null;
        }

        try
        {
            // The name is plain, but the directory may be a link to the workspace or above it: then nothing could be protected.
            _ = new WorkspacePathResolver(workspace, Path.Combine(workspace, options.Memory.DataDirectoryName));
        }
        catch (ArgumentException exception)
        {
            error = $"配置有误：{exception.Message}";
            return null;
        }

        ReplayChatModel? replay = null;
        if (arguments.ModelScript != null)
        {
            try
            {
                replay = ReplayChatModel.FromFile(arguments.ModelScript);
            }
            catch (Exception exception) when (exception is IOException or FormatException or UnauthorizedAccessException)
            {
                error = $"读不了回放脚本 {arguments.ModelScript}：{exception.Message}";
                return null;
            }
        }

        var trace = _trace ?? new PerRunJsonlTraceSink(
            Path.Combine(workspace, options.Memory.DataDirectoryName, TraceDirectoryName),
            message => _output.WriteLine($"[警告] {message}"));
        var httpClients = new List<HttpClient>();
        var models = replay != null
            ? new ModelSet(replay, _ => replay)
            : CreateModels(options, httpClients, trace);
        return new CliSessionBuilder(options, _input, _output, trace, _promptsDirectory, workspace, arguments, models.Default, models.ForTier, replay, httpClients).Build();
    }

    /// <summary>The run id of the trace events of model switches (they happen outside any run): <c>traces/model-fallback.jsonl</c>.</summary>
    public const string ModelFallbackTraceRunId = "model-fallback";

    /// <summary>
    /// One model per configured profile. With <c>Models.FallbackOrder</c>, each profile's model is a <see cref="FallbackChatModel"/>
    /// that tries the profile first and then the profiles of the fallback order (chapter 12). Every model has a single attempt
    /// inside the chain, because the runtime already retries the whole call. <see cref="ModelSet.ForTier"/> accepts a profile name
    /// (what <see cref="ModelSelector"/> chooses) or a tier (what routing chooses); anything else gives the default model.
    /// </summary>
    private static ModelSet CreateModels(AgentDemoOptions options, List<HttpClient> httpClients, ITraceSink trace)
    {
        var profiles = options.Models.ResolveProfiles(options.Agent);
        var plainModelsByName = new Dictionary<string, IChatModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles)
        {
            var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(profile.TimeoutSeconds) };
            httpClients.Add(httpClient);
            plainModelsByName[profile.Name] = new LlamaCppChatModel(httpClient, profile);
        }

        var modelsByName = new Dictionary<string, IChatModel>(StringComparer.OrdinalIgnoreCase);
        var modelsByTier = new Dictionary<string, IChatModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles)
        {
            var model = WithFallback(profile.Name, plainModelsByName, options.Models.FallbackOrder, trace);
            modelsByName[profile.Name] = model;
            modelsByTier.TryAdd(profile.Tier, model);
        }

        var defaultProfile = profiles.FirstOrDefault(profile => string.Equals(profile.Name, options.Models.DefaultProfile, StringComparison.OrdinalIgnoreCase)) ?? profiles[0];
        var defaultModel = modelsByName[defaultProfile.Name];
        return new ModelSet(defaultModel, nameOrTier =>
            modelsByName.GetValueOrDefault(nameOrTier) ?? modelsByTier.GetValueOrDefault(nameOrTier, defaultModel));
    }

    private static IChatModel WithFallback(
        string profileName, IReadOnlyDictionary<string, IChatModel> plainModelsByName, IReadOnlyList<string> fallbackOrder, ITraceSink trace)
    {
        var chain = new List<IChatModel> { plainModelsByName[profileName] };
        foreach (var fallbackName in fallbackOrder)
        {
            if (!string.Equals(fallbackName, profileName, StringComparison.OrdinalIgnoreCase)
                && plainModelsByName.TryGetValue(fallbackName, out var fallbackModel)
                && !chain.Contains(fallbackModel))
            {
                chain.Add(fallbackModel);
            }
        }

        if (chain.Count == 1)
        {
            return chain[0];
        }

        var singleAttempt = new RetryPolicy(1, TimeSpan.Zero, 0, (_, _) => Task.CompletedTask, Random.Shared);
        return new FallbackChatModel(chain, _ => singleAttempt, trace, ModelFallbackTraceRunId);
    }

    private sealed record ModelSet(IChatModel Default, Func<string, IChatModel> ForTier);
}
