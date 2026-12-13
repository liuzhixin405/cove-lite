using System.Text.Json.Nodes;
using AgentDemo.Cli;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-12 through the command line: the shipped research team runs its two roles in order, each with its own prompt, model and tools (card C-11).</summary>
[Trait("AC", "AC-12")]
[Trait("Card", "C-11")]
public class AC12_TeamCliTests : IDisposable
{
    private readonly LocalModelCli _local = new();

    public void Dispose()
    {
        _local.Dispose();
    }

    private static string ShippedTeam => Path.Combine(Path.GetDirectoryName(RepoPaths.EvalsDirectory)!, "teams", "research-team.json");

    private static IReadOnlyList<string> ToolNamesOf(JsonNode body) =>
        body["tools"] is JsonArray tools ? tools.Select(tool => (string)tool!["function"]!["name"]!).ToList() : [];

    [Fact]
    public async Task TheResearchTeam_RunsResearcherThenWriter_AndAnswersWithTheWritersText()
    {
        var answers = new Queue<string>(["要点：缓存命中率 95%（docs/cache.md）", "说明：接口快是因为缓存命中率 95%。"]);
        _local.Server.Responder = _ => answers.Dequeue();

        var (exitCode, output) = await _local.RunAsync("", "team", ShippedTeam, "接口为什么快");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.Contains("说明：接口快是因为缓存命中率 95%。", output);

        var researcher = _local.Server.RequestBodies[0];
        var writer = _local.Server.RequestBodies[1];
        // The researcher has the profile "fast"; the writer has none and gets the default (strong) model.
        Assert.Equal(new[] { LocalModelCli.FastModel, LocalModelCli.StrongModel }, _local.Server.RequestedModels.ToArray());
        Assert.Contains("你是研究员", LocalModelCli.SystemPromptOf(researcher));
        Assert.Contains("你是撰写者", LocalModelCli.SystemPromptOf(writer));
        // The writer's task has the researcher's output as context.
        Assert.True(LocalModelCli.Mentions(writer, "缓存命中率 95%（docs/cache.md）"));
        // Least privilege: exactly the tools of each role.
        Assert.Equal(new[] { "list_dir", "read_file", "search_files" }, ToolNamesOf(researcher).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.Empty(ToolNamesOf(writer));
    }

    [Fact]
    public async Task ARoleWithAnUnknownTool_IsAUsageError_NamingTheTool()
    {
        var team = JsonNode.Parse(File.ReadAllText(ShippedTeam))!;
        team["agents"]![0]!["tools"] = new JsonArray("read_file", "no_such_tool");
        var teamFile = Path.Combine(_local.Cli.Workspace.Root, "team.json");
        File.WriteAllText(teamFile, team.ToJsonString());

        var (exitCode, output) = await _local.RunAsync("", "team", teamFile, "接口为什么快");

        Assert.Equal(CliApp.ExitUsageError, exitCode);
        Assert.Contains("no_such_tool", output);
        Assert.Empty(_local.Server.RequestBodies);
    }

    [Theory]
    [InlineData("critic")]
    [InlineData("documenter")]
    [InlineData("implementer")]
    [InlineData("optimizer")]
    [InlineData("researcher")]
    [InlineData("reviewer")]
    [InlineData("tester")]
    [InlineData("writer")]
    public void EveryShippedRolePrompt_Loads(string role)
    {
        var prompts = new Core.Prompts.PromptLibrary(RepoPaths.PromptsDirectory, new Dictionary<string, string>());
        var template = prompts.Get($"roles/{role}");
        var values = template.VariableNames.ToDictionary(name => name, name => "值");

        Assert.False(string.IsNullOrWhiteSpace(template.Render(values)));
    }

    [Fact]
    public async Task EveryShippedRolePrompt_CanBeATeamRole_WithoutCrashingTheTeam()
    {
        // team renders a role template without values (it has none to give): a template with variables is not used as a role.
        var roles = Directory.GetFiles(Path.Combine(RepoPaths.PromptsDirectory, "roles"), "*.md")
            .Select(file => Path.GetFileNameWithoutExtension(file))
            .ToArray();
        var agents = string.Join(",", roles.Select(role => $$"""{"name":"{{role}}","role":"角色{{role}}","goal":"做事"}"""));
        var tasks = string.Join(",", roles.Select(role => $$"""{"id":"task-{{role}}","description":"做一件事","expectedOutput":"结果","agent":"{{role}}"}"""));
        File.WriteAllText(Path.Combine(_local.Cli.Workspace.Root, "all-roles.json"), $$"""{"process":"sequential","agents":[{{agents}}],"tasks":[{{tasks}}]}""");

        var (exitCode, output) = await _local.RunAsync("", "team", "all-roles.json", "做事");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.Contains("reviewer", roles);
        Assert.Equal(roles.Length, _local.Server.RequestBodies.Count);
    }
}
