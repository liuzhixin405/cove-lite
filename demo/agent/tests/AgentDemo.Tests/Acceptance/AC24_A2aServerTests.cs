using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AgentDemo.Core.A2a;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Safety;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-24")]
[Trait("Card", "C-22")]
public class AC24_A2aServerTests : IAsyncDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly List<string> _logs = [];
    private readonly HttpClient _http = new();
    private A2aServer? _server;
    private A2aTaskStore? _store;
    private string _baseUrl = "";

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        if (_server != null)
        {
            await _server.DisposeAsync();
        }

        _workspace.Dispose();
    }

    private void StartServer(IAgent agent, string apiKey = "")
    {
        var store = new A2aTaskStore(TimeProvider.System);
        var audit = new AuditLog(Path.Combine(_workspace.Root, "audit.jsonl"), TimeProvider.System);
        var (server, baseUrl) = LocalA2aServers.StartAsync(address =>
        {
            var options = new A2aOptions { ListenPrefix = address + "/", ApiKey = apiKey };
            var card = AgentCardBuilder.Build(options, address, [], "1.0");
            return new A2aServer(options, card, agent, store, audit, _logs.Add);
        }).GetAwaiter().GetResult();
        _store = store;
        _baseUrl = baseUrl;
        _server = server;
    }

    private static FakeAgent Upper() => new("upper", (context, _) => new AgentOutcome(true, context.Input.ToUpperInvariant()));

    private async Task<(HttpStatusCode Status, JsonNode? Body)> PostAsync(string json, string? version = "1.0", string? apiKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/a2a") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (version != null)
        {
            request.Headers.Add("A2A-Version", version);
        }

        if (apiKey != null)
        {
            request.Headers.Add("X-API-Key", apiKey);
        }

        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 || !text.TrimStart().StartsWith('{') ? null : JsonNode.Parse(text));
    }

    private static string Send(string text, bool returnImmediately = false, string? taskId = null, string? contextId = null) =>
        "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"SendMessage\",\"params\":{\"message\":{\"messageId\":\"m1\",\"role\":\"ROLE_USER\",\"parts\":[{\"text\":\"" + text + "\"}]"
        + (taskId == null ? "" : ",\"taskId\":\"" + taskId + "\"") + (contextId == null ? "" : ",\"contextId\":\"" + contextId + "\"") + "}"
        + (returnImmediately ? ",\"configuration\":{\"returnImmediately\":true}" : "") + "}}";

    private static string Rpc(string method, string paramsJson) =>
        "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + method + "\",\"params\":" + paramsJson + "}";

    [Fact]
    public async Task TheAgentCard_IsServedWithCacheHeaders_AndAnETag()
    {
        StartServer(Upper());

        using var response = await _http.GetAsync(_baseUrl + "/.well-known/agent-card.json");
        var card = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("application/json", response.Content.Headers.ContentType!.ToString());
        Assert.Equal("max-age=300", response.Headers.CacheControl!.ToString());
        Assert.NotNull(response.Headers.ETag);
        Assert.Equal("AgentDemo", card["name"]!.GetValue<string>());
        Assert.Equal(_baseUrl + "/a2a", card["supportedInterfaces"]![0]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARequestWithTheETag_GetsNotModified()
    {
        StartServer(Upper());
        using var first = await _http.GetAsync(_baseUrl + "/.well-known/agent-card.json");

        using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + "/.well-known/agent-card.json");
        request.Headers.TryAddWithoutValidation("If-None-Match", first.Headers.ETag!.Tag);
        using var second = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
    }

    [Fact]
    public async Task SendMessage_RunsTheAgent_AndReturnsACompletedTaskWithTheArtifact()
    {
        StartServer(Upper());

        var (status, body) = await PostAsync(Send("hello"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(7, body!["id"]!.GetValue<int>());
        var task = body["result"]!["task"]!;
        Assert.Equal("TASK_STATE_COMPLETED", task["status"]!["state"]!.GetValue<string>());
        Assert.Equal("HELLO", task["artifacts"]![0]!["parts"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("hello", task["history"]![0]!["parts"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReturnImmediately_GivesTheWorkingTask_AndTheResultComesLater()
    {
        var release = new TaskCompletionSource();
        StartServer(new FakeAgent("slow", (context, _) => new AgentOutcome(true, "done")) { Delay = TimeSpan.FromMilliseconds(400) });

        var (_, body) = await PostAsync(Send("go", returnImmediately: true));
        var id = body!["result"]!["task"]!["id"]!.GetValue<string>();
        var state = body["result"]!["task"]!["status"]!["state"]!.GetValue<string>();
        release.SetResult();
        await WaitForStateAsync(id, "TASK_STATE_COMPLETED");

        Assert.Contains(state, new[] { "TASK_STATE_WORKING", "TASK_STATE_SUBMITTED" });
    }

    private async Task WaitForStateAsync(string taskId, string expected)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var (_, body) = await PostAsync(Rpc("GetTask", "{\"id\":\"" + taskId + "\"}"));
            if (body?["result"]?["status"]?["state"]?.GetValue<string>() == expected)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"任务 {taskId} 没有在 5 秒内进入 {expected}");
    }

    [Fact]
    public async Task AFailingAgent_GivesAFailedTask_WithTheReason()
    {
        StartServer(FakeAgent.Failing("bad", "模型不可用"));

        var (_, body) = await PostAsync(Send("x"));

        var task = body!["result"]!["task"]!;
        Assert.Equal("TASK_STATE_FAILED", task["status"]!["state"]!.GetValue<string>());
        Assert.Equal("模型不可用", task["status"]!["message"]!["parts"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnAgentThatThrows_GivesAFailedTask_WithoutLeakingTheException()
    {
        StartServer(new FakeAgent("boom", (_, _) => throw new InvalidOperationException("geheim: /etc/passwd")));

        var (_, body) = await PostAsync(Send("x"));

        var text = body!["result"]!["task"]!["status"]!["message"]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.DoesNotContain("passwd", text);
        Assert.Equal("TASK_STATE_FAILED", body["result"]!["task"]!["status"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetTask_ReturnsTheTask_AndAnUnknownIdIsTaskNotFound()
    {
        StartServer(Upper());
        var (_, sent) = await PostAsync(Send("hello"));
        var id = sent!["result"]!["task"]!["id"]!.GetValue<string>();

        var (_, found) = await PostAsync(Rpc("GetTask", "{\"id\":\"" + id + "\"}"));
        var (_, missing) = await PostAsync(Rpc("GetTask", "{\"id\":\"nope\"}"));

        Assert.Equal(id, found!["result"]!["id"]!.GetValue<string>());
        Assert.Equal(-32001, missing!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task ListTasks_PagesAndFilters()
    {
        StartServer(Upper());
        await PostAsync(Send("one", contextId: "ctx-a"));
        await PostAsync(Send("two", contextId: "ctx-a"));
        await PostAsync(Send("three", contextId: "ctx-b"));

        var (_, all) = await PostAsync(Rpc("ListTasks", "{\"pageSize\":2}"));
        var (_, filtered) = await PostAsync(Rpc("ListTasks", "{\"contextId\":\"ctx-b\"}"));
        var (_, tooBig) = await PostAsync(Rpc("ListTasks", "{\"pageSize\":1000}"));

        Assert.Equal(2, all!["result"]!["tasks"]!.AsArray().Count);
        Assert.Equal(3, all["result"]!["totalSize"]!.GetValue<int>());
        Assert.NotEqual("", all["result"]!["nextPageToken"]!.GetValue<string>());
        Assert.Equal(1, filtered!["result"]!["totalSize"]!.GetValue<int>());
        Assert.Equal(-32602, tooBig!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task CancelTask_StopsARunningTask()
    {
        StartServer(new FakeAgent("slow", (_, _) => new AgentOutcome(true, "never")) { Delay = TimeSpan.FromSeconds(30) });
        var (_, sent) = await PostAsync(Send("go", returnImmediately: true));
        var id = sent!["result"]!["task"]!["id"]!.GetValue<string>();

        var (_, cancelled) = await PostAsync(Rpc("CancelTask", "{\"id\":\"" + id + "\"}"));
        var (_, again) = await PostAsync(Rpc("CancelTask", "{\"id\":\"" + id + "\"}"));

        Assert.Equal("TASK_STATE_CANCELED", cancelled!["result"]!["status"]!["state"]!.GetValue<string>());
        Assert.Equal(-32002, again!["error"]!["code"]!.GetValue<int>());
        await WaitForStateAsync(id, "TASK_STATE_CANCELED");
    }

    [Fact]
    public async Task CancelUnknownTask_IsTaskNotFound()
    {
        StartServer(Upper());

        var (_, body) = await PostAsync(Rpc("CancelTask", "{\"id\":\"nope\"}"));

        Assert.Equal(-32001, body!["error"]!["code"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("SendStreamingMessage", -32004)]
    [InlineData("SubscribeToTask", -32004)]
    [InlineData("GetExtendedAgentCard", -32007)]
    [InlineData("DoSomethingElse", -32601)]
    public async Task OtherMethods_AreAnsweredWithTheirErrorCodes(string method, int code)
    {
        StartServer(Upper());

        var (status, body) = await PostAsync(Rpc(method, "{}"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(code, body!["error"]!["code"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0.3")]
    [InlineData("2.0")]
    public async Task AMissingOrOtherVersion_IsVersionNotSupported_ListingTheSupportedOne(string? version)
    {
        StartServer(Upper());

        var (_, body) = await PostAsync(Send("x"), version);

        Assert.Equal(-32009, body!["error"]!["code"]!.GetValue<int>());
        Assert.Equal("1.0", body["error"]!["data"]!["supported"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task WithAnApiKey_AWrongOrMissingKeyIsHttp401_AndTheRightOneWorks()
    {
        StartServer(Upper(), apiKey: "secret");

        var (missing, _) = await PostAsync(Send("x"));
        var (wrong, _) = await PostAsync(Send("x"), apiKey: "guess");
        var (right, body) = await PostAsync(Send("x"), apiKey: "secret");

        Assert.Equal(HttpStatusCode.Unauthorized, missing);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong);
        Assert.Equal(HttpStatusCode.OK, right);
        Assert.Equal("TASK_STATE_COMPLETED", body!["result"]!["task"]!["status"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheCard_IsPublicEvenWhenAKeyIsSet()
    {
        StartServer(Upper(), apiKey: "secret");

        using var response = await _http.GetAsync(_baseUrl + "/.well-known/agent-card.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("not json", -32700)]
    [InlineData("[1,2]", -32600)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1}", -32600)]
    public async Task BadRequests_GetStandardJsonRpcErrors(string body, int code)
    {
        StartServer(Upper());

        var (status, response) = await PostAsync(body);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(code, response!["error"]!["code"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"message\":{\"messageId\":\"m\",\"role\":\"ROLE_USER\",\"parts\":[]}}")]
    [InlineData("{\"message\":{\"messageId\":\"m\",\"role\":\"ROLE_USER\",\"parts\":[{\"text\":\"a\",\"url\":\"b\"}]}}")]
    [InlineData("{\"message\":\"not an object\"}")]
    public async Task InvalidSendMessageParams_AreInvalidParams(string paramsJson)
    {
        StartServer(Upper());

        var (_, body) = await PostAsync(Rpc("SendMessage", paramsJson));

        Assert.Equal(-32602, body!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task AMessageWithOnlyAFile_IsContentTypeNotSupported()
    {
        StartServer(Upper());

        var (_, body) = await PostAsync(Rpc("SendMessage", "{\"message\":{\"messageId\":\"m\",\"role\":\"ROLE_USER\",\"parts\":[{\"url\":\"http://x/a.png\"}]}}"));

        Assert.Equal(-32005, body!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task AMessageForAnEndedTask_IsUnsupportedOperation()
    {
        StartServer(Upper());
        var (_, first) = await PostAsync(Send("one"));
        var id = first!["result"]!["task"]!["id"]!.GetValue<string>();

        var (_, body) = await PostAsync(Send("two", taskId: id));

        Assert.Equal(-32004, body!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task AMessageForAnUnknownTask_IsTaskNotFound()
    {
        StartServer(Upper());

        var (_, body) = await PostAsync(Send("two", taskId: "nope"));

        Assert.Equal(-32001, body!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task TheSameContext_ReusesTheAgentState_ButAnotherContextDoesNot()
    {
        var seen = new List<string?>();
        StartServer(new FakeAgent("state", (context, _) =>
        {
            lock (seen)
            {
                seen.Add(context.State.Get("counter"));
                context.State.Set("counter", (seen.Count).ToString());
            }

            return new AgentOutcome(true, "ok");
        }));

        await PostAsync(Send("a", contextId: "ctx-1"));
        await PostAsync(Send("b", contextId: "ctx-1"));
        await PostAsync(Send("c", contextId: "ctx-2"));

        Assert.Equal(new string?[] { null, "1", null }, seen.ToArray());
    }

    [Fact]
    public async Task EveryRequest_IsWrittenToTheAuditLog_WithoutTheKey()
    {
        StartServer(Upper(), apiKey: "secret");

        await PostAsync(Send("hello"), apiKey: "secret");
        await PostAsync(Send("hello"), apiKey: "wrong");

        var lines = File.ReadAllLines(Path.Combine(_workspace.Root, "audit.jsonl"));
        Assert.Equal(2, lines.Length);
        Assert.Contains("SendMessage", lines[0]);
        Assert.Contains("unauthorized", lines[1]);
        Assert.DoesNotContain("secret", string.Join("", lines));
    }

    [Fact]
    public async Task ABodyOverOneMegabyte_IsRefused()
    {
        StartServer(Upper());

        var (status, _) = await PostAsync(Send(new string('a', 1_100_000)));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
    }

    [Fact]
    public async Task UnknownPaths_AreNotFound()
    {
        StartServer(Upper());

        using var response = await _http.GetAsync(_baseUrl + "/other");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task StopAsync_CancelsRunningTasks_AndEndsTheListener()
    {
        StartServer(new FakeAgent("slow", (_, _) => new AgentOutcome(true, "never")) { Delay = TimeSpan.FromSeconds(30) });
        await PostAsync(Send("go", returnImmediately: true));

        await _server!.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => _http.GetAsync(_baseUrl + "/.well-known/agent-card.json"));
    }

    [Fact]
    public void ABusyPrefix_ThrowsInvalidOperation_AndBadArgumentsThrow()
    {
        StartServer(Upper());
        var options = new A2aOptions { ListenPrefix = _baseUrl + "/" };
        var second = new A2aServer(options, new AgentCard(), Upper(), new A2aTaskStore(TimeProvider.System), null, _logs.Add);

        Assert.Throws<InvalidOperationException>(second.Start);
        Assert.Throws<ArgumentNullException>(() => new A2aServer(null!, new AgentCard(), Upper(), new A2aTaskStore(TimeProvider.System), null, _logs.Add));
    }

    [Fact]
    public async Task StopAsync_WhileASendMessageWaits_DoesNotThrow_AndTheRequestGetsServiceUnavailable()
    {
        StartServer(new FakeAgent("slow", (_, _) => new AgentOutcome(true, "never")) { Delay = TimeSpan.FromSeconds(30) });
        var waiting = PostAsync(Send("go"));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_store!.List(new ListTasksRequest()).TotalSize == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        await _server!.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var (status, _) = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
    }

    [Fact]
    public async Task ANegativeHistoryLength_IsInvalidParams_AndStartsNoTask()
    {
        StartServer(Upper());

        var (_, body) = await PostAsync("""{"jsonrpc":"2.0","id":1,"method":"SendMessage","params":{"message":{"messageId":"m1","role":"ROLE_USER","parts":[{"text":"hi"}]},"configuration":{"historyLength":-1}}}""");

        Assert.Equal(A2aErrorCodes.InvalidParams, body!["error"]!["code"]!.GetValue<int>());
        Assert.Equal(0, _store!.List(new ListTasksRequest()).TotalSize);
    }
}
