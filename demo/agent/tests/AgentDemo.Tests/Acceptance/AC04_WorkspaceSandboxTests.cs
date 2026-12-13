using AgentDemo.Core.Tools;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-04")]
[Trait("Card", "C-04")]
public class AC04_WorkspaceSandboxTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly WorkspacePathResolver _resolver;

    public AC04_WorkspaceSandboxTests()
    {
        _resolver = new WorkspacePathResolver(_workspace.Root);
    }

    public void Dispose() => _workspace.Dispose();

    [Theory]
    [InlineData("src/a.txt")]
    [InlineData("./src/../src/a.txt")]
    [InlineData("a.txt")]
    public void TryResolve_PathInsideWorkspace_ReturnsAbsolutePath(string input)
    {
        var allowed = _resolver.TryResolve(input, out var fullPath, out var error);

        Assert.True(allowed, error);
        Assert.StartsWith(_resolver.Root, fullPath);
        Assert.Equal("", error);
    }

    [Fact]
    public void TryResolve_AbsolutePathInsideWorkspace_IsAllowed()
    {
        var inside = Path.Combine(_resolver.Root, "x", "y.txt");

        Assert.True(_resolver.TryResolve(inside, out var fullPath, out _));
        Assert.Equal(inside, fullPath);
    }

    [Theory]
    [InlineData("../x.txt")]
    [InlineData("src/../../x.txt")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData("/etc/passwd")]
    [InlineData(@"\\server\share\x")]
    [InlineData("//server/share/x")]
    [InlineData("a.txt:stream")]
    [InlineData("CON")]
    [InlineData("sub/nul.txt")]
    [InlineData("a<b.txt")]
    [InlineData("")]
    [InlineData("   ")]
    public void TryResolve_DangerousPath_IsDeniedWithMessage(string input)
    {
        var allowed = _resolver.TryResolve(input, out var fullPath, out var error);

        Assert.False(allowed);
        Assert.Equal("", fullPath);
        Assert.NotEqual("", error);
    }

    [Fact]
    public void TryResolve_SiblingDirectoryWithSamePrefix_IsDenied()
    {
        var sibling = _resolver.Root + "-other";

        Assert.False(_resolver.TryResolve(Path.Combine(sibling, "a.txt"), out _, out _));
    }

    [Fact]
    public void TryResolve_JunctionPointingOutside_IsDenied()
    {
        using var outside = new TempWorkspace();
        outside.WriteFile("secret.txt", "s");
        var linkPath = _workspace.PathOf("link");

        if (!TryCreateDirectoryLink(linkPath, outside.Root))
        {
            // Creating links needs privileges on some machines; the other tests still cover the sandbox.
            return;
        }

        Assert.False(_resolver.TryResolve("link/secret.txt", out _, out var error));
        Assert.Contains("链接", error);
    }

    [Fact]
    public void TryResolve_JunctionPointingInside_IsAllowed()
    {
        _workspace.WriteFile("real/a.txt", "a");
        var linkPath = _workspace.PathOf("alias");

        if (!TryCreateDirectoryLink(linkPath, _workspace.PathOf("real")))
        {
            return;
        }

        Assert.True(_resolver.TryResolve("alias/a.txt", out _, out var error), error);
    }

    [Fact]
    public void ToRelative_UsesForwardSlashes()
    {
        _resolver.TryResolve("src/deep/a.txt", out var fullPath, out _);

        Assert.Equal("src/deep/a.txt", _resolver.ToRelative(fullPath));
    }

    private static bool TryCreateDirectoryLink(string linkPath, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, target);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return TryCreateJunction(linkPath, target);
        }
    }

    private static bool TryCreateJunction(string linkPath, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var startInfo = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(linkPath);
        startInfo.ArgumentList.Add(target);

        using var process = System.Diagnostics.Process.Start(startInfo)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0;
    }
}
