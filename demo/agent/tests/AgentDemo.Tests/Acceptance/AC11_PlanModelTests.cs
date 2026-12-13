using System.Text.Json.Nodes;
using AgentDemo.Core.Planning;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-11")]
[Trait("Card", "L-20")]
public class AC11_PlanModelTests
{
    private const string ThreeStepJson = """
        {"goal":"模型改写的目标","steps":[
          {"id":"1","description":"读需求","depends_on":[],"acceptance":["列出 3 条需求"]},
          {"id":"2","description":"写代码","depends_on":["1"]},
          {"id":"3","description":"跑测试","depends_on":["1","2"],"acceptance":[" 全部通过 ", ""]}]}
        """;

    private static Plan ParseOrFail(string json, IReadOnlyCollection<string>? completedStepIds = null)
    {
        var ok = PlanParser.TryParse(JsonNode.Parse(json), "做一个计算器", completedStepIds ?? [], out var plan, out var error);
        Assert.True(ok, error);
        Assert.Equal("", error);
        return plan!;
    }

    private static string ParseError(string? json, IReadOnlyCollection<string>? completedStepIds = null)
    {
        var node = json == null ? null : JsonNode.Parse(json);
        var ok = PlanParser.TryParse(node, "目标", completedStepIds ?? [], out var plan, out var error);
        Assert.False(ok);
        Assert.Null(plan);
        return error;
    }

    private static PlanStep Step(string id, params string[] dependsOn) =>
        new() { Id = id, Description = $"步骤{id}", DependsOn = dependsOn };

    [Fact]
    public void Parse_ValidPlan_KeepsOrderDependenciesAndAcceptance_AndUsesTheGivenGoal()
    {
        var plan = ParseOrFail(ThreeStepJson);

        Assert.Equal("做一个计算器", plan.Goal);
        Assert.Equal(new[] { "1", "2", "3" }, plan.Steps.Select(step => step.Id).ToArray());
        Assert.Equal("写代码", plan.Steps[1].Description);
        Assert.Equal(new[] { "1", "2" }, plan.Steps[2].DependsOn.ToArray());
        Assert.Equal(new[] { "列出 3 条需求" }, plan.Steps[0].AcceptanceCriteria.ToArray());
        Assert.Equal(new[] { "全部通过" }, plan.Steps[2].AcceptanceCriteria.ToArray());
        Assert.Empty(plan.Steps[1].AcceptanceCriteria);
        Assert.All(plan.Steps, step => Assert.Equal(PlanStepStatus.Pending, step.Status));
    }

    [Fact]
    public void Parse_IntegerIds_AreReadAsText()
    {
        var plan = ParseOrFail("""{"steps":[{"id":1,"description":"a"},{"id":2,"description":" b ","depends_on":[1]}]}""");

        Assert.Equal(new[] { "1", "2" }, plan.Steps.Select(step => step.Id).ToArray());
        Assert.Equal("b", plan.Steps[1].Description);
        Assert.Equal(new[] { "1" }, plan.Steps[1].DependsOn.ToArray());
    }

    [Fact]
    public void Parse_TwentySteps_IsAllowed()
    {
        var steps = string.Join(",", Enumerable.Range(1, PlanParser.MaxSteps).Select(number => $$"""{"id":"{{number}}","description":"d"}"""));

        Assert.Equal(20, ParseOrFail($$"""{"steps":[{{steps}}]}""").Steps.Count);
    }

    [Theory]
    [InlineData(null, "计划 JSON 缺少 steps 数组")]
    [InlineData("""[1]""", "计划 JSON 缺少 steps 数组")]
    [InlineData("""{"goal":"x"}""", "计划 JSON 缺少 steps 数组")]
    [InlineData("""{"steps":{"id":"1"}}""", "计划 JSON 缺少 steps 数组")]
    [InlineData("""{"steps":[]}""", "计划没有步骤")]
    [InlineData("""{"steps":[{"id":"1","description":"a"},"b"]}""", "第 2 个步骤缺少 id 或 description")]
    [InlineData("""{"steps":[{"id":"1","description":"a"},{"description":"b"}]}""", "第 2 个步骤缺少 id 或 description")]
    [InlineData("""{"steps":[{"id":" ","description":"a"}]}""", "第 1 个步骤缺少 id 或 description")]
    [InlineData("""{"steps":[{"id":1.5,"description":"a"}]}""", "第 1 个步骤缺少 id 或 description")]
    [InlineData("""{"steps":[{"id":"1","description":""}]}""", "第 1 个步骤缺少 id 或 description")]
    [InlineData("""{"steps":[{"id":"1","description":5}]}""", "第 1 个步骤缺少 id 或 description")]
    [InlineData("""{"steps":[{"id":"1","description":"a"},{"id":"2","description":"b","depends_on":"1"}]}""", "步骤 2 的 depends_on 格式错误")]
    [InlineData("""{"steps":[{"id":"1","description":"a"},{"id":"2","description":"b","depends_on":[true]}]}""", "步骤 2 的 depends_on 格式错误")]
    [InlineData("""{"steps":[{"id":"1","description":"a"},{"id":"2","description":"b","acceptance":"好"}]}""", "步骤 2 的 acceptance 格式错误")]
    [InlineData("""{"steps":[{"id":"1","description":"a"},{"id":"2","description":"b","acceptance":[3]}]}""", "步骤 2 的 acceptance 格式错误")]
    [InlineData("""{"steps":[{"id":"1","description":"a"},{"id":"1","description":"b"}]}""", "步骤 id 重复：1")]
    [InlineData("""{"steps":[{"id":"1","description":"a"},{"id":"2","description":"b","depends_on":["9"]}]}""", "步骤 2 依赖了不存在的步骤 9")]
    [InlineData("""{"steps":[{"id":"1","description":"a","depends_on":["2"]},{"id":"2","description":"b","depends_on":["1"]},{"id":"3","description":"c","depends_on":["1"]},{"id":"4","description":"d"}]}""", "计划有循环依赖：1, 2, 3")]
    [InlineData("""{"steps":[{"id":"1","description":"a"},{"id":"2","description":"b","depends_on":["2"]}]}""", "计划有循环依赖：2")]
    public void Parse_InvalidPlan_GivesTheError(string? json, string expectedError)
    {
        Assert.Equal(expectedError, ParseError(json));
    }

    [Fact]
    public void Parse_MoreThanTwentySteps_IsAnError()
    {
        var steps = string.Join(",", Enumerable.Range(1, 21).Select(number => $$"""{"id":"{{number}}","description":"d"}"""));

        Assert.Equal("步骤数超过 20", ParseError($$"""{"steps":[{{steps}}]}"""));
    }

    [Fact]
    public void Parse_WithCompletedSteps_NewStepsMayDependOnThem_ButNotReuseTheirIds()
    {
        var plan = ParseOrFail("""{"steps":[{"id":"3","description":"重写","depends_on":["1"]}]}""", ["1", "2"]);
        Assert.Equal(new[] { "1" }, plan.Steps.Single().DependsOn.ToArray());

        Assert.Equal("步骤 id 与已完成的步骤重复：2", ParseError("""{"steps":[{"id":"2","description":"重做"}]}""", ["1", "2"]));
    }

    [Fact]
    public void Parse_NullGoalOrNullCompletedStepIds_Throws()
    {
        var json = JsonNode.Parse("""{"steps":[{"id":"1","description":"a"}]}""");

        Assert.Throws<ArgumentNullException>(() => PlanParser.TryParse(json, null!, [], out _, out _));
        Assert.Throws<ArgumentNullException>(() => PlanParser.TryParse(json, "g", null!, out _, out _));
    }

    [Fact]
    public void ShortOverload_HasNoCompletedSteps()
    {
        var ok = PlanParser.TryParse(JsonNode.Parse("""{"steps":[{"id":"1","description":"a","depends_on":["0"]}]}"""), "g", out var plan, out var error);

        Assert.False(ok);
        Assert.Null(plan);
        Assert.Equal("步骤 1 依赖了不存在的步骤 0", error);
    }

    [Fact]
    public void NextReadySteps_ArePendingStepsWhoseDependenciesAreDone_InPlanOrder()
    {
        var plan = new Plan("g", [Step("1"), Step("2", "1"), Step("3"), Step("4", "1", "3")]);

        Assert.Equal(new[] { "1", "3" }, plan.NextReadySteps().Select(step => step.Id).ToArray());

        plan.MarkDone("1", "完成 1");
        Assert.Equal(new[] { "2", "3" }, plan.NextReadySteps().Select(step => step.Id).ToArray());

        plan.MarkFailed("3", "坏了");
        Assert.Equal(new[] { "2" }, plan.NextReadySteps().Select(step => step.Id).ToArray());
    }

    [Fact]
    public void MarkDoneAndMarkFailed_SetStatusResultAndError()
    {
        var plan = new Plan("g", [Step("1"), Step("2")]);

        plan.MarkDone("1", "结果");
        plan.MarkFailed("2", "原因");

        Assert.Equal((PlanStepStatus.Done, "结果", (string?)null), (plan.Steps[0].Status, plan.Steps[0].Result, plan.Steps[0].Error));
        Assert.Equal((PlanStepStatus.Failed, "原因"), (plan.Steps[1].Status, plan.Steps[1].Error));
    }

    [Fact]
    public void MarkUnknownStep_Throws()
    {
        var plan = new Plan("g", [Step("1")]);

        Assert.Contains("9", Assert.Throws<KeyNotFoundException>(() => plan.MarkDone("9", "x")).Message);
        Assert.Throws<KeyNotFoundException>(() => plan.MarkFailed("9", "x"));
    }

    [Fact]
    public void IsComplete_WhenEveryStepIsDoneOrSkipped()
    {
        var plan = new Plan("g", [Step("1"), Step("2")]);
        Assert.False(plan.IsComplete);

        plan.MarkDone("1", "x");
        plan.Steps[1].Status = PlanStepStatus.Skipped;
        Assert.True(plan.IsComplete);

        plan.Steps[1].Status = PlanStepStatus.Failed;
        Assert.False(plan.IsComplete);

        Assert.True(new Plan("g", []).IsComplete);
    }

    [Fact]
    public void ReplaceRemaining_KeepsDoneSteps_ThenAddsTheNewOnes()
    {
        var plan = new Plan("g", [Step("1"), Step("2", "1"), Step("3"), Step("4", "2")]);
        plan.MarkDone("1", "r1");
        plan.MarkFailed("2", "坏了");
        plan.MarkDone("3", "r3");

        var replanned = plan.ReplaceRemaining([Step("2b", "1"), Step("5", "2b")]);

        Assert.Equal("g", replanned.Goal);
        Assert.Equal(new[] { "1", "3", "2b", "5" }, replanned.Steps.Select(step => step.Id).ToArray());
        Assert.Equal("r1", replanned.Steps[0].Result);
        Assert.Equal(PlanStepStatus.Done, replanned.Steps[1].Status);
        Assert.Equal(new[] { "2b" }, replanned.NextReadySteps().Select(step => step.Id).ToArray());
        Assert.Equal(4, plan.Steps.Count);
    }

    [Fact]
    public void ReplaceRemaining_NewIdEqualToAKeptStep_Throws()
    {
        var plan = new Plan("g", [Step("1"), Step("2")]);
        plan.MarkDone("1", "r");

        Assert.Throws<ArgumentException>(() => plan.ReplaceRemaining([Step("1")]));
    }

    [Fact]
    public void Render_ShowsGoalMarkersDependenciesAndFailures()
    {
        var plan = new Plan("做一个计算器",
        [
            new PlanStep { Id = "1", Description = "读需求" },
            new PlanStep { Id = "2", Description = "写代码", DependsOn = ["1"] },
            new PlanStep { Id = "3", Description = "跑测试", DependsOn = ["1", "2"] },
            new PlanStep { Id = "4", Description = "写文档" },
            new PlanStep { Id = "5", Description = "发布" }
        ]);
        plan.MarkDone("1", "r");
        plan.MarkFailed("3", "编译错误");
        plan.Steps[3].Status = PlanStepStatus.Skipped;
        plan.Steps[4].Status = PlanStepStatus.InProgress;

        Assert.Equal(
            "目标：做一个计算器\n[x] 1. 读需求\n[ ] 2. 写代码（依赖：1）\n[!] 3. 跑测试（依赖：1, 2）（失败：编译错误）\n[-] 4. 写文档\n[ ] 5. 发布",
            plan.Render());
    }
}
