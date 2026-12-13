using AgentDemo.Core.Prioritization;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-35")]
[Trait("Card", "L-52")]
public class AC35_PriorityTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _clock = new();

    private static WorkItem Item(
        string id,
        Priority priority = Priority.P1,
        int importance = 3,
        int effort = 3,
        DateTimeOffset? deadline = null,
        string[]? dependsOn = null,
        WorkStatus status = WorkStatus.Open) => new()
    {
        Id = id,
        Description = id,
        Priority = priority,
        Importance = importance,
        Effort = effort,
        Deadline = deadline,
        DependsOn = dependsOn ?? [],
        Status = status
    };

    [Theory]
    [InlineData("紧急修复登录失败", Priority.P0)]
    [InlineData("fix this ASAP", Priority.P0)]
    [InlineData("A CRITICAL bug", Priority.P0)]
    [InlineData("关键路径优化", Priority.P0)]
    [InlineData("Urgent: call back", Priority.P0)]
    [InlineData("整理文档", Priority.P1)]
    [InlineData("有空的时候整理文档", Priority.P2)]
    [InlineData("Do it someday", Priority.P2)]
    [InlineData("紧急但有空", Priority.P0)]
    [InlineData("", Priority.P1)]
    [InlineData(null, Priority.P1)]
    public void InferPriority_ReadsKeywords(string? description, Priority expected)
    {
        Assert.Equal(expected, PriorityScorer.InferPriority(description));
    }

    [Fact]
    public void Score_AddsBaseImportanceDependentsEffortAndDeadline()
    {
        var blocker = Item("TASK-001", Priority.P1, importance: 4, effort: 2, deadline: Now.AddHours(10));
        var dependentOne = Item("TASK-002", dependsOn: ["TASK-001"]);
        var dependentTwo = Item("TASK-003", dependsOn: ["TASK-001"]);
        var done = Item("TASK-004", dependsOn: ["TASK-001"], status: WorkStatus.Done);
        var all = new[] { blocker, dependentOne, dependentTwo, done };

        var score = PriorityScorer.Score(blocker, all, Now);

        Assert.Equal(50 + 4 * 5 + 2 * 8 - 2 * 2 + 30, score);
    }

    [Theory]
    [InlineData(-1, 40)]
    [InlineData(0, 40)]
    [InlineData(23, 30)]
    [InlineData(24, 30)]
    [InlineData(25, 10)]
    [InlineData(72, 10)]
    [InlineData(73, 0)]
    public void DeadlineBonus_DependsOnTheHoursLeft(int hoursLeft, int bonus)
    {
        var item = Item("TASK-001", Priority.P2, importance: 1, effort: 1, deadline: Now.AddHours(hoursLeft));

        Assert.Equal(10 + 5 - 2 + bonus, PriorityScorer.Score(item, [item], Now));
    }

    [Fact]
    public void Score_BasePerPriority()
    {
        Assert.Equal(100 + 15 - 6, PriorityScorer.Score(Item("a", Priority.P0), [], Now));
        Assert.Equal(50 + 15 - 6, PriorityScorer.Score(Item("a", Priority.P1), [], Now));
        Assert.Equal(10 + 15 - 6, PriorityScorer.Score(Item("a", Priority.P2), [], Now));
    }

    [Fact]
    public void Create_GivesSequentialIds_InferredPriorityAndTheDefaultWorker()
    {
        var queue = new TaskQueue(_clock);

        var first = queue.Create("紧急修复登录失败");
        var second = queue.Create("整理文档");

        Assert.Equal(("TASK-001", Priority.P0, "worker-a", WorkStatus.Open), (first.Id, first.Priority, first.AssignedTo, first.Status));
        Assert.Equal(("TASK-002", Priority.P1, "worker-a"), (second.Id, second.Priority, second.AssignedTo));
    }

    [Fact]
    public void AnExplicitPriority_WinsOverTheKeywords()
    {
        var queue = new TaskQueue(_clock);

        Assert.Equal(Priority.P2, queue.Create("紧急修复", Priority.P2).Priority);
    }

    [Fact]
    public void NextReady_AP0AlwaysComesBeforeAP1_WhateverTheScores()
    {
        var queue = new TaskQueue(_clock);
        var lowFirst = queue.Create("低分任务", Priority.P0);
        queue.Create("高分任务", Priority.P1, _clock.GetUtcNow().AddHours(1));

        Assert.Equal(lowFirst.Id, queue.NextReady()!.Id);
        Assert.Equal(new[] { "TASK-001", "TASK-002" }, queue.List().Select(item => item.Id).ToArray());
    }

    [Fact]
    public void WithinOnePriority_TheHigherScoreGoesFirst_ThenTheEarlierDeadline_ThenTheId()
    {
        var queue = new TaskQueue(_clock);
        queue.Create("普通任务甲");
        queue.Create("临近截止", deadline: _clock.GetUtcNow().AddHours(20));
        queue.Create("普通任务乙");

        var order = queue.List().Select(item => item.Id).ToArray();

        Assert.Equal(new[] { "TASK-002", "TASK-001", "TASK-003" }, order);
    }

    [Fact]
    public void ATaskWhoseDependencyIsNotDone_IsNotReady_UntilItIsDone()
    {
        var queue = new TaskQueue(_clock);
        var first = queue.Create("先做", Priority.P2);
        var second = queue.Create("后做", Priority.P0, dependsOn: [first.Id]);

        Assert.Equal(first.Id, queue.NextReady()!.Id);
        queue.Complete(first.Id);

        Assert.Equal(second.Id, queue.NextReady()!.Id);
    }

    [Fact]
    public void TasksOthersWaitFor_GetABonus()
    {
        var queue = new TaskQueue(_clock);
        queue.Create("普通任务");
        var blocker = queue.Create("被依赖的任务");
        queue.Create("依赖者甲", Priority.P2, dependsOn: [blocker.Id]);
        queue.Create("依赖者乙", Priority.P2, dependsOn: [blocker.Id]);

        Assert.Equal(blocker.Id, queue.NextReady()!.Id);
    }

    [Fact]
    public void Reprioritize_MovesATaskToTheFront()
    {
        var queue = new TaskQueue(_clock);
        queue.Create("整理文档甲");
        var second = queue.Create("整理文档乙");
        Assert.Equal("TASK-001", queue.NextReady()!.Id);

        queue.Reprioritize(second.Id, Priority.P0);

        Assert.Equal(new[] { "TASK-002", "TASK-001" }, queue.List().Select(item => item.Id).ToArray());
        Assert.Equal("TASK-002", queue.NextReady()!.Id);
    }

    [Fact]
    public void ADeadlineThatComesNear_RaisesTheScore_AsTimePasses()
    {
        var queue = new TaskQueue(_clock);
        queue.Create("远期任务", deadline: _clock.GetUtcNow().AddHours(100));
        var blocker = queue.Create("被依赖的任务");
        queue.Create("依赖者", Priority.P2, dependsOn: [blocker.Id]);
        Assert.Equal("TASK-002", queue.NextReady()!.Id);

        _clock.Advance(TimeSpan.FromHours(40));

        Assert.Equal("TASK-001", queue.NextReady()!.Id);
    }

    [Fact]
    public void DoneTasksComeLast_AndDoNotCountAsNext()
    {
        var queue = new TaskQueue(_clock);
        var done = queue.Create("已完成", Priority.P0);
        queue.Create("还要做", Priority.P2);
        queue.Complete(done.Id);

        Assert.Equal(new[] { "TASK-002", "TASK-001" }, queue.List().Select(item => item.Id).ToArray());
        Assert.Equal("TASK-002", queue.NextReady()!.Id);
    }

    [Fact]
    public void NextReady_NothingToDo_IsNull()
    {
        var queue = new TaskQueue(_clock);
        Assert.Null(queue.NextReady());
        var only = queue.Create("唯一任务");
        queue.Complete(only.Id);
        Assert.Null(queue.NextReady());
    }

    [Fact]
    public void Assign_ChangesTheWorker()
    {
        var queue = new TaskQueue(_clock);
        var task = queue.Create("任务");

        var assigned = queue.Assign(task.Id, "worker-b");

        Assert.Equal("worker-b", assigned.AssignedTo);
        Assert.Equal("worker-b", queue.List()[0].AssignedTo);
    }

    [Fact]
    public void UnknownIds_ThrowKeyNotFound_AndBadInputThrowsArgument()
    {
        var queue = new TaskQueue(_clock);
        var task = queue.Create("任务");

        Assert.Throws<KeyNotFoundException>(() => queue.SetPriority("TASK-999", Priority.P0));
        Assert.Throws<KeyNotFoundException>(() => queue.Reprioritize("TASK-999", Priority.P0));
        Assert.Throws<KeyNotFoundException>(() => queue.Assign("TASK-999", "w"));
        Assert.Throws<KeyNotFoundException>(() => queue.Complete("TASK-999"));
        Assert.Throws<KeyNotFoundException>(() => queue.Create("依赖不存在的", dependsOn: ["TASK-999"]));
        Assert.ThrowsAny<ArgumentException>(() => queue.Create("  "));
        Assert.ThrowsAny<ArgumentException>(() => queue.Assign(task.Id, " "));
    }

    [Fact]
    public void LoadAndExport_RoundTrip_AndTheNextIdContinuesAfterTheHighestNumber()
    {
        var queue = new TaskQueue(_clock);
        queue.Create("一");
        queue.Create("二");
        queue.Create("三");
        var exported = queue.Export().Where(item => item.Id != "TASK-002").ToList();

        var restored = new TaskQueue(_clock);
        restored.Load(exported);
        var next = restored.Create("四");

        Assert.Equal("TASK-004", next.Id);
        Assert.Equal(new[] { "TASK-001", "TASK-003", "TASK-004" }, restored.Export().Select(item => item.Id).ToArray());
    }

    [Fact]
    public void Export_KeepsTheOrderOfCreation_NotThePriorityOrder()
    {
        var queue = new TaskQueue(_clock);
        queue.Create("普通任务");
        queue.Create("紧急任务");

        Assert.Equal(new[] { "TASK-001", "TASK-002" }, queue.Export().Select(item => item.Id).ToArray());
        Assert.Equal(new[] { "TASK-002", "TASK-001" }, queue.List().Select(item => item.Id).ToArray());
    }

    [Fact]
    public void Ids_WithMoreThanThreeDigits_StillWork()
    {
        var queue = new TaskQueue(_clock);
        queue.Load([new WorkItem { Id = "TASK-999", Description = "x" }]);

        Assert.Equal("TASK-1000", queue.Create("y").Id);
    }

    [Fact]
    public void NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new TaskQueue(null!));
        Assert.Throws<ArgumentNullException>(() => new TaskQueue(_clock).Load(null!));
    }
}
