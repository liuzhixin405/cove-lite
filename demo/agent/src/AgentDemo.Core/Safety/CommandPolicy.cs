using AgentDemo.Core.Configuration;

namespace AgentDemo.Core.Safety;

/// <summary>The decision of <see cref="CommandPolicy"/>.</summary>
/// <param name="Allowed">Whether the command may be started.</param>
/// <param name="Reason">Why not (for the model and the audit log); <c>null</c> when allowed.</param>
public sealed record CommandDecision(bool Allowed, string? Reason);

/// <summary>
/// Rules for the commands the agent may start (chapter 18: least privilege). Only an argument list is accepted, so
/// there is nothing to parse; the executable must be on the allow list (compared without extension and ignoring case, so
/// <c>dotnet.exe</c> counts as <c>dotnet</c>; <c>ProcessCommandRunner</c> starts the program found for the name without extension,
/// so <c>dotnet.sh</c> can only ever start <c>dotnet</c> itself), interpreters are never allowed, and no argument may carry shell
/// syntax even though no shell is used (the same text could be copied into a shell later).
/// <para>
/// What the policy does not do: an allowed program can itself run other code. <c>dotnet run</c> runs a project the model
/// wrote, and git runs aliases, hooks and the commands of <c>rebase --exec</c> or <c>bisect run</c>. The policy keeps out shell
/// syntax and direct interpreters; the boundary for everything an allowed program does is the approval of each
/// <c>run_command</c> call (by default, <c>Approval.DefaultForExecute = Ask</c>; not when the user answers "always" for the run,
/// or runs with <c>--auto-approve</c>).
/// </para>
/// </summary>
public sealed class CommandPolicy
{
    /// <summary>
    /// Programs that are never started, even when the allow list names them: shells and script hosts, which run any command
    /// given as an argument, and the wrappers that start another program and so would get around the allow list. Language
    /// runtimes such as <c>python</c> or <c>node</c> are not here: putting one on the allow list is a deliberate choice.
    /// </summary>
    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        // Shells.
        "cmd", "powershell", "pwsh", "bash", "sh", "zsh", "dash", "ksh", "csh", "tcsh", "fish",
        // Windows script hosts.
        "wscript", "cscript", "mshta",
        // Wrappers that start another program.
        "env", "wsl", "busybox"
    };

    private static readonly string[] ShellSyntax = ["|", "&", ";", ">", "<", "`", "$(", "\n", "\r"];

    private readonly HashSet<string> _allowedCommands;

    /// <summary>Creates the policy from <see cref="SafetyOptions.AllowedCommands"/>.</summary>
    public CommandPolicy(SafetyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _allowedCommands = new HashSet<string>(
            options.AllowedCommands.Select(NormalizeName),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks the argument list in this order: empty list or blank first item; an executable with a directory part;
    /// an interpreter (the shells, script hosts and wrappers of <see cref="Interpreters"/>, with or without extension, any case);
    /// an executable that is not on the allow list; an argument with <c>|</c>, <c>&amp;</c>, <c>;</c>, <c>&gt;</c>, <c>&lt;</c>,
    /// a backtick, <c>$(</c> or a line break. The reason names the rule and the offending item.
    /// </summary>
    public CommandDecision Check(IReadOnlyList<string> argv)
    {
        ArgumentNullException.ThrowIfNull(argv);
        if (argv.Count == 0 || string.IsNullOrWhiteSpace(argv[0]))
        {
            return Deny("argv 不能为空");
        }

        // Both separators on every system: on Linux "C:\tools\x.exe" is no path, but it is not a plain program name either.
        if (argv[0].IndexOfAny(['/', '\\']) >= 0)
        {
            return Deny($"可执行文件只能写名字，不能带路径：{argv[0]}");
        }

        var name = NormalizeName(argv[0]);
        if (Interpreters.Contains(name))
        {
            return Deny($"不允许启动解释器：{name}");
        }

        if (!_allowedCommands.Contains(name))
        {
            return Deny($"命令不在允许列表里：{name}");
        }

        foreach (var argument in argv)
        {
            var syntax = ShellSyntax.FirstOrDefault(item => argument.Contains(item, StringComparison.Ordinal));
            if (syntax != null)
            {
                return Deny($"参数含 shell 元字符 {Describe(syntax)}：{argument}");
            }
        }

        return new CommandDecision(true, null);
    }

    private static string NormalizeName(string executable) => Path.GetFileNameWithoutExtension(executable.Trim());

    private static string Describe(string syntax) => syntax switch
    {
        "\n" => "换行",
        "\r" => "回车",
        _ => syntax
    };

    private static CommandDecision Deny(string reason) => new(false, reason);
}
