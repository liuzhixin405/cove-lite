using System.Text.RegularExpressions;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Goals;

/// <summary>Checks whether a goal has been reached (chapter 11, goal monitoring).</summary>
public sealed class GoalMonitor
{
    /// <summary>How long a <see cref="CriterionKind.CommandSucceeds"/> command may run.</summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The reason shown when the judge's reply has neither <c>True</c> nor <c>False</c>.</summary>
    public const string UnparsableJudgementReason = "判定无法解析";

    /// <summary>The reason shown for an <see cref="CriterionKind.LlmJudge"/> criterion when there is no judge model.</summary>
    public const string NoJudgeReason = "未提供评审模型";

    private static readonly Regex VerdictPattern = new(@"\b(true|false)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly string _workspaceRoot;
    private readonly WorkspacePathResolver _paths;
    private readonly ICommandRunner _commands;
    private readonly IChatModel? _judge;

    /// <summary>Creates the monitor.</summary>
    /// <param name="workspaceRoot">Commands run here.</param>
    /// <param name="paths">Turns criterion paths into full paths inside the workspace.</param>
    /// <param name="commands">Runs <see cref="CriterionKind.CommandSucceeds"/> commands.</param>
    /// <param name="judge">The model for <see cref="CriterionKind.LlmJudge"/> criteria; may be <c>null</c>.</param>
    public GoalMonitor(string workspaceRoot, WorkspacePathResolver paths, ICommandRunner commands, IChatModel? judge)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(commands);
        _workspaceRoot = workspaceRoot;
        _paths = paths;
        _commands = commands;
        _judge = judge;
    }

    /// <summary>
    /// Checks the criteria. First every deterministic one (<see cref="CriterionKind.FileExists"/>,
    /// <see cref="CriterionKind.FileContains"/>, <see cref="CriterionKind.CommandSucceeds"/>), in order. Reasons:
    /// a missing file <c>文件不存在：&lt;Target&gt;</c>; a path outside the workspace <c>路径不在工作区内：&lt;Target&gt;</c>; a file without
    /// the text <c>文件里没有找到“&lt;Expected&gt;”</c>; a command that exits with another code <c>命令失败（退出码 N）</c>; one that timed out
    /// <c>命令超时</c>; one that cannot be started <c>命令无法启动：&lt;message&gt;</c>; an empty command line <c>命令为空</c>.
    /// Only when all deterministic criteria hold, every <see cref="CriterionKind.LlmJudge"/> criterion is asked, one model call each
    /// (temperature 0) with the single user message
    /// <c>目标：&lt;Description&gt;\n待判定的标准：&lt;Name&gt;：&lt;Expected&gt;\n最新输出：\n&lt;latestOutput&gt;\n只回答 True 或 False，再用一句话说明理由。</c>
    /// The reply, with thinking removed (<c>ReasoningText.StripThinking</c>), decides by the first word <c>true</c> or <c>false</c>
    /// (whole word, ignoring case) in it: true holds; false does not hold and its reason is the cleaned reply; neither gives
    /// <see cref="UnparsableJudgementReason"/>. Without a judge model such a criterion does not hold (<see cref="NoJudgeReason"/>).
    /// <c>Unmet</c> lists the names of the criteria that do not hold in the order of the goal; <c>Feedback</c> has one line
    /// <c>- &lt;name&gt;：&lt;reason&gt;</c> per unmet criterion; <c>Usage</c> sums the judge's calls. Model failures are not caught.
    /// </summary>
    public async Task<GoalEvaluation> EvaluateAsync(Goal goal, string latestOutput, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(goal);
        latestOutput ??= "";

        var unmet = new List<(string Name, string Reason)>();
        var judgeUsage = TokenUsage.Zero;

        foreach (var criterion in goal.Criteria)
        {
            if (criterion.Kind != CriterionKind.LlmJudge)
            {
                var reason = await CheckDeterministicAsync(criterion, cancellationToken);
                if (reason != null)
                {
                    unmet.Add((criterion.Name, reason));
                }
            }
        }

        if (unmet.Count == 0)
        {
            foreach (var criterion in goal.Criteria)
            {
                if (criterion.Kind == CriterionKind.LlmJudge)
                {
                    var (reason, usage) = await EvaluateJudgeAsync(goal, criterion, latestOutput, cancellationToken);
                    judgeUsage = judgeUsage.Add(usage);
                    if (reason != null)
                    {
                        unmet.Add((criterion.Name, reason));
                    }
                }
            }
        }

        if (unmet.Count == 0)
        {
            return new GoalEvaluation(true, [], "") { Usage = judgeUsage };
        }

        var names = unmet.Select(item => item.Name).ToArray();
        var feedback = string.Join("\n", unmet.Select(item => $"- {item.Name}：{item.Reason}"));
        return new GoalEvaluation(false, names, feedback) { Usage = judgeUsage };
    }

    private async Task<string?> CheckDeterministicAsync(SuccessCriterion criterion, CancellationToken cancellationToken)
    {
        switch (criterion.Kind)
        {
            case CriterionKind.FileExists:
                return CheckFileExists(criterion);
            case CriterionKind.FileContains:
                return CheckFileContains(criterion);
            case CriterionKind.CommandSucceeds:
                return await CheckCommandSucceedsAsync(criterion, cancellationToken);
            default:
                return null;
        }
    }

    private string? CheckFileExists(SuccessCriterion criterion)
    {
        if (!_paths.TryResolve(criterion.Target, out var fullPath, out _))
        {
            return $"路径不在工作区内：{criterion.Target}";
        }
        if (!File.Exists(fullPath))
        {
            return $"文件不存在：{criterion.Target}";
        }
        return null;
    }

    private string? CheckFileContains(SuccessCriterion criterion)
    {
        if (!_paths.TryResolve(criterion.Target, out var fullPath, out _))
        {
            return $"路径不在工作区内：{criterion.Target}";
        }
        if (!File.Exists(fullPath))
        {
            return $"文件不存在：{criterion.Target}";
        }
        var content = File.ReadAllText(fullPath);
        if (!content.Contains(criterion.Expected, StringComparison.Ordinal))
        {
            return $"文件里没有找到\u201c{criterion.Expected}\u201d";
        }
        return null;
    }

    private async Task<string?> CheckCommandSucceedsAsync(SuccessCriterion criterion, CancellationToken cancellationToken)
    {
        var argv = criterion.Target.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (argv.Length == 0)
        {
            return "命令为空";
        }
        try
        {
            var result = await _commands.RunAsync(argv, _workspaceRoot, CommandTimeout, cancellationToken);
            if (result.TimedOut)
            {
                return "命令超时";
            }
            if (result.ExitCode != 0)
            {
                return $"命令失败（退出码 {result.ExitCode}）";
            }
            return null;
        }
        catch (InvalidOperationException exception)
        {
            return $"命令无法启动：{exception.Message}";
        }
    }

    /// <summary>The reason the criterion does not hold (<c>null</c> when it holds) and the tokens of the judge's call.</summary>
    private async Task<(string? Reason, TokenUsage Usage)> EvaluateJudgeAsync(
        Goal goal, SuccessCriterion criterion, string latestOutput, CancellationToken cancellationToken)
    {
        if (_judge == null)
        {
            return (NoJudgeReason, TokenUsage.Zero);
        }
        var prompt = $"目标：{goal.Description}\n待判定的标准：{criterion.Name}：{criterion.Expected}\n最新输出：\n{latestOutput}\n只回答 True 或 False，再用一句话说明理由。";
        var request = new ChatRequest { Messages = [ChatMessage.User(prompt)], Temperature = 0 };
        var response = await _judge.CompleteAsync(request, cancellationToken);
        var reply = ReasoningText.StripThinking(response.Content);
        var match = VerdictPattern.Match(reply);
        if (!match.Success)
        {
            return (UnparsableJudgementReason, response.Usage);
        }
        if (string.Equals(match.Groups[1].Value, "true", StringComparison.OrdinalIgnoreCase))
        {
            return (null, response.Usage);
        }
        return (reply.Trim().Replace("\n", " "), response.Usage);
    }
}
