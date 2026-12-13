using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-37")]
[Trait("Card", "L-10")]
public class AC37_StructuredOutputRunnerTests
{
    private sealed record Person(string Name, int Age, Mood Mood = Mood.Calm);

    private enum Mood { Calm, Angry }

    private static IReadOnlyList<string> RequireName(Person person) =>
        string.IsNullOrEmpty(person.Name) ? ["缺少字段 name"] : [];

    private static readonly IReadOnlyList<ChatMessage> Question = [ChatMessage.User("给我一个人")];

    [Fact]
    public async Task Run_ValidFirstReply_ReturnsObjectAfterOneRequest()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"name":"小王","age":30}"""));

        var person = await new StructuredOutputRunner(model).RunAsync<Person>(Question, RequireName, CancellationToken.None);

        Assert.Equal(new Person("小王", 30), person);
        Assert.Single(model.Requests);
        Assert.True(model.Requests[0].JsonMode);
    }

    [Fact]
    public async Task Run_FencedReplyWithPascalCaseAndEnumString_IsParsed()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("好的：\n```json\n{\"Name\":\"A\",\"Age\":1,\"mood\":\"Angry\"}\n```"));

        var person = await new StructuredOutputRunner(model).RunAsync<Person>(Question, RequireName, CancellationToken.None);

        Assert.Equal(new Person("A", 1, Mood.Angry), person);
    }

    [Fact]
    public async Task Run_InvalidFirstReply_SendsErrorsBackAndReturnsSecondReply()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"age":30}"""),
            ScriptedChatModel.Text("""{"name":"小王","age":30}"""));

        var person = await new StructuredOutputRunner(model).RunAsync<Person>(Question, RequireName, CancellationToken.None);

        Assert.Equal("小王", person.Name);
        Assert.Equal(2, model.Requests.Count);
        var retry = model.Requests[1].Messages;
        Assert.Equal(3, retry.Count);
        Assert.Equal("给我一个人", retry[0].Content);
        Assert.Equal(ChatRole.Assistant, retry[1].Role);
        Assert.Equal("""{"age":30}""", retry[1].Content);
        Assert.Equal(ChatRole.User, retry[2].Role);
        Assert.Equal("上一次的回复不符合要求：缺少字段 name。请只输出修正后的 JSON。", retry[2].Content);
    }

    [Fact]
    public async Task Run_MultipleErrors_AreJoinedWithFullWidthSemicolon()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"name":"x","age":1}"""),
            ScriptedChatModel.Text("""{"name":"x","age":1}"""));
        var runner = new StructuredOutputRunner(model);

        await Assert.ThrowsAsync<StructuredOutputException>(() =>
            runner.RunAsync<Person>(Question, _ => ["错误一", "错误二"], CancellationToken.None));

        Assert.Contains("错误一；错误二", model.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task Run_AllAttemptsInvalid_ThrowsWithLastRawResponse()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"age":1}"""),
            ScriptedChatModel.Text("""{"age":2}"""));

        var exception = await Assert.ThrowsAsync<StructuredOutputException>(() =>
            new StructuredOutputRunner(model, maxAttempts: 2).RunAsync<Person>(Question, RequireName, CancellationToken.None));

        Assert.Equal("""{"age":2}""", exception.LastRawResponse);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task Run_ReplyWithoutJson_CountsAsFailedAttemptAndMentionsTheProblem()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("我不知道"),
            ScriptedChatModel.Text("""{"name":"A","age":1}"""));

        var person = await new StructuredOutputRunner(model).RunAsync<Person>(Question, RequireName, CancellationToken.None);

        Assert.Equal("A", person.Name);
        Assert.Contains("未找到", model.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public async Task Run_JsonOfWrongShape_CountsAsFailedAttempt()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("""{"name":"A","age":"not a number"}"""),
            ScriptedChatModel.Text("""{"name":"A","age":5}"""));

        var person = await new StructuredOutputRunner(model).RunAsync<Person>(Question, RequireName, CancellationToken.None);

        Assert.Equal(5, person.Age);
    }

    [Fact]
    public async Task Run_Cancelled_PropagatesCancellation()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("""{"name":"A","age":1}"""));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new StructuredOutputRunner(model).RunAsync<Person>(Question, RequireName, cancellation.Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void FewerThanOneAttempt_IsRejected(int maxAttempts)
    {
        var model = new ScriptedChatModel();

        Assert.Throws<ArgumentOutOfRangeException>(() => new StructuredOutputRunner(model, maxAttempts));
    }

    [Fact]
    public void ANullModel_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new StructuredOutputRunner(null!));
    }
}
