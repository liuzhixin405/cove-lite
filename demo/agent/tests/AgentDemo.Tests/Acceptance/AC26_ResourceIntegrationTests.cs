using System.Text.Json.Nodes;
using AgentDemo.Cli;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Resources;
using AgentDemo.Core.Runtime;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-26: the budget, the model selector and the fallback chain inside real runs (card C-14).</summary>
[Trait("AC", "AC-26")]
[Trait("Card", "C-14")]
public class AC26_ResourceIntegrationTests : IDisposable
{
    private readonly RuntimeHarness _harness = new();

    public void Dispose()
    {
        _harness.Dispose();
    }

    /// <summary>A reply that says something and calls <c>read_file</c>, with the given token use.</summary>
    private static Func<ChatRequest, ChatResponse> SayAndReadFile(string content, string callId, int promptTokens, int completionTokens) =>
        _ => new ChatResponse
        {
            Content = content,
            ToolCalls = [new ToolCall(callId, "read_file", """{"path":"a.txt"}""")],
            Usage = new TokenUsage(promptTokens, completionTokens)
        };

    [Fact]
    public async Task TheTokenBudget_StopsTheRun_AndKeepsThePartialResult()
    {
        File.WriteAllText(Path.Combine(_harness.Workspace.Root, "a.txt"), "内容");
        _harness.Options.Budget.MaxTotalTokens = 1000;
        _harness.CreateBudget = () => new BudgetTracker(_harness.Options.Budget, TimeProvider.System, new Dictionary<string, decimal>());
        var model = new ScriptedChatModel(
            SayAndReadFile("先查到第一部分", "c1", 500, 100),
            SayAndReadFile("又查到第二部分", "c2", 500, 100),
            ScriptedChatModel.Text("不应该走到这里"));

        var result = await _harness.RunAsync(model, "分两步查资料");

        Assert.Equal(RunStatus.BudgetExceeded, result.Status);
        Assert.Contains("又查到第二部分", result.FinalAnswer);
        Assert.Contains(AgentRuntime.BudgetExhaustedText, result.FinalAnswer);
        Assert.Equal(2, model.Requests.Count);
        Assert.Single(_harness.Trace.OfKind(TraceKinds.Budget));
    }

    [Fact]
    public async Task TheToolCallBudget_CountsEveryExecutedToolCall()
    {
        File.WriteAllText(Path.Combine(_harness.Workspace.Root, "a.txt"), "内容");
        _harness.Options.Budget.MaxToolCalls = 1;
        _harness.CreateBudget = () => new BudgetTracker(_harness.Options.Budget, TimeProvider.System, new Dictionary<string, decimal>());
        var model = new ScriptedChatModel(
            SayAndReadFile("", "c1", 1, 1),
            ScriptedChatModel.Text("不应该走到这里"));

        var result = await _harness.RunAsync(model, "读文件");

        Assert.Equal(RunStatus.BudgetExceeded, result.Status);
        Assert.Single(model.Requests);
        Assert.Equal($"（{AgentRuntime.BudgetExhaustedText}：{BudgetTracker.ToolCallsReason}）", result.FinalAnswer);
    }

    [Fact]
    public async Task OneToolCall_CountsOnce()
    {
        File.WriteAllText(Path.Combine(_harness.Workspace.Root, "a.txt"), "内容");
        _harness.Options.Budget.MaxToolCalls = 2;
        _harness.CreateBudget = () => new BudgetTracker(_harness.Options.Budget, TimeProvider.System, new Dictionary<string, decimal>());
        var model = new ScriptedChatModel(
            SayAndReadFile("", "c1", 1, 1),
            ScriptedChatModel.Text("读完了"));

        var result = await _harness.RunAsync(model, "读文件");

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("读完了", result.FinalAnswer);
    }
}

/// <summary>AC-26 through the command line, against a local OpenAI-compatible server with two profiles (card C-14).</summary>
[Trait("AC", "AC-26")]
[Trait("Card", "C-14")]
public class AC26_ModelChoiceCliTests : IDisposable
{
    private const string StrongModel = "big-model";
    private const string FastModel = "small-model";

    private readonly FakeOpenAiServer _server = new();
    private readonly ReplayCli _cli;

    public AC26_ModelChoiceCliTests()
    {
        var options = new AgentDemoOptions();
        options.Models.Profiles =
        [
            new ModelProfileOptions { Name = "strong", BaseUrl = _server.BaseUrl, Model = StrongModel, Tier = "strong", TimeoutSeconds = 10 },
            new ModelProfileOptions { Name = "fast", BaseUrl = _server.BaseUrl, Model = FastModel, Tier = "fast", TimeoutSeconds = 10 }
        ];
        options.Models.DefaultProfile = "strong";
        _cli = new ReplayCli(options);
        Options = options;
    }

    private AgentDemoOptions Options { get; }

    public void Dispose()
    {
        _cli.Dispose();
        _server.Dispose();
    }

    [Fact]
    public async Task ASimpleTask_UsesTheFastProfile()
    {
        var (exitCode, output) = await _cli.RunAsync(null, "", "run", "今天几号", "--no-feedback");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.Equal(new[] { FastModel }, _server.RequestedModels.ToArray());
        Assert.Contains(FakeOpenAiServer.AnswerOf(FastModel), output);
    }

    [Fact]
    public async Task AReasoningTask_UsesTheStrongProfile()
    {
        var (exitCode, output) = await _cli.RunAsync(null, "", "run", "分析一下这个方案为什么慢", "--no-feedback");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.Equal(new[] { StrongModel }, _server.RequestedModels.ToArray());
    }

    [Fact]
    public async Task AFailingProfile_FallsBackToTheNextOne_AndTheSwitchIsTraced()
    {
        Options.Models.FallbackOrder = ["strong", "fast"];
        _server.FailingModels.Add(StrongModel);

        var (exitCode, output) = await _cli.RunAsync(null, "", "run", "分析一下这个方案为什么慢", "--no-feedback");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.Equal(new[] { StrongModel, FastModel }, _server.RequestedModels.ToArray());
        Assert.Contains(FakeOpenAiServer.AnswerOf(FastModel), output);
        var switchTrace = Path.Combine(_cli.DataDirectory, CliApp.TraceDirectoryName, CliApp.ModelFallbackTraceRunId + ".jsonl");
        var switchEvent = JsonNode.Parse(File.ReadAllLines(switchTrace).First())!;
        Assert.Equal(TraceKinds.Retry, (string)switchEvent["kind"]!);
    }
}
