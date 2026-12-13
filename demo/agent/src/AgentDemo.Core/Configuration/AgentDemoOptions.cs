using AgentDemo.Core.Models;
using AgentDemo.Core.Resilience;
using AgentDemo.Core.Safety;

namespace AgentDemo.Core.Configuration;

/// <summary>Root of all configuration. Bound from appsettings.json; every section has working defaults.</summary>
public sealed class AgentDemoOptions
{
    /// <summary>Legacy model endpoint settings (kept for compatibility).</summary>
    public AgentConfig Agent { get; set; } = new();

    /// <summary>Model profiles and fallback order.</summary>
    public ModelsOptions Models { get; set; } = new();

    /// <summary>Runtime loop settings.</summary>
    public RuntimeOptions Runtime { get; set; } = new();

    /// <summary>Routing rules.</summary>
    public RoutingOptions Routing { get; set; } = new();

    /// <summary>Resource limits of one run.</summary>
    public BudgetOptions Budget { get; set; } = new();

    /// <summary>Approval rules for risky tools.</summary>
    public ApprovalOptions Approval { get; set; } = new();

    /// <summary>Guardrail settings.</summary>
    public SafetyOptions Safety { get; set; } = new();

    /// <summary>Memory and session settings.</summary>
    public MemoryOptions Memory { get; set; } = new();

    /// <summary>Knowledge base settings.</summary>
    public RagOptions Rag { get; set; } = new();

    /// <summary>Multi-agent limits.</summary>
    public AgentsOptions Agents { get; set; } = new();

    /// <summary>MCP servers to connect to.</summary>
    public McpOptions Mcp { get; set; } = new();

    /// <summary>A2A server and remote agents.</summary>
    public A2aOptions A2a { get; set; } = new();

    /// <summary>Evaluation settings.</summary>
    public EvalOptions Eval { get; set; } = new();
}

/// <summary>One model profile: the same or another server with its own parameters.</summary>
public sealed class ModelProfileOptions
{
    /// <summary>Profile name, e.g. <c>strong</c> or <c>fast</c>.</summary>
    public string Name { get; set; } = "strong";

    /// <summary>OpenAI-compatible base URL ending in <c>/v1</c>.</summary>
    public string BaseUrl { get; set; } = "http://localhost:8080/v1";

    /// <summary>Model name sent in requests.</summary>
    public string Model { get; set; } = "default";

    /// <summary>Optional API key.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>strong</c> for hard tasks, <c>fast</c> for simple ones.</summary>
    public string Tier { get; set; } = "strong";

    /// <summary>Default maximum completion tokens.</summary>
    public int MaxTokens { get; set; } = 4096;

    /// <summary>Default sampling temperature.</summary>
    public double Temperature { get; set; } = 0.2;

    /// <summary>Cost units per 1000 tokens (0 for local models).</summary>
    public decimal CostPer1kTokens { get; set; }

    /// <summary>Request timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Asks the server not to think before answering (<c>chat_template_kwargs: {"enable_thinking": false}</c>, understood by
    /// llama-server with a thinking model such as Qwen; tested on 2026-12-13: no reasoning, 2 instead of 25 completion tokens for a
    /// one-number answer). For the fast profile, whose calls (routing, checks, short JSON) need no thinking and would otherwise
    /// spend part of <see cref="MaxTokens"/> on it.
    /// </summary>
    public bool DisableThinking { get; set; }
}

/// <summary>Model profiles and their fallback order.</summary>
public sealed class ModelsOptions
{
    /// <summary>Profile used when none is requested.</summary>
    public string DefaultProfile { get; set; } = "strong";

    /// <summary>Configured profiles. When empty, one is built from the legacy <c>Agent</c> section.</summary>
    public List<ModelProfileOptions> Profiles { get; set; } = [];

    /// <summary>Profile names to try in order when a model keeps failing.</summary>
    public List<string> FallbackOrder { get; set; } = [];

    /// <summary>
    /// Returns the configured profiles, or a single <c>strong</c> profile built from <paramref name="legacy"/>
    /// when none are configured.
    /// </summary>
    public IReadOnlyList<ModelProfileOptions> ResolveProfiles(AgentConfig legacy)
    {
        if (Profiles.Count > 0)
        {
            return Profiles;
        }

        return
        [
            new ModelProfileOptions
            {
                Name = "strong",
                BaseUrl = legacy.BaseUrl,
                Model = legacy.ModelName,
                ApiKey = legacy.ApiKey,
                Tier = "strong",
                TimeoutSeconds = legacy.ModelTimeoutSeconds
            }
        ];
    }
}

/// <summary>How the model's actions are exchanged with the runtime.</summary>
public enum ActionProtocolKind
{
    /// <summary>OpenAI-style <c>tool_calls</c>.</summary>
    NativeToolCalls,

    /// <summary>Tool calls written as JSON in the reply text.</summary>
    JsonAction
}

/// <summary>Reasoning strategy of a run.</summary>
public enum ReasoningMode
{
    /// <summary>Answer directly.</summary>
    Direct,

    /// <summary>Chain of thought prompt.</summary>
    Cot,

    /// <summary>Think-act-observe loop (default).</summary>
    React,

    /// <summary>Several samples and a vote.</summary>
    SelfConsistency,

    /// <summary>Tree-of-thought search.</summary>
    TreeOfThought
}

/// <summary>Runtime loop settings.</summary>
public sealed class RuntimeOptions
{
    /// <summary>Action protocol.</summary>
    public ActionProtocolKind ActionProtocol { get; set; } = ActionProtocolKind.NativeToolCalls;

    /// <summary>Maximum model turns per run.</summary>
    public int MaxTurns { get; set; } = 30;

    /// <summary>Maximum read-only tool calls executed in parallel in one turn.</summary>
    public int MaxParallelReadOnlyTools { get; set; } = 4;

    /// <summary>Reasoning strategy.</summary>
    public ReasoningMode ReasoningMode { get; set; } = ReasoningMode.React;

    /// <summary>Context window in tokens; 0 switches the summarising of old messages off (the window is not read from the server).</summary>
    public int ContextWindowTokens { get; set; }

    /// <summary>Share of the window that triggers summarising old messages.</summary>
    public double CompressionThreshold { get; set; } = 0.8;

    /// <summary>Maximum re-plans after a failed plan step.</summary>
    public int MaxReplans { get; set; } = 2;

    /// <summary>Restore changed files when a run fails.</summary>
    public bool RollbackOnFailure { get; set; }

    /// <summary>Send the final answer through a critic before returning it.</summary>
    public bool ReflectFinalAnswer { get; set; }

    /// <summary>Maximum critic rounds when <see cref="ReflectFinalAnswer"/> is on.</summary>
    public int MaxReflectionIterations { get; set; } = 2;

    /// <summary>How model calls are retried after a transient failure (chapter 12).</summary>
    public ModelRetryOptions ModelRetry { get; set; } = new();
}

/// <summary>
/// The retry of model calls after a transient failure (timeout, 429, 5xx): the run's own calls in <c>AgentRuntime</c>, and in the
/// command line also the calls of the planner, router, critic, memory extraction and the other helpers.
/// </summary>
public sealed class ModelRetryOptions
{
    /// <summary>Total attempts including the first one; at least 1 (1 means no retry).</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>The wait before the first retry, in seconds; it doubles for each further retry.</summary>
    public double BaseDelaySeconds { get; set; } = 1;

    /// <summary>The random spread of each wait, 0 to 1 (0.2 means ±20%).</summary>
    public double JitterRatio { get; set; } = 0.2;

    /// <summary>
    /// The policy of these settings. A value out of range (fewer than 1 attempt, a negative wait, a spread outside 0 to 1) throws
    /// <see cref="ArgumentOutOfRangeException"/> naming the setting.
    /// </summary>
    public RetryPolicy CreatePolicy(Func<TimeSpan, CancellationToken, Task> delay, Random random)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttempts, 1, "Runtime.ModelRetry.MaxAttempts");
        ArgumentOutOfRangeException.ThrowIfNegative(BaseDelaySeconds, "Runtime.ModelRetry.BaseDelaySeconds");
        ArgumentOutOfRangeException.ThrowIfNegative(JitterRatio, "Runtime.ModelRetry.JitterRatio");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(JitterRatio, 1, "Runtime.ModelRetry.JitterRatio");
        return new RetryPolicy(MaxAttempts, TimeSpan.FromSeconds(BaseDelaySeconds), JitterRatio, delay, random);
    }
}

/// <summary>One routing rule.</summary>
public sealed class RoutingRule
{
    /// <summary>Case-insensitive regular expression.</summary>
    public string Pattern { get; set; } = "";

    /// <summary>Route chosen when the pattern matches.</summary>
    public string Route { get; set; } = "";
}

/// <summary>What happens to a task that was routed to a route.</summary>
public enum RouteMode
{
    /// <summary>One ReAct run with the route's tools and model tier.</summary>
    Run,

    /// <summary>Make a plan, let the user approve it, then run its steps one by one.</summary>
    Plan,

    /// <summary>The task is too vague: hand it back to the user with a request for details.</summary>
    Clarify
}

/// <summary>What a route means: how the task is run, with which tools and on which model tier.</summary>
public sealed class RouteTargetOptions
{
    /// <summary>What kind of tasks belong here; shown to the model when it has to choose a route.</summary>
    public string Description { get; set; } = "";

    /// <summary>How the task is run; <c>null</c> in a configured entry keeps the mode of the built-in route (<see cref="RouteMode.Run"/> for a new route).</summary>
    public RouteMode? Mode { get; set; }

    /// <summary>
    /// Names of the tools the run may use; <c>null</c> means all registered tools in a resolved route. In a configured entry
    /// <c>null</c> (not written) keeps the tools of the built-in route of the same name; see <see cref="NoTools"/> and
    /// <see cref="AllTools"/> for the cases a list cannot say.
    /// </summary>
    public List<string>? Tools { get; set; }

    /// <summary>
    /// The route gets no tools at all. Needed because the configuration cannot say it with <c>"Tools": []</c>: the binder leaves an
    /// empty list <c>null</c>. Wins over <see cref="AllTools"/> and <see cref="Tools"/> (least privilege).
    /// </summary>
    public bool NoTools { get; set; }

    /// <summary>The route gets all registered tools, also when it replaces a built-in route that has a tool list. Wins over <see cref="Tools"/>.</summary>
    public bool AllTools { get; set; }

    /// <summary>Model tier (<c>strong</c> or <c>fast</c>); <c>null</c> uses the default model (in a configured entry: keeps the built-in route's tier).</summary>
    public string? Tier { get; set; }
}

/// <summary>Routing settings.</summary>
public sealed class RoutingOptions
{
    /// <summary>Route used when nothing else decides.</summary>
    public string FallbackRoute { get; set; } = "clarify";

    /// <summary>Ask the model to route when no rule matches.</summary>
    public bool UseLlmRouter { get; set; } = true;

    /// <summary>Rules checked first, in order.</summary>
    public List<RoutingRule> Rules { get; set; } = [];

    /// <summary>
    /// Routes defined in appsettings.json, by route name. Use <see cref="ResolveTargets"/> to get the routes in effect: a configured
    /// entry changes only what it writes of the built-in route of the same name (they are not bound onto the built-in ones, because
    /// the configuration binder would add a configured tool list to the default one).
    /// </summary>
    public Dictionary<string, RouteTargetOptions> Targets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What each route means: the built-in routes (read-only questions get the read-only tools on the fast tier,
    /// changes get all tools on the strong tier, large tasks get a plan, vague tasks a question back to the user),
    /// with every entry of <see cref="Targets"/> added, or laid over the built-in one of the same name: an empty description and a
    /// <c>null</c> mode, tier or tool list keep the built-in value. In the result <see cref="RouteTargetOptions.Mode"/> is set,
    /// <see cref="RouteTargetOptions.Tools"/> is the final list (<c>null</c> = all tools, empty = none) and the two flags are false.
    /// </summary>
    public Dictionary<string, RouteTargetOptions> ResolveTargets()
    {
        var builtInTargets = CreateBuiltInTargets();
        var targets = new Dictionary<string, RouteTargetOptions>(StringComparer.OrdinalIgnoreCase);
        foreach (var (routeName, builtIn) in builtInTargets)
        {
            targets[routeName] = Resolve(builtIn, builtIn: null);
        }

        foreach (var (routeName, configured) in Targets)
        {
            targets[routeName] = Resolve(configured, builtInTargets.GetValueOrDefault(routeName));
        }

        return targets;
    }

    private static RouteTargetOptions Resolve(RouteTargetOptions target, RouteTargetOptions? builtIn)
    {
        List<string>? tools;
        if (target.NoTools)
        {
            tools = [];
        }
        else if (target.AllTools)
        {
            tools = null;
        }
        else
        {
            tools = target.Tools ?? builtIn?.Tools;
        }

        return new RouteTargetOptions
        {
            Description = target.Description.Length > 0 ? target.Description : builtIn?.Description ?? "",
            Mode = target.Mode ?? builtIn?.Mode ?? RouteMode.Run,
            Tools = tools == null ? null : [.. tools],
            Tier = target.Tier ?? builtIn?.Tier
        };
    }

    private static Dictionary<string, RouteTargetOptions> CreateBuiltInTargets() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["read"] = new RouteTargetOptions
        {
            Description = "只需要阅读、搜索或解释代码和文件，不修改任何东西",
            Tools = ["read_file", "search_files", "list_dir", "read_many_files", "note"],
            Tier = "fast"
        },
        ["write"] = new RouteTargetOptions
        {
            Description = "需要创建或修改文件的小任务",
            Tier = "strong"
        },
        ["plan"] = new RouteTargetOptions
        {
            Description = "涉及多个文件或多个阶段的大任务，需要先拆成步骤",
            Mode = RouteMode.Plan,
            Tier = "strong"
        },
        ["clarify"] = new RouteTargetOptions
        {
            Description = "请求太含糊，需要先向用户问清楚",
            Mode = RouteMode.Clarify
        }
    };
}

/// <summary>Resource limits of a run. A value of 0 means no limit.</summary>
public sealed class BudgetOptions
{
    /// <summary>Maximum prompt plus completion tokens.</summary>
    public int MaxTotalTokens { get; set; } = 400_000;

    /// <summary>Maximum tool calls.</summary>
    public int MaxToolCalls { get; set; } = 80;

    /// <summary>Maximum wall-clock seconds.</summary>
    public int MaxWallClockSeconds { get; set; } = 3600;

    /// <summary>Maximum cost units.</summary>
    public decimal MaxCostUnits { get; set; }
}

/// <summary>One approval rule; the first matching rule wins.</summary>
public sealed class ApprovalRule
{
    /// <summary>Tool name the rule applies to.</summary>
    public string Tool { get; set; } = "";

    /// <summary>Optional text the call arguments must contain.</summary>
    public string? ArgumentContains { get; set; }

    /// <summary>What to do when the rule matches.</summary>
    public ApprovalDecision Decision { get; set; } = ApprovalDecision.Ask;
}

/// <summary>Approval defaults and rules.</summary>
public sealed class ApprovalOptions
{
    /// <summary>Default for tools that write files.</summary>
    public ApprovalDecision DefaultForWrite { get; set; } = ApprovalDecision.Ask;

    /// <summary>Default for tools that run processes.</summary>
    public ApprovalDecision DefaultForExecute { get; set; } = ApprovalDecision.Ask;

    /// <summary>Default for tools that reach outside the workspace.</summary>
    public ApprovalDecision DefaultForExternal { get; set; } = ApprovalDecision.Ask;

    /// <summary>Rules checked in order before the defaults.</summary>
    public List<ApprovalRule> Rules { get; set; } = [];
}

/// <summary>Guardrail settings.</summary>
public sealed class SafetyOptions
{
    /// <summary>Longest accepted user input.</summary>
    public int MaxInputCharacters { get; set; } = 20_000;

    /// <summary>Also let the model judge inputs against the policy list.</summary>
    public bool UseLlmPolicyCheck { get; set; }

    /// <summary>Redact secrets in tool output before the model sees it.</summary>
    public bool RedactToolOutputForModel { get; set; }

    /// <summary>
    /// Executable names (without extension) that <c>run_command</c> may start. An allowed program can run other code itself (see
    /// <c>CommandPolicy</c>), so by default every call needs an approval (<c>Approval.DefaultForExecute</c>).
    /// </summary>
    public List<string> AllowedCommands { get; set; } = ["dotnet", "git"];

    /// <summary>Timeout of a command in seconds.</summary>
    public int CommandTimeoutSeconds { get; set; } = 120;
}

/// <summary>Memory and session settings.</summary>
public sealed class MemoryOptions
{
    /// <summary>Directory name for runtime data inside the workspace.</summary>
    public string DataDirectoryName { get; set; } = ".agent";

    /// <summary>Project instruction files, first existing one is used.</summary>
    public List<string> ProjectInstructionFiles { get; set; } = ["AGENT.md", "AGENTS.md"];

    /// <summary>Long-term memories recalled into a run.</summary>
    public int MaxRecalledMemories { get; set; } = 5;

    /// <summary>Past experiences shown to the model as examples.</summary>
    public int MaxExperienceExamples { get; set; } = 2;
}

/// <summary>Knowledge base settings.</summary>
public sealed class RagOptions
{
    /// <summary>Workspace-relative directories that are indexed.</summary>
    public List<string> SourceDirectories { get; set; } = ["docs"];

    /// <summary>File extensions that are indexed.</summary>
    public List<string> Extensions { get; set; } = [".md", ".txt", ".cs"];

    /// <summary>Maximum characters per chunk.</summary>
    public int ChunkSize { get; set; } = 800;

    /// <summary>Characters repeated at the start of the next chunk.</summary>
    public int ChunkOverlap { get; set; } = 100;

    /// <summary>Use the embeddings endpoint in addition to BM25.</summary>
    public bool UseEmbeddings { get; set; }

    /// <summary>Default number of results.</summary>
    public int TopK { get; set; } = 5;
}

/// <summary>Multi-agent limits.</summary>
public sealed class AgentsOptions
{
    /// <summary>Maximum nesting depth of agents.</summary>
    public int MaxDepth { get; set; } = 3;

    /// <summary>Maximum delegations of one supervisor.</summary>
    public int MaxDelegations { get; set; } = 8;
}

/// <summary>One MCP server started as a child process.</summary>
public sealed class McpServerOptions
{
    /// <summary>Executable to start.</summary>
    public string Command { get; set; } = "";

    /// <summary>Command line arguments.</summary>
    public List<string> Args { get; set; } = [];

    /// <summary>Extra environment variables.</summary>
    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>When not empty, only these tools are exposed.</summary>
    public List<string> ToolFilter { get; set; } = [];
}

/// <summary>MCP client settings.</summary>
public sealed class McpOptions
{
    /// <summary>Servers by name.</summary>
    public Dictionary<string, McpServerOptions> Servers { get; set; } = [];
}

/// <summary>A remote A2A agent.</summary>
public sealed class RemoteAgentOptions
{
    /// <summary>Name used for the tool.</summary>
    public string Name { get; set; } = "";

    /// <summary>Base URL of the remote agent (the card is read from its well-known path).</summary>
    public string CardUrl { get; set; } = "";

    /// <summary>API key sent in <c>X-API-Key</c>.</summary>
    public string? ApiKey { get; set; }
}

/// <summary>A2A server and client settings.</summary>
public sealed class A2aOptions
{
    /// <summary>HttpListener prefix of the server.</summary>
    public string ListenPrefix { get; set; } = "http://localhost:8765/";

    /// <summary>When not empty, requests must send it in <c>X-API-Key</c>.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Description published in the agent card.</summary>
    public string Description { get; set; } = "按《智能体设计模式》实现的本地编码智能体";

    /// <summary>Remote agents that become tools.</summary>
    public List<RemoteAgentOptions> RemoteAgents { get; set; } = [];
}

/// <summary>Evaluation settings.</summary>
public sealed class EvalOptions
{
    /// <summary>Pass-rate drop (0-1) that counts as a regression.</summary>
    public double RegressionThreshold { get; set; } = 0.05;
}
