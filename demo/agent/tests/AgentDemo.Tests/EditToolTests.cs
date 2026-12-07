using AgentDemo.Core.Models;
using AgentDemo.Core.Tools;
using Xunit;

namespace AgentDemo.Tests;

public class EditToolTests : IDisposable
{
    private readonly string _tempDir;
    private readonly EditTool _tool = new();

    public EditToolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    private string CreateTempFile(string content)
    {
        var path = Path.Combine(_tempDir, "test.txt");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Validate_MissingPath_ReturnsFalse()
    {
        var action = new AgentAction
        {
            Type = "edit",
            Content = "new",
            Parameters = { ["mode"] = "replace", ["start"] = 1, ["end"] = 2 }
        };
        Assert.False(_tool.Validate(action));
    }

    [Fact]
    public void Validate_MissingMode_ReturnsFalse()
    {
        var action = new AgentAction
        {
            Type = "edit",
            Path = "test.txt",
            Content = "new"
        };
        Assert.False(_tool.Validate(action));
    }

    [Fact]
    public void Validate_ReplaceModeMissingRange_ReturnsFalse()
    {
        var action = new AgentAction
        {
            Type = "edit",
            Path = "test.txt",
            Content = "new",
            Parameters = { ["mode"] = "replace" }
        };
        Assert.False(_tool.Validate(action));
    }

    [Fact]
    public void Validate_InsertModeMissingAfter_ReturnsFalse()
    {
        var action = new AgentAction
        {
            Type = "edit",
            Path = "test.txt",
            Content = "new",
            Parameters = { ["mode"] = "insert" }
        };
        Assert.False(_tool.Validate(action));
    }

    [Fact]
    public void Validate_ReplaceModeComplete_ReturnsTrue()
    {
        var action = new AgentAction
        {
            Type = "edit",
            Path = "test.txt",
            Content = "new",
            Parameters = { ["mode"] = "replace", ["start"] = 1, ["end"] = 2 }
        };
        Assert.True(_tool.Validate(action));
    }

    [Fact]
    public void Validate_InsertModeComplete_ReturnsTrue()
    {
        var action = new AgentAction
        {
            Type = "edit",
            Path = "test.txt",
            Content = "new",
            Parameters = { ["mode"] = "insert", ["after"] = 2 }
        };
        Assert.True(_tool.Validate(action));
    }

    [Fact]
    public async Task Execute_ReplaceLines_ModifiesFile()
    {
        var path = CreateTempFile("line1\nline2\nline3\nline4\n");
        var action = new AgentAction
        {
            Type = "edit",
            Path = path,
            Content = "replaced",
            Parameters = { ["mode"] = "replace", ["start"] = 2, ["end"] = 3 }
        };

        var result = await _tool.ExecuteAsync(action);

        Assert.True(result.Success);
        var lines = await File.ReadAllLinesAsync(path);
        Assert.Equal("line1", lines[0]);
        Assert.Equal("replaced", lines[1]);
        Assert.Equal("line4", lines[2]);
    }

    [Fact]
    public async Task Execute_InsertLines_ModifiesFile()
    {
        var path = CreateTempFile("line1\nline2\nline3\n");
        var action = new AgentAction
        {
            Type = "edit",
            Path = path,
            Content = "inserted",
            Parameters = { ["mode"] = "insert", ["after"] = 1 }
        };

        var result = await _tool.ExecuteAsync(action);

        Assert.True(result.Success);
        var lines = await File.ReadAllLinesAsync(path);
        Assert.Equal("line1", lines[0]);
        Assert.Equal("inserted", lines[1]);
        Assert.Equal("line2", lines[2]);
        Assert.Equal("line3", lines[3]);
    }

    [Fact]
    public async Task Execute_InvalidRange_ReturnsError()
    {
        var path = CreateTempFile("line1\nline2\n");
        var action = new AgentAction
        {
            Type = "edit",
            Path = path,
            Content = "x",
            Parameters = { ["mode"] = "replace", ["start"] = 1, ["end"] = 99 }
        };

        var result = await _tool.ExecuteAsync(action);

        Assert.False(result.Success);
        Assert.Contains("Invalid range", result.Error);
    }

    [Fact]
    public async Task Execute_NonExistentFile_ReturnsError()
    {
        var action = new AgentAction
        {
            Type = "edit",
            Path = Path.Combine(_tempDir, "nope.txt"),
            Content = "x",
            Parameters = { ["mode"] = "replace", ["start"] = 1, ["end"] = 1 }
        };

        var result = await _tool.ExecuteAsync(action);

        Assert.False(result.Success);
        Assert.Contains("File not found", result.Error);
    }
}
