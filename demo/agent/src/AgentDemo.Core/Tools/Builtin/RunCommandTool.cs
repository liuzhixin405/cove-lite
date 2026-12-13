using System.Text;
using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Goals;
using AgentDemo.Core.Safety;

namespace AgentDemo.Core.Tools.Builtin;

/// <summary>
/// <c>run_command {"argv":[…],"timeout_seconds"}</c>: starts an allowed program in the workspace root, without a shell.
/// The runtime asks the user before every call (<see cref="ToolRisk.Execute"/>).
/// </summary>
public sealed class RunCommandTool : IAgentTool
{
    private readonly CommandPolicy _policy;
    private readonly ICommandRunner _runner;
    private readonly SafetyOptions _options;

    /// <summary>Creates the tool.</summary>
    public RunCommandTool(CommandPolicy policy, ICommandRunner runner, SafetyOptions options)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <inheritdoc />
    public string Name => "run_command";

    /// <inheritdoc />
    public string Description =>
        "Runs a program from an argument list (no shell, no pipes or redirects) in the workspace root, for example [\"dotnet\",\"test\"].";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "argv":{"type":"array","items":{"type":"string"},"description":"the program followed by its arguments"},
          "timeout_seconds":{"type":"integer","description":"optional; at most the configured timeout"}},
         "required":["argv"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.Execute;

    /// <summary>
    /// Checks <c>argv</c> (an array of strings, not empty), the timeout (default and upper limit: <c>CommandTimeoutSeconds</c>; below 1 is
    /// <c>InvalidArguments</c>) and the policy (<c>PermissionDenied</c> with the reason). Then runs the command.
    /// A command that cannot start is <c>Failed</c>; a timeout is <c>Transient</c> with the text <c>timeout</c>; a non-zero exit code is
    /// <c>Failed</c> with the exit code and the output; exit code 0 gives the output (standard output, and standard error after a
    /// <c>[stderr]</c> line when there is any).
    /// </summary>
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        if (!TryReadArgv(arguments, out var argv))
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "argv 必须是非空的字符串数组");
        }

        var timeoutSeconds = arguments.GetOptionalInt("timeout_seconds") ?? _options.CommandTimeoutSeconds;
        if (timeoutSeconds < 1)
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "timeout_seconds 必须大于 0");
        }

        timeoutSeconds = Math.Min(timeoutSeconds, _options.CommandTimeoutSeconds);

        var decision = _policy.Check(argv);
        if (!decision.Allowed)
        {
            return ToolResult.Fail(ToolErrorKind.PermissionDenied, decision.Reason ?? "命令被策略拒绝");
        }

        CommandResult result;
        try
        {
            result = await _runner.RunAsync(argv, context.WorkspaceRoot, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            return ToolResult.Fail(ToolErrorKind.Failed, exception.Message);
        }

        var output = FormatOutput(result);
        if (result.TimedOut)
        {
            return ToolResult.Fail(ToolErrorKind.Transient, $"timeout：命令超过 {timeoutSeconds} 秒，已被结束。已有输出：\n{output}");
        }

        return result.ExitCode == 0
            ? ToolResult.Ok(output)
            : ToolResult.Fail(ToolErrorKind.Failed, $"退出码 {result.ExitCode}\n{output}");
    }

    private static bool TryReadArgv(ToolArguments arguments, out IReadOnlyList<string> argv)
    {
        argv = [];
        if (arguments.Raw["argv"] is not JsonArray items || items.Count == 0)
        {
            return false;
        }

        var values = new List<string>();
        foreach (var item in items)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var text))
            {
                return false;
            }

            values.Add(text);
        }

        argv = values;
        return true;
    }

    private static string FormatOutput(CommandResult result)
    {
        if (string.IsNullOrEmpty(result.StdErr))
        {
            return result.StdOut;
        }

        return new StringBuilder(result.StdOut).Append("\n[stderr]\n").Append(result.StdErr).ToString();
    }
}
