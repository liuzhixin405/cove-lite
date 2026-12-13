using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-42")]
[Trait("Card", "L-07")]
public class AC42_ReplaceTextToolTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly ReplaceTextTool _tool = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task Replace_TextOccursOnce_IsReplaced()
    {
        _workspace.WriteFile("a.cs", "int foo = 1;\nint baz = 2;\n");

        var result = await TestToolContext.InvokeAsync(_tool, _workspace, """{"path":"a.cs","old":"foo","new":"bar"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("int bar = 1;\nint baz = 2;\n", _workspace.ReadFile("a.cs"));
        Assert.Equal(["a.cs"], result.AffectedFiles);
    }

    [Fact]
    public async Task Replace_TextNotFound_IsNotFoundAndFileUnchanged()
    {
        _workspace.WriteFile("a.cs", "abc");

        var result = await TestToolContext.InvokeAsync(_tool, _workspace, """{"path":"a.cs","old":"zzz","new":"y"}""");

        Assert.Equal(ToolErrorKind.NotFound, result.ErrorKind);
        Assert.Equal("abc", _workspace.ReadFile("a.cs"));
    }

    [Fact]
    public async Task Replace_TextOccursTwice_IsInvalidArgumentsMentioningTheCount()
    {
        _workspace.WriteFile("a.cs", "foo foo");

        var result = await TestToolContext.InvokeAsync(_tool, _workspace, """{"path":"a.cs","old":"foo","new":"bar"}""");

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Contains("2", result.Error);
        Assert.Equal("foo foo", _workspace.ReadFile("a.cs"));
    }

    [Fact]
    public async Task Replace_EmptyOld_IsInvalidArguments()
    {
        _workspace.WriteFile("a.cs", "abc");

        var result = await TestToolContext.InvokeAsync(_tool, _workspace, """{"path":"a.cs","old":"","new":"y"}""");

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
    }

    [Fact]
    public async Task Replace_FileWithCrLf_KeepsCrLfEvenWhenOldAndNewUseLf()
    {
        File.WriteAllBytes(_workspace.PathOf("a.txt"), "one\r\ntwo\r\nthree\r\n"u8.ToArray());

        var result = await TestToolContext.InvokeAsync(_tool, _workspace, """{"path":"a.txt","old":"one\ntwo","new":"uno\ndos"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("uno\r\ndos\r\nthree\r\n", File.ReadAllText(_workspace.PathOf("a.txt")));
    }

    [Fact]
    public async Task Replace_MissingFile_IsNotFound()
    {
        var result = await TestToolContext.InvokeAsync(_tool, _workspace, """{"path":"nope.cs","old":"a","new":"b"}""");

        Assert.Equal(ToolErrorKind.NotFound, result.ErrorKind);
    }

    [Fact]
    public async Task Replace_PathOutsideWorkspace_IsPermissionDenied()
    {
        var result = await TestToolContext.InvokeAsync(_tool, _workspace, """{"path":"../a.cs","old":"a","new":"b"}""");

        Assert.Equal(ToolErrorKind.PermissionDenied, result.ErrorKind);
    }

    [Fact]
    public async Task Replace_FileWithUtf8Bom_KeepsTheBom()
    {
        var original = new byte[] { 0xEF, 0xBB, 0xBF }.Concat("abc\r\ndef"u8.ToArray()).ToArray();
        File.WriteAllBytes(_workspace.PathOf("bom.txt"), original);

        var result = await TestToolContext.InvokeAsync(_tool, _workspace, """{"path":"bom.txt","old":"abc","new":"xyz"}""");

        Assert.True(result.Success, result.Error);
        var expected = new byte[] { 0xEF, 0xBB, 0xBF }.Concat("xyz\r\ndef"u8.ToArray()).ToArray();
        Assert.Equal(expected, File.ReadAllBytes(_workspace.PathOf("bom.txt")));
    }

    [Fact]
    public async Task Replace_FileWithoutBom_DoesNotGetOne()
    {
        File.WriteAllBytes(_workspace.PathOf("plain.txt"), "abc"u8.ToArray());

        await TestToolContext.InvokeAsync(_tool, _workspace, """{"path":"plain.txt","old":"abc","new":"xyz"}""");

        Assert.Equal("xyz"u8.ToArray(), File.ReadAllBytes(_workspace.PathOf("plain.txt")));
    }

    [Fact]
    public async Task Replace_EmptyOldAndMissingFile_ReportsInvalidArgumentsFirst()
    {
        var result = await TestToolContext.InvokeAsync(_tool, _workspace, """{"path":"nope.cs","old":"","new":"b"}""");

        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
    }
}
