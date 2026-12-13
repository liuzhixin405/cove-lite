using System.Runtime.InteropServices;
using System.Text;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>
/// Defects of the tools found in the second review (2026-12-13): the data directory reached through a link to the workspace or
/// an 8.3 short name, a data directory that is the workspace itself, and line endings in <c>replace_text</c> and <c>edit_lines</c>.
/// </summary>
[Trait("AC", "AC-04")]
[Trait("Card", "C-26")]
public class AC04_ToolSecondReviewFixesTests : IDisposable
{
    private const string DataDirectoryName = "agent-data";

    private readonly TempWorkspace _workspace = new();
    private readonly IReadOnlyDictionary<string, IAgentTool> _legacyTools =
        LegacyToolAdapter.CreateDefaults().ToDictionary(tool => tool.Name);

    public void Dispose() => _workspace.Dispose();

    private string DataDirectory => Path.Combine(_workspace.Root, DataDirectoryName);

    private WorkspacePathResolver Resolver() => new(_workspace.Root, DataDirectory);

    /// <summary>A context like the runtime's; the data directory has a name that is not hidden anyway, so only the protection hides it.</summary>
    private ToolContext Context() => new()
    {
        WorkspaceRoot = _workspace.Root,
        Paths = Resolver(),
        RunId = "test-run",
        State = new SharedState(),
        User = new FakeUserInteraction(),
        Trace = NullTraceSink.Instance,
        DataDirectory = DataDirectory
    };

    private Task<ToolResult> Run(IAgentTool tool, string argumentsJson) =>
        tool.InvokeAsync(ToolArguments.Parse(argumentsJson), Context(), CancellationToken.None);

    private Task<ToolResult> RunLegacy(string toolName, string argumentsJson) => Run(_legacyTools[toolName], argumentsJson);

    private void WriteBytes(string relativePath, string text) =>
        File.WriteAllBytes(_workspace.PathOf(relativePath), Encoding.UTF8.GetBytes(text));

    private string ReadExactText(string relativePath) => Encoding.UTF8.GetString(File.ReadAllBytes(_workspace.PathOf(relativePath)));

    /// <summary>Creates <c>mirror</c>, a link to the workspace root itself, with the data directory holding a secret.</summary>
    private void CreateMirrorOfTheWorkspace()
    {
        _workspace.WriteFile(DataDirectoryName + "/memory.json", "secret-word");
        DirectoryLinks.Create(_workspace.PathOf("mirror"), _workspace.Root);
    }

    [Fact]
    public void TheDataDirectory_ThroughALinkToTheWorkspaceRoot_IsDenied()
    {
        CreateMirrorOfTheWorkspace();

        var allowed = Resolver().TryResolve($"mirror/{DataDirectoryName}/memory.json", out _, out var error);

        Assert.False(allowed);
        Assert.Contains("数据目录", error);
    }

    [Fact]
    public async Task ListDir_ThroughALinkToTheWorkspaceRoot_HidesTheDataDirectory()
    {
        CreateMirrorOfTheWorkspace();

        _workspace.WriteFile("src/a.txt", "");

        var result = await Run(new ListDirTool(), """{"path":"mirror"}""");

        Assert.True(result.Success, result.Error);
        Assert.Contains("src/", result.Output);
        Assert.DoesNotContain(DataDirectoryName, result.Output);
    }

    [Fact]
    public async Task SearchFiles_ThroughALinkToTheWorkspaceRoot_SkipsTheDataDirectory()
    {
        CreateMirrorOfTheWorkspace();

        _workspace.WriteFile("a.txt", "secret-word");

        var result = await RunLegacy("search_files", """{"pattern":"secret-word","path":"mirror"}""");

        Assert.True(result.Success, result.Error);
        Assert.Contains("a.txt", result.Output);
        Assert.DoesNotContain("memory.json", result.Output);
    }

    [Fact]
    public void TheDataDirectory_ByItsShortName_IsDenied()
    {
        // Temporary directories often have no 8.3 names; the system volume's "Program Files\Common Files" usually has one
        // (COMMON~1). Only read: nothing is created there.
        var workspaceRoot = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var protectedDirectory = Path.Combine(workspaceRoot, "Common Files");
        var shortName = Directory.Exists(protectedDirectory) ? ShortNames.Of(protectedDirectory) : null;
        if (shortName == null || string.Equals(shortName, "Common Files", StringComparison.OrdinalIgnoreCase))
        {
            // Not Windows, or 8.3 names are switched off on this volume: there is no other name to check.
            return;
        }

        var resolver = new WorkspacePathResolver(workspaceRoot, protectedDirectory);

        var allowed = resolver.TryResolve(shortName + "/some-file.txt", out _, out var error);

        Assert.False(allowed);
        Assert.Contains("数据目录", error);
        Assert.True(resolver.TryResolve("some-file.txt", out _, out _));
    }

    [Fact]
    public void ALinkToALinkThatLeadsOutside_IsDenied()
    {
        using var outside = new TempWorkspace();
        outside.WriteFile("secret.txt", "secret-word");
        DirectoryLinks.Create(_workspace.PathOf("first"), outside.Root);
        DirectoryLinks.Create(_workspace.PathOf("second"), _workspace.PathOf("first"));

        var allowed = Resolver().TryResolve("second/secret.txt", out _, out var error);

        Assert.False(allowed);
        Assert.Contains("工作区之外", error);
    }

    [Fact]
    public void ALinkToAPlaceThatDoesNotExist_IsDenied()
    {
        // Writing through it would create its target, wherever that is. (On Windows the dangling junction counts as existing
        // and cannot be opened; on Linux and macOS it counts as missing and is recognised as a link: refused either way.)
        using var outside = new TempWorkspace();
        var target = Path.Combine(outside.Root, "removed-later");
        Directory.CreateDirectory(target);
        DirectoryLinks.Create(_workspace.PathOf("dangling"), target);

        Directory.Delete(target);

        var allowed = Resolver().TryResolve("dangling/new.txt", out _, out var error);

        Assert.False(allowed);
        Assert.Contains("链接", error);
    }

    [Fact]
    public void AWorkspaceAtTheRootOfADrive_AllowsItsFiles()
    {
        var driveRoot = Path.GetPathRoot(_workspace.Root)!;
        var resolver = new WorkspacePathResolver(driveRoot);

        var allowed = resolver.TryResolve("some-file-that-need-not-exist.txt", out var fullPath, out var error);

        Assert.True(allowed, error);
        Assert.Equal(Path.Combine(driveRoot, "some-file-that-need-not-exist.txt"), fullPath);
    }

    [Fact]
    public async Task SearchFiles_InAWorkspaceReachedThroughALink_GivesWorkspacePaths_AndSkipsTheDataDirectory()
    {
        using var linkParent = new TempWorkspace();
        var linkedRoot = Path.Combine(linkParent.Root, "linked-workspace");
        DirectoryLinks.Create(linkedRoot, _workspace.Root);

        _workspace.WriteFile("a.txt", "secret-word");
        _workspace.WriteFile(DataDirectoryName + "/memory.json", "secret-word");
        var context = new ToolContext
        {
            WorkspaceRoot = linkedRoot,
            Paths = new WorkspacePathResolver(linkedRoot, Path.Combine(linkedRoot, DataDirectoryName)),
            RunId = "test-run",
            State = new SharedState(),
            User = new FakeUserInteraction(),
            Trace = NullTraceSink.Instance,
            DataDirectory = Path.Combine(linkedRoot, DataDirectoryName)
        };

        var result = await _legacyTools["search_files"].InvokeAsync(
            ToolArguments.Parse("""{"pattern":"secret-word"}"""), context, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains("a.txt", result.Output);
        Assert.DoesNotContain(_workspace.Root, result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(linkedRoot, result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("memory.json", result.Output);
    }

    [Fact]
    public async Task ListDir_HidesTheHiddenDirectoriesWhateverTheirCase()
    {
        _workspace.WriteFile(".GIT/config", "");
        _workspace.WriteFile("Bin/a.dll", "");
        _workspace.WriteFile("src/a.cs", "");

        var result = await Run(new ListDirTool(), """{"path":"."}""");

        Assert.True(result.Success, result.Error);
        Assert.Contains("src/", result.Output);
        Assert.DoesNotContain(".GIT", result.Output);
        Assert.DoesNotContain("Bin", result.Output);
    }

    [Fact]
    public async Task SearchFiles_WithTheWorkspaceWrittenInAnotherCase_GivesPathsRelativeToIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            // Only Windows paths ignore case.
            return;
        }

        _workspace.WriteFile("sub/a.txt", "secret-word");
        var differentCase = Path.Combine(_workspace.Root, "sub").ToLowerInvariant();

        var result = await RunLegacy(
            "search_files",
            new System.Text.Json.Nodes.JsonObject { ["pattern"] = "secret-word", ["path"] = differentCase }.ToJsonString());

        Assert.True(result.Success, result.Error);
        Assert.Contains("sub/a.txt:1:", result.Output);
        Assert.DoesNotContain(differentCase, result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ADataDirectoryThatIsALinkToAMissingPlace_StillProtectsItsPath_AndTheResolverIsCreated()
    {
        using var outside = new TempWorkspace();
        var target = Path.Combine(outside.Root, "removed-later");
        Directory.CreateDirectory(target);
        DirectoryLinks.Create(DataDirectory, target);
        Directory.Delete(target);

        var resolver = Resolver();

        Assert.False(resolver.TryResolve(DataDirectoryName + "/memory.json", out _, out _));
        Assert.True(resolver.TryResolve("a.txt", out _, out var error), error);
    }

    [Fact]
    public void AnExistingFileWithAPathLongerThan260Characters_IsAllowed()
    {
        var deepDirectory = _workspace.Root;
        while (deepDirectory.Length < 300)
        {
            deepDirectory = Path.Combine(deepDirectory, "a-fairly-long-directory-name");
        }

        Directory.CreateDirectory(deepDirectory);
        var deepFile = Path.Combine(deepDirectory, "file.txt");
        File.WriteAllText(deepFile, "text");

        var allowed = Resolver().TryResolve(deepFile, out var fullPath, out var error);

        Assert.True(allowed, error);
        Assert.Equal(deepFile, fullPath);
    }

    [Fact]
    public async Task SearchFiles_InAWorkspaceAtTheRootOfADrive_GivesPathsRelativeToIt()
    {
        var driveRoot = Path.GetPathRoot(_workspace.Root)!;
        _workspace.WriteFile("a.txt", "secret-word");
        var searchPath = Path.GetRelativePath(driveRoot, _workspace.Root);
        var context = new ToolContext
        {
            WorkspaceRoot = driveRoot,
            Paths = new WorkspacePathResolver(driveRoot),
            RunId = "test-run",
            State = new SharedState(),
            User = new FakeUserInteraction(),
            Trace = NullTraceSink.Instance,
            DataDirectory = Path.Combine(_workspace.Root, DataDirectoryName)
        };

        var result = await _legacyTools["search_files"].InvokeAsync(
            ToolArguments.Parse(new System.Text.Json.Nodes.JsonObject { ["pattern"] = "secret-word", ["path"] = searchPath }.ToJsonString()),
            context,
            CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains(searchPath.Replace('\\', '/') + "/a.txt", result.Output);
        Assert.DoesNotContain(driveRoot, result.Output);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    public void ADataDirectoryThatIsTheWorkspaceOrAParent_IsRejected(string dataDirectoryName)
    {
        Assert.Throws<ArgumentException>(() => new WorkspacePathResolver(_workspace.Root, dataDirectoryName));
    }

    [Fact]
    public async Task ReplaceText_OldWithoutALineBreak_NewGetsTheLineEndingOfTheLineFound()
    {
        WriteBytes("windows.txt", "a\r\nb\r\nc\r\n");
        WriteBytes("unix.txt", "a\nb\nc\n");

        var windowsResult = await Run(new ReplaceTextTool(), """{"path":"windows.txt","old":"b","new":"b1\nb2"}""");
        var unixResult = await Run(new ReplaceTextTool(), """{"path":"unix.txt","old":"b","new":"b1\r\nb2"}""");

        Assert.True(windowsResult.Success, windowsResult.Error);
        Assert.True(unixResult.Success, unixResult.Error);
        Assert.Equal("a\r\nb1\r\nb2\r\nc\r\n", ReadExactText("windows.txt"));
        Assert.Equal("a\nb1\nb2\nc\n", ReadExactText("unix.txt"));
    }

    [Fact]
    public async Task ReplaceText_OldWithTheMixedLineBreaksOfTheFile_IsFound_AndNewStaysAsWritten()
    {
        WriteBytes("mixed.txt", "a\r\nb\nc\n");

        var result = await Run(new ReplaceTextTool(), """{"path":"mixed.txt","old":"a\r\nb\nc","new":"x\r\ny\nz"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("x\r\ny\nz\n", ReadExactText("mixed.txt"));
    }

    [Fact]
    public async Task EditLines_DeletingTheLastLineOfAFileWithoutFinalNewline_KeepsTheFileWithoutOne()
    {
        WriteBytes("a.txt", "one\r\ntwo");

        var result = await RunLegacy("edit_lines", """{"path":"a.txt","content":"","start":2,"end":2}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("one", ReadExactText("a.txt"));
    }

    [Fact]
    public async Task EditLines_InsertingNothingAfterALastLineWithoutNewline_LeavesTheFileAsItWas()
    {
        WriteBytes("a.txt", "one\ntwo");

        var result = await RunLegacy("edit_lines", """{"path":"a.txt","content":"","after":2}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("one\ntwo", ReadExactText("a.txt"));
    }

    /// <summary>The Windows 8.3 short name of an existing file or directory.</summary>
    private static class ShortNames
    {
        /// <summary>The short form of the last component of <paramref name="path"/>; <c>null</c> when not on Windows or on failure.</summary>
        public static string? Of(string path)
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            var buffer = new StringBuilder(1024);
            var length = GetShortPathNameW(path, buffer, (uint)buffer.Capacity);
            if (length == 0 || length >= buffer.Capacity)
            {
                return null;
            }

            return Path.GetFileName(buffer.ToString());
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetShortPathNameW(string longPath, StringBuilder shortPath, uint bufferLength);
    }
}
