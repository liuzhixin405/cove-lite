using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Mcp;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-17")]
[Trait("Card", "L-66")]
public class AC17_McpModelsTests
{
    [Theory]
    [InlineData("""{"type":"text","text":"hello"}""", "hello")]
    [InlineData("""{"type":"text"}""", "")]
    [InlineData("""{"type":"image","mimeType":"image/png"}""", "[image image/png]")]
    [InlineData("""{"type":"image","uri":"file:///a.png","mimeType":"image/png"}""", "[image file:///a.png]")]
    [InlineData("""{"type":"resource_link","uri":"file:///a.txt"}""", "[resource_link file:///a.txt]")]
    [InlineData("""{"type":"audio"}""", "[audio]")]
    public void ToDisplayText_ShowsTextOrAPlaceholder(string json, string expected)
    {
        var content = JsonSerializer.Deserialize<McpContent>(json)!;

        Assert.Equal(expected, content.ToDisplayText());
    }

    [Theory]
    [InlineData(null, "complete")]
    [InlineData("", "complete")]
    [InlineData("complete", "complete")]
    [InlineData("incomplete", "incomplete")]
    public void EffectiveResultType_DefaultsToComplete(string? resultType, string expected)
    {
        Assert.Equal(expected, new ListToolsResult { ResultType = resultType }.EffectiveResultType);
        Assert.Equal(expected, new CallToolResult { ResultType = resultType }.EffectiveResultType);
    }

    [Fact]
    public void BuildRequestMeta_HasTheThreeKeysInOrder()
    {
        var meta = McpMeta.BuildRequestMeta("agentdemo", "1.0");

        Assert.Equal(
            """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"agentdemo","version":"1.0"}}""",
            meta.ToJsonString());
    }

    [Fact]
    public void BuildRequestMeta_GivesANewObjectEveryTime()
    {
        var first = McpMeta.BuildRequestMeta("a", "1");
        first["extra"] = 1;

        Assert.False(McpMeta.BuildRequestMeta("a", "1").ContainsKey("extra"));
    }

    [Fact]
    public void GetServerInfo_ReadsNameAndVersionFromTheMeta()
    {
        var result = JsonSerializer.Deserialize<DiscoverResult>("""
            {"resultType":"complete","supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"ttlMs":60000,"cacheScope":"public",
             "_meta":{"io.modelcontextprotocol/serverInfo":{"name":"calc","version":"2.1"}}}
            """)!;

        Assert.Equal(("calc", "2.1"), result.GetServerInfo());
    }

    [Theory]
    [InlineData("""{"supportedVersions":[],"capabilities":{},"ttlMs":0,"cacheScope":"private"}""", null, null)]
    [InlineData("""{"supportedVersions":[],"capabilities":{},"ttlMs":0,"cacheScope":"private","_meta":{}}""", null, null)]
    [InlineData("""{"supportedVersions":[],"capabilities":{},"ttlMs":0,"cacheScope":"private","_meta":{"io.modelcontextprotocol/serverInfo":{"version":"1"}}}""", null, null)]
    [InlineData("""{"supportedVersions":[],"capabilities":{},"ttlMs":0,"cacheScope":"private","_meta":{"io.modelcontextprotocol/serverInfo":{"name":"x"}}}""", "x", "")]
    public void GetServerInfo_NullWhenThereIsNoName_AndAMissingVersionIsEmpty(string json, string? name, string? version)
    {
        var info = JsonSerializer.Deserialize<DiscoverResult>(json)!.GetServerInfo();

        Assert.Equal(name == null ? null : (name, version!), info);
    }

    [Fact]
    public void ADiscoverResult_RoundTripsWithoutLosingFields_AndUnknownFieldsAreIgnored()
    {
        const string Json = """
            {"resultType":"complete","supportedVersions":["2026-07-28","2025-11-25"],"capabilities":{"tools":{"listChanged":true}},
             "instructions":"use add","ttlMs":60000,"cacheScope":"public","somethingNew":1}
            """;

        var result = JsonSerializer.Deserialize<DiscoverResult>(Json)!;
        var again = JsonNode.Parse(JsonSerializer.Serialize(result))!;

        Assert.Equal(new[] { "2026-07-28", "2025-11-25" }, result.SupportedVersions.ToArray());
        Assert.True(again["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
        Assert.Equal("use add", again["instructions"]!.GetValue<string>());
        Assert.Equal(60000, again["ttlMs"]!.GetValue<long>());
        Assert.Null(again["_meta"]);
    }

    [Fact]
    public void AToolsListPage_RoundTrips()
    {
        const string Json = """
            {"tools":[{"name":"add","title":"Add","description":"Adds","inputSchema":{"type":"object","properties":{"a":{"type":"number"}}},
             "annotations":{"readOnlyHint":true}}],"nextCursor":"p2","resultType":"complete","ttlMs":1000,"cacheScope":"private"}
            """;

        var result = JsonSerializer.Deserialize<ListToolsResult>(Json)!;
        var again = JsonNode.Parse(JsonSerializer.Serialize(result))!;

        Assert.Equal("add", result.Tools[0].Name);
        Assert.Equal("p2", result.NextCursor);
        Assert.True(again["tools"]![0]!["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.Null(again["tools"]![0]!["outputSchema"]);
    }

    [Fact]
    public void ACallToolResult_WithoutIsError_MeansNoError()
    {
        var result = JsonSerializer.Deserialize<CallToolResult>("""{"content":[{"type":"text","text":"42"}]}""")!;

        Assert.False(result.IsError);
        Assert.Equal("42", result.Content[0].ToDisplayText());
    }
}
