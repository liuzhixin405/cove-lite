using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Memory;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-46")]
[Trait("Card", "C-16")]
public class AC46_HooksTests
{
    private static ChatRequest Request(string system = "你是助手。") => new()
    {
        Messages = [ChatMessage.System(system), ChatMessage.User("你好")]
    };

    private sealed class MarkingHooks(string mark) : IAgentHooks
    {
        public List<string> Log { get; } = [];

        public Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken)
        {
            Log.Add("before_model:" + mark);
            return Task.FromResult(request with { Messages = [.. request.Messages, ChatMessage.User(mark)] });
        }

        public Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken)
        {
            Log.Add("after_model:" + mark);
            return Task.CompletedTask;
        }

        public Func<ToolResult?> Decide { get; set; } = () => null;

        public Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken)
        {
            Log.Add("before_tool:" + mark);
            return Task.FromResult(Decide());
        }

        public Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken)
        {
            Log.Add("after_tool:" + mark);
            return Task.FromResult(ToolResult.Ok(result.Output + mark));
        }
    }

    [Fact]
    public async Task Composite_ChainsTheRequests_InOrder()
    {
        var composite = new CompositeHooks([new MarkingHooks("A"), new MarkingHooks("B")]);

        var request = await composite.BeforeModelAsync(Request(), CancellationToken.None);

        Assert.Equal(new[] { "你是助手。", "你好", "A", "B" }, request.Messages.Select(message => message.Content).ToArray());
    }

    [Fact]
    public async Task Composite_AfterModel_CallsEveryHook()
    {
        var first = new MarkingHooks("A");
        var second = new MarkingHooks("B");

        await new CompositeHooks([first, second]).AfterModelAsync(new ChatResponse { Content = "x" }, CancellationToken.None);

        Assert.Equal(new[] { "after_model:A" }, first.Log.ToArray());
        Assert.Equal(new[] { "after_model:B" }, second.Log.ToArray());
    }

    [Fact]
    public async Task Composite_BeforeTool_TheFirstDecisionWins_AndLaterHooksAreNotAsked()
    {
        var first = new MarkingHooks("A") { Decide = () => ToolResult.Fail(ToolErrorKind.Blocked, "第一个拦截") };
        var second = new MarkingHooks("B") { Decide = () => ToolResult.Fail(ToolErrorKind.Blocked, "第二个拦截") };
        var context = TestToolContext.Create(new TempWorkspace());

        var result = await new CompositeHooks([first, second]).BeforeToolAsync(new ToolCall("1", "t", "{}"), context, CancellationToken.None);

        Assert.Equal("第一个拦截", result!.Error);
        Assert.Empty(second.Log);
    }

    [Fact]
    public async Task Composite_BeforeTool_WithoutADecision_ReturnsNull()
    {
        var context = TestToolContext.Create(new TempWorkspace());

        var result = await new CompositeHooks([new MarkingHooks("A")]).BeforeToolAsync(new ToolCall("1", "t", "{}"), context, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task Composite_AfterTool_ChainsTheResults()
    {
        var composite = new CompositeHooks([new MarkingHooks("A"), new MarkingHooks("B")]);

        var result = await composite.AfterToolAsync(new ToolCall("1", "t", "{}"), ToolResult.Ok("x"), CancellationToken.None);

        Assert.Equal("xAB", result.Output);
    }

    [Fact]
    public void Composite_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => new CompositeHooks(null!));
    }

    private static SessionState StateWith(params (string Key, string Value)[] values)
    {
        var user = values.Where(item => item.Key.StartsWith(SessionState.UserPrefix)).ToDictionary(item => item.Key[SessionState.UserPrefix.Length..], item => item.Value);
        var app = values.Where(item => item.Key.StartsWith(SessionState.AppPrefix)).ToDictionary(item => item.Key[SessionState.AppPrefix.Length..], item => item.Value);
        return new SessionState(new Dictionary<string, string>(), user, app);
    }

    [Fact]
    public async Task Personalization_AddsTheKnownUserFacts_ToTheSystemMessage()
    {
        var state = StateWith(("user:name", "小王"), ("user:preferences", "回答简短"), ("user:language", "中文"));
        var hook = new PersonalizationHook(() => state);

        var request = await hook.BeforeModelAsync(Request(), CancellationToken.None);

        Assert.Equal("你是助手。\n\n用户信息：\n- 姓名：小王\n- 偏好：回答简短\n- 语言：中文", request.Messages[0].Content);
        Assert.Equal("你好", request.Messages[1].Content);
    }

    [Fact]
    public async Task Personalization_LeavesOutValuesThatAreMissingOrBlank()
    {
        var hook = new PersonalizationHook(() => StateWith(("user:name", "小王"), ("user:language", "  ")));

        var request = await hook.BeforeModelAsync(Request(), CancellationToken.None);

        Assert.Equal("你是助手。\n\n用户信息：\n- 姓名：小王", request.Messages[0].Content);
    }

    [Fact]
    public async Task Personalization_WithoutFacts_OrState_OrSystemMessage_ChangesNothing()
    {
        var request = Request();

        var withoutFacts = await new PersonalizationHook(() => StateWith(("app:theme", "dark"))).BeforeModelAsync(request, CancellationToken.None);
        var withoutState = await new PersonalizationHook(() => null).BeforeModelAsync(request, CancellationToken.None);
        var noSystem = new ChatRequest { Messages = [ChatMessage.User("你好")] };
        var withoutSystem = await new PersonalizationHook(() => StateWith(("user:name", "小王"))).BeforeModelAsync(noSystem, CancellationToken.None);

        Assert.Same(request, withoutFacts);
        Assert.Same(request, withoutState);
        Assert.Same(noSystem, withoutSystem);
    }

    [Fact]
    public async Task Personalization_ReadsTheStateAtTheTimeOfEachCall()
    {
        SessionState? current = null;
        var hook = new PersonalizationHook(() => current);

        var before = await hook.BeforeModelAsync(Request(), CancellationToken.None);
        current = StateWith(("user:name", "小李"));
        var after = await hook.BeforeModelAsync(Request(), CancellationToken.None);

        Assert.DoesNotContain("小李", before.Messages[0].Content);
        Assert.Contains("小李", after.Messages[0].Content);
    }

    private static SafetyHooks CreateSafety(bool redact = true) =>
        new(new SafetyOptions { RedactToolOutputForModel = redact }, new SensitiveDataRedactor());

    private static ToolContext ContextWithUser(string? userId)
    {
        var context = TestToolContext.Create(new TempWorkspace());
        if (userId != null)
        {
            context.State.Set("user:id", userId);
        }

        return context;
    }

    [Fact]
    public async Task Safety_ACallThatNamesAnotherUser_IsBlocked()
    {
        var call = new ToolCall("1", "get_orders", "{\"user_id\":\"bob\"}");

        var result = await CreateSafety().BeforeToolAsync(call, ContextWithUser("alice"), CancellationToken.None);

        Assert.Equal(ToolErrorKind.Blocked, result!.ErrorKind);
        Assert.Equal("user_id 与当前会话用户不一致", result.Error);
    }

    [Theory]
    [InlineData("{\"user_id\":\"alice\"}", "alice")]
    [InlineData("{\"other\":1}", "alice")]
    [InlineData("{\"user_id\":\"bob\"}", null)]
    [InlineData("not json", "alice")]
    [InlineData("{\"user_id\":5}", "alice")]
    public async Task Safety_OtherCalls_PassThrough(string argumentsJson, string? sessionUser)
    {
        var result = await CreateSafety().BeforeToolAsync(new ToolCall("1", "t", argumentsJson), ContextWithUser(sessionUser), CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task Safety_AfterTool_RedactsTheOutputForTheModel_WhenTheOptionIsOn()
    {
        var hooks = CreateSafety(redact: true);
        var original = ToolResult.Ok("联系 13812345678 或看 key sk-abcdefghijklmnopqrstuvwxyz123456");

        var result = await hooks.AfterToolAsync(new ToolCall("1", "t", "{}"), original, CancellationToken.None);

        Assert.DoesNotContain("13812345678", result.Output);
        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwxyz123456", result.Output);
    }

    [Fact]
    public async Task Safety_AfterTool_WithTheOptionOff_ReturnsTheResultAsItIs()
    {
        var original = ToolResult.Ok("联系 13812345678");

        var result = await CreateSafety(redact: false).AfterToolAsync(new ToolCall("1", "t", "{}"), original, CancellationToken.None);

        Assert.Same(original, result);
    }

    [Fact]
    public async Task Safety_AfterTool_RedactsTheErrorTextToo()
    {
        var failed = ToolResult.Fail(ToolErrorKind.Failed, "出错：13812345678");

        var result = await CreateSafety().AfterToolAsync(new ToolCall("1", "t", "{}"), failed, CancellationToken.None);

        Assert.DoesNotContain("13812345678", result.Error);
        Assert.False(result.Success);
    }
}
