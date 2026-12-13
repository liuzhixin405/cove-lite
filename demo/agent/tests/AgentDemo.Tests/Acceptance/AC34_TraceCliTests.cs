using System.Text.Json.Nodes;
using AgentDemo.Cli;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Observability;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-34: the command line writes one trace file per run into the data directory, and a broken trace never stops a run.</summary>
[Trait("AC", "AC-34")]
[Trait("Card", "C-26")]
public class AC34_TraceCliTests : IDisposable
{
    /// <summary>Two tool calls, then the answer.</summary>
    private const string TwoToolCallsScript = """
        [
          {"tool_calls":[{"id":"c1","name":"read_file","arguments":{"path":"a.txt"}}]},
          {"tool_calls":[{"id":"c2","name":"read_file","arguments":{"path":"b.txt"}}]},
          {"content":"读完了"}
        ]
        """;

    private ReplayCli _cli = new();

    public void Dispose()
    {
        _cli.Dispose();
    }

    private void CreateTheTwoFiles()
    {
        File.WriteAllText(Path.Combine(_cli.Workspace.Root, "a.txt"), "甲");
        File.WriteAllText(Path.Combine(_cli.Workspace.Root, "b.txt"), "乙");
    }

    private static List<JsonObject> ReadEvents(string file) =>
        File.ReadAllLines(file).Select(line => JsonNode.Parse(line)!.AsObject()).ToList();

    [Fact]
    public async Task ARun_WritesItsEventsInOrder_IntoTracesRunIdJsonl()
    {
        CreateTheTwoFiles();

        var (exitCode, output) = await _cli.RunAsync(TwoToolCallsScript, "", "run", "读 a.txt 和 b.txt", "--no-feedback");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        var traceFile = Assert.Single(Directory.GetFiles(Path.Combine(_cli.DataDirectory, CliApp.TraceDirectoryName), "*.jsonl"));
        var events = ReadEvents(traceFile);
        var kinds = events.Select(traceEvent => (string)traceEvent["kind"]!).ToList();
        Assert.Equal(TraceKinds.RunStart, kinds.First());
        Assert.Equal(TraceKinds.RunEnd, kinds.Last());
        Assert.Equal(3, kinds.Count(kind => kind == TraceKinds.ModelCall));
        Assert.Equal(2, kinds.Count(kind => kind == TraceKinds.ToolCall));
        Assert.Equal(2, kinds.Count(kind => kind == TraceKinds.ToolResult));
        Assert.True(kinds.IndexOf(TraceKinds.ToolCall) < kinds.IndexOf(TraceKinds.ToolResult));

        // The file is named after the run, and every event in it belongs to that run.
        var runId = Path.GetFileNameWithoutExtension(traceFile);
        Assert.All(events, traceEvent => Assert.Equal(runId, (string)traceEvent["runId"]!));
        var firstModelCall = events.First(traceEvent => (string)traceEvent["kind"]! == TraceKinds.ModelCall);
        Assert.NotNull(firstModelCall["data"]!["latency_ms"]);
        Assert.NotNull(firstModelCall["data"]!["prompt_tokens"]);

        var metrics = RunMetrics.From(events.Select(ToTraceEvent));
        Assert.Equal((2, 0), (metrics.ToolCalls, metrics.FailedToolCalls));
    }

    [Fact]
    public async Task AnUnwritableTraceDirectory_WarnsOnce_AndTheRunStillCompletes()
    {
        CreateTheTwoFiles();
        Directory.CreateDirectory(_cli.DataDirectory);
        // A file where the directory should be: every write of the trace fails.
        File.WriteAllText(Path.Combine(_cli.DataDirectory, CliApp.TraceDirectoryName), "");

        var (exitCode, output) = await _cli.RunAsync(TwoToolCallsScript, "", "run", "读 a.txt 和 b.txt", "--no-feedback");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.Contains("读完了", output);
        Assert.Equal(1, CountOccurrences(output, "[警告]"));
    }

    [Fact]
    public async Task TheConfiguredDataDirectory_IsUsedForTracesAndToolData()
    {
        _cli.Dispose();
        var options = new AgentDemoOptions();
        options.Memory.DataDirectoryName = "agent-data";
        _cli = new ReplayCli(options);
        const string script = """
            [
              {"tool_calls":[{"id":"c1","name":"task_create","arguments":{"description":"整理文档"}}]},
              {"content":"建好了"}
            ]
            """;

        var (exitCode, output) = await _cli.RunAsync(script, "", "run", "建一个任务", "--no-feedback", "--auto-approve");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.True(File.Exists(Path.Combine(_cli.Workspace.Root, "agent-data", "tasks.json")), output);
        Assert.Single(Directory.GetFiles(Path.Combine(_cli.Workspace.Root, "agent-data", CliApp.TraceDirectoryName), "*.jsonl"));
        Assert.False(Directory.Exists(Path.Combine(_cli.Workspace.Root, ".agent")));
        // The progress line shows the arguments readably, not as JSON escapes.
        Assert.Contains("→ task_create {\"description\":\"整理文档\"}", output);
    }

    private static TraceEvent ToTraceEvent(JsonObject line) => new(
        DateTimeOffset.Parse((string)line["timestamp"]!, System.Globalization.CultureInfo.InvariantCulture),
        (string)line["runId"]!,
        (string)line["agent"]!,
        (string)line["kind"]!,
        line["data"]!.DeepClone().AsObject());

    private static int CountOccurrences(string text, string part)
    {
        int count = 0;
        for (int index = text.IndexOf(part, StringComparison.Ordinal); index >= 0; index = text.IndexOf(part, index + part.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
