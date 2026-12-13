using System.Text.Json.Nodes;
using AgentDemo.Core.Mcp;
using AgentDemo.Core.Protocols;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-18")]
[Trait("Card", "C-21")]
public class AC18_McpServerTests : IAsyncDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly List<string> _logs = [];
    private readonly List<IAsyncDisposable> _toDispose = [];
    private readonly List<Task> _servers = [];
    private readonly CancellationTokenSource _stop = new();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        foreach (var item in _toDispose)
        {
            await item.DisposeAsync();
        }

        await Task.WhenAll(_servers).WaitAsync(TimeSpan.FromSeconds(5));
        _workspace.Dispose();
    }

    private McpServer CreateServer(params IAgentTool[] tools) =>
        new(tools, "agentdemo", "1.0", () => TestToolContext.Create(_workspace), _logs.Add);

    private static IAgentTool[] ReadOnlyTools() =>
        DefaultTools.CreateRegistry().Subset(["calculator", "read_file", "list_dir"]).All.ToArray();

    private McpClient Connect(McpServer server)
    {
        var (clientInput, clientOutput, serverInput, serverOutput) = MemoryPipe.CreateDuplex();
        _servers.Add(server.RunAsync(serverInput, serverOutput, _stop.Token));
        var connection = new JsonRpcConnection(clientInput, clientOutput, null, null, _logs.Add);
        connection.Start();
        var client = new McpClient(connection, "test-client", "0.1", TimeSpan.FromSeconds(5));
        _toDispose.Add(client);
        return client;
    }

    private static JsonObject Modern(JsonObject? parameters = null)
    {
        var result = parameters ?? new JsonObject();
        result["_meta"] = McpMeta.BuildRequestMeta("t", "1");
        return result;
    }

    [Fact]
    public async Task AModernClient_ConnectsListsAndCalls_ThroughTheRealClient()
    {
        var client = Connect(CreateServer(ReadOnlyTools()));

        await client.ConnectAsync(CancellationToken.None);
        var tools = await client.ListToolsAsync(CancellationToken.None);
        var result = await client.CallToolAsync("calculator", new JsonObject { ["expression"] = "6*7" }, CancellationToken.None);

        Assert.True(client.IsModern);
        Assert.Equal(("agentdemo", "1.0"), client.ServerInfo);
        Assert.Equal(new[] { "calculator", "list_dir", "read_file" }, tools.Select(tool => tool.Name).ToArray());
        Assert.False(result.IsError);
        Assert.Equal("42", result.Content[0].Text);
    }

    [Fact]
    public async Task ALegacyClient_UsesInitialize_AndStillGetsTheTools()
    {
        var server = CreateServer(ReadOnlyTools());
        var (clientInput, clientOutput, serverInput, serverOutput) = MemoryPipe.CreateDuplex();
        _servers.Add(server.RunAsync(serverInput, serverOutput, _stop.Token));
        var connection = new JsonRpcConnection(clientInput, clientOutput, null, null, _logs.Add);
        connection.Start();
        _toDispose.Add(connection);

        var initialized = await connection.SendRequestAsync("initialize", new JsonObject { ["protocolVersion"] = "2025-11-25" }, TimeSpan.FromSeconds(5), CancellationToken.None);
        await connection.SendNotificationAsync("notifications/initialized", null, CancellationToken.None);
        var list = await connection.SendRequestAsync("tools/list", new JsonObject(), TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal("2025-11-25", initialized!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("agentdemo", initialized["serverInfo"]!["name"]!.GetValue<string>());
        Assert.Equal(3, list!["tools"]!.AsArray().Count);
    }

    [Fact]
    public async Task ADiscoverWithAnotherVersion_IsAnUnsupportedVersionError_ListingTheSupportedOne()
    {
        var server = CreateServer(ReadOnlyTools());
        var meta = McpMeta.BuildRequestMeta("t", "1");
        meta[McpMeta.ProtocolVersionKey] = "2099-01-01";

        var error = await Assert.ThrowsAsync<JsonRpcException>(() =>
            server.HandleRequestAsync("server/discover", new JsonObject { ["_meta"] = meta }, CancellationToken.None));

        Assert.Equal(-32022, error.Code);
        Assert.Equal("2026-07-28", error.ErrorData!["supported"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task AModernRequestWithAnotherVersion_IsRejectedToo_ButOneWithoutMetaIsLegacyAndAccepted()
    {
        var server = CreateServer(ReadOnlyTools());
        var meta = McpMeta.BuildRequestMeta("t", "1");
        meta[McpMeta.ProtocolVersionKey] = "2099-01-01";

        var error = await Assert.ThrowsAsync<JsonRpcException>(() =>
            server.HandleRequestAsync("tools/list", new JsonObject { ["_meta"] = meta }, CancellationToken.None));
        var legacy = await server.HandleRequestAsync("tools/list", new JsonObject(), CancellationToken.None);

        Assert.Equal(-32022, error.Code);
        Assert.NotNull(legacy);
    }

    [Fact]
    public async Task DiscoverWithoutAnyMeta_IsAnUnsupportedVersionError()
    {
        var server = CreateServer(ReadOnlyTools());

        var error = await Assert.ThrowsAsync<JsonRpcException>(() => server.HandleRequestAsync("server/discover", null, CancellationToken.None));

        Assert.Equal(-32022, error.Code);
    }

    [Fact]
    public async Task AnUnknownTool_IsInvalidParams()
    {
        var server = CreateServer(ReadOnlyTools());

        var error = await Assert.ThrowsAsync<JsonRpcException>(() =>
            server.HandleRequestAsync("tools/call", Modern(new JsonObject { ["name"] = "write_file", ["arguments"] = new JsonObject() }), CancellationToken.None));

        Assert.Equal(-32602, error.Code);
        Assert.Contains("write_file", error.Message);
    }

    [Fact]
    public async Task AMissingToolName_IsInvalidParams()
    {
        var server = CreateServer(ReadOnlyTools());

        var error = await Assert.ThrowsAsync<JsonRpcException>(() => server.HandleRequestAsync("tools/call", Modern(), CancellationToken.None));

        Assert.Equal(-32602, error.Code);
    }

    [Fact]
    public async Task MissingToolArguments_AreAToolError_SoTheModelCanTryAgain()
    {
        var server = CreateServer(ReadOnlyTools());

        var result = await server.HandleRequestAsync(
            "tools/call", Modern(new JsonObject { ["name"] = "calculator", ["arguments"] = new JsonObject() }), CancellationToken.None);

        Assert.True(result!["isError"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(result["content"]![0]!["text"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AToolThatFails_IsAnIsErrorResult_NotAProtocolError()
    {
        var server = CreateServer(ReadOnlyTools());

        var result = await server.HandleRequestAsync(
            "tools/call",
            Modern(new JsonObject { ["name"] = "calculator", ["arguments"] = new JsonObject { ["expression"] = "1/0" } }),
            CancellationToken.None);

        Assert.True(result!["isError"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(result["content"]![0]!["text"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ReadFile_WorksInsideTheWorkspace()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace.Root, "a.txt"), "hello");
        var client = Connect(CreateServer(ReadOnlyTools()));
        await client.ConnectAsync(CancellationToken.None);

        var result = await client.CallToolAsync("read_file", new JsonObject { ["path"] = "a.txt" }, CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("hello", result.Content[0].Text);
    }

    [Fact]
    public async Task TheToolList_MarksReadOnlyTools_AndCarriesTheSchema()
    {
        var server = CreateServer(ReadOnlyTools());

        var list = await server.HandleRequestAsync("tools/list", Modern(), CancellationToken.None);

        var calculator = list!["tools"]!.AsArray().Single(tool => tool!["name"]!.GetValue<string>() == "calculator")!;
        Assert.True(calculator["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.Equal("object", calculator["inputSchema"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnknownMethods_AreMethodNotFound_AndPingAnswers()
    {
        var server = CreateServer(ReadOnlyTools());

        var error = await Assert.ThrowsAsync<JsonRpcException>(() => server.HandleRequestAsync("resources/list", Modern(), CancellationToken.None));
        var pong = await server.HandleRequestAsync("ping", null, CancellationToken.None);

        Assert.Equal(-32601, error.Code);
        Assert.NotNull(pong);
    }

    [Fact]
    public async Task RunAsync_EndsWhenTheInputEnds()
    {
        var server = CreateServer(ReadOnlyTools());
        var (_, clientOutput, serverInput, serverOutput) = MemoryPipe.CreateDuplex();

        var running = server.RunAsync(serverInput, serverOutput, CancellationToken.None);
        await clientOutput.DisposeAsync();

        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RunAsync_EndsWhenCancelled()
    {
        var server = CreateServer(ReadOnlyTools());
        var (_, _, serverInput, serverOutput) = MemoryPipe.CreateDuplex();
        using var source = new CancellationTokenSource();

        var running = server.RunAsync(serverInput, serverOutput, source.Token);
        await source.CancelAsync();

        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void ToolNames_AreSorted_AndBadArgumentsThrow()
    {
        Assert.Equal(new[] { "calculator", "list_dir", "read_file" }, CreateServer(ReadOnlyTools()).ToolNames.ToArray());
        Assert.Throws<ArgumentNullException>(() => new McpServer(null!, "a", "1", () => TestToolContext.Create(_workspace), _logs.Add));
        Assert.Throws<ArgumentException>(() => CreateServer(new CalculatorTool(), new CalculatorTool()));
    }

    [Fact]
    public async Task AnOlderClientsMetaWithoutAVersion_IsServed()
    {
        var server = CreateServer(ReadOnlyTools());
        var meta = new JsonObject { ["progressToken"] = "p1" };

        var result = await server.HandleRequestAsync("tools/list", new JsonObject { ["_meta"] = meta }, CancellationToken.None);

        Assert.NotNull(result);
    }
}
