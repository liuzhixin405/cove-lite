using System.Text.Json.Nodes;
using AgentDemo.Core.Mcp;
using AgentDemo.Core.Protocols;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

internal sealed class FakeMcpToolClient : IMcpToolClient
{
    private readonly Func<string, JsonObject, CallToolResult> _call;

    public FakeMcpToolClient(IReadOnlyList<McpTool> tools, Func<string, JsonObject, CallToolResult>? call = null)
    {
        Tools = tools;
        _call = call ?? ((_, _) => new CallToolResult { Content = [new McpContent { Text = "ok" }] });
    }

    public IReadOnlyList<McpTool> Tools { get; }

    public List<(string Name, JsonObject Arguments)> Calls { get; } = [];

    public Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken cancellationToken) => Task.FromResult(Tools);

    public Task<CallToolResult> CallToolAsync(string toolName, JsonObject arguments, CancellationToken cancellationToken)
    {
        Calls.Add((toolName, arguments));
        return Task.FromResult(_call(toolName, arguments));
    }
}

[Trait("AC", "AC-17")]
[Trait("Card", "L-67")]
public class AC17_McpToolAdapterTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private static McpTool Tool(string name, string? description = "adds", string? title = null, string? annotationsJson = null) => new()
    {
        Name = name,
        Description = description,
        Title = title,
        InputSchema = JsonNode.Parse("""{"type":"object","properties":{"a":{"type":"number"}}}""")!.AsObject(),
        Annotations = annotationsJson == null ? null : JsonNode.Parse(annotationsJson)!.AsObject()
    };

    private Task<ToolResult> Invoke(IAgentTool tool, string json) =>
        tool.InvokeAsync(ToolArguments.Parse(json), TestToolContext.Create(_workspace), CancellationToken.None);

    [Theory]
    [InlineData("calc", "add", "mcp__calc__add")]
    [InlineData("Calc", "Add-Two", "mcp__calc__add_two")]
    [InlineData("my server", "read.file", "mcp__my_server__read_file")]
    [InlineData("计算", "加法", "mcp________")]
    public void BuildName_IsLowerCaseWithUnderscores(string server, string tool, string expected)
    {
        Assert.Equal(expected, McpToolAdapter.BuildName(server, tool));
    }

    [Fact]
    public void BuildName_ALongName_IsCutTo64Characters_WithAHashOfTheOriginal()
    {
        var name = McpToolAdapter.BuildName("calc", new string('a', 80));
        var other = McpToolAdapter.BuildName("calc", new string('a', 79) + "b");

        Assert.Equal(64, name.Length);
        Assert.StartsWith("mcp__calc__" + new string('a', 47), name);
        Assert.NotEqual(name, other);
        Assert.Matches("^[a-z0-9_]{64}$", name);
        var expectedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("calc__" + new string('a', 80)))).ToLowerInvariant()[..6];
        Assert.EndsWith(expectedHash, name);
    }

    [Fact]
    public void BuildName_AName_OfExactly64Characters_IsKept()
    {
        var name = McpToolAdapter.BuildName("s", new string('a', 64 - "mcp__s__".Length));

        Assert.Equal(64, name.Length);
        Assert.EndsWith(new string('a', 64 - "mcp__s__".Length), name);
    }

    [Fact]
    public void Properties_FollowTheTool()
    {
        var adapter = new McpToolAdapter("calc", Tool("add"), new FakeMcpToolClient([]));

        Assert.Equal("mcp__calc__add", adapter.Name);
        Assert.Equal("adds", adapter.Description);
        Assert.Equal("object", adapter.ParametersSchema["type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("adds", "T", "adds")]
    [InlineData(null, "Add Title", "Add Title")]
    [InlineData("", "Add Title", "Add Title")]
    [InlineData(null, null, "MCP 工具 add")]
    public void Description_FallsBackToTheTitle_ThenToAGenericText(string? description, string? title, string expected)
    {
        Assert.Equal(expected, new McpToolAdapter("calc", Tool("add", description, title), new FakeMcpToolClient([])).Description);
    }

    [Theory]
    [InlineData("""{"readOnlyHint":true}""", ToolRisk.ReadOnly)]
    [InlineData("""{"readOnlyHint":false}""", ToolRisk.External)]
    [InlineData("""{"destructiveHint":false}""", ToolRisk.External)]
    [InlineData(null, ToolRisk.External)]
    public void Risk_IsReadOnlyOnlyWhenTheServerSaysSo(string? annotations, ToolRisk expected)
    {
        Assert.Equal(expected, new McpToolAdapter("calc", Tool("add", annotationsJson: annotations), new FakeMcpToolClient([])).Risk);
    }

    [Fact]
    public async Task ASuccessfulCall_SendsTheOriginalNameAndArguments_AndReturnsTheText()
    {
        var client = new FakeMcpToolClient([Tool("add")], (_, _) => new CallToolResult
        {
            Content = [new McpContent { Text = "line one" }, new McpContent { Type = "image", MimeType = "image/png" }, new McpContent { Text = "line three" }]
        });
        var adapter = new McpToolAdapter("calc", Tool("add"), client);

        var result = await Invoke(adapter, """{"a":1,"b":2}""");

        Assert.True(result.Success);
        Assert.Equal("line one\n[image image/png]\nline three", result.Output);
        var call = Assert.Single(client.Calls);
        Assert.Equal("add", call.Name);
        Assert.Equal(2, call.Arguments["b"]!.GetValue<int>());
    }

    [Fact]
    public async Task NoContent_GivesAnEmptyOutput()
    {
        var client = new FakeMcpToolClient([], (_, _) => new CallToolResult());

        var result = await Invoke(new McpToolAdapter("calc", Tool("add"), client), "{}");

        Assert.True(result.Success);
        Assert.Equal("", result.Output);
    }

    [Fact]
    public async Task IsError_GivesAFailedResult_WithTheText()
    {
        var client = new FakeMcpToolClient([], (_, _) => new CallToolResult { IsError = true, Content = [new McpContent { Text = "division by zero" }] });

        var result = await Invoke(new McpToolAdapter("calc", Tool("div"), client), "{}");

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.Failed, result.ErrorKind);
        Assert.Equal("division by zero", result.Error);
    }

    [Fact]
    public async Task AJsonRpcError_GivesFailed_WithTheCodeAndMessage()
    {
        var client = new FakeMcpToolClient([], (_, _) => throw new JsonRpcException(-32602, "Unknown tool"));

        var result = await Invoke(new McpToolAdapter("calc", Tool("add"), client), "{}");

        Assert.Equal(ToolErrorKind.Failed, result.ErrorKind);
        Assert.Equal("MCP 错误 -32602：Unknown tool", result.Error);
    }

    [Fact]
    public async Task ATimeout_GivesTransient()
    {
        var client = new FakeMcpToolClient([], (_, _) => throw new TimeoutException("30 秒没有响应"));

        var result = await Invoke(new McpToolAdapter("calc", Tool("add"), client), "{}");

        Assert.Equal(ToolErrorKind.Transient, result.ErrorKind);
        Assert.Equal("MCP 调用超时：30 秒没有响应", result.Error);
    }

    [Fact]
    public async Task AProtocolError_GivesFailed()
    {
        var client = new FakeMcpToolClient([], (_, _) => throw new McpProtocolException("结果格式不对"));

        var result = await Invoke(new McpToolAdapter("calc", Tool("add"), client), "{}");

        Assert.Equal(ToolErrorKind.Failed, result.ErrorKind);
        Assert.Equal("MCP 协议错误：结果格式不对", result.Error);
    }

    [Fact]
    public async Task Cancellation_IsNotCaught()
    {
        var client = new FakeMcpToolClient([], (_, _) => throw new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => Invoke(new McpToolAdapter("calc", Tool("add"), client), "{}"));
    }

    [Fact]
    public async Task CreateAll_MakesOneToolPerServerTool_InTheOrderOfTheServer()
    {
        var client = new FakeMcpToolClient([Tool("add"), Tool("sub"), Tool("mul")]);

        var tools = await McpToolAdapter.CreateAllAsync("calc", client, null, CancellationToken.None);

        Assert.Equal(new[] { "mcp__calc__add", "mcp__calc__sub", "mcp__calc__mul" }, tools.Select(tool => tool.Name).ToArray());
    }

    [Fact]
    public async Task CreateAll_ToolFilter_KeepsOnlyTheListedTools_ByOriginalName()
    {
        var client = new FakeMcpToolClient([Tool("add"), Tool("Sub"), Tool("mul")]);

        var tools = await McpToolAdapter.CreateAllAsync("calc", client, ["add", "Sub", "nothing"], CancellationToken.None);

        Assert.Equal(new[] { "mcp__calc__add", "mcp__calc__sub" }, tools.Select(tool => tool.Name).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateAll_AnEmptyOrMissingFilter_KeepsEverything(bool useNull)
    {
        var client = new FakeMcpToolClient([Tool("add"), Tool("sub")]);

        var tools = await McpToolAdapter.CreateAllAsync("calc", client, useNull ? null : [], CancellationToken.None);

        Assert.Equal(2, tools.Count);
    }

    [Fact]
    public async Task CreateAll_NamesThatCollide_AreMadeUnique()
    {
        var client = new FakeMcpToolClient([Tool("Add-Two"), Tool("add_two"), Tool("add.two")]);

        var tools = await McpToolAdapter.CreateAllAsync("calc", client, null, CancellationToken.None);

        Assert.Equal(new[] { "mcp__calc__add_two", "mcp__calc__add_two_2", "mcp__calc__add_two_3" }, tools.Select(tool => tool.Name).ToArray());
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var client = new FakeMcpToolClient([]);

        Assert.Throws<ArgumentException>(() => new McpToolAdapter(" ", Tool("a"), client));
        Assert.Throws<ArgumentNullException>(() => new McpToolAdapter("s", null!, client));
        Assert.Throws<ArgumentNullException>(() => new McpToolAdapter("s", Tool("a"), null!));
    }

    [Fact]
    public async Task CreateAll_ANameThatEqualsAnEarlierRenamedOne_IsStillUnique()
    {
        var client = new FakeMcpToolClient([Tool("a"), Tool("a"), Tool("a_2")]);

        var tools = await McpToolAdapter.CreateAllAsync("calc", client, null, CancellationToken.None);

        Assert.Equal(new[] { "mcp__calc__a", "mcp__calc__a_2", "mcp__calc__a_2_2" }, tools.Select(tool => tool.Name).ToArray());
    }

    [Fact]
    public async Task CreateAll_UniqueNamesOfLongTools_StayWithinTheLengthLimit()
    {
        var longName = new string('x', 100);
        var client = new FakeMcpToolClient([Tool(longName), Tool(longName)]);

        var tools = await McpToolAdapter.CreateAllAsync("calc", client, null, CancellationToken.None);

        Assert.All(tools, tool => Assert.True(tool.Name.Length <= McpToolAdapter.MaximumNameLength, tool.Name));
        Assert.NotEqual(tools[0].Name, tools[1].Name);
        Assert.EndsWith("_2", tools[1].Name);
    }
}
