using AgentDemo.Cli;
using AgentDemo.Core.Configuration;

namespace AgentDemo.Tests.TestSupport;

/// <summary>
/// Runs the command line in a temporary workspace with an optional replay script for the model, the way the replayed CLI tests do.
/// The script file is kept outside the workspace so that it does not show up in the workspace (for example in <c>git diff</c>).
/// </summary>
public sealed class ReplayCli : IDisposable
{
    private readonly string _scriptPath;
    private readonly AgentDemoOptions _options;

    /// <param name="options">The configuration of every run; <c>null</c> uses the defaults.</param>
    public ReplayCli(AgentDemoOptions? options = null)
    {
        _options = options ?? new AgentDemoOptions();
        _scriptPath = Path.GetFullPath(Path.Combine(Workspace.Root, "..", Path.GetFileName(Workspace.Root) + ".script.json"));
    }

    /// <summary>The temporary workspace (removed by <see cref="Dispose"/>).</summary>
    public TempWorkspace Workspace { get; } = new();

    /// <summary>The data directory of the agent inside the workspace (<c>Memory.DataDirectoryName</c>, <c>.agent</c> by default).</summary>
    public string DataDirectory => Path.Combine(Workspace.Root, _options.Memory.DataDirectoryName);

    /// <summary>Runs the command line; <paramref name="script"/> <c>null</c> runs without <c>--model-script</c>.</summary>
    public Task<(int ExitCode, string Output)> RunAsync(string? script, string input, params string[] args) =>
        RunAsync(script, input, CancellationToken.None, args);

    /// <summary>
    /// Runs the command line until it ends or <paramref name="cancellationToken"/> is cancelled (what Ctrl+C does, for a
    /// command such as <c>a2a serve</c> that runs until then).
    /// </summary>
    public async Task<(int ExitCode, string Output)> RunAsync(string? script, string input, CancellationToken cancellationToken, params string[] args)
    {
        var allArguments = args.Concat(["--workspace", Workspace.Root]).ToList();
        if (script != null)
        {
            File.WriteAllText(_scriptPath, script);
            allArguments.AddRange(["--model-script", _scriptPath]);
        }

        var output = new StringWriter();
        var app = new CliApp(new StringReader(input), output, _options, RepoPaths.PromptsDirectory);
        var exitCode = await app.RunAsync(allArguments.ToArray(), cancellationToken);
        return (exitCode, output.ToString());
    }

    public void Dispose()
    {
        File.Delete(_scriptPath);
        Workspace.Dispose();
    }
}
