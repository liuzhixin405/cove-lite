using AgentDemo.Core.Tools;
using Xunit;

namespace AgentDemo.Tests;

public class ToolRegistryTests
{
    [Fact]
    public void CreateDefault_RegistersAllTools()
    {
        var registry = ToolRegistry.CreateDefault();
        Assert.NotNull(registry);
    }

    [Fact]
    public void TryGet_KnownTool_ReturnsTrue()
    {
        var registry = ToolRegistry.CreateDefault();
        Assert.True(registry.TryGet("read", out var tool));
        Assert.NotNull(tool);
        Assert.Equal("read", tool!.ActionType);
    }

    [Fact]
    public void TryGet_UnknownTool_ReturnsFalse()
    {
        var registry = ToolRegistry.CreateDefault();
        Assert.False(registry.TryGet("nonexistent", out _));
    }

    [Fact]
    public void TryGet_AllDefaultTools_AreRegistered()
    {
        var registry = ToolRegistry.CreateDefault();
        string[] expectedTools = { "read", "write", "search", "done", "note", "edit" };
        foreach (var name in expectedTools)
        {
            Assert.True(registry.TryGet(name, out var tool), $"Tool '{name}' should be registered");
            Assert.NotNull(tool);
        }
    }

    [Fact]
    public void TryGet_WriteTool_ReturnsCorrectActionType()
    {
        var registry = ToolRegistry.CreateDefault();
        Assert.True(registry.TryGet("write", out var tool));
        Assert.NotNull(tool);
        Assert.Equal("write", tool!.ActionType);
        Assert.IsType<WriteTool>(tool);
    }
}
