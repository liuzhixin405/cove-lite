using AgentDemo.Cli;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Tools;

namespace AgentDemo.Tests.Acceptance;

/// <summary>The small parts of the command line: argument reading, console questions and the replay model.</summary>
[Trait("AC", "AC-38")]
[Trait("Card", "C-07")]
public class AC38_CliPartsTests
{
    private static CliArguments Parse(params string[] args)
    {
        Assert.True(CliArguments.TryParse(args, out var arguments, out var error), error);
        return arguments!;
    }

    private static string ParseError(params string[] args)
    {
        Assert.False(CliArguments.TryParse(args, out var arguments, out var error));
        Assert.Null(arguments);
        return error;
    }

    [Fact]
    public void NoArguments_IsChat()
    {
        var arguments = Parse();

        Assert.Equal("chat", arguments.Command);
        Assert.Null(arguments.Task);
        Assert.False(arguments.AutoApprove);
    }

    [Fact]
    public void Run_ReadsTaskAndEveryOption_InAnyOrder()
    {
        var arguments = Parse("run", "--auto-approve", "做点事", "--workspace", "w", "--protocol", "json", "--plan", "--route", "--model-script", "s.json");

        Assert.Equal(new CliArguments("run", "做点事", "w", "json", true, true, true, "s.json") { AskFeedback = true }, arguments);
    }

    [Theory]
    [InlineData(new[] { "fly" }, "未知命令：fly")]
    [InlineData(new[] { "run" }, "run 命令需要任务文字")]
    [InlineData(new[] { "plan", " " }, "plan 命令需要任务文字")]
    [InlineData(new[] { "chat", "你好" }, "chat 命令不带任务文字；进入会话后再输入")]
    [InlineData(new[] { "run", "a", "b" }, "多余的参数：b（任务文字含空格时请加引号）")]
    [InlineData(new[] { "run", "a", "--speed" }, "未知选项：--speed")]
    [InlineData(new[] { "run", "a", "--workspace" }, "--workspace 后面需要一个值")]
    [InlineData(new[] { "run", "a", "--protocol", "xml" }, "--protocol 只能是 native 或 json，收到：xml")]
    public void WrongArguments_GiveAClearError(string[] args, string expectedError)
    {
        Assert.Equal(expectedError, ParseError(args));
    }

    [Theory]
    [InlineData("y", ApprovalAnswer.Allow)]
    [InlineData(" Y \n", ApprovalAnswer.Allow)]
    [InlineData("a", ApprovalAnswer.AllowAlways)]
    [InlineData("n", ApprovalAnswer.Deny)]
    [InlineData("也许", ApprovalAnswer.Deny)]
    [InlineData("", ApprovalAnswer.Deny)]
    public async Task Approval_AsksAndReadsOneLine(string typed, ApprovalAnswer expected)
    {
        var output = new StringWriter();
        var user = new ConsoleUserInteraction(new StringReader(typed + "\n"), output);

        var answer = await user.RequestApprovalAsync(
            new ApprovalRequest("write_file", ToolRisk.Write, "写入 out.txt", "{}"),
            CancellationToken.None);

        Assert.Equal(expected, answer);
        Assert.Contains("需要批准：write_file（风险：Write）", output.ToString());
        Assert.Contains("写入 out.txt", output.ToString());
    }

    [Fact]
    public async Task Approval_AtTheEndOfTheInput_RefusesInsteadOfAllowing()
    {
        var user = new ConsoleUserInteraction(new StringReader(""), new StringWriter());

        var answer = await user.RequestApprovalAsync(new ApprovalRequest("t", ToolRisk.Execute, "s", "{}"), CancellationToken.None);

        Assert.Equal(ApprovalAnswer.Deny, answer);
    }

    [Fact]
    public async Task AskAndNotify_ShowTheTextAndReturnTheTypedLine()
    {
        var output = new StringWriter();
        var user = new ConsoleUserInteraction(new StringReader("小王\n"), output);

        var answer = await user.AskAsync("你叫什么？", CancellationToken.None);
        user.Notify("你好");
        var noMoreInput = await user.AskAsync("还有吗？", CancellationToken.None);

        Assert.Equal("小王", answer);
        Assert.Equal("", noMoreInput);
        Assert.Contains("你叫什么？", output.ToString());
        Assert.Contains("你好", output.ToString());
    }

    [Fact]
    public async Task Replay_PlaysRepliesInOrder_TextToolCallsAndFailures()
    {
        var model = ReplayChatModel.FromJson("""
            [
              {"content":"第一句"},
              {"tool_calls":[
                {"id":"c1","name":"read_file","arguments":{"path":"a.txt"}},
                {"name":"note","arguments":"{\"content\":\"x\"}"},
                {"name":"list_dir"}]},
              {"error":503}
            ]
            """);
        var request = new ChatRequest { Messages = [ChatMessage.User("问")] };

        var first = await model.CompleteAsync(request, CancellationToken.None);
        var second = await model.CompleteAsync(request, CancellationToken.None);
        var failure = await Assert.ThrowsAsync<ModelCallException>(() => model.CompleteAsync(request, CancellationToken.None));

        Assert.Equal("第一句", first.Content);
        Assert.Equal("stop", first.FinishReason);
        Assert.Empty(first.ToolCalls);
        Assert.Equal("tool_calls", second.FinishReason);
        Assert.Equal(
            new[]
            {
                new ToolCall("c1", "read_file", """{"path":"a.txt"}"""),
                new ToolCall("call_2", "note", """{"content":"x"}"""),
                new ToolCall("call_3", "list_dir", "{}")
            },
            second.ToolCalls.ToArray());
        Assert.Equal(503, failure.StatusCode);
        Assert.False(model.IsExhausted);
    }

    [Fact]
    public void ChatHistory_KeepsTheMessagesOfARun_WithoutTheSystemPrompt()
    {
        var result = new AgentDemo.Core.Runtime.RunResult
        {
            Status = AgentDemo.Core.Runtime.RunStatus.Completed,
            FinalAnswer = "好",
            Messages = [ChatMessage.System("规则"), ChatMessage.User("问"), ChatMessage.Assistant("好")]
        };

        var history = ChatHistory.After("问", result);

        Assert.Equal(new[] { ChatRole.User, ChatRole.Assistant }, history.Select(message => message.Role).ToArray());
    }

    [Fact]
    public void ChatHistory_ARunWithoutMessages_StillKeepsTheTaskAndTheAnswer()
    {
        var result = new AgentDemo.Core.Runtime.RunResult
        {
            Status = AgentDemo.Core.Runtime.RunStatus.Escalated,
            FinalAnswer = "请补充细节"
        };

        var history = ChatHistory.After("弄一下", result);

        Assert.Equal(
            new[] { (ChatRole.User, "弄一下"), (ChatRole.Assistant, "请补充细节") },
            history.Select(message => (message.Role, message.Content)).ToArray());
    }

    [Fact]
    public async Task Replay_WhenTheScriptRunsOut_ThrowsAndRemembersIt()
    {
        var model = ReplayChatModel.FromJson("""[{"content":"唯一"}]""");
        var request = new ChatRequest { Messages = [ChatMessage.User("问")] };
        await model.CompleteAsync(request, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<ReplayScriptExhaustedException>(() => model.CompleteAsync(request, CancellationToken.None));

        Assert.Equal("回放脚本已用完", exception.Message);
        Assert.True(model.IsExhausted);
    }

    [Theory]
    [InlineData("不是 JSON", "不是合法的 JSON")]
    [InlineData("""{"content":"x"}""", "必须是 JSON 数组")]
    [InlineData("""["x"]""", "第 1 项不是对象")]
    [InlineData("""[{"content":"x"},{"error":"503"}]""", "第 2 项的 error 必须是数字")]
    [InlineData("""[{"error":null}]""", "第 1 项的 error 必须是数字")]
    public void Replay_MalformedScript_ThrowsFormatException(string json, string expectedMessage)
    {
        var exception = Assert.Throws<FormatException>(() => ReplayChatModel.FromJson(json));

        Assert.Contains(expectedMessage, exception.Message);
    }

    [Fact]
    public async Task Replay_ToolCallWithoutName_ThrowsFormatExceptionWhenPlayed()
    {
        var model = ReplayChatModel.FromJson("""[{"tool_calls":[{"id":"c1"}]}]""");

        var exception = await Assert.ThrowsAsync<FormatException>(
            () => model.CompleteAsync(new ChatRequest { Messages = [ChatMessage.User("问")] }, CancellationToken.None));

        Assert.Contains("缺少 name", exception.Message);
    }

    [Fact]
    public void DefaultTools_HaveTheNamesTheDefaultRoutesUse()
    {
        var names = DefaultTools.CreateRegistry().All.Select(tool => tool.Name).ToHashSet();

        var routeTools = new AgentDemo.Core.Configuration.AgentDemoOptions().Routing.ResolveTargets()["read"].Tools!;

        Assert.All(routeTools, toolName => Assert.Contains(toolName, names));
    }
}
