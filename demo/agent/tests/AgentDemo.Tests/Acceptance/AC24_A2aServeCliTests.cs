using System.Text.Json.Nodes;
using AgentDemo.Core.A2a;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>
/// AC-24: <c>a2a serve</c> gives a remote caller what its Agent Card promises: the read-only tools, without those that need the
/// local person or the local user's memories (final review, 2026-12-13: the backend had every tool, writing ones included).
/// </summary>
[Trait("AC", "AC-24")]
[Trait("Card", "C-22")]
public class AC24_A2aServeCliTests : IDisposable
{
    private static readonly string[] NeverOffered = ["write_file", "edit_lines", "replace_text", "run_command", "ask_user", "escalate", "recall_memory", "exit_loop"];

    private readonly LocalModelCli _local = new();

    public void Dispose() => _local.Dispose();

    private static A2aClient CreateClient(HttpClient httpClient) =>
        new(httpClient, null, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30), Task.Delay, TimeProvider.System);

    /// <summary>Reads the card until the server answers (it starts in the background), at most 20 seconds.</summary>
    private static async Task<AgentCard> WaitForCardAsync(A2aClient client, Uri baseUrl, Task serving)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            try
            {
                return await client.GetAgentCardAsync(baseUrl, CancellationToken.None);
            }
            catch (HttpRequestException) when (DateTime.UtcNow < deadline && !serving.IsCompleted)
            {
                await Task.Delay(100);
            }
        }
    }

    /// <summary>
    /// Runs <c>a2a serve</c> on a free local port, waits for its card and runs <paramref name="check"/>, then stops the server.
    /// When a parallel test took the port in between, the command ends at once (it cannot listen): then another port is tried.
    /// </summary>
    private async Task ServeAsync(Func<A2aClient, AgentCard, Task> check)
    {
        using var httpClient = new HttpClient();
        var client = CreateClient(httpClient);
        for (var attempt = 1; ; attempt++)
        {
            var baseUrl = $"http://127.0.0.1:{LocalA2aServers.FreePort()}";
            _local.Options.A2a.ListenPrefix = baseUrl + "/";
            using var stop = new CancellationTokenSource();
            var serving = _local.Cli.RunAsync(null, "", stop.Token, "a2a", "serve");
            AgentCard card;
            try
            {
                card = await WaitForCardAsync(client, new Uri(baseUrl), serving);
            }
            catch (HttpRequestException) when (serving.IsCompleted && attempt < 5)
            {
                await serving;
                continue;
            }

            try
            {
                await check(client, card);
                return;
            }
            finally
            {
                stop.Cancel();
                await serving;
            }
        }
    }

    [Fact]
    public async Task ARemoteCaller_DoesNotGetTheToolsOfTheConfiguredMcpServers()
    {
        // Second review (2026-12-13): a2a serve started the configured MCP servers and offered their read-only tools to remote
        // callers; the servers belong to the local user, and "read-only" is only the server's own hint.
        _local.Options.Mcp.Servers["self"] = new AgentDemo.Core.Configuration.McpServerOptions
        {
            Command = "dotnet",
            Args = [Path.Combine(AppContext.BaseDirectory, "AgentDemo.Cli.dll"), "mcp", "serve", "--workspace", _local.Cli.Workspace.Root]
        };

        await ServeAsync(async (client, card) =>
        {
            var task = await client.SendMessageAsync(card, "列出工作区", null, returnImmediately: false, CancellationToken.None);

            Assert.Equal(A2aTaskState.Completed, task.Status.State);
            var offeredToTheModel = _local.Server.RequestBodies[0]["tools"]!.AsArray()
                .Select(tool => tool!["function"]!["name"]!.GetValue<string>())
                .ToList();
            Assert.Contains("read_file", offeredToTheModel);
            Assert.DoesNotContain(offeredToTheModel, name => name.StartsWith("mcp__", StringComparison.Ordinal));
            Assert.DoesNotContain(card.Skills, skill => skill.Id.StartsWith("mcp__", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task ARemoteCaller_GetsOnlyTheToolsTheCardPromises()
    {
        await ServeAsync(async (client, card) =>
        {
            var task = await client.SendMessageAsync(card, "列出工作区", null, returnImmediately: false, CancellationToken.None);

            Assert.Equal(A2aTaskState.Completed, task.Status.State);
            var offeredToTheModel = _local.Server.RequestBodies[0]["tools"]!.AsArray()
                .Select(tool => tool!["function"]!["name"]!.GetValue<string>())
                .ToList();
            Assert.Contains("read_file", offeredToTheModel);
            foreach (var name in NeverOffered)
            {
                Assert.DoesNotContain(name, offeredToTheModel);
            }
        });
    }
}
