using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Resilience;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-20")]
[Trait("Card", "L-49")]
public class AC20_FallbackChatModelTests
{
    private readonly RecordingTraceSink _trace = new();

    private sealed class NamedModel : IChatModel
    {
        private readonly Queue<Func<ChatResponse>> _script;

        public NamedModel(string name, params Func<ChatResponse>[] script)
        {
            Name = name;
            _script = new Queue<Func<ChatResponse>>(script);
        }

        public string Name { get; }

        public int Calls { get; private set; }

        public Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_script.Dequeue()());
        }
    }

    private static Func<ChatResponse> Ok(string text) => () => new ChatResponse { Content = text };

    private static Func<ChatResponse> Fail(int status) => () => throw new ModelCallException($"HTTP {status}", status);

    private static RetryPolicy Retries(int attempts) =>
        new(attempts, TimeSpan.FromMilliseconds(1), 0, (_, _) => Task.CompletedTask, new Random(1));

    private FallbackChatModel Create(int attempts, params NamedModel[] models) =>
        new(models, _ => Retries(attempts), _trace, "run-1");

    private static ChatRequest Request() => new() { Messages = [ChatMessage.User("hi")] };

    [Fact]
    public async Task TheFirstModelAnswers_NothingElseIsCalled()
    {
        var first = new NamedModel("a", Ok("来自甲"));
        var second = new NamedModel("b", Ok("来自乙"));

        var response = await Create(3, first, second).CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal("来自甲", response.Content);
        Assert.Equal(0, second.Calls);
        Assert.Empty(_trace.OfKind(TraceKinds.Retry));
    }

    [Fact]
    public async Task WhenTheFirstModelKeepsFailingTransiently_TheNextOneIsUsed_AndTheSwitchIsInTheTrace()
    {
        var first = new NamedModel("a", Fail(503), Fail(503));
        var second = new NamedModel("b", Ok("来自乙"));

        var response = await Create(2, first, second).CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal("来自乙", response.Content);
        Assert.Equal(2, first.Calls);
        var switchEvent = Assert.Single(_trace.OfKind(TraceKinds.Retry));
        Assert.Equal("model_fallback", switchEvent.Data["event"]!.GetValue<string>());
        Assert.Equal("a", switchEvent.Data["from"]!.GetValue<string>());
        Assert.Equal("b", switchEvent.Data["to"]!.GetValue<string>());
        Assert.Contains("503", switchEvent.Data["reason"]!.GetValue<string>());
        Assert.Equal("run-1", switchEvent.RunId);
    }

    [Fact]
    public async Task APermanentError_IsThrownAtOnce_WithoutTryingTheNextModel()
    {
        var first = new NamedModel("a", Fail(400));
        var second = new NamedModel("b", Ok("来自乙"));

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => Create(3, first, second).CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal(400, exception.StatusCode);
        Assert.Equal(0, second.Calls);
        Assert.Empty(_trace.OfKind(TraceKinds.Retry));
    }

    [Fact]
    public async Task WhenEveryModelFails_TheLastExceptionIsThrown_AndEverySwitchIsTraced()
    {
        var first = new NamedModel("a", Fail(503));
        var second = new NamedModel("b", Fail(429));
        var third = new NamedModel("c", Fail(502));

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => Create(1, first, second, third).CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal(502, exception.StatusCode);
        Assert.Equal(2, _trace.OfKind(TraceKinds.Retry).Count());
    }

    [Fact]
    public async Task EveryModelUsesItsOwnRetryPolicy()
    {
        var first = new NamedModel("a", Fail(503), Fail(503), Fail(503));
        var second = new NamedModel("b", Fail(503), Ok("乙的第二次"));
        var model = new FallbackChatModel(
            [first, second],
            chat => chat.Name == "a" ? Retries(3) : Retries(2),
            _trace,
            "run-1");

        var response = await model.CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal(3, first.Calls);
        Assert.Equal(2, second.Calls);
        Assert.Equal("乙的第二次", response.Content);
    }

    [Fact]
    public async Task CancellationIsNotTreatedAsAFailureOfTheModel()
    {
        using var source = new CancellationTokenSource();
        var first = new NamedModel("a", () => throw new OperationCanceledException(source.Token));
        var second = new NamedModel("b", Ok("乙"));
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(3, first, second).CompleteAsync(Request(), source.Token));

        Assert.Equal(0, second.Calls);
    }

    [Fact]
    public void TheNameIsTheNameOfTheFirstModel()
    {
        Assert.Equal("a", Create(1, new NamedModel("a"), new NamedModel("b")).Name);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Assert.Throws<ArgumentException>(() => new FallbackChatModel([], _ => Retries(1), _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new FallbackChatModel(null!, _ => Retries(1), _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new FallbackChatModel([new NamedModel("a")], null!, _trace, "r"));
        Assert.Throws<ArgumentNullException>(() => new FallbackChatModel([new NamedModel("a")], _ => Retries(1), null!, "r"));
    }
}
