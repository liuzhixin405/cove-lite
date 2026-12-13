using AgentDemo.Cli.Commands;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Learning;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Memory;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Planning;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Rag;
using AgentDemo.Core.Resources;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Goals;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Cli;

/// <summary>Puts the runtime, the stores, the guards, the hooks and the tools of a command line together.</summary>
internal sealed class CliSessionBuilder(
    AgentDemoOptions options,
    TextReader input,
    TextWriter output,
    ITraceSink trace,
    string promptsDirectory,
    string workspace,
    CliArguments arguments,
    IChatModel defaultModel,
    Func<string, IChatModel> modelForTier,
    ReplayChatModel? replay,
    List<HttpClient> httpClients)
{
    /// <summary>The name of the file of the long-term memories inside the data directory.</summary>
    public const string MemoryFileName = "memory.json";

    /// <summary>The name of the file of the experiences.</summary>
    public const string ExperienceFileName = "experiences.json";

    /// <summary>The name of the file of the audit log.</summary>
    public const string AuditFileName = "audit.jsonl";

    /// <summary>The name of the file of the ratings.</summary>
    public const string FeedbackFileName = "feedback.jsonl";

    public CliSession Build()
    {
        var time = TimeProvider.System;
        var dataDirectory = Path.Combine(workspace, options.Memory.DataDirectoryName);
        var memory = new JsonMemoryStore(Path.Combine(dataDirectory, MemoryFileName), time);
        var experiences = new ExperienceStore(Path.Combine(dataDirectory, ExperienceFileName));
        var sessions = new JsonFileSessionService(dataDirectory, time);
        var audit = new AuditLog(Path.Combine(dataDirectory, AuditFileName), time);
        var feedback = new FeedbackStore(Path.Combine(dataDirectory, FeedbackFileName), experiences, time);
        var redactor = new SensitiveDataRedactor();
        var prompts = new PromptLibrary(promptsDirectory, new Dictionary<string, string>());
        var embedder = CreateEmbedder();
        var extrasProvider = new PromptExtrasProvider(workspace, options.Memory, memory, experiences);

        // AgentRuntime retries its own model calls; every other caller gets models that retry by themselves (Runtime.ModelRetry),
        // the knowledge search tool too: its model call happens inside the tool, where the runtime's retry does not reach.
        var helperRetryPolicy = options.Runtime.ModelRetry.CreatePolicy(Task.Delay, Random.Shared);
        IChatModel HelperModelForTier(string tier) => new RetryingChatModel(modelForTier(tier), helperRetryPolicy);
        var helperDefaultModel = new RetryingChatModel(defaultModel, helperRetryPolicy);

        var tools = CreateTools(memory, time, dataDirectory, embedder, helperDefaultModel);

        CliSession? created = null;
        var dependencies = new AgentRuntimeDependencies
        {
            Model = defaultModel,
            ModelForTier = modelForTier,
            Tools = tools,
            Options = options,
            WorkspaceRoot = workspace,
            User = new ConsoleUserInteraction(input, output),
            Trace = trace,
            Hooks = CreateHooks(redactor, HelperModelForTier("fast"), () => created?.CurrentState),
            AutoApprove = arguments.AutoApprove,
            InputGuard = CreateInputGuard(HelperModelForTier("fast")),
            OutputGuard = new OutputGuard(redactor),
            Audit = audit,
            ExtrasProvider = extrasProvider,
            CreateBudget = () => CreateBudget(time)
        };
        var runtime = new AgentRuntime(dependencies);
        // Chapter 11: checks a step's acceptance criteria and the --goal statements with the fast model as judge.
        var goalMonitor = new GoalMonitor(workspace, new WorkspacePathResolver(workspace), new ProcessCommandRunner(), HelperModelForTier("fast"));
        created = new CliSession(httpClients)
        {
            Options = options,
            Workspace = workspace,
            DataDirectory = dataDirectory,
            UserId = arguments.UserId,
            Dependencies = dependencies,
            HelperModelForTier = HelperModelForTier,
            DefaultModel = helperDefaultModel,
            Runtime = runtime,
            PlanRunner = new PlanRunner(dependencies, runtime, prompts, goalMonitor),
            GoalMonitor = goalMonitor,
            ModelSelector = new ModelSelector(options.Models),
            Prompts = prompts,
            Trace = trace,
            Input = input,
            Output = output,
            Memory = memory,
            Experiences = experiences,
            Sessions = sessions,
            Feedback = feedback,
            ExtrasProvider = extrasProvider,
            Replay = replay,
            Embedder = embedder
        };
        return created;
    }

    /// <summary>The limits of one run (chapter 16): tokens, tool calls, wall-clock time and cost from <c>Budget</c>.</summary>
    private BudgetTracker CreateBudget(TimeProvider time)
    {
        var costPer1kTokensByProfile = options.Models.ResolveProfiles(options.Agent)
            .ToDictionary(profile => profile.Name, profile => profile.CostPer1kTokens);
        return new BudgetTracker(options.Budget, time, costPer1kTokensByProfile);
    }

    private IEmbedder? CreateEmbedder()
    {
        if (!options.Rag.UseEmbeddings || replay != null)
        {
            return null;
        }

        // Like the default model (CliApp): a DefaultProfile that names no profile falls back to the first one.
        var profiles = options.Models.ResolveProfiles(options.Agent);
        var profile = profiles.FirstOrDefault(candidate => string.Equals(candidate.Name, options.Models.DefaultProfile, StringComparison.OrdinalIgnoreCase)) ?? profiles[0];
        var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(profile.TimeoutSeconds) };
        httpClients.Add(httpClient);
        return new LlamaCppEmbedder(httpClient, profile);
    }

    private AgentToolRegistry CreateTools(IMemoryStore memory, TimeProvider time, string dataDirectory, IEmbedder? embedder, IChatModel retrieverModel)
    {
        var tools = DefaultTools.CreateRegistry();
        tools.Register(new AskUserTool());
        tools.Register(new EscalateTool(time));
        tools.Register(new ExitLoopTool());
        tools.Register(new SaveMemoryTool(memory));
        tools.Register(new RecallMemoryTool(memory));
        tools.Register(new RunCommandTool(new CommandPolicy(options.Safety), new ProcessCommandRunner(), options.Safety));
        // The priority task queue of AC-35 (.agent/tasks.json).
        tools.Register(new TaskCreateTool(time));
        tools.Register(new TaskSetPriorityTool(time));
        tools.Register(new TaskAssignTool(time));
        tools.Register(new TaskListTool(time));

        var indexPath = KnowledgeCommand.IndexPath(dataDirectory);
        if (File.Exists(indexPath))
        {
            var knowledgeBase = KnowledgeCommand.CreateKnowledgeBase(options, workspace, dataDirectory, embedder);
            tools.Register(new KnowledgeSearchTool(new AgenticRetriever(knowledgeBase, retrieverModel)));
        }

        return tools;
    }

    private IAgentHooks CreateHooks(SensitiveDataRedactor redactor, IChatModel summaryModel, Func<SessionState?> currentState)
    {
        // The progress lines come after the safety hooks: a call those block is shown with its refusal, and a tool output is shown as the
        // model gets it (redacted when Safety.RedactToolOutputForModel is on).
        var hooks = new List<IAgentHooks>
        {
            new SafetyHooks(options.Safety, redactor),
            new ConsoleProgressHooks(output),
            new PersonalizationHook(currentState)
        };
        if (options.Runtime.ContextWindowTokens > 0)
        {
            var policy = new ContextWindowPolicy(options.Runtime.ContextWindowTokens, options.Runtime.CompressionThreshold);
            hooks.Add(new ContextWindowHook(policy, ContextWindowHook.SummarizerFor(summaryModel)));
        }

        return new CompositeHooks(hooks);
    }

    private IInputGuard CreateInputGuard(IChatModel policyModel)
    {
        IPolicyEvaluator? evaluator = options.Safety.UseLlmPolicyCheck
            ? new LlmPolicyEvaluator(policyModel, LlmPolicyEvaluator.DefaultPolicies)
            : null;
        return new InputGuard(options.Safety, new InjectionDetector(), evaluator);
    }
}
