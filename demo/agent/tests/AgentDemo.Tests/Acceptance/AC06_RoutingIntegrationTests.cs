using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Routing;
using AgentDemo.Core.Runtime;
using AgentDemo.Tests.TestSupport;
using Microsoft.Extensions.Configuration;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-06 (integration): the route decides the tools, the model tier and how the task is run.</summary>
[Trait("AC", "AC-06")]
[Trait("Card", "C-06")]
public class AC06_RoutingIntegrationTests : IDisposable
{
    private static readonly string[] ReadOnlyToolNames = ["list_dir", "note", "read_file", "read_many_files", "search_files"];

    private readonly RuntimeHarness _harness = new();
    private readonly ScriptedChatModel _fastModel = new() { Name = "fast-model" };
    private readonly ScriptedChatModel _strongModel = new() { Name = "strong-model" };

    public AC06_RoutingIntegrationTests()
    {
        _harness.ModelForTier = tier => tier == "fast" ? _fastModel : _strongModel;
    }

    public void Dispose() => _harness.Dispose();

    private static RuleRouter Rules() => new(
    [
        ("查看|读取|read", "read"),
        ("创建|新建|create", "write"),
        ("规划|plan", "plan"),
        ("神秘", "mystery")
    ]);

    private RoutedAgent CreateAgent(IRouter router, ScriptedChatModel? defaultModel = null)
    {
        var dependencies = _harness.CreateDependencies(defaultModel ?? new ScriptedChatModel());
        var runtime = new AgentRuntime(dependencies);
        var prompts = new PromptLibrary(RepoPaths.PromptsDirectory, new Dictionary<string, string>());
        return new RoutedAgent(dependencies, router, runtime, new PlanRunner(dependencies, runtime, prompts));
    }

    private static string[] ToolNamesOf(ChatRequest request) =>
        request.Tools.Select(spec => spec.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task ReadRoute_UsesOnlyTheReadOnlyTools_AndTheFastModel()
    {
        _fastModel.Then(ScriptedChatModel.Text("a.txt 里是 hello"));

        var result = await CreateAgent(Rules()).RunAsync(new RunRequest { Task = "查看 a.txt" }, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Empty(_strongModel.Requests);
        Assert.Equal(ReadOnlyToolNames, ToolNamesOf(Assert.Single(_fastModel.Requests)));
    }

    [Fact]
    public async Task WriteRoute_UsesAllToolsAndTheStrongModel()
    {
        _strongModel.Then(ScriptedChatModel.Text("已创建"));

        var result = await CreateAgent(Rules()).RunAsync(new RunRequest { Task = "新建一个 HTML 文件" }, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Empty(_fastModel.Requests);
        var toolNames = ToolNamesOf(Assert.Single(_strongModel.Requests));
        Assert.Equal(_harness.Tools.All.Count, toolNames.Length);
        Assert.Contains("write_file", toolNames);
    }

    [Fact]
    public async Task EveryRun_WritesOneRouteEvent_WithRouteSourceTierAndTools()
    {
        _fastModel.Then(ScriptedChatModel.Text("好"));

        await CreateAgent(Rules()).RunAsync(new RunRequest { Task = "读取 a.txt" }, CancellationToken.None);

        var routeEvent = Assert.Single(_harness.Trace.OfKind(TraceKinds.Route));
        Assert.Equal(RoutedAgent.TraceAgentName, routeEvent.Agent);
        Assert.Equal("read", routeEvent.Data["route"]!.GetValue<string>());
        Assert.Equal(RouteSources.Rule, routeEvent.Data["source"]!.GetValue<string>());
        Assert.Equal("Run", routeEvent.Data["mode"]!.GetValue<string>());
        Assert.Equal("fast", routeEvent.Data["tier"]!.GetValue<string>());
        Assert.Equal(
            new[] { "read_file", "search_files", "list_dir", "read_many_files", "note" },
            routeEvent.Data["tools"]!.AsArray().Select(name => name!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task ToolsTheCallerAllowed_AreNeverWidenedByTheRoute()
    {
        _fastModel.Then(ScriptedChatModel.Text("好"));
        var request = new RunRequest { Task = "查看 a.txt", AllowedTools = ["read_file", "write_file"] };

        await CreateAgent(Rules()).RunAsync(request, CancellationToken.None);

        Assert.Equal(new[] { "read_file" }, ToolNamesOf(Assert.Single(_fastModel.Requests)));
    }

    [Fact]
    public async Task PlanRoute_RunsThePlanRunner_OnTheStrongModel()
    {
        _strongModel
            .Then(ScriptedChatModel.Text("""{"steps":[{"id":"1","description":"写页面"}]}"""))
            .Then(ScriptedChatModel.Text("页面写好了"));

        var result = await CreateAgent(Rules()).RunAsync(new RunRequest { Task = "规划一个网站" }, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal("1. 写页面：页面写好了", result.FinalAnswer);
        Assert.Equal("Plan", Assert.Single(_harness.Trace.OfKind(TraceKinds.Route)).Data["mode"]!.GetValue<string>());
        Assert.Contains(_harness.Trace.OfKind(TraceKinds.Plan), planEvent => planEvent.Data["event"]!.GetValue<string>() == "plan_created");
        Assert.Empty(_fastModel.Requests);
    }

    [Fact]
    public async Task NoRuleMatching_TheModelCannotChoose_GivesTheClarifyRoute_AndAskTheUserBack()
    {
        var routerModel = new ScriptedChatModel(ScriptedChatModel.Text("xyz"));
        var router = new CompositeRouter(
            [Rules(), new LlmRouter(routerModel, DescribeTargets(_harness.Options.Routing), "clarify")],
            "clarify");

        var result = await CreateAgent(router).RunAsync(new RunRequest { Task = "帮我弄一下" }, CancellationToken.None);

        Assert.Equal(RunStatus.Escalated, result.Status);
        Assert.Equal("clarify", result.StopReason);
        Assert.Equal(RoutedAgent.ClarifyAnswer, result.FinalAnswer);
        Assert.Empty(_fastModel.Requests);
        Assert.Empty(_strongModel.Requests);
        var routeEvent = Assert.Single(_harness.Trace.OfKind(TraceKinds.Route));
        Assert.Equal(RouteSources.Fallback, routeEvent.Data["source"]!.GetValue<string>());
        Assert.Equal("Clarify", routeEvent.Data["mode"]!.GetValue<string>());
    }

    [Fact]
    public async Task ModelChoosingARoute_IsUsed_WhenNoRuleMatches()
    {
        _fastModel.Then(ScriptedChatModel.Text("解释完了"));
        var routerModel = new ScriptedChatModel(ScriptedChatModel.Text("read"));
        var router = new CompositeRouter(
            [Rules(), new LlmRouter(routerModel, DescribeTargets(_harness.Options.Routing), "clarify")],
            "clarify");

        var result = await CreateAgent(router).RunAsync(new RunRequest { Task = "这个项目是做什么的" }, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(RouteSources.Llm, Assert.Single(_harness.Trace.OfKind(TraceKinds.Route)).Data["source"]!.GetValue<string>());
        Assert.Single(_fastModel.Requests);
    }

    [Fact]
    public async Task RouteWithoutATarget_Fails_AndStillWritesTheRouteEvent()
    {
        var result = await CreateAgent(Rules()).RunAsync(new RunRequest { Task = "神秘任务" }, CancellationToken.None);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Equal("unknown_route: mystery", result.StopReason);
        var routeEvent = Assert.Single(_harness.Trace.OfKind(TraceKinds.Route));
        Assert.Equal("mystery", routeEvent.Data["route"]!.GetValue<string>());
        Assert.Null(routeEvent.Data["mode"]);
    }

    [Fact]
    public async Task TierWithoutAModelForTier_FallsBackToTheDefaultModel()
    {
        _harness.ModelForTier = null;
        var defaultModel = new ScriptedChatModel(ScriptedChatModel.Text("默认模型回答"));

        var result = await CreateAgent(Rules(), defaultModel).RunAsync(new RunRequest { Task = "查看 a.txt" }, CancellationToken.None);

        Assert.Equal("默认模型回答", result.FinalAnswer);
        Assert.Single(defaultModel.Requests);
    }

    [Fact]
    public async Task Cancelled_WhileRouting_ReturnsCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await CreateAgent(Rules()).RunAsync(new RunRequest { Task = "查看 a.txt" }, cancellation.Token);

        Assert.Equal(RunStatus.Cancelled, result.Status);
        Assert.Empty(_harness.Trace.OfKind(TraceKinds.Route));
    }

    [Fact]
    public void DefaultTargets_CoverEveryRouteTheShippedConfigurationCanReturn()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .Build();
        var options = configuration.Get<AgentDemoOptions>()!;

        var targets = options.Routing.ResolveTargets();

        Assert.NotEmpty(options.Routing.Rules);
        Assert.Contains(options.Routing.FallbackRoute, targets.Keys);
        Assert.All(options.Routing.Rules, rule => Assert.Contains(rule.Route, targets.Keys));
        Assert.All(targets.Values, target => Assert.False(string.IsNullOrWhiteSpace(target.Description)));
        Assert.All(
            targets.Values.Where(target => target.Tools != null).SelectMany(target => target.Tools!),
            toolName => Assert.True(_harness.Tools.TryGet(toolName, out _), $"工具未注册：{toolName}"));
    }

    [Fact]
    public async Task RouteListingAToolThatDoesNotExist_Fails_WithoutRunningAnything()
    {
        _harness.Options.Routing.Targets["read"] = new RouteTargetOptions { Description = "读", Tools = ["read_file", "raed_file"] };
        _fastModel.Then(ScriptedChatModel.Text("不该被调用"));

        var result = await CreateAgent(Rules()).RunAsync(new RunRequest { Task = "查看 a.txt" }, CancellationToken.None);

        Assert.Equal(RunStatus.Failed, result.Status);
        Assert.Contains("invalid_route_config: route read", result.StopReason);
        Assert.Contains("raed_file", result.StopReason);
        Assert.Empty(_fastModel.Requests);
        Assert.Single(_harness.Trace.OfKind(TraceKinds.Route));
    }

    [Fact]
    public void ConfiguredRouteNames_AreMatchedIgnoringCase()
    {
        var routing = new RoutingOptions();
        routing.Targets["READ"] = new RouteTargetOptions { Description = "自定义读", Tier = "strong" };

        var targets = routing.ResolveTargets();

        Assert.Equal("自定义读", targets["read"].Description);
        Assert.Equal(4, targets.Count);
    }

    [Fact]
    public void TargetsFromConfiguration_ChangeOnlyWhatTheyWrite_OfTheDefaultTargetOfTheSameName()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Routing:Targets:read:Description"] = "只读",
                ["Routing:Targets:read:Tools:0"] = "read_file",
                ["Routing:Targets:docs:Description"] = "写文档",
                ["Routing:Targets:docs:Tier"] = "fast"
            })
            .Build();

        var targets = configuration.Get<AgentDemoOptions>()!.Routing.ResolveTargets();

        Assert.Equal(new[] { "read_file" }, targets["read"].Tools!.ToArray());
        // Not written: kept from the built-in route.
        Assert.Equal("fast", targets["read"].Tier);
        Assert.Equal("写文档", targets["docs"].Description);
        Assert.Equal("fast", targets["docs"].Tier);
        Assert.Contains("write", targets.Keys);
        Assert.Equal(5, new AgentDemoOptions().Routing.ResolveTargets()["read"].Tools!.Count);
    }

    private static Dictionary<string, RouteTargetOptions> ResolveFromConfiguration(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build().Get<AgentDemoOptions>()!.Routing.ResolveTargets();

    [Fact]
    public void OverridingOnlyTheTier_KeepsTheReadOnlyTools()
    {
        var targets = ResolveFromConfiguration(new() { ["Routing:Targets:read:Tier"] = "strong" });

        Assert.Equal("strong", targets["read"].Tier);
        Assert.Equal(new AgentDemoOptions().Routing.ResolveTargets()["read"].Tools, targets["read"].Tools);
        Assert.DoesNotContain("write_file", targets["read"].Tools!);
        Assert.Equal(RouteMode.Run, targets["read"].Mode);
    }

    [Fact]
    public void OverridingOnlyTheTierOfThePlanRoute_KeepsItsMode()
    {
        var targets = ResolveFromConfiguration(new() { ["Routing:Targets:plan:Tier"] = "fast" });

        Assert.Equal(RouteMode.Plan, targets["plan"].Mode);
        Assert.Equal("fast", targets["plan"].Tier);
    }

    [Fact]
    public void AnEmptyToolListCannotBeWritten_SoNoToolsGivesNone()
    {
        var targets = ResolveFromConfiguration(new()
        {
            ["Routing:Targets:read:NoTools"] = "true",
            ["Routing:Targets:chat:Description"] = "只聊天",
            ["Routing:Targets:chat:NoTools"] = "true",
            ["Routing:Targets:chat:AllTools"] = "true"
        });

        Assert.Empty(targets["read"].Tools!);
        // NoTools wins over AllTools.
        Assert.Empty(targets["chat"].Tools!);
    }

    [Fact]
    public void AllTools_GivesEveryTool_EvenWhenTheBuiltInRouteHasAList()
    {
        var targets = ResolveFromConfiguration(new() { ["Routing:Targets:read:AllTools"] = "true" });

        Assert.Null(targets["read"].Tools);
    }

    [Fact]
    public void ANewRouteWithoutModeOrTools_RunsWithAllTools()
    {
        var targets = ResolveFromConfiguration(new() { ["Routing:Targets:docs:Description"] = "写文档" });

        Assert.Equal(RouteMode.Run, targets["docs"].Mode);
        Assert.Null(targets["docs"].Tools);
    }

    [Fact]
    public async Task ARouteWithNoTools_RunsWithoutAnyTool()
    {
        _harness.Options.Routing.Targets["read"] = new RouteTargetOptions { NoTools = true };
        _fastModel.Then(ScriptedChatModel.Text("答案"));

        var result = await CreateAgent(Rules()).RunAsync(new RunRequest { Task = "查看 a.txt" }, CancellationToken.None);

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Empty(_fastModel.Requests.Single().Tools);
    }

    private static Dictionary<string, string> DescribeTargets(RoutingOptions routing) =>
        routing.ResolveTargets().ToDictionary(target => target.Key, target => target.Value.Description);
}
