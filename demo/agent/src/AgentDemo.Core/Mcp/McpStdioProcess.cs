using System.Diagnostics;
using AgentDemo.Core.Configuration;

namespace AgentDemo.Core.Mcp;

/// <summary>
/// A child process that speaks MCP on its standard input and output (chapter 10, stdio transport). The process is started from the
/// configured command and arguments, never through a shell. Its standard error is passed to a log callback line by line.
/// </summary>
public sealed class McpStdioProcess : IAsyncDisposable
{
    /// <summary>How long <see cref="DisposeAsync"/> waits for the server to end after its input is closed, before it ends the process tree.</summary>
    public static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);

    private readonly Process _process;
    private int _disposed;

    private McpStdioProcess(Process process)
    {
        _process = process;
        ProcessId = process.Id;
    }

    /// <summary>The stream to read the server's messages from (its standard output).</summary>
    public Stream Output => _process.StandardOutput.BaseStream;

    /// <summary>The stream to write messages to (its standard input).</summary>
    public Stream Input => _process.StandardInput.BaseStream;

    /// <summary>
    /// Starts the server described by <paramref name="options"/> in <paramref name="workingDirectory"/>. The environment variables of the
    /// options are added to the environment of this process. <paramref name="log"/> gets every line of standard error.
    /// </summary>
    /// <exception cref="InvalidOperationException">The program cannot be started.</exception>
    public static McpStdioProcess Start(McpServerOptions options, string workingDirectory, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(log);
        if (string.IsNullOrWhiteSpace(options.Command))
        {
            throw new InvalidOperationException("MCP 服务器没有配置 Command");
        }

        var startInfo = new ProcessStartInfo(options.Command)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in options.Args)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in options.Env)
        {
            startInfo.Environment[name] = value;
        }

        var process = new Process { StartInfo = startInfo };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data != null)
            {
                log(eventArgs.Data);
            }
        };

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            process.Dispose();
            throw new InvalidOperationException($"无法启动 MCP 服务器 {options.Command}：{exception.Message}", exception);
        }

        process.BeginErrorReadLine();
        return new McpStdioProcess(process);
    }

    /// <summary>The id of the server process (also after it ended).</summary>
    public int ProcessId { get; }

    /// <summary>Whether the process is still running (false once this object is disposed).</summary>
    public bool IsRunning => Volatile.Read(ref _disposed) == 0 && !_process.HasExited;

    /// <summary>Waits until the process has ended (or the token is cancelled).</summary>
    public Task WaitForExitAsync(CancellationToken cancellationToken) => _process.WaitForExitAsync(cancellationToken);

    /// <summary>Closes the standard input (the signal to stop), waits up to five seconds, then ends the process and its children.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        try
        {
            _process.StandardInput.Close();
        }
        catch (IOException)
        {
            // Already closed by the other side.
        }

        using var wait = new CancellationTokenSource(ShutdownWait);
        try
        {
            await _process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync(CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                // The process ended on its own at the same moment.
            }
        }

        _process.Dispose();
    }
}
