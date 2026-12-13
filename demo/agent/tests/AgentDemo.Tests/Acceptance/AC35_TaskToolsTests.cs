using AgentDemo.Core.Prioritization;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-35")]
[Trait("Card", "L-53")]
public class AC35_TaskToolsTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly ManualTimeProvider _clock = new();

    public void Dispose() => _workspace.Dispose();

    private ToolContext Context() => TestToolContext.Create(_workspace, new FakeUserInteraction());

    private Task<ToolResult> Run(IAgentTool tool, string argumentsJson) =>
        tool.InvokeAsync(ToolArguments.Parse(argumentsJson), Context(), CancellationToken.None);

    private TaskCreateTool Create() => new(_clock);

    private TaskSetPriorityTool SetPriority() => new(_clock);

    private TaskAssignTool Assign() => new(_clock);

    private TaskListTool List() => new(_clock);

    private string TasksFile => Path.Combine(Context().DataDirectory, "tasks.json");

    [Fact]
    public async Task Create_GivesTheFirstTaskTheIdTask001_AndGuessesP0FromTheKeyword()
    {
        var result = await Run(Create(), """{"description":"紧急修复登录失败"}""");

        Assert.True(result.Success);
        Assert.Equal("TASK-001 [P0] 紧急修复登录失败（worker-a，Open）", result.Output);
    }

    [Fact]
    public async Task ASecondTask_GetsTask002_P1_AndTheDefaultWorker()
    {
        await Run(Create(), """{"description":"紧急修复登录失败"}""");

        var result = await Run(Create(), """{"description":"整理文档"}""");

        Assert.Equal("TASK-002 [P1] 整理文档（worker-a，Open）", result.Output);
    }

    [Fact]
    public async Task Create_WithPriorityDeadlineAndDependencies()
    {
        await Run(Create(), """{"description":"先做的事"}""");

        var result = await Run(Create(), """{"description":"后做的事","priority":"p2","deadline":"2026-06-01","depends_on":["TASK-001"]}""");

        Assert.Equal("TASK-002 [P2] 后做的事（worker-a，Open）", result.Output);
        var saved = new TaskStore(Context().DataDirectory, _clock).Read(queue => queue.Export());
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), saved[1].Deadline);
        Assert.Equal(new[] { "TASK-001" }, saved[1].DependsOn.ToArray());
    }

    [Theory]
    [InlineData("""{"description":"  "}""")]
    [InlineData("""{"description":"x","priority":"P5"}""")]
    [InlineData("""{"description":"x","deadline":"明天"}""")]
    public async Task Create_BadValues_AreInvalidArguments_AndNothingIsSaved(string argumentsJson)
    {
        var result = await Run(Create(), argumentsJson);

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.False(File.Exists(TasksFile));
    }

    [Fact]
    public async Task Create_ADependencyThatDoesNotExist_IsNotFound()
    {
        var result = await Run(Create(), """{"description":"x","depends_on":["TASK-042"]}""");

        Assert.Equal(ToolErrorKind.NotFound, result.ErrorKind);
        Assert.Contains("TASK-042", result.Error);
    }

    [Fact]
    public async Task SetPriority_ChangesItAndReturnsTheLine()
    {
        await Run(Create(), """{"description":"整理文档"}""");

        var result = await Run(SetPriority(), """{"id":"TASK-001","priority":"P0"}""");

        Assert.Equal("TASK-001 [P0] 整理文档（worker-a，Open）", result.Output);
    }

    [Fact]
    public async Task SetPriority_P5_IsInvalid_WithTheAllowedValuesListed()
    {
        await Run(Create(), """{"description":"整理文档"}""");

        var result = await Run(SetPriority(), """{"id":"TASK-001","priority":"P5"}""");

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Contains("P0、P1、P2", result.Error);
    }

    [Fact]
    public async Task UnknownIds_AreNotFound_InTheSetPriorityAndAssignTools()
    {
        var priority = await Run(SetPriority(), """{"id":"TASK-999","priority":"P0"}""");
        var assign = await Run(Assign(), """{"id":"TASK-999","worker":"worker-b"}""");

        Assert.Equal(ToolErrorKind.NotFound, priority.ErrorKind);
        Assert.Equal(ToolErrorKind.NotFound, assign.ErrorKind);
    }

    [Fact]
    public async Task Assign_GivesTheTaskToAnotherWorker_AndABlankWorkerIsInvalid()
    {
        await Run(Create(), """{"description":"整理文档"}""");

        var result = await Run(Assign(), """{"id":"TASK-001","worker":"worker-b"}""");
        var blank = await Run(Assign(), """{"id":"TASK-001","worker":" "}""");

        Assert.Equal("TASK-001 [P1] 整理文档（worker-b，Open）", result.Output);
        Assert.Equal(ToolErrorKind.InvalidArguments, blank.ErrorKind);
    }

    [Fact]
    public async Task List_ShowsTheTasksInTheOrderTheyShouldBeDone_OneLineEach()
    {
        await Run(Create(), """{"description":"整理文档"}""");
        await Run(Create(), """{"description":"紧急修复登录失败"}""");

        var result = await Run(List(), "{}");

        Assert.Equal(
            "TASK-002 [P0] 紧急修复登录失败（worker-a，Open）\nTASK-001 [P1] 整理文档（worker-a，Open）",
            result.Output);
    }

    [Fact]
    public async Task List_WithoutTasks_SaysSo()
    {
        var result = await Run(List(), "{}");

        Assert.True(result.Success);
        Assert.Equal(TaskListTool.NoTasksText, result.Output);
        Assert.False(File.Exists(TasksFile));
    }

    [Fact]
    public async Task TasksAreSavedToTheDataDirectory_AndTheNextIdContinuesAfterARestart()
    {
        await Run(Create(), """{"description":"一"}""");
        await Run(Create(), """{"description":"二"}""");

        var afterRestart = await Run(new TaskCreateTool(new ManualTimeProvider()), """{"description":"三"}""");

        Assert.True(File.Exists(TasksFile));
        Assert.Equal("TASK-003 [P1] 三（worker-a，Open）", afterRestart.Output);
        Assert.False(File.Exists(TasksFile + ".tmp"));
    }

    [Fact]
    public async Task ParallelCreates_AreAllKept_WithDistinctIds()
    {
        await Task.WhenAll(Enumerable.Range(1, 12).Select(number => Run(Create(), $$"""{"description":"任务{{number}}"}""")));

        var listed = (await Run(List(), "{}")).Output.Split('\n');
        Assert.Equal(12, listed.Length);
        Assert.Equal(12, listed.Select(line => line.Split(' ')[0]).Distinct().Count());
    }

    [Fact]
    public async Task ACorruptFile_ThrowsInvalidDataExceptionWithThePath()
    {
        Directory.CreateDirectory(Context().DataDirectory);
        File.WriteAllText(TasksFile, "{ 不是数组");

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => Run(List(), "{}"));

        Assert.Contains(TasksFile, exception.Message);
    }

    [Fact]
    public async Task StoreUpdate_ThatThrows_SavesNothing()
    {
        var store = new TaskStore(Context().DataDirectory, _clock);
        store.Update(queue => queue.Create("保留"));

        Assert.Throws<InvalidOperationException>(() => store.Update<int>(queue =>
        {
            queue.Create("不该保存");
            throw new InvalidOperationException("中途失败");
        }));

        Assert.Single(store.Read(queue => queue.Export()));
    }

    [Fact]
    public void ToolDefinitions_AreValid()
    {
        var tools = new IAgentTool[] { Create(), SetPriority(), Assign(), List() };

        Assert.Equal(new[] { "task_create", "task_set_priority", "task_assign", "task_list" }, tools.Select(tool => tool.Name).ToArray());
        Assert.Equal(new[] { ToolRisk.Write, ToolRisk.Write, ToolRisk.Write, ToolRisk.ReadOnly }, tools.Select(tool => tool.Risk).ToArray());
        Assert.Empty(ToolArguments.Parse("""{"description":"x"}""").Validate(tools[0].ParametersSchema));
        Assert.NotEmpty(ToolArguments.Parse("{}").Validate(tools[0].ParametersSchema));
        Assert.Empty(ToolArguments.Parse("""{"id":"TASK-001","priority":"P0"}""").Validate(tools[1].ParametersSchema));
        Assert.Empty(ToolArguments.Parse("{}").Validate(tools[3].ParametersSchema));
    }

    [Fact]
    public void NullTimeProvider_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new TaskCreateTool(null!));
        Assert.Throws<ArgumentNullException>(() => new TaskListTool(null!));
        Assert.ThrowsAny<ArgumentException>(() => new TaskStore(" ", _clock));
    }
}
