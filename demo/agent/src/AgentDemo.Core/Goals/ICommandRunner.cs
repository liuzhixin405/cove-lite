namespace AgentDemo.Core.Goals;

/// <summary>The result of running a command.</summary>
/// <param name="ExitCode">The exit code; -1 when the command was stopped because of the timeout.</param>
/// <param name="StdOut">What it wrote to standard output (cut at 64 KB).</param>
/// <param name="StdErr">What it wrote to standard error (cut at 64 KB).</param>
/// <param name="TimedOut">Whether it ran longer than the timeout and was stopped.</param>
public sealed record CommandResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

/// <summary>Runs an external command without a shell.</summary>
public interface ICommandRunner
{
    /// <summary>
    /// Starts <c>argv[0]</c> with the other items as arguments in <paramref name="workingDirectory"/> and waits for it.
    /// A command that cannot be started throws <see cref="InvalidOperationException"/>.
    /// </summary>
    Task<CommandResult> RunAsync(IReadOnlyList<string> argv, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken);
}
