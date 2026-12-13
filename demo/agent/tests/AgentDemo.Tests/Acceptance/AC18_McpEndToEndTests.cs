using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Mcp;
using AgentDemo.Core.Protocols;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-18 end to end: <c>AgentDemo.Cli mcp serve</c> as a real child process, driven by the agent's own MCP client (card C-21).</summary>
[Trait("AC", "AC-18")]
[Trait("Card", "C-21")]
public class AC18_McpEndToEndTests : IAsyncLifetime
{
    private readonly TempWorkspace _workspace = new();
    private readonly List<string> _serverLog = [];
    private McpStdioProcess _process = null!;
    private McpClient _client = null!;

    public async Task InitializeAsync()
    {
        File.WriteAllText(Path.Combine(_workspace.Root, "a.txt"), "工作区里的文件");
        var cliDll = Path.Combine(AppContext.BaseDirectory, "AgentDemo.Cli.dll");
        var server = new McpServerOptions { Command = "dotnet", Args = [cliDll, "mcp", "serve", "--workspace", _workspace.Root] };
        _process = McpStdioProcess.Start(server, _workspace.Root, line => { lock (_serverLog) { _serverLog.Add(line); } });
        var connection = new JsonRpcConnection(_process.Output, _process.Input, null, null, line => { lock (_serverLog) { _serverLog.Add(line); } });
        _client = new McpClient(connection, "test-client", "1.0", TimeSpan.FromSeconds(30));
        connection.Start();
        await _client.ConnectAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _process.DisposeAsync();
        _workspace.Dispose();
    }

    [Fact]
    public async Task TheServer_OffersOnlyReadOnlyTools_ThatDoNotNeedAPerson()
    {
        var names = (await _client.ListToolsAsync(CancellationToken.None)).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("calculator", names);
        Assert.Contains("read_file", names);
        Assert.Contains("list_dir", names);
        Assert.DoesNotContain("write_file", names);
        Assert.DoesNotContain("replace_text", names);
        Assert.DoesNotContain("run_command", names);
        // Standard input is the protocol channel: a tool that asks the person at the keyboard would read protocol messages.
        Assert.DoesNotContain("ask_user", names);
        Assert.DoesNotContain("escalate", names);
        // The local user's long-term memories are personal data.
        Assert.DoesNotContain("recall_memory", names);
        Assert.DoesNotContain("exit_loop", names);
    }

    [Fact]
    public async Task Calculator_Answers42()
    {
        var result = await _client.CallToolAsync("calculator", new JsonObject { ["expression"] = "6*7" }, CancellationToken.None);

        Assert.Contains("42", string.Concat(result.Content.Select(content => content.Text)));
    }

    [Fact]
    public async Task ReadFile_ReadsTheServersWorkspace()
    {
        var result = await _client.CallToolAsync("read_file", new JsonObject { ["path"] = "a.txt" }, CancellationToken.None);

        Assert.Contains("工作区里的文件", string.Concat(result.Content.Select(content => content.Text)));
    }

    [Fact]
    public async Task Disposing_LetsTheChildProcessEndByItself_BeforeTheForcedKill()
    {
        await _client.DisposeAsync();
        var processId = _process.ProcessId;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await _process.DisposeAsync();

        // DisposeAsync closes the server's input and waits ShutdownWait before it ends the process tree: ending clearly earlier
        // means the server saw the end of its input and stopped by itself.
        Assert.True(watch.Elapsed < McpStdioProcess.ShutdownWait - TimeSpan.FromSeconds(1), $"用了 {watch.Elapsed}");
        Assert.True(HasEnded(processId));
    }

    private static bool HasEnded(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true; // No process with this id any more.
        }
    }
}

/// <summary>AC-18: <c>mcp list</c> connects to the configured MCP servers and lists the tools the agent would get (card C-21).</summary>
[Trait("AC", "AC-18")]
[Trait("Card", "C-21")]
public class AC18_McpListCliTests : IDisposable
{
    private readonly AgentDemoOptions _options = new();
    private readonly ReplayCli _cli;

    public AC18_McpListCliTests()
    {
        _cli = new ReplayCli(_options);
    }

    public void Dispose()
    {
        _cli.Dispose();
    }

    private static McpServerOptions TheAgentItself(string workspace) => new()
    {
        Command = "dotnet",
        Args = [Path.Combine(AppContext.BaseDirectory, "AgentDemo.Cli.dll"), "mcp", "serve", "--workspace", workspace]
    };

    [Fact]
    public async Task List_ShowsTheToolsOfEachServer_AfterItsToolFilter()
    {
        var server = TheAgentItself(_cli.Workspace.Root);
        server.ToolFilter = ["calculator", "read_file"];
        _options.Mcp.Servers["self"] = server;

        var (exitCode, output) = await _cli.RunAsync(null, "", "mcp", "list");

        Assert.True(exitCode == AgentDemo.Cli.CliApp.ExitSuccess, output);
        Assert.Contains("self：2 个工具", output);
        Assert.Contains("calculator", output);
        Assert.Contains("read_file", output);
        Assert.DoesNotContain("list_dir", output);
    }

    [Fact]
    public async Task AnUnreachableServer_IsReported_AndTheExitCodeSaysSo()
    {
        _options.Mcp.Servers["self"] = TheAgentItself(_cli.Workspace.Root);
        _options.Mcp.Servers["broken"] = new McpServerOptions { Command = "no-such-program-for-mcp-list" };

        var (exitCode, output) = await _cli.RunAsync(null, "", "mcp", "list");

        Assert.Equal(AgentDemo.Cli.CliApp.ExitTaskNotCompleted, exitCode);
        Assert.Contains("broken：不可用", output);
        Assert.Contains("self：", output);
    }

    [Fact]
    public async Task WithoutServers_ListSaysSo()
    {
        var (exitCode, output) = await _cli.RunAsync(null, "", "mcp", "list");

        Assert.Equal(AgentDemo.Cli.CliApp.ExitSuccess, exitCode);
        Assert.Contains("没有配置 MCP 服务器", output);
    }
}
