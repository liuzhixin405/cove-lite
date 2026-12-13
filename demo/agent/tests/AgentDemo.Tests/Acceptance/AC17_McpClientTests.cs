using System.Text.Json.Nodes;
using AgentDemo.Core.Mcp;
using AgentDemo.Core.Protocols;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-17")]
[Trait("Card", "C-20")]
public class AC17_McpClientTests : IAsyncDisposable
{
    private readonly List<string> _warnings = [];
    private readonly List<IAsyncDisposable> _toDispose = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var item in _toDispose)
        {
            await item.DisposeAsync();
        }
    }

    private static JsonNode Json(string text) => JsonNode.Parse(text)!;

    private static JsonNode ModernDiscover() => Json("""
        {"resultType":"complete","supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"instructions":"Use add.","ttlMs":60000,"cacheScope":"public",
         "_meta":{"io.modelcontextprotocol/serverInfo":{"name":"calc","version":"2.1"}}}
        """);

    private static JsonNode LegacyInitialize() => Json("""
        {"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"oldcalc","version":"1.0"}}
        """);

    private (McpClient Client, FakeMcpServer Server) Create(
        Func<string, JsonNode?, Task<JsonNode?>> handler,
        TimeSpan? timeout = null)
    {
        var server = new FakeMcpServer(handler);
        var connection = new JsonRpcConnection(server.ClientInput, server.ClientOutput, null, null, _warnings.Add);
        connection.Start();
        var client = new McpClient(connection, "agentdemo", "1.0", timeout ?? TimeSpan.FromSeconds(5));
        _toDispose.Add(client);
        _toDispose.Add(server);
        return (client, server);
    }

    private static Task<JsonNode?> Reply(JsonNode? node) => Task.FromResult(node);

    private static JsonRpcException Error(int code, string message = "error", string? dataJson = null) =>
        new(code, message, dataJson == null ? null : Json(dataJson));

    [Fact]
    public async Task ModernServer_DiscoverComesFirst_WithTheVersionAndClientInfoInMeta()
    {
        var (client, server) = Create((method, _) => Reply(method == "server/discover" ? ModernDiscover() : Json("""{"tools":[]}""")));

        await client.ConnectAsync(CancellationToken.None);
        await client.ListToolsAsync(CancellationToken.None);

        Assert.True(client.IsModern);
        Assert.Equal("2026-07-28", client.NegotiatedVersion);
        Assert.Equal(("calc", "2.1"), client.ServerInfo);
        Assert.Equal("Use add.", client.Instructions);
        Assert.Equal("server/discover", server.Requests[0].Method);
        var meta = server.ParamsOf("server/discover")!["_meta"]!;
        Assert.Equal("2026-07-28", meta["io.modelcontextprotocol/protocolVersion"]!.GetValue<string>());
        Assert.NotNull(meta["io.modelcontextprotocol/clientCapabilities"]);
        Assert.Equal("agentdemo", meta["io.modelcontextprotocol/clientInfo"]!["name"]!.GetValue<string>());
        Assert.Equal("2026-07-28", server.ParamsOf("tools/list")!["_meta"]!["io.modelcontextprotocol/protocolVersion"]!.GetValue<string>());
        Assert.DoesNotContain(server.Requests, request => request.Method == "initialize");
    }

    [Fact]
    public async Task LegacyServer_MethodNotFound_FallsBackToInitialize_ThenTheInitializedNotification()
    {
        var (client, server) = Create((method, _) => method switch
        {
            "server/discover" => throw Error(-32601, "Method not found"),
            "initialize" => Reply(LegacyInitialize()),
            _ => Reply(Json("""{"tools":[]}"""))
        });

        await client.ConnectAsync(CancellationToken.None);
        await client.ListToolsAsync(CancellationToken.None);

        Assert.False(client.IsModern);
        Assert.Equal("2025-11-25", client.NegotiatedVersion);
        Assert.Equal(("oldcalc", "1.0"), client.ServerInfo);
        var initialize = server.ParamsOf("initialize")!;
        Assert.Equal("2025-11-25", initialize["protocolVersion"]!.GetValue<string>());
        Assert.Equal("agentdemo", initialize["clientInfo"]!["name"]!.GetValue<string>());
        await WaitUntilAsync(() => server.Notifications.Contains("notifications/initialized"));
        Assert.Null(server.ParamsOf("tools/list")!["_meta"]);
        Assert.Equal(new[] { "server/discover", "initialize", "tools/list" }, server.Requests.Select(request => request.Method).ToArray());
    }

    [Fact]
    public async Task AnUnsupportedVersionError_RetriesWithTheListedVersion_AndNeverFallsBackToInitialize()
    {
        var discovers = 0;
        var (client, server) = Create((method, _) =>
        {
            if (method != "server/discover")
            {
                return Reply(Json("{}"));
            }

            return ++discovers == 1
                ? throw Error(-32022, "Unsupported protocol version", """{"supported":["2099-01-01","2026-07-28"]}""")
                : Reply(ModernDiscover());
        });

        await client.ConnectAsync(CancellationToken.None);

        Assert.True(client.IsModern);
        Assert.Equal(2, server.Requests.Count(request => request.Method == "server/discover"));
        Assert.DoesNotContain(server.Requests, request => request.Method == "initialize");
        Assert.Equal("2026-07-28", server.ParamsOf("server/discover", 1)!["_meta"]!["io.modelcontextprotocol/protocolVersion"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"supported":["2099-01-01"]}""")]
    [InlineData("""{"supported":[]}""")]
    [InlineData("""{}""")]
    public async Task AnUnsupportedVersionError_WithoutACommonVersion_Throws_WithoutInitialize(string dataJson)
    {
        var (client, server) = Create((_, _) => throw Error(-32022, "Unsupported protocol version", dataJson));

        await Assert.ThrowsAsync<McpProtocolException>(() => client.ConnectAsync(CancellationToken.None));

        Assert.DoesNotContain(server.Requests, request => request.Method == "initialize");
    }

    [Fact]
    public async Task AnUnsupportedVersionError_TwiceInARow_Throws()
    {
        var (client, server) = Create((_, _) => throw Error(-32022, "no", """{"supported":["2026-07-28"]}"""));

        await Assert.ThrowsAsync<McpProtocolException>(() => client.ConnectAsync(CancellationToken.None));

        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task ADiscoverThatTimesOut_FallsBackToTheLegacyHandshake()
    {
        var (client, server) = Create(
            (method, _) => method == "server/discover" ? new TaskCompletionSource<JsonNode?>().Task : Reply(LegacyInitialize()),
            TimeSpan.FromMilliseconds(200));

        await client.ConnectAsync(CancellationToken.None);

        Assert.False(client.IsModern);
        Assert.Contains(server.Requests, request => request.Method == "initialize");
    }

    [Fact]
    public async Task ADiscoverResultWithoutTheModernVersion_FallsBackToTheLegacyHandshake()
    {
        var (client, _) = Create((method, _) => method == "server/discover"
            ? Reply(Json("""{"resultType":"complete","supportedVersions":["2025-11-25"],"capabilities":{},"ttlMs":0,"cacheScope":"private"}"""))
            : Reply(LegacyInitialize()));

        await client.ConnectAsync(CancellationToken.None);

        Assert.False(client.IsModern);
    }

    [Fact]
    public async Task ToolsListPages_AreMerged_AndTheCursorIsSent()
    {
        var (client, server) = Create((method, parameters) => method switch
        {
            "server/discover" => Reply(ModernDiscover()),
            "tools/list" when parameters?["cursor"] == null => Reply(Json("""{"tools":[{"name":"add","inputSchema":{"type":"object"}}],"nextCursor":"p2"}""")),
            "tools/list" => Reply(Json("""{"tools":[{"name":"sub","inputSchema":{"type":"object"}}]}""")),
            _ => Reply(Json("{}"))
        });
        await client.ConnectAsync(CancellationToken.None);

        var tools = await client.ListToolsAsync(CancellationToken.None);

        Assert.Equal(new[] { "add", "sub" }, tools.Select(tool => tool.Name).ToArray());
        Assert.Equal("p2", server.ParamsOf("tools/list", 1)!["cursor"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACursorThatRepeats_ThrowsInsteadOfLoopingForever()
    {
        var (client, _) = Create((method, _) => method == "server/discover"
            ? Reply(ModernDiscover())
            : Reply(Json("""{"tools":[],"nextCursor":"same"}""")));
        await client.ConnectAsync(CancellationToken.None);

        await Assert.ThrowsAsync<McpProtocolException>(() => client.ListToolsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CallTool_SendsNameAndArguments_AndReturnsTheResult()
    {
        var (client, server) = Create((method, _) => method == "server/discover"
            ? Reply(ModernDiscover())
            : Reply(Json("""{"content":[{"type":"text","text":"42"}],"isError":false}""")));
        await client.ConnectAsync(CancellationToken.None);

        var result = await client.CallToolAsync("calculator", Json("""{"expression":"6*7"}""").AsObject(), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal("42", result.Content[0].Text);
        var parameters = server.ParamsOf("tools/call")!;
        Assert.Equal("calculator", parameters["name"]!.GetValue<string>());
        Assert.Equal("6*7", parameters["arguments"]!["expression"]!.GetValue<string>());
        Assert.NotNull(parameters["_meta"]);
    }

    [Fact]
    public async Task AToolResultWithIsError_IsReturnedNotThrown()
    {
        var (client, _) = Create((method, _) => method == "server/discover"
            ? Reply(ModernDiscover())
            : Reply(Json("""{"content":[{"type":"text","text":"division by zero"}],"isError":true}""")));
        await client.ConnectAsync(CancellationToken.None);

        var result = await client.CallToolAsync("calculator", new JsonObject(), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("division by zero", result.Content[0].Text);
    }

    [Fact]
    public async Task AJsonRpcErrorOnACall_IsThrownWithItsCode()
    {
        var (client, _) = Create((method, _) => method == "server/discover" ? Reply(ModernDiscover()) : throw Error(-32602, "Unknown tool: nope"));
        await client.ConnectAsync(CancellationToken.None);

        var error = await Assert.ThrowsAsync<JsonRpcException>(() => client.CallToolAsync("nope", new JsonObject(), CancellationToken.None));

        Assert.Equal(-32602, error.Code);
    }

    [Fact]
    public async Task ACallWithoutAnAnswer_ThrowsTimeout()
    {
        var (client, _) = Create(
            (method, _) => method == "server/discover" ? Reply(ModernDiscover()) : new TaskCompletionSource<JsonNode?>().Task,
            TimeSpan.FromMilliseconds(200));
        await client.ConnectAsync(CancellationToken.None);

        await Assert.ThrowsAsync<TimeoutException>(() => client.CallToolAsync("slow", new JsonObject(), CancellationToken.None));
    }

    [Fact]
    public async Task ANonJsonLineFromTheServer_IsIgnoredWithAWarning_AndTheConversationGoesOn()
    {
        FakeMcpServer? server = null;
        var created = Create(async (method, _) =>
        {
            if (method == "tools/list")
            {
                await server!.WriteRawLineAsync("Starting server on stdio…");
            }

            return method == "server/discover" ? ModernDiscover() : Json("""{"tools":[{"name":"add","inputSchema":{"type":"object"}}]}""");
        });
        server = created.Server;
        await created.Client.ConnectAsync(CancellationToken.None);

        var tools = await created.Client.ListToolsAsync(CancellationToken.None);

        Assert.Single(tools);
        Assert.Contains(_warnings, warning => warning.Contains("Starting server"));
    }

    [Fact]
    public async Task ResourcesAndPrompts_AreListedAndRead()
    {
        var (client, server) = Create((method, _) => method switch
        {
            "server/discover" => Reply(ModernDiscover()),
            "resources/list" => Reply(Json("""{"resources":[{"uri":"file:///a.md","name":"a"}]}""")),
            "resources/read" => Reply(Json("""{"contents":[{"uri":"file:///a.md","mimeType":"text/markdown","text":"# A"}]}""")),
            "prompts/list" => Reply(Json("""{"prompts":[{"name":"review"}]}""")),
            "prompts/get" => Reply(Json("""{"description":"d","messages":[{"role":"user","content":{"type":"text","text":"Review x"}}]}""")),
            _ => Reply(Json("{}"))
        });
        await client.ConnectAsync(CancellationToken.None);

        var resources = await client.ListResourcesAsync(CancellationToken.None);
        var contents = await client.ReadResourceAsync("file:///a.md", CancellationToken.None);
        var prompts = await client.ListPromptsAsync(CancellationToken.None);
        var prompt = await client.GetPromptAsync("review", new Dictionary<string, string> { ["target"] = "x" }, CancellationToken.None);

        Assert.Equal("a", resources[0].Name);
        Assert.Equal("# A", contents.Contents[0].Text);
        Assert.Equal("review", prompts[0].Name);
        Assert.Equal("Review x", prompt.Messages[0].Content.Text);
        Assert.Equal("x", server.ParamsOf("prompts/get")!["arguments"]!["target"]!.GetValue<string>());
        Assert.Equal("file:///a.md", server.ParamsOf("resources/read")!["uri"]!.GetValue<string>());
    }

    [Fact]
    public async Task AMalformedResult_IsAProtocolError()
    {
        var (client, _) = Create((method, _) => method == "server/discover" ? Reply(ModernDiscover()) : Reply(Json("""{"tools":"not a list"}""")));
        await client.ConnectAsync(CancellationToken.None);

        await Assert.ThrowsAsync<McpProtocolException>(() => client.ListToolsAsync(CancellationToken.None));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new McpClient(null!, "a", "1", TimeSpan.FromSeconds(1)));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "条件在 5 秒内没有满足");
    }
}
