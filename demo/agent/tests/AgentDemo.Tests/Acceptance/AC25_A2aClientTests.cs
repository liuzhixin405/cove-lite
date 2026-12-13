using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.A2a;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-25")]
[Trait("Card", "L-71")]
public class AC25_A2aClientTests
{
    private const string TaskJson = """
        {"id":"t1","contextId":"c1","status":{"state":"TASK_STATE_COMPLETED"},
         "artifacts":[{"artifactId":"a1","parts":[{"text":"HELLO"}]}]}
        """;

    private const string SendResultJson = "{\"task\":" + TaskJson + "}";

    private readonly ManualTimeProvider _clock = new();
    private readonly RecordingDelay _delay;
    private readonly List<(string Method, string Url, string? Body, string? Version, string? ApiKey)> _requests = [];

    public AC25_A2aClientTests()
    {
        _delay = new RecordingDelay(_clock);
    }

    private static AgentCard Card(string binding = "JSONRPC", string url = "http://agent.test/a2a") => new()
    {
        Name = "AgentDemo",
        SupportedInterfaces = [new AgentInterface { Url = url, ProtocolBinding = binding, ProtocolVersion = "1.0" }]
    };

    private A2aClient CreateClient(Func<string, JsonNode?, HttpResponseMessage> server, string? apiKey = null, int pollTimeoutSeconds = 30)
    {
        var handler = new StubHttpMessageHandler((request, body, _) =>
        {
            _requests.Add((
                request.Method.Method,
                request.RequestUri!.ToString(),
                body,
                request.Headers.TryGetValues("A2A-Version", out var version) ? version.Single() : null,
                request.Headers.TryGetValues("X-API-Key", out var key) ? key.Single() : null));
            var method = body == null ? "" : JsonNode.Parse(body)!["method"]!.GetValue<string>();
            return Task.FromResult(server(method, body == null ? null : JsonNode.Parse(body)));
        });
        return new A2aClient(new HttpClient(handler), apiKey, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(pollTimeoutSeconds), _delay.Wait, _clock);
    }

    private static HttpResponseMessage Result(string resultJson, int id = 1) =>
        StubHttpMessageHandler.Json("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":" + resultJson + "}");

    private static HttpResponseMessage RpcError(int code, string message) =>
        StubHttpMessageHandler.Json("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":" + code + ",\"message\":\"" + message + "\"}}");

    private static string TaskInState(string state) => "{\"id\":\"t1\",\"contextId\":\"c1\",\"status\":{\"state\":\"" + state + "\"}}";

    [Fact]
    public async Task GetAgentCard_ReadsTheWellKnownAddress_WithTheVersionHeader()
    {
        var client = CreateClient((_, _) => StubHttpMessageHandler.Json("""
            {"name":"AgentDemo","description":"d","supportedInterfaces":[{"url":"http://agent.test/a2a","protocolBinding":"JSONRPC","protocolVersion":"1.0"}],"version":"1"}
            """));

        var card = await client.GetAgentCardAsync(new Uri("http://agent.test:8765/"), CancellationToken.None);

        Assert.Equal("AgentDemo", card.Name);
        var request = Assert.Single(_requests);
        Assert.Equal(("GET", "http://agent.test:8765/.well-known/agent-card.json", "1.0"), (request.Method, request.Url, request.Version));
    }

    [Fact]
    public async Task GetAgentCard_TheAddressWithoutAFinalSlash_GivesTheSameRequest()
    {
        var client = CreateClient((_, _) => StubHttpMessageHandler.Json("""{"name":"X","supportedInterfaces":[]}"""));

        await client.GetAgentCardAsync(new Uri("http://agent.test:8765"), CancellationToken.None);

        Assert.Equal("http://agent.test:8765/.well-known/agent-card.json", _requests[0].Url);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, -404)]
    [InlineData(HttpStatusCode.Unauthorized, -401)]
    [InlineData(HttpStatusCode.InternalServerError, -500)]
    public async Task GetAgentCard_AnHttpFailure_IsAnA2aException_WithTheNegativeStatus(HttpStatusCode status, int code)
    {
        var client = CreateClient((_, _) => StubHttpMessageHandler.Json("nope", status));

        var error = await Assert.ThrowsAsync<A2aException>(() => client.GetAgentCardAsync(new Uri("http://agent.test/"), CancellationToken.None));

        Assert.Equal(code, error.Code);
        Assert.Contains(((int)status).ToString(), error.Message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[1]")]
    public async Task GetAgentCard_ABodyThatIsNotACard_IsAnInvalidAgentResponse(string body)
    {
        var client = CreateClient((_, _) => StubHttpMessageHandler.Json(body));

        var error = await Assert.ThrowsAsync<A2aException>(() => client.GetAgentCardAsync(new Uri("http://agent.test/"), CancellationToken.None));

        Assert.Equal(-32006, error.Code);
    }

    [Fact]
    public async Task SendMessage_PostsAJsonRpcRequest_ToTheJsonRpcInterface_AndReturnsTheTask()
    {
        var client = CreateClient((_, _) => Result(SendResultJson), apiKey: "secret");

        var task = await client.SendMessageAsync(Card(), "hello", "ctx-1", returnImmediately: false, CancellationToken.None);

        Assert.Equal("t1", task.Id);
        Assert.Equal(A2aTaskState.Completed, task.Status.State);
        Assert.Equal("HELLO", task.Artifacts![0].Parts[0].Text);
        var request = Assert.Single(_requests);
        Assert.Equal(("POST", "http://agent.test/a2a", "1.0", "secret"), (request.Method, request.Url, request.Version, request.ApiKey));
        var body = JsonNode.Parse(request.Body!)!;
        Assert.Equal("2.0", body["jsonrpc"]!.GetValue<string>());
        Assert.Equal(1, body["id"]!.GetValue<int>());
        Assert.Equal("SendMessage", body["method"]!.GetValue<string>());
        var message = body["params"]!["message"]!;
        Assert.Equal("ROLE_USER", message["role"]!.GetValue<string>());
        Assert.Equal("ctx-1", message["contextId"]!.GetValue<string>());
        Assert.Equal("hello", message["parts"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(32, message["messageId"]!.GetValue<string>().Length);
        Assert.Null(body["params"]!["configuration"]);
    }

    [Fact]
    public async Task SendMessage_ReturnImmediately_IsSentInTheConfiguration()
    {
        var client = CreateClient((_, _) => Result("{\"task\":" + TaskInState("TASK_STATE_WORKING") + "}"));

        await client.SendMessageAsync(Card(), "hello", null, returnImmediately: true, CancellationToken.None);

        var body = JsonNode.Parse(_requests[0].Body!)!;
        Assert.True(body["params"]!["configuration"]!["returnImmediately"]!.GetValue<bool>());
        Assert.Null(body["params"]!["message"]!["contextId"]);
    }

    [Fact]
    public async Task WithoutAnApiKey_NoKeyHeaderIsSent()
    {
        var client = CreateClient((_, _) => Result(SendResultJson), apiKey: "");

        await client.SendMessageAsync(Card(), "x", null, false, CancellationToken.None);

        Assert.Null(_requests[0].ApiKey);
    }

    [Fact]
    public async Task TheRequestIds_CountUp()
    {
        var client = CreateClient((_, _) => Result(SendResultJson));

        await client.SendMessageAsync(Card(), "a", null, false, CancellationToken.None);
        await client.GetTaskAsync(Card(), "t1", null, CancellationToken.None);

        Assert.Equal(new[] { 1, 2 }, _requests.Select(request => JsonNode.Parse(request.Body!)!["id"]!.GetValue<int>()).ToArray());
    }

    [Fact]
    public async Task SendMessage_AMessageResult_IsWrappedIntoACompletedTask()
    {
        var client = CreateClient((_, _) => Result("""{"message":{"messageId":"m9","contextId":"c9","taskId":"t9","role":"ROLE_AGENT","parts":[{"text":"HI"}]}}"""));

        var task = await client.SendMessageAsync(Card(), "hello", "ignored", false, CancellationToken.None);

        Assert.Equal(("t9", "c9"), (task.Id, task.ContextId));
        Assert.Equal(A2aTaskState.Completed, task.Status.State);
        Assert.Equal("HI", task.Status.Message!.Parts[0].Text);
        var artifact = Assert.Single(task.Artifacts!);
        Assert.Equal("message", artifact.ArtifactId);
        Assert.Equal("HI", artifact.Parts[0].Text);
    }

    [Fact]
    public async Task SendMessage_AMessageResultWithoutIds_UsesTheCallersContext()
    {
        var client = CreateClient((_, _) => Result("""{"message":{"messageId":"m9","role":"ROLE_AGENT","parts":[{"text":"HI"}]}}"""));

        var task = await client.SendMessageAsync(Card(), "hello", "mine", false, CancellationToken.None);

        Assert.Equal(("", "mine"), (task.Id, task.ContextId));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"task":{"id":"t","contextId":"c","status":{"state":"TASK_STATE_WORKING"}},"message":{"messageId":"m","parts":[]}}""")]
    public async Task SendMessage_AResultWithoutExactlyOneOfTaskAndMessage_IsInvalid(string resultJson)
    {
        var client = CreateClient((_, _) => Result(resultJson));

        var error = await Assert.ThrowsAsync<A2aException>(() => client.SendMessageAsync(Card(), "x", null, false, CancellationToken.None));

        Assert.Equal(-32006, error.Code);
    }

    [Fact]
    public async Task AJsonRpcError_IsAnA2aException_WithItsCodeAndMessage()
    {
        var client = CreateClient((_, _) => RpcError(-32009, "Version not supported"));

        var error = await Assert.ThrowsAsync<A2aException>(() => client.SendMessageAsync(Card(), "x", null, false, CancellationToken.None));

        Assert.Equal((-32009, "Version not supported"), (error.Code, error.Message));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, -401)]
    [InlineData(HttpStatusCode.ServiceUnavailable, -503)]
    public async Task AnHttpFailureOnARequest_HasTheNegativeStatusAsCode(HttpStatusCode status, int code)
    {
        var client = CreateClient((_, _) => StubHttpMessageHandler.Json("denied", status));

        var error = await Assert.ThrowsAsync<A2aException>(() => client.GetTaskAsync(Card(), "t1", null, CancellationToken.None));

        Assert.Equal(code, error.Code);
        Assert.Contains(((int)status).ToString(), error.Message);
    }

    [Fact]
    public async Task ACardWithoutAJsonRpcInterface_IsUnsupported_AndNothingIsSent()
    {
        var client = CreateClient((_, _) => Result(TaskJson));

        var error = await Assert.ThrowsAsync<A2aException>(() => client.SendMessageAsync(Card(binding: "GRPC"), "x", null, false, CancellationToken.None));

        Assert.Equal(-32004, error.Code);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task TheFirstJsonRpcInterface_IsUsed()
    {
        var card = new AgentCard
        {
            SupportedInterfaces =
            [
                new AgentInterface { Url = "http://grpc.test", ProtocolBinding = "GRPC" },
                new AgentInterface { Url = "http://first.test/a2a", ProtocolBinding = "jsonrpc" },
                new AgentInterface { Url = "http://second.test/a2a", ProtocolBinding = "JSONRPC" }
            ]
        };
        var client = CreateClient((_, _) => Result(TaskJson));

        await client.GetTaskAsync(card, "t1", null, CancellationToken.None);

        Assert.Equal("http://first.test/a2a", _requests[0].Url);
    }

    [Fact]
    public async Task GetTask_SendsTheIdAndTheHistoryLength()
    {
        var client = CreateClient((_, _) => Result(TaskJson));

        var task = await client.GetTaskAsync(Card(), "t1", 3, CancellationToken.None);

        Assert.Equal("t1", task.Id);
        var body = JsonNode.Parse(_requests[0].Body!)!;
        Assert.Equal("GetTask", body["method"]!.GetValue<string>());
        Assert.Equal("t1", body["params"]!["id"]!.GetValue<string>());
        Assert.Equal(3, body["params"]!["historyLength"]!.GetValue<int>());
    }

    [Fact]
    public async Task GetTask_WithoutAHistoryLength_LeavesItOut()
    {
        var client = CreateClient((_, _) => Result(TaskJson));

        await client.GetTaskAsync(Card(), "t1", null, CancellationToken.None);

        Assert.Null(JsonNode.Parse(_requests[0].Body!)!["params"]!["historyLength"]);
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1}""")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"result":{"id":5}}""")]
    public async Task ABodyThatIsNoJsonRpcResponse_IsAnInvalidAgentResponse(string body)
    {
        var client = CreateClient((_, _) => StubHttpMessageHandler.Json(body));

        var error = await Assert.ThrowsAsync<A2aException>(() => client.GetTaskAsync(Card(), "t1", null, CancellationToken.None));

        Assert.Equal(-32006, error.Code);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new A2aClient(null!, null, TimeSpan.Zero, TimeSpan.Zero, _delay.Wait, _clock));
        Assert.Throws<ArgumentNullException>(() => new A2aClient(new HttpClient(), null, TimeSpan.Zero, TimeSpan.Zero, null!, _clock));
        Assert.Throws<ArgumentNullException>(() => new A2aClient(new HttpClient(), null, TimeSpan.Zero, TimeSpan.Zero, _delay.Wait, null!));
    }

    [Fact]
    public async Task ACardFromOneHost_CannotSendTheRequestsAndTheKeyToAnother()
    {
        var client = CreateClient((method, _) => method == ""
            ? StubHttpMessageHandler.Json("""{"name":"AgentDemo","supportedInterfaces":[{"url":"http://other.test/a2a","protocolBinding":"JSONRPC","protocolVersion":"1.0"}]}""")
            : Result(SendResultJson), apiKey: "secret");
        var card = await client.GetAgentCardAsync(new Uri("http://agent.test/"), CancellationToken.None);

        var error = await Assert.ThrowsAsync<A2aException>(() => client.SendMessageAsync(card, "hello", null, false, CancellationToken.None));

        Assert.Equal(A2aErrorCodes.InvalidAgentResponse, error.Code);
        Assert.Single(_requests);
        Assert.Equal("GET", _requests[0].Method);
    }

    [Fact]
    public async Task ACardWhoseEndpointHasItsOrigin_IsUsed_WithTheKey()
    {
        var client = CreateClient((method, _) => method == ""
            ? StubHttpMessageHandler.Json("""{"name":"AgentDemo","supportedInterfaces":[{"url":"http://agent.test/a2a","protocolBinding":"JSONRPC","protocolVersion":"1.0"}]}""")
            : Result(SendResultJson), apiKey: "secret");
        var card = await client.GetAgentCardAsync(new Uri("http://agent.test/"), CancellationToken.None);

        await client.SendMessageAsync(card, "hello", null, false, CancellationToken.None);

        Assert.Equal(("POST", "secret"), (_requests[1].Method, _requests[1].ApiKey));
    }
}

[Trait("AC", "AC-25")]
[Trait("Card", "L-71b")]
public class AC25_A2aClientPollingTests
{
    private readonly ManualTimeProvider _clock = new();
    private readonly RecordingDelay _delay;
    private readonly List<string> _methods = [];

    public AC25_A2aClientPollingTests()
    {
        _delay = new RecordingDelay(_clock);
    }

    private static AgentCard Card() => new()
    {
        SupportedInterfaces = [new AgentInterface { Url = "http://agent.test/a2a", ProtocolBinding = "JSONRPC" }]
    };

    private static string TaskIn(string state) =>
        "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"id\":\"t1\",\"contextId\":\"c1\",\"status\":{\"state\":\"" + state + "\"}}}";

    private A2aClient CreateClient(Func<string, int, HttpResponseMessage> server, int pollTimeoutSeconds = 10)
    {
        var getTaskCalls = 0;
        var handler = new StubHttpMessageHandler((_, body, _) =>
        {
            var method = JsonNode.Parse(body!)!["method"]!.GetValue<string>();
            _methods.Add(method);
            if (method == "GetTask")
            {
                getTaskCalls++;
            }

            return Task.FromResult(server(method, getTaskCalls));
        });
        return new A2aClient(new HttpClient(handler), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(pollTimeoutSeconds), _delay.Wait, _clock);
    }

    [Fact]
    public async Task Polling_StopsAtTheFirstTerminalState_WaitingTheIntervalBetweenAsks()
    {
        var client = CreateClient((_, call) => StubHttpMessageHandler.Json(TaskIn(call < 3 ? "TASK_STATE_WORKING" : "TASK_STATE_COMPLETED")));

        var task = await client.WaitForCompletionAsync(Card(), "t1", CancellationToken.None);

        Assert.Equal(A2aTaskState.Completed, task.Status.State);
        Assert.Equal(3, _methods.Count(method => method == "GetTask"));
        Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2) }, _delay.Delays.ToArray());
    }

    [Theory]
    [InlineData("TASK_STATE_FAILED")]
    [InlineData("TASK_STATE_CANCELED")]
    [InlineData("TASK_STATE_REJECTED")]
    public async Task EveryTerminalState_EndsThePolling_WithoutWaiting(string state)
    {
        var client = CreateClient((_, _) => StubHttpMessageHandler.Json(TaskIn(state)));

        await client.WaitForCompletionAsync(Card(), "t1", CancellationToken.None);

        Assert.Empty(_delay.Delays);
        Assert.Single(_methods);
    }

    [Theory]
    [InlineData("TASK_STATE_INPUT_REQUIRED")]
    [InlineData("TASK_STATE_AUTH_REQUIRED")]
    public async Task AnInterruptedTask_IsReturnedForTheCallerToHandle(string state)
    {
        var client = CreateClient((_, _) => StubHttpMessageHandler.Json(TaskIn(state)));

        var task = await client.WaitForCompletionAsync(Card(), "t1", CancellationToken.None);

        Assert.True(A2aTaskStates.IsInterrupted(task.Status.State));
        Assert.Single(_methods);
    }

    [Fact]
    public async Task WhenTheTimeIsUp_TheTaskIsCancelledOnce_AndTimeoutIsThrown()
    {
        var client = CreateClient((method, _) => StubHttpMessageHandler.Json(
            method == "CancelTask" ? TaskIn("TASK_STATE_CANCELED") : TaskIn("TASK_STATE_WORKING")), pollTimeoutSeconds: 5);

        await Assert.ThrowsAsync<TimeoutException>(() => client.WaitForCompletionAsync(Card(), "t1", CancellationToken.None));

        Assert.Equal(1, _methods.Count(method => method == "CancelTask"));
        Assert.Equal("CancelTask", _methods[^1]);
        Assert.Equal(3, _delay.Delays.Count);
    }

    [Fact]
    public async Task AFailingCancel_DoesNotHideTheTimeout()
    {
        var client = CreateClient((method, _) => method == "CancelTask"
            ? StubHttpMessageHandler.Json("""{"jsonrpc":"2.0","id":1,"error":{"code":-32002,"message":"not cancelable"}}""")
            : StubHttpMessageHandler.Json(TaskIn("TASK_STATE_WORKING")), pollTimeoutSeconds: 1);

        await Assert.ThrowsAsync<TimeoutException>(() => client.WaitForCompletionAsync(Card(), "t1", CancellationToken.None));
    }

    [Fact]
    public async Task ACancelledToken_StopsThePolling()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();
        var client = CreateClient((_, _) => StubHttpMessageHandler.Json(TaskIn("TASK_STATE_WORKING")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.WaitForCompletionAsync(Card(), "t1", source.Token));
    }

    [Fact]
    public async Task CancelTask_SendsTheIdAndReturnsTheTask()
    {
        var client = CreateClient((_, _) => StubHttpMessageHandler.Json(TaskIn("TASK_STATE_CANCELED")));

        var task = await client.CancelTaskAsync(Card(), "t1", CancellationToken.None);

        Assert.Equal(A2aTaskState.Canceled, task.Status.State);
        Assert.Equal(new[] { "CancelTask" }, _methods.ToArray());
    }

}
