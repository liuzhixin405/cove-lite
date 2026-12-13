using System.Text.Json.Nodes;
using AgentDemo.Core.Chains;
using AgentDemo.Core.Llm;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-05")]
[Trait("Card", "L-18")]
public class AC05_PromptChainTests
{
    private static readonly Dictionary<string, string> Inputs = new() { ["text"] = "笔记本：CPU 3.5GHz，内存 16GB" };

    /// <summary>Valid when the output is a JSON object with a <c>cpu</c> field.</summary>
    private static IReadOnlyList<string> MustBeJsonWithCpu(string output)
    {
        try
        {
            return JsonNode.Parse(output) is JsonObject json && json.ContainsKey("cpu") ? [] : ["缺少字段 cpu"];
        }
        catch (System.Text.Json.JsonException)
        {
            return ["不是合法 JSON"];
        }
    }

    private static PromptChain ThreeStepChain(IChatModel model) =>
        new PromptChain(model)
            .AddStep(new ChainStep("extract", "从下面的文字提取规格：{{text}}"))
            .AddStep(new ChainStep("to_json", "把规格转成 JSON：{{extract}}", MustBeJsonWithCpu, JsonMode: true))
            .AddStep(new ChainStep("summarize", "用一句话总结：{{to_json}}"));

    [Fact]
    public async Task ThreeSteps_EachSeesTheOutputBefore_AndAllOutputsAreReturned()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("  CPU 3.5GHz；内存 16GB \n"),
            ScriptedChatModel.Text("""{"cpu":"3.5GHz","memory":"16GB"}"""),
            ScriptedChatModel.Text("一台 3.5GHz 的笔记本"));

        var result = await ThreeStepChain(model).RunAsync(Inputs, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(result.FailedStep);
        Assert.Null(result.Error);
        Assert.Equal(3, result.Outputs.Count);
        Assert.Equal("CPU 3.5GHz；内存 16GB", result.Outputs["extract"]);
        Assert.Equal("一台 3.5GHz 的笔记本", result.Outputs["summarize"]);
        Assert.False(result.Outputs.ContainsKey("text"));
        Assert.Equal("从下面的文字提取规格：笔记本：CPU 3.5GHz，内存 16GB", Assert.Single(model.Requests[0].Messages).Content);
        Assert.Equal("把规格转成 JSON：CPU 3.5GHz；内存 16GB", Assert.Single(model.Requests[1].Messages).Content);
        Assert.Equal("用一句话总结：{\"cpu\":\"3.5GHz\",\"memory\":\"16GB\"}", Assert.Single(model.Requests[2].Messages).Content);
        Assert.False(model.Requests[0].JsonMode);
        Assert.True(model.Requests[1].JsonMode);
    }

    [Fact]
    public async Task InvalidOutputOnce_IsRetriedWithTheValidationError()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("规格"),
            ScriptedChatModel.Text("""{"memory":"16GB"}"""),
            ScriptedChatModel.Text("""{"cpu":"3.5GHz"}"""),
            ScriptedChatModel.Text("总结"));

        var result = await ThreeStepChain(model).RunAsync(Inputs, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(3, result.Outputs.Count);
        Assert.Equal("""{"cpu":"3.5GHz"}""", result.Outputs["to_json"]);
        var retryMessages = model.Requests[2].Messages;
        Assert.Equal(3, retryMessages.Count);
        Assert.Equal((ChatRole.User, "把规格转成 JSON：规格"), (retryMessages[0].Role, retryMessages[0].Content));
        Assert.Equal((ChatRole.Assistant, """{"memory":"16GB"}"""), (retryMessages[1].Role, retryMessages[1].Content));
        Assert.Equal((ChatRole.User, "上一次输出未通过校验：缺少字段 cpu。请修正后重新输出。"), (retryMessages[2].Role, retryMessages[2].Content));
        Assert.True(model.Requests[2].JsonMode);
    }

    [Fact]
    public async Task InvalidOutputEveryTime_FailsThatStep_AndLaterStepsDoNotCallTheModel()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("规格"),
            ScriptedChatModel.Text("不是 JSON"),
            ScriptedChatModel.Text("""{"memory":"16GB"}"""));

        var result = await ThreeStepChain(model).RunAsync(Inputs, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("to_json", result.FailedStep);
        Assert.Equal("缺少字段 cpu", result.Error);
        Assert.Equal(3, model.Requests.Count);
        Assert.Equal(["extract"], result.Outputs.Keys.ToList());
    }

    [Fact]
    public async Task EachRetry_StartsAgainFromTheOriginalPrompt_WithOnlyTheLastReply()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("第一次"),
            ScriptedChatModel.Text("第二次"),
            ScriptedChatModel.Text("第三次"));
        var chain = new PromptChain(model, maxAttemptsPerStep: 3)
            .AddStep(new ChainStep("only", "题目", _ => ["错误A", "错误B"]));

        var result = await chain.RunAsync(new Dictionary<string, string>(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("错误A；错误B", result.Error);
        var lastMessages = model.Requests[2].Messages;
        Assert.Equal(new[] { "题目", "第二次", "上一次输出未通过校验：错误A；错误B。请修正后重新输出。" }, lastMessages.Select(message => message.Content).ToArray());
    }

    [Fact]
    public async Task FunctionStep_SeesInputsAndEarlierOutputs_AndDoesNotCallTheModel()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("abc"), ScriptedChatModel.Text("完成"));
        var chain = new PromptChain(model)
            .AddStep(new ChainStep("first", "{{text}}"))
            .AddFunction(new FunctionStep("upper", variables => variables["first"].ToUpperInvariant() + "/" + variables["text"].Length))
            .AddStep(new ChainStep("last", "结果：{{upper}}"));

        var result = await chain.RunAsync(new Dictionary<string, string> { ["text"] = "xy" }, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("ABC/2", result.Outputs["upper"]);
        Assert.Equal(2, model.Requests.Count);
        Assert.Equal("结果：ABC/2", model.Requests[1].Messages[0].Content);
    }

    [Fact]
    public async Task FunctionStepThrowing_FailsThatStep()
    {
        var model = new ScriptedChatModel();
        var chain = new PromptChain(model)
            .AddFunction(new FunctionStep("parse", _ => throw new FormatException("格式不对")))
            .AddStep(new ChainStep("never", "不会执行"));

        var result = await chain.RunAsync(new Dictionary<string, string>(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("parse", result.FailedStep);
        Assert.Equal("格式不对", result.Error);
        Assert.Empty(result.Outputs);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task MissingTemplateVariable_FailsThatStepWithoutCallingTheModel()
    {
        var model = new ScriptedChatModel();
        var chain = new PromptChain(model).AddStep(new ChainStep("ask", "问题：{{question}}"));

        var result = await chain.RunAsync(new Dictionary<string, string>(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("ask", result.FailedStep);
        Assert.Contains("question", result.Error);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public void DuplicateStepName_Throws_AcrossBothKindsOfStep()
    {
        var chain = new PromptChain(new ScriptedChatModel()).AddStep(new ChainStep("a", "x"));

        var promptError = Assert.Throws<ArgumentException>(() => chain.AddStep(new ChainStep("a", "y")));
        Assert.Contains("步骤名重复：a", promptError.Message);
        Assert.Throws<ArgumentException>(() => chain.AddFunction(new FunctionStep("a", _ => "")));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var model = new ScriptedChatModel();
        Assert.Throws<ArgumentNullException>(() => new PromptChain(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PromptChain(model, maxAttemptsPerStep: 0));
        Assert.Throws<ArgumentNullException>(() => new PromptChain(model).AddStep(null!));
        Assert.Throws<ArgumentNullException>(() => new PromptChain(model).AddFunction(null!));
    }

    [Fact]
    public async Task Cancelled_Throws()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var chain = new PromptChain(new ScriptedChatModel(ScriptedChatModel.Text("x"))).AddStep(new ChainStep("a", "x"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chain.RunAsync(new Dictionary<string, string>(), cancellation.Token));
    }
}
