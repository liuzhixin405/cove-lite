using System.Text.Json.Nodes;
using AgentDemo.Core.Observability;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-34")]
[Trait("Card", "L-60")]
public class AC34_JsonlTraceSinkTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly List<string> _warnings = [];

    public void Dispose() => _workspace.Dispose();

    private string LogPath => Path.Combine(_workspace.Root, "traces", "run.jsonl");

    private JsonlTraceSink Create(string? path = null) => new(path ?? LogPath, _warnings.Add);

    private static TraceEvent Event(string kind, JsonObject? data = null, string runId = "r1") =>
        new(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero), runId, "agent", kind, data ?? new JsonObject());

    private string[] Lines() => File.ReadAllText(LogPath).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void AnEvent_IsOneJsonLine_WithTheDocumentedFields()
    {
        using var sink = Create();

        sink.Write(Event("model_call", new JsonObject { ["latency_ms"] = 12.5 }));

        var json = JsonNode.Parse(Assert.Single(Lines()))!.AsObject();
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero), DateTimeOffset.Parse(json["timestamp"]!.GetValue<string>()));
        Assert.Equal(("r1", "agent", "model_call"), (json["runId"]!.GetValue<string>(), json["agent"]!.GetValue<string>(), json["kind"]!.GetValue<string>()));
        Assert.Equal(12.5, json["data"]!["latency_ms"]!.GetValue<double>());
    }

    [Fact]
    public void TheDirectoryIsCreated_EventsAreAppended_AndAnExistingFileIsKept()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        File.WriteAllText(LogPath, "{\"old\":1}\n");
        using var sink = Create();

        sink.Write(Event("run_start"));
        sink.Write(Event("run_end"));

        Assert.Equal(3, Lines().Length);
        Assert.Equal("{\"old\":1}", Lines()[0]);
    }

    [Fact]
    public void TheFile_HasNoBom_EndsWithANewline_AndKeepsChinese()
    {
        using var sink = Create();

        sink.Write(Event("error", new JsonObject { ["message"] = "模型出错" }));

        var bytes = File.ReadAllBytes(LogPath);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Equal((byte)'\n', bytes[^1]);
        Assert.Contains("模型出错", File.ReadAllText(LogPath));
    }

    [Fact]
    public void ALongString_IsCutAndMarkedWithTheOriginalLength_AtAnyDepth()
    {
        using var sink = Create();
        var longText = new string('字', 2500);
        var exact = new string('x', 2000);
        var traceEvent = Event("tool_result", new JsonObject
        {
            ["output"] = longText,
            ["exact"] = exact,
            ["nested"] = new JsonObject { ["inner"] = longText },
            ["list"] = new JsonArray(longText, "short")
        });

        sink.Write(traceEvent);

        var data = JsonNode.Parse(Lines()[0])!["data"]!;
        var expected = new string('字', 2000) + "…（原长 2500）";
        Assert.Equal(expected, data["output"]!.GetValue<string>());
        Assert.Equal(exact, data["exact"]!.GetValue<string>());
        Assert.Equal(expected, data["nested"]!["inner"]!.GetValue<string>());
        Assert.Equal(expected, data["list"]![0]!.GetValue<string>());
        Assert.Equal("short", data["list"]![1]!.GetValue<string>());
        Assert.Equal(2500, traceEvent.Data["output"]!.GetValue<string>().Length);
    }

    [Fact]
    public void ANonStringValue_IsWrittenAsItIs()
    {
        using var sink = Create();

        sink.Write(Event("budget", new JsonObject { ["tokens"] = 1234, ["ok"] = true, ["none"] = null }));

        var data = JsonNode.Parse(Lines()[0])!["data"]!;
        Assert.Equal(1234, data["tokens"]!.GetValue<int>());
        Assert.True(data["ok"]!.GetValue<bool>());
        Assert.Null(data["none"]);
    }

    [Fact]
    public void WhenTheFileCannotBeWritten_TheWarningComesOnce_AndLaterEventsAreDropped()
    {
        var blocked = Path.Combine(_workspace.Root, "blocked");
        File.WriteAllText(blocked, "I am a file, not a directory");
        using var sink = Create(Path.Combine(blocked, "run.jsonl"));

        sink.Write(Event("run_start"));
        sink.Write(Event("run_end"));
        sink.Write(Event("run_end"));

        var warning = Assert.Single(_warnings);
        Assert.Contains("run.jsonl", warning);
    }

    [Fact]
    public void ARunThroughTheSink_NeverThrows_EvenWhenTheFileIsBroken()
    {
        var blocked = Path.Combine(_workspace.Root, "blocked");
        File.WriteAllText(blocked, "x");
        using var sink = Create(Path.Combine(blocked, "run.jsonl"));

        var exception = Record.Exception(() => sink.Write(Event("run_start")));

        Assert.Null(exception);
    }

    [Fact]
    public async Task ConcurrentWrites_NeverMixUpLines()
    {
        using var sink = Create();

        await Task.WhenAll(Enumerable.Range(0, 80).Select(index =>
            Task.Run(() => sink.Write(Event("tool_call", new JsonObject { ["text"] = new string('字', 600) }, "run-" + index)))));

        var lines = Lines();
        Assert.Equal(80, lines.Length);
        Assert.Equal(80, lines.Select(line => JsonNode.Parse(line)!["runId"]!.GetValue<string>()).Distinct().Count());
    }

    [Fact]
    public void ABlankPathOrNullArguments_Throw()
    {
        Assert.Throws<ArgumentException>(() => new JsonlTraceSink(" ", _ => { }));
        Assert.Throws<ArgumentNullException>(() => new JsonlTraceSink("x", null!));
        using var sink = Create();
        Assert.Throws<ArgumentNullException>(() => sink.Write(null!));
    }
}

[Trait("AC", "AC-34")]
[Trait("Card", "L-60")]
public class AC34_RunMetricsTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private static TraceEvent Event(string kind, int seconds, JsonObject? data = null) =>
        new(Start.AddSeconds(seconds), "r1", "agent", kind, data ?? new JsonObject());

    private static TraceEvent ModelCall(int seconds, int prompt, int completion, double latency) => Event("model_call", seconds, new JsonObject
    {
        ["prompt_tokens"] = prompt,
        ["completion_tokens"] = completion,
        ["latency_ms"] = latency
    });

    private static TraceEvent ToolResult(int seconds, bool success) =>
        Event("tool_result", seconds, new JsonObject { ["tool"] = "read_file", ["success"] = success });

    [Fact]
    public void ARunWithTwoToolCalls_IsAddedUp()
    {
        var metrics = RunMetrics.From(
        [
            Event("run_start", 0),
            ModelCall(1, 100, 10, 200),
            Event("tool_call", 2),
            ToolResult(3, true),
            ModelCall(4, 150, 20, 400),
            Event("tool_call", 5),
            ToolResult(6, false),
            ModelCall(7, 200, 30, 300),
            Event("run_end", 9)
        ]);

        Assert.Equal(3, metrics.Turns);
        Assert.Equal(2, metrics.ToolCalls);
        Assert.Equal(1, metrics.FailedToolCalls);
        Assert.Equal(450, metrics.PromptTokens);
        Assert.Equal(60, metrics.CompletionTokens);
        Assert.Equal(TimeSpan.FromSeconds(9), metrics.TotalDuration);
        Assert.Equal(300.0, metrics.AverageModelLatencyMs, 10);
    }

    [Fact]
    public void NoEvents_GiveZeros()
    {
        var metrics = RunMetrics.From([]);

        Assert.Equal(new RunMetrics(0, 0, 0, 0, 0, TimeSpan.Zero, 0), metrics);
    }

    [Fact]
    public void OneEvent_HasNoDuration()
    {
        Assert.Equal(TimeSpan.Zero, RunMetrics.From([Event("run_start", 5)]).TotalDuration);
    }

    [Fact]
    public void TheDuration_DoesNotDependOnTheOrderOfTheEvents()
    {
        var metrics = RunMetrics.From([Event("run_end", 9), Event("run_start", 0), Event("tool_call", 4)]);

        Assert.Equal(TimeSpan.FromSeconds(9), metrics.TotalDuration);
    }

    [Fact]
    public void MissingValues_CountAsZero_AndAMissingSuccessCountsAsFailed()
    {
        var metrics = RunMetrics.From(
        [
            Event("model_call", 0),
            Event("model_call", 1, new JsonObject { ["prompt_tokens"] = "many", ["latency_ms"] = 100 }),
            Event("tool_result", 2)
        ]);

        Assert.Equal(2, metrics.Turns);
        Assert.Equal(0, metrics.PromptTokens);
        Assert.Equal(50.0, metrics.AverageModelLatencyMs, 10);
        Assert.Equal((1, 1), (metrics.ToolCalls, metrics.FailedToolCalls));
    }

    [Fact]
    public void OtherEventKinds_AreIgnoredExceptForTheDuration()
    {
        var metrics = RunMetrics.From([Event("plan", 0), Event("route", 2)]);

        Assert.Equal((0, 0), (metrics.Turns, metrics.ToolCalls));
        Assert.Equal(TimeSpan.FromSeconds(2), metrics.TotalDuration);
    }

    [Fact]
    public void NullEvents_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => RunMetrics.From(null!));
    }
}
