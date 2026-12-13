namespace AgentDemo.Tests.TestSupport;

/// <summary>
/// A temporary directory used as the agent workspace. It lives under a GUID-named folder in the temp
/// directory and is deleted on dispose. Never lists the temp directory itself (it may not be listable).
/// </summary>
public sealed class TempWorkspace : IDisposable
{
    /// <summary>Creates the directory.</summary>
    public TempWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), "agentdemo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    /// <summary>Absolute path of the workspace.</summary>
    public string Root { get; }

    /// <summary>Absolute path of a workspace-relative path (uses the platform separator).</summary>
    public string PathOf(string relativePath) =>
        Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Writes a file, creating parent directories.</summary>
    public void WriteFile(string relativePath, string content)
    {
        var fullPath = PathOf(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    /// <summary>Reads a file as text.</summary>
    public string ReadFile(string relativePath) => File.ReadAllText(PathOf(relativePath));

    /// <summary>Whether a file or directory exists.</summary>
    public bool Exists(string relativePath) =>
        File.Exists(PathOf(relativePath)) || Directory.Exists(PathOf(relativePath));

    /// <summary>Deletes the workspace; failures are ignored.</summary>
    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
