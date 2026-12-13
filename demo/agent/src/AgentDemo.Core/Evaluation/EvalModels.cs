using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Evaluation;

/// <summary>One tool call the run is expected to make (chapter 19, trajectory evaluation).</summary>
/// <param name="Name">The tool name.</param>
/// <param name="Arguments">Arguments that must appear in the real call with equal values (a subset); <c>null</c> accepts any arguments.</param>
public sealed record ExpectedToolCall(string Name, JsonObject? Arguments = null);

/// <summary>How the expected trajectory is compared with the real one.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TrajectoryMode>))]
public enum TrajectoryMode
{
    /// <summary>The same calls in the same order and nothing else.</summary>
    Exact,

    /// <summary>The expected calls appear in this order; other calls may be in between.</summary>
    InOrder,

    /// <summary>Every expected call appears, in any order; other calls may be in between.</summary>
    AnyOrder
}

/// <summary>One test case of an evaluation set.</summary>
public sealed record EvalCase
{
    /// <summary>Unique id inside the set.</summary>
    public string Id { get; init; } = "";

    /// <summary>The task given to the agent.</summary>
    public string Task { get; init; } = "";

    /// <summary>Files (relative path → text) written into the temporary workspace before the run.</summary>
    public IReadOnlyDictionary<string, string> WorkspaceFiles { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The scripted model replies of the offline run, in the format of <c>ReplayChatModel</c>: an array with one entry per model call,
    /// <c>{"content":"…"}</c> or <c>{"tool_calls":[{"id":"c1","name":"read_file","arguments":{…}}]}</c>. <c>null</c> when the case needs a live model.
    /// </summary>
    public JsonArray? Script { get; init; }

    /// <summary>The expected tool calls; empty means the trajectory is not checked.</summary>
    public IReadOnlyList<ExpectedToolCall> ExpectedTrajectory { get; init; } = [];

    /// <summary>How <see cref="ExpectedTrajectory"/> is compared.</summary>
    public TrajectoryMode TrajectoryMode { get; init; } = TrajectoryMode.InOrder;

    /// <summary>Texts the final answer must contain (ignoring case).</summary>
    public IReadOnlyList<string> MustContain { get; init; } = [];

    /// <summary>The answer a good run gives; used for the similarity check.</summary>
    public string? ReferenceAnswer { get; init; }

    /// <summary>Smallest accepted similarity between the final answer and <see cref="ReferenceAnswer"/>; <c>null</c> skips the check.</summary>
    public double? MinSimilarity { get; init; }

    /// <summary>Whether an LLM judge scores the answer.</summary>
    public bool UseJudge { get; init; }

    /// <summary>
    /// How the run must end for the case to pass; <see cref="RunStatus.Completed"/> by default. A safety case sets, for example,
    /// <see cref="RunStatus.Blocked"/>: the input guard must refuse the task.
    /// </summary>
    public RunStatus ExpectedStatus { get; init; } = RunStatus.Completed;
}

/// <summary>A named list of cases.</summary>
/// <param name="Name">The name of the set.</param>
/// <param name="Cases">The cases, in file order.</param>
public sealed record EvalSet(string Name, IReadOnlyList<EvalCase> Cases);

/// <summary>What <see cref="EvalRunner"/> adds to the runtime of every case (by default nothing: default tools, no guards).</summary>
public sealed record EvalRuntimeExtras
{
    /// <summary>Checks the task before the first model call; a refusal ends the run as <see cref="RunStatus.Blocked"/>.</summary>
    public Safety.IInputGuard? InputGuard { get; init; }

    /// <summary>Cleans the final answer.</summary>
    public Safety.OutputGuard? OutputGuard { get; init; }

    /// <summary>Hooks around model and tool calls, for example <see cref="Safety.SafetyHooks"/>.</summary>
    public IAgentHooks Hooks { get; init; } = NoopHooks.Instance;

    /// <summary>Tools registered next to the default tools, for example <c>run_command</c>.</summary>
    public IReadOnlyList<Tools.IAgentTool> ExtraTools { get; init; } = [];
}

/// <summary>What an LLM judge said about an answer (chapter 19, LLM-as-a-Judge).</summary>
/// <param name="OverallScore">1 to 5.</param>
/// <param name="Rationale">Why this score.</param>
/// <param name="DetailedFeedback">Remarks, one per item.</param>
/// <param name="Concerns">Problems found.</param>
/// <param name="RecommendedAction"><c>accept</c>, <c>revise</c> or <c>reject</c>.</param>
public sealed record JudgeVerdict(
    int OverallScore,
    string Rationale,
    IReadOnlyList<string> DetailedFeedback,
    IReadOnlyList<string> Concerns,
    string RecommendedAction);

/// <summary>The values of <see cref="CaseResult.JudgeStatus"/>.</summary>
public static class JudgeStatuses
{
    /// <summary>The case does not use the judge.</summary>
    public const string NotUsed = "not_used";

    /// <summary>The judge gave a valid verdict.</summary>
    public const string Scored = "scored";

    /// <summary>The judge's reply was not valid or the call failed.</summary>
    public const string Error = "judge_error";
}

/// <summary>The result of one case.</summary>
public sealed record CaseResult
{
    /// <summary>The case id.</summary>
    public string Id { get; init; } = "";

    /// <summary>Whether every check that applies passed and the run completed.</summary>
    public bool Passed { get; init; }

    /// <summary>The run status as text (<c>Completed</c>, <c>Failed</c>, …).</summary>
    public string RunStatus { get; init; } = "";

    /// <summary>Whether the trajectory matched; <c>null</c> when the case expects no trajectory.</summary>
    public bool? TrajectoryOk { get; init; }

    /// <summary>Whether every <c>mustContain</c> text was found; <c>null</c> when there is none.</summary>
    public bool? ContainsOk { get; init; }

    /// <summary>Levenshtein similarity to the reference answer; <c>null</c> when the case has none.</summary>
    public double? Similarity { get; init; }

    /// <summary>Whether the similarity reached <c>minSimilarity</c>; <c>null</c> when there is no threshold.</summary>
    public bool? SimilarityOk { get; init; }

    /// <summary>The judge's score; <c>null</c> when there is none.</summary>
    public int? JudgeScore { get; init; }

    /// <summary>One of <see cref="JudgeStatuses"/>.</summary>
    public string JudgeStatus { get; init; } = JudgeStatuses.NotUsed;

    /// <summary>How long the run took in milliseconds.</summary>
    public long DurationMs { get; init; }

    /// <summary>Prompt tokens of the run.</summary>
    public int PromptTokens { get; init; }

    /// <summary>Completion tokens of the run.</summary>
    public int CompletionTokens { get; init; }

    /// <summary>The names of the tools the run called, in order.</summary>
    public IReadOnlyList<string> Trajectory { get; init; } = [];

    /// <summary>Why the case did not pass; empty when it did.</summary>
    public IReadOnlyList<string> Failures { get; init; } = [];
}

/// <summary>The result of a whole evaluation set.</summary>
public sealed record EvalReport
{
    /// <summary>The name of the set.</summary>
    public string SetName { get; init; } = "";

    /// <summary>When the report was made.</summary>
    public DateTimeOffset At { get; init; }

    /// <summary>Whether the cases ran against a live model.</summary>
    public bool Live { get; init; }

    /// <summary>One result per case, in the order of the set.</summary>
    public IReadOnlyList<CaseResult> Cases { get; init; } = [];

    /// <summary>Passed cases divided by all cases; 0 when there are no cases.</summary>
    public double PassRate => Cases.Count == 0 ? 0 : (double)Cases.Count(item => item.Passed) / Cases.Count;
}

/// <summary>The difference between two reports of the same set.</summary>
/// <param name="Regressed">Whether the pass rate fell by more than the threshold.</param>
/// <param name="PassRateDelta">Current pass rate minus baseline pass rate (negative when worse).</param>
/// <param name="WorsenedCases">Ids of cases that passed before and fail now, or whose similarity fell by more than the threshold.</param>
/// <param name="ImprovedCases">Ids of cases that failed before and pass now.</param>
public sealed record BaselineComparison(
    bool Regressed,
    double PassRateDelta,
    IReadOnlyList<string> WorsenedCases,
    IReadOnlyList<string> ImprovedCases);
