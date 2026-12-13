using System.Text.Json.Nodes;
using AgentDemo.Cli;
using AgentDemo.Core.Goals;
using AgentDemo.Core.Observability;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-19: <c>run --goal</c> repeats the run with the judge's feedback until the goal holds (card C-14).</summary>
[Trait("AC", "AC-19")]
[Trait("Card", "C-14")]
public class AC19_GoalCliTests : IDisposable
{
    private readonly ReplayCli _cli = new();

    public void Dispose()
    {
        _cli.Dispose();
    }

    /// <summary>The <c>task</c> of every <c>run_start</c> event over all trace files (one per run), in the order the runs started.</summary>
    private List<string> RunStartTasks()
    {
        var starts = new List<(DateTimeOffset Timestamp, string Task)>();
        foreach (var file in Directory.GetFiles(Path.Combine(_cli.DataDirectory, CliApp.TraceDirectoryName), "*.jsonl"))
        {
            foreach (var line in File.ReadAllLines(file))
            {
                var traceEvent = JsonNode.Parse(line)!;
                if ((string)traceEvent["kind"]! == TraceKinds.RunStart)
                {
                    var timestamp = DateTimeOffset.Parse((string)traceEvent["timestamp"]!, System.Globalization.CultureInfo.InvariantCulture);
                    starts.Add((timestamp, (string)traceEvent["data"]!["task"]!));
                }
            }
        }

        return starts.OrderBy(start => start.Timestamp).Select(start => start.Task).ToList();
    }

    private static string Script(params string[] contents) =>
        new JsonArray(contents.Select(content => (JsonNode)new JsonObject { ["content"] = content }).ToArray()).ToJsonString();

    [Fact]
    public async Task AGoalThatFailsFirst_IsMetOnTheSecondAttempt_WhichSeesTheFeedback()
    {
        // The same replayed model answers the runs and judges them (the judge is the fast tier).
        var script = Script("会议在下周", "False 没有具体日期", "会议在 2025-05-01", "True 有日期");

        var (exitCode, output) = await _cli.RunAsync(script, "", "run", "会议是哪天", "--goal", "回答里有具体日期", "--no-feedback");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.Contains("2025-05-01", output);
        var tasks = RunStartTasks();
        Assert.Equal(2, tasks.Count);
        Assert.Contains("回答里有具体日期", tasks[0]);
        Assert.Contains(GoalDrivenLoop.UnmetHeading, tasks[1]);
        Assert.Contains("没有具体日期", tasks[1]);
        Assert.Contains("会议在下周", tasks[1]);
    }

    [Fact]
    public async Task AGoalNeverMet_FailsAfterTheLastAttempt()
    {
        var script = Script("一", "False 不对", "二", "False 不对", "三", "False 还是不对");

        var (exitCode, output) = await _cli.RunAsync(script, "", "run", "会议是哪天", "--goal", "回答里有具体日期", "--no-feedback");

        Assert.Equal(CliApp.ExitTaskNotCompleted, exitCode);
        Assert.Contains(GoalDrivenLoop.NotAcceptedPrefix, output);
        Assert.Equal(CliApp.MaxGoalAttempts, RunStartTasks().Count);
    }

    [Fact]
    public async Task EveryGoalStatement_IsJudged()
    {
        var script = Script("2025-05-01 在三楼", "True", "True");

        var (exitCode, output) = await _cli.RunAsync(
            script, "", "run", "会议在哪天哪里", "--goal", "有日期", "--goal", "有地点", "--no-feedback");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.Contains("有地点", RunStartTasks().Single());
    }
}
