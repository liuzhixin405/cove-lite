using AgentDemo.Cli;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-35 through the command line: <c>tasks add</c> and <c>tasks list</c> share the queue file with the task tools (card C-14).</summary>
[Trait("AC", "AC-35")]
[Trait("Card", "C-14")]
public class AC35_TasksCliTests : IDisposable
{
    private readonly ReplayCli _cli = new();

    public void Dispose()
    {
        _cli.Dispose();
    }

    [Fact]
    public async Task AnEmptyQueue_SaysSo()
    {
        var (exitCode, output) = await _cli.RunAsync(null, "", "tasks", "list");

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("任务队列是空的", output);
    }

    [Fact]
    public async Task AddedTasks_AreListedByPriority_AndKeptInTheDataDirectory()
    {
        var (firstExitCode, firstOutput) = await _cli.RunAsync(null, "", "tasks", "add", "写周报", "--priority", "P2");
        var (_, secondOutput) = await _cli.RunAsync(null, "", "tasks", "add", "紧急修复登录失败");

        Assert.Equal(CliApp.ExitSuccess, firstExitCode);
        Assert.Contains("TASK-001 [P2] 写周报", firstOutput);
        // The priority is guessed from the description ("紧急").
        Assert.Contains("TASK-002 [P0] 紧急修复登录失败", secondOutput);
        Assert.True(File.Exists(Path.Combine(_cli.DataDirectory, "tasks.json")));

        var (_, listOutput) = await _cli.RunAsync(null, "", "tasks", "list");
        var urgent = listOutput.IndexOf("TASK-002", StringComparison.Ordinal);
        var report = listOutput.IndexOf("TASK-001", StringComparison.Ordinal);
        Assert.True(urgent >= 0 && report > urgent, listOutput);
    }

    [Theory]
    [InlineData("--priority", "P9")]
    [InlineData("--priority", "high")]
    public async Task AnUnknownPriority_IsAUsageError(string option, string value)
    {
        var (exitCode, output) = await _cli.RunAsync(null, "", "tasks", "add", "写周报", option, value);

        Assert.Equal(CliApp.ExitUsageError, exitCode);
        Assert.Contains("--priority", output);
    }

    [Fact]
    public async Task AddWithoutADescription_IsAUsageError()
    {
        var (exitCode, _) = await _cli.RunAsync(null, "", "tasks", "add");

        Assert.Equal(CliApp.ExitUsageError, exitCode);
    }
}
