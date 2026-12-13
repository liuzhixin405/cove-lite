using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace AgentDemo.Core.Goals;

/// <summary>
/// Starts a command from an argument list, never through a shell (chapter 18: no model-written text reaches a shell).
/// The executable is looked up in <c>PATH</c> only, not in the working directory, so a file named <c>dotnet.exe</c>
/// in the workspace is never run by accident.
/// </summary>
public sealed class ProcessCommandRunner : ICommandRunner
{
    /// <summary>The most characters kept of each output stream.</summary>
    public const int MaxOutputCharacters = 64 * 1024;

    /// <summary>Appended to an output that was cut.</summary>
    public const string TruncationMarker = "\n…（输出已截断）";

    private static readonly TimeSpan OutputDrainLimit = TimeSpan.FromSeconds(2);

    /// <inheritdoc />
    public async Task<CommandResult> RunAsync(
        IReadOnlyList<string> argv,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argv);
        if (argv.Count == 0 || string.IsNullOrWhiteSpace(argv[0]))
        {
            throw new ArgumentException("argv 不能为空", nameof(argv));
        }

        if (!Directory.Exists(workingDirectory))
        {
            throw new InvalidOperationException($"工作目录不存在：{workingDirectory}");
        }

        var executable = ResolveExecutable(argv[0], workingDirectory);
        using var process = new Process { StartInfo = CreateStartInfo(executable, argv, workingDirectory) };
        try
        {
            process.Start();
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException($"无法启动 {argv[0]}：{exception.Message}", exception);
        }

        process.StandardInput.Close();
        var standardOut = ReadLimitedAsync(process.StandardOutput);
        var standardError = ReadLimitedAsync(process.StandardError);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException)
        {
            KillProcessTree(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            timedOut = true;
        }

        var output = await WaitForOutputAsync(standardOut);
        var error = await WaitForOutputAsync(standardError);
        return new CommandResult(timedOut ? -1 : process.ExitCode, output, error, timedOut);
    }

    private static ProcessStartInfo CreateStartInfo(string executable, IReadOnlyList<string> argv, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        for (var index = 1; index < argv.Count; index++)
        {
            startInfo.ArgumentList.Add(argv[index]);
        }

        return startInfo;
    }

    /// <summary>
    /// Finds <paramref name="name"/> in <c>PATH</c>; a name with a directory part is used as it is. A bare name is looked up
    /// without its extension (with the extensions of <c>PATHEXT</c> on Windows, in that order), the way <c>CommandPolicy</c>
    /// compares names: <c>dotnet.exe</c> is looked up as <c>dotnet</c>, so in a directory with both it finds <c>dotnet.com</c> or
    /// <c>dotnet.exe</c>, whichever extension comes first in <c>PATHEXT</c>; <c>git.sh</c> is looked up as <c>git</c>, never as a
    /// different program called <c>git.sh</c>.
    /// </summary>
    private static string ResolveExecutable(string name, string workingDirectory)
    {
        if (name.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
        {
            return name;
        }

        var nameWithoutExtension = Path.GetFileNameWithoutExtension(name.Trim());

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        var workingFullPath = Path.GetFullPath(workingDirectory).TrimEnd(Path.DirectorySeparatorChar);

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IsUsableDirectory(directory, workingFullPath))
            {
                continue;
            }

            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, nameWithoutExtension + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new InvalidOperationException($"找不到可执行文件：{name}");
    }

    private static bool IsUsableDirectory(string directory, string workingFullPath)
    {
        try
        {
            var fullPath = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
            return !string.Equals(fullPath, workingFullPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Reads the whole stream (so the child never blocks on a full pipe) but keeps only the first characters.</summary>
    private static async Task<string> ReadLimitedAsync(StreamReader reader)
    {
        var kept = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
        {
            var room = MaxOutputCharacters - kept.Length;
            if (room > 0)
            {
                kept.Append(buffer, 0, Math.Min(count, room));
            }

            truncated |= count > room;
        }

        return truncated ? kept + TruncationMarker : kept.ToString();
    }

    /// <summary>After a kill the pipes close at once; the limit only protects against a grandchild that keeps one open.</summary>
    private static async Task<string> WaitForOutputAsync(Task<string> reading)
    {
        var finished = await Task.WhenAny(reading, Task.Delay(OutputDrainLimit));
        return finished == reading ? await reading : "";
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process ended on its own between the timeout and the kill.
        }
    }
}
