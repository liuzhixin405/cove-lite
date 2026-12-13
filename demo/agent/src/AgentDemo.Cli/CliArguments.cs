using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Cli;

/// <summary>What the user asked for on the command line.</summary>
/// <param name="Command"><c>run</c>, <c>chat</c>, <c>plan</c>, <c>team</c>, <c>research</c>, <c>kb</c>, <c>eval</c>, <c>explore</c>, <c>review</c>, <c>a2a</c>, <c>mcp</c>, <c>memory</c> or <c>tasks</c>.</param>
/// <param name="Task">The task text: the task of <c>run</c> and <c>plan</c>, the task of <c>team</c>, the question of <c>research</c>, the problem of <c>explore</c>, the search text of <c>kb search</c> and <c>memory search</c>, the key of <c>memory delete</c> and the message of <c>a2a send</c>; <c>null</c> when the command has none.</param>
/// <param name="Workspace">Directory the agent works in; <c>null</c> means the current directory.</param>
/// <param name="Protocol"><c>native</c> or <c>json</c>; <c>null</c> keeps the configured protocol.</param>
/// <param name="UsePlan">Make a plan first and run its steps (<c>run --plan</c>).</param>
/// <param name="UseRouting">Let the router choose tools, model tier and mode (<c>run --route</c>).</param>
/// <param name="AutoApprove">Answer every approval question with "allow".</param>
/// <param name="ModelScript">Replay replies from this file instead of calling a model.</param>
public sealed record CliArguments(
    string Command,
    string? Task,
    string? Workspace,
    string? Protocol,
    bool UsePlan,
    bool UseRouting,
    bool AutoApprove,
    string? ModelScript)
{
    /// <summary>The text shown for <c>--help</c> and after a usage error.</summary>
    public const string Usage = """
        用法：AgentDemo.Cli [命令] [选项]
          run "<任务>"                   单次任务
          plan "<任务>"                  只生成计划并请你批准
          chat                           多轮会话（不带命令时的默认行为）
          team <团队文件> "<任务>"       让一个多智能体团队完成任务
          research "<问题>"              在知识库里分轮检索，写出带引用的报告
          kb index | kb search "<文字>"  建立 / 查询知识库索引
          eval <评测集文件>              跑评测集，和基线比较
          explore "<问题>"               多轮生成想法、评审、排名（Co-Scientist）
          review                         审查一份 diff（默认 git diff HEAD）
          a2a serve | card <地址> | send <地址> "<文字>"   A2A 服务器、读取 Agent Card、向远程智能体发消息
          mcp serve | list               用标准输入输出提供 MCP 服务器 / 列出配置的 MCP 服务器的工具
          memory list | search "<文字>" | delete <键>   查看和管理长期记忆
          tasks list | add "<描述>"      查看任务队列 / 加一个任务
        选项：
          --workspace <目录>      工作目录，默认当前目录
          --protocol native|json  动作协议，默认用配置里的值
          --plan                  run：先规划，再逐步执行
          --route                 run：先路由，再按路由选择工具、模型档位和方式
          --auto-approve          所有批准询问都回答“允许”
          --model-script <文件>   用脚本回放代替真实模型
          --help                  显示这段说明
          --reasoning react|cot|self-consistency|tot   run：推理方式，默认用配置里的值
          --reflect               run：回答之后让评审者检查，必要时修改
          --goal "<陈述>"         run：验收目标（可重复）；没有达到就带着反馈重做
          --user <名字>           用户标识，决定用哪份长期记忆，默认 local
          --session <编号>        chat：接着这个会话继续
          --no-feedback           run：结束后不询问评分（默认会问一次：1 好、0 一般、-1 不好）
          --rounds <数>           explore：轮数，默认 2；research：最多检索几轮，默认 3
          --ideas <数>            explore：每轮想法数，默认 3
          --output <文件>         research、explore：结果文件
          --diff-file <文件>      review：从文件读 diff
          --baseline <文件>       eval：和这份报告比较
          --report <文件>         eval：把报告写到这里
          --case <编号>           eval：只跑这个用例（可重复）
          --live                  eval：用真实模型，不用脚本
          --priority P0|P1|P2     tasks add：优先级，默认按描述推断
        """;

    /// <summary>The word after the command (<c>serve</c> of <c>a2a serve</c>); <c>null</c> when the command has none.</summary>
    public string? SubCommand { get; init; }

    /// <summary>The other words after the command and the sub-command, in order (the team file, the address of <c>a2a</c>), without the one that became <see cref="Task"/>.</summary>
    public IReadOnlyList<string> Operands { get; init; } = Array.Empty<string>();

    /// <summary><c>react</c>, <c>cot</c>, <c>self-consistency</c> or <c>tot</c>; <c>null</c> keeps the configured mode.</summary>
    public string? Reasoning { get; init; }

    /// <summary>Check the answer with a critic after the run.</summary>
    public bool Reflect { get; init; }

    /// <summary>The user the memories belong to.</summary>
    public string UserId { get; init; } = "local";

    /// <summary>The session that <c>chat</c> continues; <c>null</c> starts a new one.</summary>
    public string? SessionId { get; init; }

    /// <summary>Ask for a rating at the end of <c>run</c>: true for <c>run</c> unless <c>--no-feedback</c> is given, false for every other command (AC-21, card C-16).</summary>
    public bool AskFeedback { get; init; }

    /// <summary>The number of <c>--rounds</c>; <c>null</c> when it was not given (each command then uses its own default).</summary>
    public int? Rounds { get; init; }

    /// <summary>Ideas per round of <c>explore</c>.</summary>
    public int IdeasPerRound { get; init; } = 3;

    /// <summary>
    /// The result file of <c>research</c> and <c>explore</c>; <c>null</c> uses the default: <c>report.md</c> in the workspace
    /// for <c>research</c>, a time-stamped file under <c>exploration/</c> in the data directory for <c>explore</c>.
    /// </summary>
    public string? OutputFile { get; init; }

    /// <summary>The diff file of <c>review</c>.</summary>
    public string? DiffFile { get; init; }

    /// <summary>The report <c>eval</c> compares with.</summary>
    public string? BaselineFile { get; init; }

    /// <summary>Where <c>eval</c> writes its report; <c>null</c> chooses a name in the data directory.</summary>
    public string? ReportFile { get; init; }

    /// <summary>The cases <c>eval</c> runs; empty runs all.</summary>
    public IReadOnlyList<string> CaseIds { get; init; } = Array.Empty<string>();

    /// <summary>Use the real model in <c>eval</c>.</summary>
    public bool Live { get; init; }

    /// <summary>
    /// The goal of <c>run</c> (<c>--goal</c>, may be repeated): each is a statement an LLM judge checks against the answer; the run
    /// is repeated with the feedback until all hold (chapter 11). Empty runs the task once as usual.
    /// </summary>
    public IReadOnlyList<string> GoalStatements { get; init; } = Array.Empty<string>();

    /// <summary>The priority of <c>tasks add</c> (<c>P0</c>, <c>P1</c> or <c>P2</c>); <c>null</c> lets the queue guess it from the description.</summary>
    public string? Priority { get; init; }

    private sealed record CommandShape(string[]? SubCommands, int Operands, bool OperandIsTask);

    private static readonly Dictionary<string, CommandShape> Shapes = new()
    {
        ["run"] = new(null, 1, true),
        ["plan"] = new(null, 1, true),
        ["chat"] = new(null, 0, false),
        ["team"] = new(null, 2, false),
        ["research"] = new(null, 1, true),
        ["kb"] = new(["index", "search"], 0, false),
        ["eval"] = new(null, 1, false),
        ["explore"] = new(null, 1, true),
        ["review"] = new(null, 0, false),
        ["a2a"] = new(["serve", "card", "send"], 0, false),
        ["mcp"] = new(["serve", "list"], 0, false),
        ["memory"] = new(["list", "search", "delete"], 0, false),
        ["tasks"] = new(["list", "add"], 0, false)
    };

    private static readonly HashSet<string> ValueOptions =
    [
        "--workspace", "--protocol", "--model-script", "--reasoning", "--user", "--session", "--rounds", "--ideas",
        "--output", "--diff-file", "--baseline", "--report", "--case", "--goal", "--priority"
    ];

    /// <summary>
    /// Reads the command line. Without arguments the command is <c>chat</c>. On failure <paramref name="arguments"/>
    /// is <c>null</c> and <paramref name="error"/> says what is wrong.
    /// </summary>
    public static bool TryParse(string[] args, out CliArguments? arguments, out string error)
    {
        arguments = null;
        error = "";

        var command = "chat";
        var remaining = args.ToList();
        if (remaining.Count > 0 && !remaining[0].StartsWith("--"))
        {
            command = remaining[0];
            remaining.RemoveAt(0);
        }

        if (!Shapes.TryGetValue(command, out var shape))
        {
            error = $"未知命令：{command}";
            return false;
        }

        if (!TrySplit(command, remaining, out var options, out var flags, out var words, out error))
        {
            return false;
        }

        string? subCommand = null;
        if (shape.SubCommands != null)
        {
            if (words.Count == 0 || !shape.SubCommands.Contains(words[0]))
            {
                error = $"{command} 命令需要子命令：{string.Join(" | ", shape.SubCommands)}";
                return false;
            }

            subCommand = words[0];
            words.RemoveAt(0);
        }

        var expected = ExpectedOperands(command, subCommand, shape);
        if (!CheckOperands(command, expected, words, out error))
        {
            return false;
        }

        if (!TryReadNumbers(options, out var rounds, out var ideas, out error))
        {
            return false;
        }

        var protocol = options.GetValueOrDefault("--protocol")?.LastOrDefault();
        if (protocol is not (null or "native" or "json"))
        {
            error = $"--protocol 只能是 native 或 json，收到：{protocol}";
            return false;
        }

        var reasoning = options.GetValueOrDefault("--reasoning")?.LastOrDefault();
        if (reasoning is not (null or "react" or "cot" or "self-consistency" or "tot"))
        {
            error = $"--reasoning 只能是 react、cot、self-consistency 或 tot，收到：{reasoning}";
            return false;
        }

        var priority = options.GetValueOrDefault("--priority")?.LastOrDefault();
        if (priority != null && !TaskToolSupport.TryParsePriority(priority, out _))
        {
            error = $"--priority 只能是 P0、P1 或 P2，收到：{priority}";
            return false;
        }

        var (task, operands) = SplitTask(command, subCommand, shape, words);
        arguments = new CliArguments(
            command,
            task,
            options.GetValueOrDefault("--workspace")?.LastOrDefault(),
            protocol,
            flags.Contains("--plan"),
            flags.Contains("--route"),
            flags.Contains("--auto-approve"),
            options.GetValueOrDefault("--model-script")?.LastOrDefault())
        {
            SubCommand = subCommand,
            Operands = operands.Count == 0 ? Array.Empty<string>() : operands,
            Reasoning = reasoning,
            Reflect = flags.Contains("--reflect"),
            UserId = options.GetValueOrDefault("--user")?.LastOrDefault() ?? "local",
            SessionId = options.GetValueOrDefault("--session")?.LastOrDefault(),
            // Only a single run asks for a rating (AC-21, card C-16); chat turns and the other commands never do.
            AskFeedback = command == "run" && !flags.Contains("--no-feedback"),
            Rounds = rounds,
            IdeasPerRound = ideas,
            OutputFile = options.GetValueOrDefault("--output")?.LastOrDefault(),
            DiffFile = options.GetValueOrDefault("--diff-file")?.LastOrDefault(),
            BaselineFile = options.GetValueOrDefault("--baseline")?.LastOrDefault(),
            ReportFile = options.GetValueOrDefault("--report")?.LastOrDefault(),
            CaseIds = options.TryGetValue("--case", out var caseIds) ? caseIds : Array.Empty<string>(),
            Live = flags.Contains("--live"),
            GoalStatements = options.TryGetValue("--goal", out var goals) ? goals : Array.Empty<string>(),
            Priority = priority
        };
        return true;
    }

    private static readonly HashSet<string> Flags = ["--plan", "--route", "--auto-approve", "--reflect", "--no-feedback", "--live"];

    /// <summary>Separates the options (with their values), the flags and the plain words.</summary>
    private static bool TrySplit(
        string command,
        List<string> remaining,
        out Dictionary<string, List<string>> options,
        out HashSet<string> flags,
        out List<string> words,
        out string error)
    {
        options = [];
        flags = [];
        words = [];
        error = "";
        for (var index = 0; index < remaining.Count; index++)
        {
            var argument = remaining[index];
            if (Flags.Contains(argument))
            {
                flags.Add(argument);
            }
            else if (ValueOptions.Contains(argument))
            {
                if (index + 1 >= remaining.Count)
                {
                    error = $"{argument} 后面需要一个值";
                    return false;
                }

                index++;
                if (!options.TryGetValue(argument, out var values))
                {
                    values = [];
                    options[argument] = values;
                }

                values.Add(remaining[index]);
            }
            else if (argument.StartsWith("--"))
            {
                error = $"未知选项：{argument}";
                return false;
            }
            else
            {
                words.Add(argument);
            }
        }

        return true;
    }

    private static int ExpectedOperands(string command, string? subCommand, CommandShape shape) => (command, subCommand) switch
    {
        ("kb", "search") => 1,
        ("a2a", "card") => 1,
        ("a2a", "send") => 2,
        ("memory", "search") => 1,
        ("memory", "delete") => 1,
        ("tasks", "add") => 1,
        _ => shape.Operands
    };

    private static bool CheckOperands(string command, int expected, List<string> words, out string error)
    {
        error = "";
        if (words.Count > expected)
        {
            error = command switch
            {
                "chat" => "chat 命令不带任务文字；进入会话后再输入",
                "run" or "plan" => $"多余的参数：{words[expected]}（任务文字含空格时请加引号）",
                _ => $"多余的参数：{words[expected]}"
            };
            return false;
        }

        if (words.Count < expected)
        {
            error = command switch
            {
                "run" or "plan" => $"{command} 命令需要任务文字",
                "team" => "team 命令需要团队文件和任务文字",
                "research" => "research 命令需要问题",
                "explore" => "explore 命令需要问题",
                "eval" => "eval 命令需要评测集文件",
                _ => $"{command} 命令缺少参数"
            };
            return false;
        }

        if (command is "run" or "plan" or "research" or "explore" && string.IsNullOrWhiteSpace(words[0]))
        {
            error = command is "run" or "plan" ? $"{command} 命令需要任务文字" : $"{command} 命令需要问题";
            return false;
        }

        return true;
    }

    private static bool TryReadNumbers(Dictionary<string, List<string>> options, out int? rounds, out int ideas, out string error)
    {
        rounds = null;
        ideas = 3;
        var givenRounds = 0;
        if (!TryReadPositive(options, "--rounds", ref givenRounds, out error))
        {
            return false;
        }

        if (options.ContainsKey("--rounds"))
        {
            rounds = givenRounds;
        }

        return TryReadPositive(options, "--ideas", ref ideas, out error);
    }

    private static bool TryReadPositive(Dictionary<string, List<string>> options, string name, ref int value, out string error)
    {
        error = "";
        if (!options.TryGetValue(name, out var values))
        {
            return true;
        }

        if (!int.TryParse(values[^1], out var parsed) || parsed < 1)
        {
            error = $"{name} 必须是大于 0 的整数，收到：{values[^1]}";
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary>The words that are the task (the last operand of a command that has one) and the others.</summary>
    private static (string? Task, IReadOnlyList<string> Operands) SplitTask(string command, string? subCommand, CommandShape shape, List<string> words)
    {
        var lastIsTask = shape.OperandIsTask || (command, subCommand) is ("kb", "search") or ("a2a", "send") or ("memory", "search") or ("memory", "delete") || command == "team";
        if (!lastIsTask || words.Count == 0)
        {
            return (null, words);
        }

        return (words[^1], words.Take(words.Count - 1).ToList());
    }
}
