using System.Text.Json.Nodes;
using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-03")]
[Trait("Card", "L-04")]
public class AC03_AgentToolRegistryTests
{
    [Fact]
    public void Register_DuplicateName_ThrowsInvalidOperationException()
    {
        var registry = new AgentToolRegistry();
        registry.Register(new FakeTool("read_file"));

        Assert.Throws<InvalidOperationException>(() => registry.Register(new FakeTool("read_file")));
    }

    [Fact]
    public void TryGet_FindsRegisteredToolsOnly()
    {
        var registry = new AgentToolRegistry();
        var tool = new FakeTool("read_file");
        registry.Register(tool);

        Assert.True(registry.TryGet("read_file", out var found));
        Assert.Same(tool, found);
        Assert.False(registry.TryGet("READ_FILE", out _));
        Assert.False(registry.TryGet("nothing", out _));
    }

    [Fact]
    public void AllAndGetSpecs_AreSortedByName()
    {
        var registry = new AgentToolRegistry();
        registry.Register(new FakeTool("write_file"));
        registry.Register(new FakeTool("calculator"));
        registry.Register(new FakeTool("read_file"));

        Assert.Equal(["calculator", "read_file", "write_file"], registry.All.Select(tool => tool.Name));
        Assert.Equal(["calculator", "read_file", "write_file"], registry.GetSpecs().Select(spec => spec.Name));
    }

    [Fact]
    public void GetSpecs_CopiesDescriptionAndSchema()
    {
        var registry = new AgentToolRegistry();
        var tool = new FakeTool("read_file", description: "Reads a file");
        registry.Register(tool);

        var spec = Assert.Single(registry.GetSpecs());

        Assert.Equal("Reads a file", spec.Description);
        Assert.Same(tool.ParametersSchema, spec.ParametersSchema);
    }

    [Fact]
    public void Subset_ContainsOnlyTheNamedTools()
    {
        var registry = new AgentToolRegistry();
        registry.Register(new FakeTool("read_file"));
        registry.Register(new FakeTool("write_file"));

        var subset = registry.Subset(["read_file"]);

        Assert.Equal(["read_file"], subset.All.Select(tool => tool.Name));
        Assert.Equal(2, registry.All.Count);
    }

    [Fact]
    public void Subset_UnknownNames_ThrowsArgumentExceptionListingThem()
    {
        var registry = new AgentToolRegistry();
        registry.Register(new FakeTool("read_file"));

        var exception = Assert.Throws<ArgumentException>(() => registry.Subset(["read_file", "ghost", "phantom"]));

        Assert.Contains("ghost", exception.Message);
        Assert.Contains("phantom", exception.Message);
    }

    [Fact]
    public void RenderCatalog_ListsNamesDescriptionsAndParameters()
    {
        var schema = JsonNode.Parse("""
            {"type":"object","properties":{
               "path":{"type":"string","description":"file path"},
               "start_line":{"type":"integer","description":"first line"}},
             "required":["path"]}
            """)!.AsObject();
        var registry = new AgentToolRegistry();
        registry.Register(new FakeTool("read_file", parametersSchema: schema, description: "Reads a file"));

        var catalog = registry.RenderCatalogForJsonProtocol();

        var lines = catalog.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        Assert.Equal("- read_file: Reads a file", lines[0]);
        Assert.Equal("  参数: path (string, 必填) - file path; start_line (integer, 可选) - first line", lines[1]);
    }

    [Fact]
    public void RenderCatalog_ToolWithoutParameters_SaysNone()
    {
        var registry = new AgentToolRegistry();
        registry.Register(new FakeTool("noop", parametersSchema: JsonNode.Parse("""{"type":"object","properties":{}}""")!.AsObject(), description: "Does nothing"));

        var lines = registry.RenderCatalogForJsonProtocol().Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

        Assert.Equal("  参数: 无", lines[1]);
    }
}
