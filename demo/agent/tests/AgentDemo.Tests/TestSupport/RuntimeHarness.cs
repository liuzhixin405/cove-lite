using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Tests.TestSupport;

/// <summary>
/// Builds an <see cref="AgentRuntime"/> for tests: a temporary workspace, the default tools, a scripted user,
/// a recording trace sink and a delay function that does not really wait.
/// </summary>
public sealed class RuntimeHarness : IDisposable
{
    /// <summary>Creates a harness with a fresh temporary workspace.</summary>
    public RuntimeHarness()
    {
        Tools = CreateDefaultTools();
    }

    /// <summary>The temporary workspace.</summary>
    public TempWorkspace Workspace { get; } = new();

    /// <summary>Configuration; tests change it before calling <see cref="RunAsync"/>.</summary>
    public AgentDemoOptions Options { get; } = new();

    /// <summary>The scripted user.</summary>
    public FakeUserInteraction User { get; init; } = new();

    /// <summary>All trace events.</summary>
    public RecordingTraceSink Trace { get; } = new();

    /// <summary>The waits the runtime asked for.</summary>
    public RecordingDelay Delay { get; } = new();

    /// <summary>The tools of the run; tests may register more.</summary>
    public AgentToolRegistry Tools { get; }

    /// <summary>Hooks used by the run.</summary>
    public IAgentHooks Hooks { get; set; } = NoopHooks.Instance;

    /// <summary>Turn every approval question into "allow".</summary>
    public bool AutoApprove { get; set; }

    /// <summary>Checks the task before the model sees it; <c>null</c> checks nothing.</summary>
    public IInputGuard? InputGuard { get; set; }

    /// <summary>Cleans the final answer; <c>null</c> leaves it as it is.</summary>
    public OutputGuard? OutputGuard { get; set; }

    /// <summary>Receives approvals, guard decisions and escalations; <c>null</c> writes no audit log.</summary>
    public AuditLog? Audit { get; set; }

    /// <summary>Makes the extras of a run whose request has none.</summary>
    public PromptExtrasProvider? ExtrasProvider { get; set; }

    /// <summary>Budget used by the run.</summary>
    public Func<IRunBudget> CreateBudget { get; set; } = () => new UnlimitedBudget();

    /// <summary>Gives the model of a tier; <c>null</c> when the test has only one model.</summary>
    public Func<string, IChatModel>? ModelForTier { get; set; }

    /// <inheritdoc />
    public void Dispose() => Workspace.Dispose();

    /// <summary>Runs <paramref name="task"/> against <paramref name="model"/>.</summary>
    public Task<RunResult> RunAsync(IChatModel model, string task = "任务", CancellationToken cancellationToken = default) =>
        RunAsync(model, new RunRequest { Task = task }, cancellationToken);

    /// <summary>Runs <paramref name="request"/> against <paramref name="model"/>.</summary>
    public Task<RunResult> RunAsync(IChatModel model, RunRequest request, CancellationToken cancellationToken = default) =>
        new AgentRuntime(CreateDependencies(model)).RunAsync(request, cancellationToken);

    /// <summary>Everything a runtime needs, built from the harness settings.</summary>
    public AgentRuntimeDependencies CreateDependencies(IChatModel model) => new()
    {
        Model = model,
        ModelForTier = ModelForTier,
        Tools = Tools,
        Options = Options,
        WorkspaceRoot = Workspace.Root,
        User = User,
        Trace = Trace,
        Hooks = Hooks,
        CreateBudget = CreateBudget,
        AutoApprove = AutoApprove,
        InputGuard = InputGuard,
        OutputGuard = OutputGuard,
        Audit = Audit,
        ExtrasProvider = ExtrasProvider,
        Delay = Delay.Wait,
        Random = new Random(42)
    };

    private static AgentToolRegistry CreateDefaultTools() => DefaultTools.CreateRegistry();
}
