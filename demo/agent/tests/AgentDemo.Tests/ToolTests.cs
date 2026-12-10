using AgentDemo.Core.Models;
using AgentDemo.Core.Tools;
using Xunit;

namespace AgentDemo.Tests;

public class ToolTests
{
    private readonly string _tempDir;

    public ToolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task ReadTool_ExistingFile_ReturnsContent()
    {
        var filePath = Path.Combine(_tempDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "line1\nline2\nline3");

        var tool = new ReadTool();
        var action = new AgentAction { Type = "read", Path = filePath };

        Assert.True(tool.Validate(action));
        var result = await tool.ExecuteAsync(action);

        Assert.True(result.Success);
        Assert.Contains("line1", result.Output);
        Assert.Contains("line2", result.Output);
    }

    [Fact]
    public async Task ReadTool_MissingFile_ReturnsError()
    {
        var tool = new ReadTool();
        var action = new AgentAction { Type = "read", Path = Path.Combine(_tempDir, "nope.txt") };

        var result = await tool.ExecuteAsync(action);
        Assert.False(result.Success);
    }

    [Fact]
    public void ReadTool_EmptyPath_FailsValidation()
    {
        var tool = new ReadTool();
        var action = new AgentAction { Type = "read", Path = "" };
        Assert.False(tool.Validate(action));
    }

    [Fact]
    public async Task WriteTool_CreatesFile()
    {
        var filePath = Path.Combine(_tempDir, "output.txt");
        var tool = new WriteTool();
        var action = new AgentAction { Type = "write", Path = filePath, Content = "hello world" };

        Assert.True(tool.Validate(action));
        var result = await tool.ExecuteAsync(action);

        Assert.True(result.Success);
        Assert.True(File.Exists(filePath));
        Assert.Equal("hello world", await File.ReadAllTextAsync(filePath));
    }

    [Fact]
    public void WriteTool_MissingContent_FailsValidation()
    {
        var tool = new WriteTool();
        var action = new AgentAction { Type = "write", Path = "some/path.txt", Content = null };
        Assert.False(tool.Validate(action));
    }

    [Fact]
    public async Task SearchTool_FindsPattern()
    {
        var filePath = Path.Combine(_tempDir, "search.txt");
        await File.WriteAllTextAsync(filePath, "foo bar\nbaz foo\nnothing");

        var tool = new SearchTool();
        var action = new AgentAction { Type = "search", Pattern = "foo", Path = _tempDir };

        Assert.True(tool.Validate(action));
        var result = await tool.ExecuteAsync(action);

        Assert.True(result.Success);
        Assert.Contains("foo", result.Output);
    }

    [Fact]
    public void SearchTool_EmptyPattern_FailsValidation()
    {
        var tool = new SearchTool();
        var action = new AgentAction { Type = "search", Pattern = "" };
        Assert.False(tool.Validate(action));
    }

    [Fact]
    public async Task DoneTool_ReturnsContent()
    {
        var tool = new DoneTool();
        var action = new AgentAction { Type = "done", Content = "Task finished" };

        Assert.True(tool.Validate(action));
        var result = await tool.ExecuteAsync(action);

        Assert.True(result.Success);
        Assert.Equal("Task finished", result.Output);
    }

    [Fact]
    public async Task DoneTool_EmptyContent_StillSucceeds()
    {
        var tool = new DoneTool();
        var action = new AgentAction { Type = "done" };

        var result = await tool.ExecuteAsync(action);
        Assert.True(result.Success);
    }

    [Fact]
    public async Task NoteTool_StoresNote()
    {
        var tool = new NoteTool();
        var action = new AgentAction { Type = "note", Content = "Important observation" };

        Assert.True(tool.Validate(action));
        var result = await tool.ExecuteAsync(action);

        Assert.True(result.Success);
        Assert.Contains("Important observation", result.Output);
    }

    [Fact]
    public void NoteTool_EmptyContent_FailsValidation()
    {
        var tool = new NoteTool();
        var action = new AgentAction { Type = "note", Content = "" };
        Assert.False(tool.Validate(action));
    }

    [Fact]
    public async Task SearchTool_NoMatches_ReturnsDescriptiveMessage()
    {
        var tool = new SearchTool();
        var action = new AgentAction { Type = "search", Pattern = "xyznonexistent", Path = _tempDir };

        var result = await tool.ExecuteAsync(action);

        Assert.True(result.Success);
        Assert.Contains("No matches found", result.Output);
        Assert.Contains("xyznonexistent", result.Output);
        Assert.Contains("workspace", result.Output);
    }

    [Fact]
    public async Task SearchTool_NoMatches_IncludesPatternInOutput()
    {
        var tool = new SearchTool();
        var action = new AgentAction { Type = "search", Pattern = "uniquepattern123", Path = _tempDir };

        var result = await tool.ExecuteAsync(action);

        Assert.True(result.Success);
        Assert.Contains("uniquepattern123", result.Output);
    }
}
