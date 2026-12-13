using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-03")]
[Trait("Card", "L-05")]
public class AC03_LegacyToolAdapterTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly IReadOnlyDictionary<string, IAgentTool> _tools =
        LegacyToolAdapter.CreateDefaults().ToDictionary(tool => tool.Name);

    public void Dispose() => _workspace.Dispose();

    private Task<ToolResult> Run(string tool, string argumentsJson) =>
        TestToolContext.InvokeAsync(_tools[tool], _workspace, argumentsJson);

    [Fact]
    public void CreateDefaults_ExposesFiveToolsWithRisks()
    {
        Assert.Equal(["edit_lines", "note", "read_file", "search_files", "write_file"], _tools.Keys.Order());
        Assert.Equal(ToolRisk.ReadOnly, _tools["read_file"].Risk);
        Assert.Equal(ToolRisk.Write, _tools["write_file"].Risk);
        Assert.Equal(ToolRisk.Write, _tools["edit_lines"].Risk);
    }

    [Fact]
    public async Task ReadFile_WithRange_ReturnsOnlyThoseLines()
    {
        _workspace.WriteFile("a.txt", "x\ny\nz\n");

        var result = await Run("read_file", """{"path":"a.txt","start_line":2,"line_count":1}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("2: y", result.Output);
    }

    [Fact]
    public async Task ReadFile_OutsideWorkspace_IsPermissionDeniedAndLegacyToolIsNotCalled()
    {
        var result = await Run("read_file", """{"path":"../x"}""");

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.PermissionDenied, result.ErrorKind);
    }

    [Fact]
    public async Task ReadFile_MissingFile_IsNotFound()
    {
        var result = await Run("read_file", """{"path":"missing.txt"}""");

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.NotFound, result.ErrorKind);
    }

    [Fact]
    public async Task WriteFile_CreatesFileAndReportsRelativeAffectedPath()
    {
        var result = await Run("write_file", """{"path":"sub/b.txt","content":"hi"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("hi", _workspace.ReadFile("sub/b.txt"));
        Assert.Equal(["sub/b.txt"], result.AffectedFiles);
    }

    [Fact]
    public async Task EditLines_ReplaceMode_ReplacesTheRange()
    {
        _workspace.WriteFile("a.txt", "x\ny\nz\n");

        var result = await Run("edit_lines", """{"path":"a.txt","start":2,"end":2,"content":"Y"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal(["x", "Y", "z"], File.ReadAllLines(_workspace.PathOf("a.txt")).ToList());
        Assert.Equal(["a.txt"], result.AffectedFiles);
    }

    [Fact]
    public async Task EditLines_InsertMode_InsertsAfterTheLine()
    {
        _workspace.WriteFile("a.txt", "x\nz\n");

        var result = await Run("edit_lines", """{"path":"a.txt","after":1,"content":"y"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal(["x", "y", "z"], File.ReadAllLines(_workspace.PathOf("a.txt")).ToList());
    }

    [Theory]
    [InlineData("""{"path":"a.txt","content":"Y"}""")]
    [InlineData("""{"path":"a.txt","content":"Y","start":1,"end":1,"after":1}""")]
    public async Task EditLines_NeitherOrBothModes_IsInvalidArguments(string argumentsJson)
    {
        _workspace.WriteFile("a.txt", "x\n");

        var result = await Run("edit_lines", argumentsJson);

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Contains("start", result.Error);
    }

    [Fact]
    public async Task SearchFiles_WithoutPath_SearchesWorkspaceRootAndReturnsRelativePaths()
    {
        _workspace.WriteFile("src/a.cs", "one\nfoo bar\n");

        var result = await Run("search_files", """{"pattern":"foo"}""");

        Assert.True(result.Success, result.Error);
        Assert.Contains("src/a.cs:2: foo bar", result.Output);
        Assert.DoesNotContain(_workspace.Root, result.Output);
    }

    [Theory]
    [InlineData(".agent/checkpoints/run1/a.cs")]
    [InlineData(".git/objects/a")]
    [InlineData("bin/Debug/a.txt")]
    [InlineData("obj/a.txt")]
    public async Task SearchFiles_SkipsTheDirectoriesListDirHides(string hiddenFile)
    {
        _workspace.WriteFile("src/a.cs", "foo now\n");
        _workspace.WriteFile(hiddenFile, "foo old backup\n");

        var result = await Run("search_files", """{"pattern":"foo"}""");

        Assert.True(result.Success, result.Error);
        Assert.Contains("src/a.cs:1: foo now", result.Output);
        Assert.DoesNotContain("foo old backup", result.Output);
    }

    [Fact]
    public async Task SearchFiles_PathOutsideWorkspace_IsPermissionDenied()
    {
        var result = await Run("search_files", """{"pattern":"x","path":"../.."}""");

        Assert.Equal(ToolErrorKind.PermissionDenied, result.ErrorKind);
    }

    [Fact]
    public async Task Note_RecordsTheNote()
    {
        var result = await Run("note", """{"content":"remember this"}""");

        Assert.True(result.Success, result.Error);
        Assert.Contains("remember this", result.Output);
    }

    [Fact]
    public async Task LegacyFailure_BecomesFailedResultWithMessage()
    {
        _workspace.WriteFile("a.txt", "x\n");

        var result = await Run("edit_lines", """{"path":"a.txt","start":5,"end":6,"content":"Y"}""");

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.Failed, result.ErrorKind);
        Assert.Contains("Invalid range", result.Error);
    }

    [Theory]
    [InlineData("write_file", """{"path":"a.txt","content":5}""", "content")]
    [InlineData("read_file", """{"path":"a.txt","start_line":"2"}""", "start_line")]
    [InlineData("read_file", """{"path":"a.txt","line_count":1.5}""", "line_count")]
    [InlineData("edit_lines", """{"path":"a.txt","content":"x","start":"1","end":1}""", "start")]
    [InlineData("search_files", """{"pattern":7}""", "pattern")]
    [InlineData("read_file", """{"path":42}""", "path")]
    public async Task WrongArgumentType_IsInvalidArgumentsNamingTheParameter(string tool, string argumentsJson, string parameter)
    {
        _workspace.WriteFile("a.txt", "x\ny\n");

        var result = await Run(tool, argumentsJson);

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Contains($"'{parameter}'", result.Error);
        Assert.Equal("x\ny\n", _workspace.ReadFile("a.txt"));
    }

    [Theory]
    [InlineData("read_file", """{}""")]
    [InlineData("write_file", """{"content":"x"}""")]
    [InlineData("edit_lines", """{"content":"x","start":1,"end":1}""")]
    public async Task MissingPath_IsInvalidArguments(string tool, string argumentsJson)
    {
        var result = await Run(tool, argumentsJson);

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Contains("'path'", result.Error);
    }

    [Fact]
    public async Task SearchFiles_BackslashesInMatchedText_AreKeptOnlyThePathIsNormalised()
    {
        _workspace.WriteFile("sub/a.cs", "var path = @\"C:\\temp\\x\";\n");

        var result = await Run("search_files", """{"pattern":"temp"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("sub/a.cs:1: var path = @\"C:\\temp\\x\";", result.Output.Trim());
    }
}
