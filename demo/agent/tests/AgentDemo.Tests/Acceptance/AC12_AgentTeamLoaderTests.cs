using AgentDemo.Core.Agents;
using AgentDemo.Core.Llm;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-12")]
[Trait("Card", "L-37")]
public class AC12_AgentTeamLoaderTests
{
    private static readonly IReadOnlySet<string> KnownTools = new HashSet<string> { "read_file", "write_file", "web_search" };

    private static TeamDefinition Team(
        string process = "sequential",
        string? manager = null,
        TeamAgentDefinition[]? agents = null,
        TeamTaskDefinition[]? tasks = null) => new()
    {
        Process = process,
        Manager = manager,
        Agents = agents ??
        [
            new TeamAgentDefinition { Name = "researcher", Role = "研究员", Goal = "找资料", Tools = ["read_file"] },
            new TeamAgentDefinition { Name = "writer", Role = "撰写者", Goal = "写文章" }
        ],
        Tasks = tasks ??
        [
            new TeamTaskDefinition { Id = "research", Description = "收集资料", ExpectedOutput = "三条要点", Agent = "researcher" },
            new TeamTaskDefinition { Id = "write", Description = "写文章", ExpectedOutput = "一篇短文", Agent = "writer", Context = ["research"] }
        ]
    };

    private static Dictionary<string, FakeAgent> Agents(params string[] names) =>
        names.ToDictionary(name => name, name => FakeAgent.Echoing(name));

    private static IAgent Load(TeamDefinition definition, Dictionary<string, FakeAgent> agents, IChatModel? manager = null) =>
        AgentTeamLoader.Load(definition, role => agents[role.Name], manager ?? new ScriptedChatModel(), KnownTools);

    [Fact]
    public async Task Sequential_RunsTheTasksInDependencyOrder_AndFeedsEarlierResultsIntoLaterOnes()
    {
        var agents = Agents("researcher", "writer");
        var team = Load(Team(), agents);

        var outcome = await team.RunAsync(AgentTestContext.Create("介绍 RAG"), CancellationToken.None);

        Assert.True(outcome.Success);
        var researcherInput = Assert.Single(agents["researcher"].Inputs);
        Assert.Equal("总任务：介绍 RAG\n\n收集资料\n期望输出：三条要点", researcherInput);
        var writerInput = Assert.Single(agents["writer"].Inputs);
        Assert.StartsWith("总任务：介绍 RAG\n\n写文章\n期望输出：一篇短文\n\n以下是前置任务的结果：\n", writerInput);
        Assert.EndsWith("[research] researcher:" + researcherInput, writerInput);
        Assert.Equal("writer:" + writerInput, outcome.Output);
    }

    [Fact]
    public async Task Sequential_ATaskDeclaredBeforeItsDependency_StillRunsAfterIt()
    {
        var agents = Agents("researcher", "writer");
        var definition = Team(tasks:
        [
            new TeamTaskDefinition { Id = "write", Description = "写文章", Agent = "writer", Context = ["research"] },
            new TeamTaskDefinition { Id = "research", Description = "收集资料", Agent = "researcher" }
        ]);
        var order = new List<string>();
        var recording = agents.ToDictionary(
            pair => pair.Key,
            pair => new FakeAgent(pair.Key, (context, _) => { order.Add(pair.Key); return new AgentOutcome(true, "结果"); }));

        await Load(definition, recording).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.Equal(new[] { "researcher", "writer" }, order.ToArray());
    }

    [Fact]
    public async Task Sequential_TaskOutputsAreKeptInTheSharedState()
    {
        var state = new SharedState();
        var agents = Agents("researcher", "writer");

        await Load(Team(), agents).RunAsync(AgentTestContext.Create("x", state: state), CancellationToken.None);

        Assert.StartsWith("researcher:", state.Get("task:research"));
        Assert.StartsWith("writer:", state.Get("task:write"));
    }

    [Fact]
    public async Task Sequential_ATaskWithoutContext_GetsNoContextHeading()
    {
        var agents = Agents("researcher", "writer");

        await Load(Team(), agents).RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.DoesNotContain(AgentTeamLoader.ContextHeading, agents["researcher"].Inputs[0]);
    }

    [Fact]
    public async Task Hierarchical_BuildsASupervisorNamedAfterTheManager_WithAllAgentsAsWorkers()
    {
        var manager = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"agent":"researcher","input":"查资料"}"""),
            ScriptedChatModel.Text("""{"final":"全部完成"}"""));
        var agents = Agents("researcher", "writer");

        var team = Load(Team(process: "hierarchical", manager: "总监"), agents, manager);
        var outcome = await team.RunAsync(AgentTestContext.Create("介绍 RAG"), CancellationToken.None);

        Assert.Equal("总监", team.Name);
        Assert.Equal("全部完成", outcome.Output);
        var firstRequest = manager.Requests[0];
        Assert.Contains("- researcher：研究员：找资料", firstRequest.Messages[0].Content);
        Assert.Contains("- writer：撰写者：写文章", firstRequest.Messages[0].Content);
        Assert.Equal(
            "介绍 RAG\n\n任务清单：\n- research：收集资料（负责人：researcher）\n- write：写文章（负责人：writer）",
            firstRequest.Messages[1].Content);
        Assert.Equal(new[] { "查资料" }, agents["researcher"].Inputs.ToArray());
    }

    [Fact]
    public void Hierarchical_WithoutAManagerName_UsesTheDefault()
    {
        var team = Load(Team(process: "hierarchical"), Agents("researcher", "writer"));

        Assert.Equal(AgentTeamLoader.DefaultManagerName, team.Name);
    }

    [Fact]
    public void ATaskWithAnUnknownAgent_Fails_NamingTheTaskAndTheAgent()
    {
        var definition = Team(tasks: [new TeamTaskDefinition { Id = "t1", Description = "x", Agent = "ghost" }]);

        var exception = Assert.Throws<InvalidDataException>(() => Load(definition, Agents("researcher", "writer")));

        Assert.Contains("t1", exception.Message);
        Assert.Contains("ghost", exception.Message);
    }

    [Fact]
    public void AnAgentWithAnUnknownTool_Fails_NamingTheAgentAndTheTool()
    {
        var definition = Team(agents:
        [
            new TeamAgentDefinition { Name = "researcher", Role = "r", Goal = "g", Tools = ["read_file", "launch_missiles"] },
            new TeamAgentDefinition { Name = "writer", Role = "w", Goal = "g" }
        ]);

        var exception = Assert.Throws<InvalidDataException>(() => Load(definition, Agents("researcher", "writer")));

        Assert.Contains("researcher", exception.Message);
        Assert.Contains("launch_missiles", exception.Message);
    }

    [Fact]
    public void AContextThatPointsToNoTask_Fails()
    {
        var definition = Team(tasks: [new TeamTaskDefinition { Id = "t1", Description = "x", Agent = "writer", Context = ["nope"] }]);

        var exception = Assert.Throws<InvalidDataException>(() => Load(definition, Agents("researcher", "writer")));

        Assert.Contains("t1", exception.Message);
        Assert.Contains("nope", exception.Message);
    }

    [Fact]
    public void TasksThatDependOnEachOtherInACircle_Fail_NamingThem()
    {
        var definition = Team(tasks:
        [
            new TeamTaskDefinition { Id = "a", Description = "x", Agent = "writer", Context = ["b"] },
            new TeamTaskDefinition { Id = "b", Description = "y", Agent = "writer", Context = ["a"] },
            new TeamTaskDefinition { Id = "c", Description = "z", Agent = "writer" }
        ]);

        var exception = Assert.Throws<InvalidDataException>(() => Load(definition, Agents("researcher", "writer")));

        Assert.Contains("循环", exception.Message);
        Assert.Contains("a", exception.Message);
        Assert.Contains("b", exception.Message);
    }

    [Fact]
    public void DuplicateNamesAndEmptyTeamsAndUnknownProcess_Fail()
    {
        var agents = Agents("researcher", "writer");
        var duplicateAgent = Team(agents: [new TeamAgentDefinition { Name = "writer" }, new TeamAgentDefinition { Name = "writer" }]);
        var duplicateTask = Team(tasks:
        [
            new TeamTaskDefinition { Id = "t", Description = "x", Agent = "writer" },
            new TeamTaskDefinition { Id = "t", Description = "y", Agent = "writer" }
        ]);

        Assert.Throws<InvalidDataException>(() => Load(duplicateAgent, agents));
        Assert.Throws<InvalidDataException>(() => Load(duplicateTask, agents));
        Assert.Throws<InvalidDataException>(() => Load(new TeamDefinition(), agents));
        Assert.Throws<InvalidDataException>(() => Load(Team(process: "chaotic"), agents));
    }

    [Fact]
    public void NullArguments_Throw()
    {
        var agents = Agents("researcher", "writer");
        Assert.Throws<ArgumentNullException>(() => AgentTeamLoader.Load(null!, definition => agents[definition.Name], new ScriptedChatModel(), KnownTools));
        Assert.Throws<ArgumentNullException>(() => AgentTeamLoader.Load(Team(), null!, new ScriptedChatModel(), KnownTools));
        Assert.Throws<ArgumentNullException>(() => AgentTeamLoader.Load(Team(), definition => agents[definition.Name], new ScriptedChatModel(), null!));
    }

    [Fact]
    public void AgentNamesThatDifferOnlyInCase_AreDuplicates()
    {
        var team = Team(agents:
        [
            new TeamAgentDefinition { Name = "writer", Role = "撰写者", Goal = "写" },
            new TeamAgentDefinition { Name = "Writer", Role = "撰写者", Goal = "写" }
        ], tasks: [new TeamTaskDefinition { Id = "write", Description = "写", ExpectedOutput = "文", Agent = "writer" }]);

        var error = Assert.Throws<InvalidDataException>(() => Load(team, Agents("writer", "Writer")));

        Assert.Contains("重复", error.Message);
    }
}

[Trait("AC", "AC-12")]
[Trait("Card", "C-TeamDefinition")]
public class AC12_TeamDefinitionTests
{
    [Fact]
    public void FromJson_ReadsCamelCaseNames()
    {
        const string json = """
            {
              "process": "hierarchical", "manager": "总监",
              "agents": [{"name":"writer","role":"撰写者","goal":"写","backstory":"资深编辑","tools":["read_file"],"allowDelegation":true,"profile":"fast"}],
              "tasks": [{"id":"t1","description":"写文章","expectedOutput":"短文","agent":"writer","context":["t0"]}]
            }
            """;

        var team = TeamDefinition.FromJson(json);

        Assert.Equal(("hierarchical", "总监"), (team.Process, team.Manager));
        var agent = Assert.Single(team.Agents);
        Assert.Equal(("writer", "撰写者", "资深编辑", true, "fast"), (agent.Name, agent.Role, agent.Backstory, agent.AllowDelegation, agent.Profile));
        Assert.Equal(new[] { "read_file" }, agent.Tools.ToArray());
        var task = Assert.Single(team.Tasks);
        Assert.Equal(("t1", "短文", "writer"), (task.Id, task.ExpectedOutput, task.Agent));
        Assert.Equal(new[] { "t0" }, task.Context.ToArray());
    }

    [Fact]
    public void FromJson_Defaults_AreSequentialWithNothingInIt()
    {
        var team = TeamDefinition.FromJson("{}");

        Assert.Equal(TeamDefinition.SequentialProcess, team.Process);
        Assert.Empty(team.Agents);
        Assert.Empty(team.Tasks);
        Assert.Null(team.Manager);
    }

    [Theory]
    [InlineData("不是 JSON")]
    [InlineData("null")]
    [InlineData("""{"agents": 5}""")]
    public void FromJson_BadInput_ThrowsInvalidData(string json)
    {
        Assert.Throws<InvalidDataException>(() => TeamDefinition.FromJson(json));
    }
}
