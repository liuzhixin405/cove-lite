using AgentDemo.Core.A2a;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Configuration;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>The A2A client, the remote agent and the A2A server together, over a real local HTTP connection.</summary>
[Trait("AC", "AC-25")]
[Trait("Card", "C-22")]
public class AC25_A2aEndToEndTests : IAsyncDisposable
{
    private readonly HttpClient _http = new();
    private readonly List<string> _logs = [];
    private A2aServer? _server;

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        if (_server != null)
        {
            await _server.DisposeAsync();
        }
    }

    private Uri StartServer(IAgent agent, string apiKey = "")
    {
        var (server, baseUrl) = LocalA2aServers.StartAsync(address =>
        {
            var options = new A2aOptions { ListenPrefix = address + "/", ApiKey = apiKey };
            var card = AgentCardBuilder.Build(options, address, [], "1.0");
            return new A2aServer(options, card, agent, new A2aTaskStore(TimeProvider.System), null, _logs.Add);
        }).GetAwaiter().GetResult();
        _server = server;
        return new Uri(baseUrl);
    }

    private A2aClient Client(string? apiKey = null) =>
        new(_http, apiKey, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(10), Task.Delay, TimeProvider.System);

    [Fact]
    public async Task ARemoteAgent_TalksToTheServer_ThroughTheDiscoveredCard()
    {
        var address = StartServer(new FakeAgent("upper", (context, _) => new AgentOutcome(true, context.Input.ToUpperInvariant())));
        var client = Client();
        var card = await client.GetAgentCardAsync(address, CancellationToken.None);
        var remote = new RemoteAgent(client, card);

        var outcome = await remote.RunAsync(AgentTestContext.Create("hello"), CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("HELLO", outcome.Output);
    }

    [Fact]
    public async Task TheConversation_ContinuesInTheSameContext()
    {
        var address = StartServer(new FakeAgent("counter", (context, _) =>
        {
            var count = int.Parse(context.State.Get("count") ?? "0") + 1;
            context.State.Set("count", count.ToString());
            return new AgentOutcome(true, $"call {count}");
        }));
        var client = Client();
        var remote = new RemoteAgent(client, await client.GetAgentCardAsync(address, CancellationToken.None));
        var state = new SharedState();

        var first = await remote.RunAsync(AgentTestContext.Create("a", state: state), CancellationToken.None);
        var second = await remote.RunAsync(AgentTestContext.Create("b", state: state), CancellationToken.None);

        Assert.Equal(("call 1", "call 2"), (first.Output, second.Output));
    }

    [Fact]
    public async Task AWrongKey_IsReportedAsAnA2aError()
    {
        var address = StartServer(FakeAgent.Returning("x", "ok"), apiKey: "secret");
        var card = await Client().GetAgentCardAsync(address, CancellationToken.None);

        var outcome = await new RemoteAgent(Client("wrong"), card).RunAsync(AgentTestContext.Create("hi"), CancellationToken.None);
        var good = await new RemoteAgent(Client("secret"), card).RunAsync(AgentTestContext.Create("hi"), CancellationToken.None);

        Assert.StartsWith("A2A 错误 -401：", outcome.Error);
        Assert.True(good.Success);
    }

    [Fact]
    public async Task AFailingRemoteAgent_IsAFailureForTheCaller()
    {
        var address = StartServer(FakeAgent.Failing("bad", "模型不可用"));
        var client = Client();
        var remote = new RemoteAgent(client, await client.GetAgentCardAsync(address, CancellationToken.None));

        var outcome = await remote.RunAsync(AgentTestContext.Create("x"), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("远程任务 Failed：模型不可用", outcome.Error);
    }

    [Fact]
    public async Task AnAsynchronousTask_IsPolledByTheClientUntilItIsDone()
    {
        var address = StartServer(new FakeAgent("slow", (_, _) => new AgentOutcome(true, "late")) { Delay = TimeSpan.FromMilliseconds(300) });
        var client = Client();
        var card = await client.GetAgentCardAsync(address, CancellationToken.None);

        var started = await client.SendMessageAsync(card, "go", null, returnImmediately: true, CancellationToken.None);
        var finished = await client.WaitForCompletionAsync(card, started.Id, CancellationToken.None);

        Assert.False(A2aTaskStates.IsTerminal(started.Status.State));
        Assert.Equal(A2aTaskState.Completed, finished.Status.State);
        Assert.Equal("late", finished.Artifacts![0].Parts[0].Text);
    }
}
