namespace AgentDemo.Tests.TestSupport;

/// <summary>Directory links for tests: a symbolic link, or (when that needs privileges) a Windows junction.</summary>
public static class DirectoryLinks
{
    /// <summary>
    /// Creates the link or fails the test: a junction needs no privileges on Windows, nor does a symbolic link on Linux and
    /// macOS, so a test that needs a link never passes without having checked anything.
    /// </summary>
    public static void Create(string linkPath, string target)
    {
        if (!TryCreate(linkPath, target))
        {
            throw new InvalidOperationException($"无法创建目录链接 {linkPath} -> {target}");
        }
    }

    public static bool TryCreate(string linkPath, string target)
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
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(linkPath);
    }
}
