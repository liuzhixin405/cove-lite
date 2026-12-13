using AgentDemo.Core.Workflows;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-41")]
[Trait("Card", "L-36")]
public class AC41_GraphWorkflowTests
{
    private static Func<GraphState, CancellationToken, Task<NodeResult>> Output(string text) =>
        (_, _) => Task.FromResult(NodeResult.Continue(text));

    private static GraphWorkflow DraftReview(Func<int, string> reviewOutput, List<string>? visits = null)
    {
        var reviews = 0;
        return new GraphWorkflow()
            .AddNode("draft", (_, _) => { visits?.Add("draft"); return Task.FromResult(NodeResult.Continue("初稿")); })
            .AddNode("review", (_, _) => { visits?.Add("review"); return Task.FromResult(NodeResult.Continue(reviewOutput(++reviews))); })
            .AddEdge("draft", "review")
            .AddConditionalEdge("review", state => state.Values["review"].Contains("通过") ? GraphWorkflow.End : "draft")
            .SetStart("draft");
    }

    [Fact]
    public async Task ConditionalEdge_GoesBackUntilTheReviewPasses_SoTheVisitsAreDraftReviewDraftReview()
    {
        var visits = new List<string>();
        var workflow = DraftReview(count => count < 2 ? "不行" : "通过", visits);

        var result = await workflow.RunAsync(GraphState.From(), maxSteps: 10, CancellationToken.None);

        Assert.Equal(WorkflowStatus.Completed, result.Status);
        Assert.Equal(new[] { "draft", "review", "draft", "review" }, visits.ToArray());
        Assert.Equal(new[] { "draft", "review", "draft", "review" }, result.State.Visited.ToArray());
        Assert.Equal("通过", result.State.Values["review"]);
        Assert.Equal("初稿", result.State.Values["draft"]);
        Assert.Null(result.State.CurrentNode);
    }

    [Fact]
    public async Task TheInitialValuesAreVisibleToTheNodes()
    {
        var workflow = new GraphWorkflow()
            .AddNode("hello", (state, _) => Task.FromResult(NodeResult.Continue($"你好，{state.Values["name"]}")))
            .SetStart("hello");

        var result = await workflow.RunAsync(GraphState.From(new Dictionary<string, string> { ["name"] = "小王" }), 5, CancellationToken.None);

        Assert.Equal("你好，小王", result.State.Values["hello"]);
        Assert.Equal("小王", result.State.Values["name"]);
    }

    [Fact]
    public async Task ANodeWithoutAnOutgoingEdge_EndsTheWorkflow()
    {
        var workflow = new GraphWorkflow().AddNode("only", Output("x")).SetStart("only");

        var result = await workflow.RunAsync(GraphState.From(), 5, CancellationToken.None);

        Assert.Equal(WorkflowStatus.Completed, result.Status);
        Assert.Equal(new[] { "only" }, result.State.Visited.ToArray());
    }

    [Fact]
    public async Task MoreStepsThanTheLimit_Fails_WithMaxSteps()
    {
        var workflow = DraftReview(_ => "不行");

        var result = await workflow.RunAsync(GraphState.From(), maxSteps: 5, CancellationToken.None);

        Assert.Equal(WorkflowStatus.Failed, result.Status);
        Assert.Equal("max_steps", result.Error);
        Assert.Equal(5, result.State.Visited.Count);
    }

    [Fact]
    public async Task ExactlyMaxSteps_StillCompletes()
    {
        var workflow = new GraphWorkflow()
            .AddNode("a", Output("1")).AddNode("b", Output("2"))
            .AddEdge("a", "b").SetStart("a");

        var result = await workflow.RunAsync(GraphState.From(), maxSteps: 2, CancellationToken.None);

        Assert.Equal(WorkflowStatus.Completed, result.Status);
    }

    [Fact]
    public async Task ANodeAsksAQuestion_TheRunPauses_AndResumeRunsThatNodeAgainWithTheAnswer()
    {
        var workflow = new GraphWorkflow()
            .AddNode("title", (state, _) => Task.FromResult(state.Values.TryGetValue("human:title", out var answer)
                ? NodeResult.Continue($"标题：{answer}")
                : NodeResult.NeedsHumanInput("确认标题？")))
            .AddNode("publish", (state, _) => Task.FromResult(NodeResult.Continue($"已发布 {state.Values["title"]}")))
            .AddEdge("title", "publish")
            .SetStart("title");

        var paused = await workflow.RunAsync(GraphState.From(), 10, CancellationToken.None);

        Assert.Equal(WorkflowStatus.Paused, paused.Status);
        Assert.Equal("确认标题？", paused.Question);
        Assert.Equal("title", paused.State.CurrentNode);
        Assert.Empty(paused.State.Visited);

        var restored = GraphState.FromJson(paused.State.ToJson());
        var finished = await workflow.ResumeAsync(restored, "RAG 入门", 10, CancellationToken.None);

        Assert.Equal(WorkflowStatus.Completed, finished.Status);
        Assert.Equal("RAG 入门", finished.State.Values["human:title"]);
        Assert.Equal("已发布 标题：RAG 入门", finished.State.Values["publish"]);
        Assert.Equal(new[] { "title", "publish" }, finished.State.Visited.ToArray());
    }

    [Fact]
    public async Task ResumeCountsOnlyItsOwnSteps()
    {
        var workflow = new GraphWorkflow()
            .AddNode("ask", (state, _) => Task.FromResult(state.Values.ContainsKey("human:ask") ? NodeResult.Continue("ok") : NodeResult.NeedsHumanInput("?")))
            .SetStart("ask");
        var paused = await workflow.RunAsync(GraphState.From(), 1, CancellationToken.None);

        var finished = await workflow.ResumeAsync(paused.State, "yes", maxSteps: 1, CancellationToken.None);

        Assert.Equal(WorkflowStatus.Completed, finished.Status);
    }

    [Fact]
    public async Task ResumeWithoutACurrentNodeOrWithAnUnknownOne_Throws()
    {
        var workflow = new GraphWorkflow().AddNode("a", Output("x")).SetStart("a");

        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.ResumeAsync(GraphState.From(), "x", 5, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.ResumeAsync(GraphState.From().WithCurrent("ghost"), "x", 5, CancellationToken.None));
    }

    [Fact]
    public async Task ANodeThatThrows_FailsTheRun_WithTheNodeName()
    {
        var workflow = new GraphWorkflow()
            .AddNode("fragile", (_, _) => throw new InvalidOperationException("坏了"))
            .SetStart("fragile");

        var result = await workflow.RunAsync(GraphState.From(), 5, CancellationToken.None);

        Assert.Equal(WorkflowStatus.Failed, result.Status);
        Assert.Equal("节点 fragile 失败：坏了", result.Error);
    }

    [Fact]
    public async Task Cancellation_IsNotSwallowed()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var workflow = new GraphWorkflow().AddNode("a", (_, token) => { token.ThrowIfCancellationRequested(); return Task.FromResult(NodeResult.Continue("x")); }).SetStart("a");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.RunAsync(GraphState.From(), 5, source.Token));
    }

    [Fact]
    public async Task AConditionalEdgeThatReturnsAnUnknownNode_FailsTheRun()
    {
        var workflow = new GraphWorkflow()
            .AddNode("a", Output("x"))
            .AddConditionalEdge("a", _ => "ghost")
            .SetStart("a");

        var result = await workflow.RunAsync(GraphState.From(), 5, CancellationToken.None);

        Assert.Equal(WorkflowStatus.Failed, result.Status);
        Assert.Contains("ghost", result.Error);
    }

    [Fact]
    public void Validate_AnEdgeToAMissingNode_Throws_NamingIt()
    {
        var workflow = new GraphWorkflow().AddNode("a", Output("x")).AddEdge("a", "ghost").SetStart("a");

        var exception = Assert.Throws<InvalidOperationException>(workflow.Validate);

        Assert.Contains("ghost", exception.Message);
    }

    [Fact]
    public void Validate_AnEdgeFromAMissingNode_Throws()
    {
        var workflow = new GraphWorkflow().AddNode("a", Output("x")).AddEdge("ghost", "a").SetStart("a");

        Assert.Contains("ghost", Assert.Throws<InvalidOperationException>(workflow.Validate).Message);
    }

    [Fact]
    public void Validate_NoStartOrAnUnknownStart_Throws()
    {
        var withoutStart = new GraphWorkflow().AddNode("a", Output("x"));
        var unknownStart = new GraphWorkflow().AddNode("a", Output("x")).SetStart("ghost");

        Assert.Throws<InvalidOperationException>(withoutStart.Validate);
        Assert.Contains("ghost", Assert.Throws<InvalidOperationException>(unknownStart.Validate).Message);
    }

    [Fact]
    public void Validate_PlainAndConditionalEdgeOnOneNode_Throws_AndTwoPlainEdgesToo()
    {
        var both = new GraphWorkflow().AddNode("a", Output("x")).AddNode("b", Output("y"))
            .AddEdge("a", "b").AddConditionalEdge("a", _ => "b").SetStart("a");
        var twoPlain = new GraphWorkflow().AddNode("a", Output("x")).AddNode("b", Output("y"))
            .AddEdge("a", "b").AddEdge("a", GraphWorkflow.End).SetStart("a");

        Assert.Contains("a", Assert.Throws<InvalidOperationException>(both.Validate).Message);
        Assert.Contains("a", Assert.Throws<InvalidOperationException>(twoPlain.Validate).Message);
    }

    [Fact]
    public async Task RunAsync_ValidatesFirst()
    {
        var workflow = new GraphWorkflow().AddNode("a", Output("x")).AddEdge("a", "ghost").SetStart("a");

        await Assert.ThrowsAsync<InvalidOperationException>(() => workflow.RunAsync(GraphState.From(), 5, CancellationToken.None));
    }

    [Fact]
    public void AddNode_DuplicateBlankOrReservedName_Throws()
    {
        var workflow = new GraphWorkflow().AddNode("a", Output("x"));

        Assert.Throws<ArgumentException>(() => workflow.AddNode("a", Output("y")));
        Assert.Throws<ArgumentException>(() => workflow.AddNode(" ", Output("y")));
        Assert.Throws<ArgumentException>(() => workflow.AddNode(GraphWorkflow.End, Output("y")));
        Assert.Throws<ArgumentNullException>(() => workflow.AddNode("b", null!));
    }

    [Fact]
    public async Task RunningTwice_GivesTheSameResult_TheWorkflowKeepsNoRunState()
    {
        var workflow = new GraphWorkflow().AddNode("a", Output("x")).AddNode("b", Output("y")).AddEdge("a", "b").SetStart("a");

        var first = await workflow.RunAsync(GraphState.From(), 5, CancellationToken.None);
        var second = await workflow.RunAsync(GraphState.From(), 5, CancellationToken.None);

        Assert.Equal(first.State.Visited, second.State.Visited);
    }
}

[Trait("AC", "AC-41")]
[Trait("Card", "C-GraphModels")]
public class AC41_GraphModelsTests
{
    [Fact]
    public void GraphState_IsImmutable_AndWithMethodsReturnCopies()
    {
        var start = GraphState.From(new Dictionary<string, string> { ["a"] = "1" });

        var changed = start.WithValue("b", "2").WithVisited("n1").WithCurrent("n2");

        Assert.Equal(new[] { "a" }, start.Values.Keys.ToArray());
        Assert.Empty(start.Visited);
        Assert.Null(start.CurrentNode);
        Assert.Equal(new[] { "a", "b" }, changed.Values.Keys.OrderBy(key => key).ToArray());
        Assert.Equal(new[] { "n1" }, changed.Visited.ToArray());
        Assert.Equal("n2", changed.CurrentNode);
    }

    [Fact]
    public void GraphState_RoundTripsThroughJson()
    {
        var state = GraphState.From(new Dictionary<string, string> { ["问"] = "答" }).WithVisited("a").WithVisited("b").WithCurrent("c");

        var restored = GraphState.FromJson(state.ToJson());

        Assert.Equal(state.Values.ToList(), restored.Values.ToList());
        Assert.Equal(state.Visited, restored.Visited);
        Assert.Equal("c", restored.CurrentNode);
    }

    [Theory]
    [InlineData("不是 JSON")]
    [InlineData("null")]
    public void GraphState_FromBadJson_ThrowsInvalidData(string json)
    {
        Assert.Throws<InvalidDataException>(() => GraphState.FromJson(json));
    }

    [Fact]
    public void NodeResult_HasEitherAnOutputOrAQuestion()
    {
        var done = NodeResult.Continue("结果");
        var asking = NodeResult.NeedsHumanInput("确认吗？");

        Assert.Equal("结果", done.Output);
        Assert.Null(done.Question);
        Assert.Null(asking.Output);
        Assert.Equal("确认吗？", asking.Question);
    }
}
