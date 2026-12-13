using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-42")]
[Trait("Card", "L-06")]
public class AC42_ListAndReadManyToolsTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private static List<string> Lines(string text) =>
        text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).ToList();

    [Fact]
    public async Task ListDir_ListsDirectChildrenSortedWithSlashOnDirectories()
    {
        _workspace.WriteFile("b.txt", "b");
        _workspace.WriteFile("a.txt", "a");
        _workspace.WriteFile("src/deep/c.cs", "c");

        var result = await TestToolContext.InvokeAsync(new ListDirTool(), _workspace, """{"path":"."}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal(["a.txt", "b.txt", "src/"], Lines(result.Output));
    }

    [Fact]
    public async Task ListDir_SkipsGitBinObjAndAgentDirectories()
    {
        foreach (var hidden in new[] { ".git", "bin", "obj", ".agent" })
        {
            _workspace.WriteFile($"{hidden}/x", "x");
        }

        _workspace.WriteFile("keep.txt", "k");

        var result = await TestToolContext.InvokeAsync(new ListDirTool(), _workspace, "{}");

        Assert.Equal(["keep.txt"], Lines(result.Output));
    }

    [Fact]
    public async Task ListDir_MoreEntriesThanMax_ReportsHowManyAreMissing()
    {
        _workspace.WriteFile("a.txt", "");
        _workspace.WriteFile("b.txt", "");
        _workspace.WriteFile("c.txt", "");

        var result = await TestToolContext.InvokeAsync(new ListDirTool(), _workspace, """{"max_entries":2}""");

        Assert.Equal(["a.txt", "b.txt", "…（还有 1 项未列出）"], Lines(result.Output));
    }

    [Theory]
    [InlineData("""{"path":"nope"}""", ToolErrorKind.NotFound)]
    [InlineData("""{"path":"../.."}""", ToolErrorKind.PermissionDenied)]
    [InlineData("""{"path":"a.txt"}""", ToolErrorKind.InvalidArguments)]
    public async Task ListDir_BadPath_FailsWithMatchingKind(string argumentsJson, ToolErrorKind expected)
    {
        _workspace.WriteFile("a.txt", "a");

        var result = await TestToolContext.InvokeAsync(new ListDirTool(), _workspace, argumentsJson);

        Assert.False(result.Success);
        Assert.Equal(expected, result.ErrorKind);
    }

    [Fact]
    public async Task ReadManyFiles_ReturnsEachFileUnderItsHeader()
    {
        _workspace.WriteFile("a.txt", "hello");
        _workspace.WriteFile("b.txt", "world");

        var result = await TestToolContext.InvokeAsync(new ReadManyFilesTool(), _workspace, """{"paths":["a.txt","b.txt"]}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal(["=== a.txt ===", "hello", "=== b.txt ===", "world"], Lines(result.Output));
    }

    [Fact]
    public async Task ReadManyFiles_OneBadPath_ReportsItAndStillReturnsTheOthers()
    {
        _workspace.WriteFile("a.txt", "hello");

        var result = await TestToolContext.InvokeAsync(
            new ReadManyFilesTool(), _workspace, """{"paths":["a.txt","missing.txt","../secret.txt"]}""");

        Assert.True(result.Success, result.Error);
        var lines = Lines(result.Output);
        Assert.Contains("hello", lines);
        Assert.Contains("=== missing.txt ===", lines);
        Assert.Contains(lines, line => line.StartsWith("ERROR(NotFound)"));
        Assert.Contains("=== ../secret.txt ===", lines);
        Assert.Contains(lines, line => line.StartsWith("ERROR(PermissionDenied)"));
    }

    [Fact]
    public async Task ReadManyFiles_TotalOverLimit_IsTruncatedAndSaysSo()
    {
        _workspace.WriteFile("a.txt", new string('x', 500));
        _workspace.WriteFile("b.txt", new string('y', 500));

        var result = await TestToolContext.InvokeAsync(
            new ReadManyFilesTool(), _workspace, """{"paths":["a.txt","b.txt"],"max_total_chars":600}""");

        Assert.True(result.Success, result.Error);
        Assert.Contains("已截断", result.Output);
        Assert.True(result.Output.Count(character => character == 'y') < 500);
    }

    [Theory]
    [InlineData("""{"paths":[]}""")]
    public async Task ReadManyFiles_NoPaths_IsInvalidArguments(string argumentsJson)
    {
        var result = await TestToolContext.InvokeAsync(new ReadManyFilesTool(), _workspace, argumentsJson);

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
    }

    [Fact]
    public async Task ReadManyFiles_MoreThanTwentyPaths_IsInvalidArguments()
    {
        var paths = string.Join(",", Enumerable.Range(0, 21).Select(index => $"\"f{index}.txt\""));

        var result = await TestToolContext.InvokeAsync(new ReadManyFilesTool(), _workspace, $$"""{"paths":[{{paths}}]}""");

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
    }

    [Fact]
    public async Task ReadManyFiles_ContentExactlyFillsTheLimit_IsNotMarkedTruncated()
    {
        _workspace.WriteFile("a.txt", new string('x', 10));

        var result = await TestToolContext.InvokeAsync(
            new ReadManyFilesTool(), _workspace, """{"paths":["a.txt"],"max_total_chars":10}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("=== a.txt ===\n" + new string('x', 10), result.Output);
    }

    [Fact]
    public async Task ReadManyFiles_FileFillsTheLimit_LaterFilesAreNotRead()
    {
        _workspace.WriteFile("a.txt", new string('x', 10));
        _workspace.WriteFile("b.txt", "second");

        var result = await TestToolContext.InvokeAsync(
            new ReadManyFilesTool(), _workspace, """{"paths":["a.txt","b.txt"],"max_total_chars":10}""");

        Assert.True(result.Success, result.Error);
        Assert.Contains("已截断", result.Output);
        Assert.DoesNotContain("second", result.Output);
    }

    [Theory]
    [InlineData("""{"paths":["a.txt"],"max_total_chars":0}""")]
    [InlineData("""{"paths":["a.txt"],"max_total_chars":-5}""")]
    public async Task ReadManyFiles_NonPositiveLimit_IsInvalidArguments(string argumentsJson)
    {
        _workspace.WriteFile("a.txt", "x");

        var result = await TestToolContext.InvokeAsync(new ReadManyFilesTool(), _workspace, argumentsJson);

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Contains("max_total_chars", result.Error);
    }

    [Theory]
    [InlineData("""{"path":".","max_entries":0}""")]
    [InlineData("""{"path":".","max_entries":-1}""")]
    public async Task ListDir_NonPositiveMaxEntries_IsInvalidArguments(string argumentsJson)
    {
        _workspace.WriteFile("a.txt", "x");

        var result = await TestToolContext.InvokeAsync(new ListDirTool(), _workspace, argumentsJson);

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Contains("max_entries", result.Error);
    }
}
