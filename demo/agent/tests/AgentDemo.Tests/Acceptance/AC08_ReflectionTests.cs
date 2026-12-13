using AgentDemo.Core.Llm;
using AgentDemo.Core.Reflection;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-08")]
[Trait("Card", "L-19")]
public class AC08_ReflectionTests
{
    [Fact]
    public async Task CriticApprovingTheThirdDraft_EndsAfterThreeRounds()
    {
        var producer = new RecordingProducer();
        var critic = new ScriptedCritic(
            new CritiqueResult(false, ["结果错误"], null),
            new CritiqueResult(false, ["缺少注释"], null),
            new CritiqueResult(true, [], "可以了"));

        var result = await new ReflectionLoop(producer, critic).RunAsync("写一个加法函数", CancellationToken.None);

        Assert.True(result.Approved);
        Assert.Equal(3, result.Iterations);
        Assert.Equal("草稿 3", result.FinalDraft);
        Assert.Empty(result.OpenIssues);
        Assert.Equal(3, result.History.Count);
        Assert.Equal(3, producer.Inputs.Count);
        Assert.Equal("写一个加法函数", producer.Inputs[0]);
        Assert.Equal("写一个加法函数\n\n上一版草稿：\n草稿 1\n\n评审意见：\n- 结果错误", producer.Inputs[1]);
        Assert.Equal("写一个加法函数\n\n上一版草稿：\n草稿 2\n\n评审意见：\n- 缺少注释", producer.Inputs[2]);
        Assert.Equal(new[] { "草稿 1", "草稿 2", "草稿 3" }, critic.Drafts.ToArray());
        Assert.All(critic.Tasks, task => Assert.Equal("写一个加法函数", task));
    }

    [Fact]
    public async Task SeveralIssues_AreListedOnePerLine()
    {
        var producer = new RecordingProducer();
        var critic = new ScriptedCritic(new CritiqueResult(false, ["问题一", "问题二"], null), new CritiqueResult(true, [], null));

        await new ReflectionLoop(producer, critic).RunAsync("任务", CancellationToken.None);

        Assert.Equal("任务\n\n上一版草稿：\n草稿 1\n\n评审意见：\n- 问题一\n- 问题二", producer.Inputs[1]);
    }

    [Fact]
    public async Task NeverApproved_ReturnsTheLastDraft_WithTheLastIssues()
    {
        var producer = new RecordingProducer();
        var critic = new ScriptedCritic(new CritiqueResult(false, ["第一轮问题"], null), new CritiqueResult(false, ["第二轮问题"], null));

        var result = await new ReflectionLoop(producer, critic, maxIterations: 2).RunAsync("任务", CancellationToken.None);

        Assert.False(result.Approved);
        Assert.Equal(2, result.Iterations);
        Assert.Equal("草稿 2", result.FinalDraft);
        Assert.Equal(["第二轮问题"], result.OpenIssues.ToList());
        Assert.Equal(2, producer.Inputs.Count);
    }

    [Fact]
    public async Task ApprovedAtOnce_RunsOneRound()
    {
        var producer = new RecordingProducer();
        var result = await new ReflectionLoop(producer, new ScriptedCritic(new CritiqueResult(true, [], null))).RunAsync("任务", CancellationToken.None);

        Assert.True(result.Approved);
        Assert.Equal(1, result.Iterations);
        Assert.Single(producer.Inputs);
    }

    [Fact]
    public void ReflectionLoop_BadArguments_Throw()
    {
        var producer = new RecordingProducer();
        var critic = new ScriptedCritic();
        Assert.Throws<ArgumentNullException>(() => new ReflectionLoop(null!, critic));
        Assert.Throws<ArgumentNullException>(() => new ReflectionLoop(producer, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReflectionLoop(producer, critic, maxIterations: 0));
    }

    [Fact]
    public async Task ReflectionLoop_Cancelled_Throws()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var loop = new ReflectionLoop(new RecordingProducer(), new ScriptedCritic(new CritiqueResult(true, [], null)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.RunAsync("任务", cancellation.Token));
    }

    [Fact]
    public async Task LlmCritic_ReadsTheJsonVerdict()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(
            "```json\n{\"approved\":false,\"issues\":[\"缺少测试\", \"  \", \" 命名不清 \"],\"reasoning\":\"不完整\"}\n```"));

        var critique = await new LlmCritic(model, "你是一名资深软件工程师，负责代码审查").CritiqueAsync("写加法", "def add(a, b): ...", CancellationToken.None);

        Assert.False(critique.Approved);
        Assert.Equal(["缺少测试", "命名不清"], critique.Issues.ToList());
        Assert.Equal("不完整", critique.Reasoning);
    }

    [Fact]
    public async Task LlmCritic_ApprovedWithoutIssues_IsApproved()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"approved":true,"issues":[]}"""));

        var critique = await new LlmCritic(model, "评审").CritiqueAsync("任务", "草稿", CancellationToken.None);

        Assert.True(critique.Approved);
        Assert.Empty(critique.Issues);
        Assert.Null(critique.Reasoning);
    }

    [Fact]
    public async Task LlmCritic_ApprovedButWithIssues_IsNotApproved()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"approved":true,"issues":["还有一个小问题"]}"""));

        var critique = await new LlmCritic(model, "评审").CritiqueAsync("任务", "草稿", CancellationToken.None);

        Assert.False(critique.Approved);
        Assert.Equal(["还有一个小问题"], critique.Issues.ToList());
    }

    [Theory]
    [InlineData("看起来不错")]
    [InlineData("[1, 2]")]
    [InlineData("""{"issues":[]}""")]
    [InlineData("""{"approved":"yes"}""")]
    [InlineData("""{"approved":false,"issues":"太长"}""")]
    [InlineData("""{"approved":false,"issues":[1]}""")]
    [InlineData("""{"approved":false,"reasoning":5}""")]
    public async Task LlmCritic_UnreadableReply_IsNotApproved(string reply)
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text(reply));

        var critique = await new LlmCritic(model, "评审").CritiqueAsync("任务", "草稿", CancellationToken.None);

        Assert.False(critique.Approved);
        Assert.Equal(["评审结果无法解析"], critique.Issues.ToList());
        Assert.Equal(reply, critique.Reasoning);
    }

    [Fact]
    public async Task LlmCritic_AReplyCutOffAtTheOutputLimit_SaysSo()
    {
        var model = new ScriptedChatModel(_ => new ChatResponse { Content = """{"approved":false,"issues":["第一条""", FinishReason = "length" });

        var critique = await new LlmCritic(model, "评审").CritiqueAsync("任务", "草稿", CancellationToken.None);

        Assert.False(critique.Approved);
        Assert.Equal(new[] { LlmCritic.TruncatedIssue }, critique.Issues.ToArray());
    }

    [Fact]
    public async Task LlmCritic_AReadableReplyAtTheOutputLimit_IsKept()
    {
        var model = new ScriptedChatModel(_ => new ChatResponse { Content = """{"approved":true,"issues":[]}""", FinishReason = "length" });

        var critique = await new LlmCritic(model, "评审").CritiqueAsync("任务", "草稿", CancellationToken.None);

        Assert.True(critique.Approved);
    }

    [Fact]
    public async Task LlmCritic_Request_HasTheRoleAndFormatAsSystem_AndTaskWithDraftAsUser()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"approved":true,"issues":[]}"""));

        await new LlmCritic(model, "你是一名资深软件工程师，负责代码审查").CritiqueAsync("写加法", "def add(a, b): return a + b", CancellationToken.None);

        var request = Assert.Single(model.Requests);
        Assert.True(request.JsonMode);
        Assert.Equal(0, request.Temperature);
        Assert.Equal(ChatRole.System, request.Messages[0].Role);
        Assert.Equal(
            "你是一名资深软件工程师，负责代码审查\n\n请对照任务评审下面的草稿。只输出一个 JSON 对象：{\"approved\": true 或 false, \"issues\": [\"问题1\", \"问题2\"], \"reasoning\": \"理由\"}。没有问题时 issues 为空数组。字符串里要引用文字时用「」，不要用英文双引号。",
            request.Messages[0].Content);
        Assert.Equal(ChatRole.User, request.Messages[1].Role);
        Assert.Equal("任务：\n写加法\n\n草稿：\ndef add(a, b): return a + b", request.Messages[1].Content);
    }

    [Fact]
    public void LlmCritic_BadArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new LlmCritic(null!, "评审"));
        Assert.ThrowsAny<ArgumentException>(() => new LlmCritic(new ScriptedChatModel(), " "));
    }

    [Fact]
    public async Task LlmCritic_InTheLoop_DrivesRevisionsUntilApproved()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"approved":false,"issues":["结果错误"],"reasoning":"减号"}"""),
            ScriptedChatModel.Text("""{"approved":true,"issues":[],"reasoning":"正确"}"""));
        var producer = new RecordingProducer();

        var result = await new ReflectionLoop(producer, new LlmCritic(model, "评审")).RunAsync("写加法", CancellationToken.None);

        Assert.True(result.Approved);
        Assert.Equal(2, result.Iterations);
        Assert.Contains("- 结果错误", producer.Inputs[1]);
    }

    /// <summary>Returns <c>草稿 1</c>, <c>草稿 2</c>, … and records every input.</summary>
    private sealed class RecordingProducer : IProducer
    {
        public List<string> Inputs { get; } = [];

        public Task<string> ProduceAsync(string input, CancellationToken cancellationToken)
        {
            Inputs.Add(input);
            return Task.FromResult($"草稿 {Inputs.Count}");
        }
    }

    /// <summary>Returns the given critiques in order and records what it was asked to judge.</summary>
    private sealed class ScriptedCritic(params CritiqueResult[] critiques) : ICritic
    {
        private readonly Queue<CritiqueResult> _critiques = new(critiques);

        public List<string> Tasks { get; } = [];

        public List<string> Drafts { get; } = [];

        public Task<CritiqueResult> CritiqueAsync(string task, string draft, CancellationToken cancellationToken)
        {
            Tasks.Add(task);
            Drafts.Add(draft);
            return Task.FromResult(_critiques.Dequeue());
        }
    }
}
