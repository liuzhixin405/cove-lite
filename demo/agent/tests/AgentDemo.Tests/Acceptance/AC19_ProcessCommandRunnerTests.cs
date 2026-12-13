using System.Diagnostics;
using AgentDemo.Core.Goals;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-19")]
[Trait("Card", "C-14")]
public class AC19_ProcessCommandRunnerTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly ProcessCommandRunner _runner = new();

    public void Dispose() => _workspace.Dispose();

    private Task<CommandResult> Run(string[] argv, double seconds = 60, CancellationToken cancellationToken = default) =>
        _runner.RunAsync(argv, _workspace.Root, TimeSpan.FromSeconds(seconds), cancellationToken);

    [Fact]
    public async Task ACommand_ReturnsItsExitCodeAndOutput()
    {
        var result = await Run(["dotnet", "--version"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Matches(@"^\d+\.\d+\.\d+", result.StdOut.Trim());
        Assert.False(result.TimedOut);
    }

    [Fact]
    public async Task ANonZeroExitCode_IsReported_WithTheErrorOutput()
    {
        var result = await Run(["dotnet", "no-such-command-xyz"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.False(string.IsNullOrWhiteSpace(result.StdOut + result.StdErr));
    }

    [Fact]
    public async Task TheCommandRunsInTheGivenDirectory()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace.Root, "global.json"), """{"sdk":{"rollForward":"latestMajor"}}""");

        var result = await Run(["dotnet", "--version"]);

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task ArgumentsAreNotInterpretedByAShell()
    {
        var result = await Run(["dotnet", "--version&&echo", "hacked"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("hacked\r", result.StdOut + "\r");
    }

    [Fact]
    public async Task ARunningCommand_IsStoppedAtTheTimeout()
    {
        var watch = Stopwatch.StartNew();

        var result = await Run(["ping", "-n", "10", "127.0.0.1"], seconds: 1);

        watch.Stop();
        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task Cancelling_StopsTheCommand_AndThrows()
    {
        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var watch = Stopwatch.StartNew();

        // 30 pings take about 29 seconds, so a command that was not stopped is far beyond the limit even
        // when a busy machine makes starting and killing the process slow.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(["ping", "-n", "30", "127.0.0.1"], cancellationToken: source.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task ALongOutput_IsCutAtTheLimit_WithTheMarker()
    {
        File.WriteAllText(Path.Combine(_workspace.Root, "big.txt"), new string('x', ProcessCommandRunner.MaxOutputCharacters * 2));

        var result = await Run(["cmd", "/c", "type", "big.txt"]);

        Assert.Equal(0, result.ExitCode);
        Assert.EndsWith(ProcessCommandRunner.TruncationMarker, result.StdOut);
        Assert.Equal(ProcessCommandRunner.MaxOutputCharacters + ProcessCommandRunner.TruncationMarker.Length, result.StdOut.Length);
    }

    [Fact]
    public async Task AtTheTimeout_TheWholeProcessTreeIsStopped()
    {
        var startedAt = DateTime.Now;

        // cmd starts ping as its child; killing only cmd would leave ping running.
        var result = await Run(["cmd", "/c", "ping", "-n", "30", "127.0.0.1"], seconds: 1);

        Assert.True(result.TimedOut);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.Empty(PingProcessesStartedSince(startedAt));
    }

    /// <summary>The ping processes started since <paramref name="since"/> that still run (only this class starts ping, one test at a time).</summary>
    private static List<Process> PingProcessesStartedSince(DateTime since)
    {
        var running = new List<Process>();
        foreach (var process in Process.GetProcessesByName("PING"))
        {
            try
            {
                if (!process.HasExited && process.StartTime >= since)
                {
                    running.Add(process);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process ended or belongs to someone else: not ours.
            }
        }

        return running;
    }

    [Fact]
    public async Task AProgramThatDoesNotExist_ThrowsInvalidOperation_WithTheName()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(["no-such-program-xyz"]));

        Assert.Contains("no-such-program-xyz", error.Message);
    }

    [Fact]
    public async Task AFileInTheWorkingDirectory_NeverReplacesTheProgramFoundOnPath()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace.Root, "dotnet.exe"), "not a program");
        await File.WriteAllTextAsync(Path.Combine(_workspace.Root, "dotnet.cmd"), "@echo hacked");

        var result = await Run(["dotnet", "--version"]);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("hacked", result.StdOut);
    }

    [Fact]
    public async Task AMissingWorkingDirectory_ThrowsInvalidOperation()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _runner.RunAsync(["dotnet", "--version"], Path.Combine(_workspace.Root, "nope"), TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    public async Task AnEmptyArgumentList_Throws(int count)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new string[count]));
    }
}
