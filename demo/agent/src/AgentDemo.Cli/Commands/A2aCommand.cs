using System.Text.Json;
using AgentDemo.Core.A2a;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;

namespace AgentDemo.Cli.Commands;

/// <summary>The <c>a2a</c> command: serves this agent to others, reads an Agent Card, and sends a message to a remote agent (chapter 15).</summary>
internal static class A2aCommand
{
    public const string AgentName = "AgentDemo";

    /// <summary>The time the client waits for a remote task to end.</summary>
    public static readonly TimeSpan PollTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The wait between two questions about a remote task.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    public static async Task<int> RunAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        if (arguments.SubCommand == "serve")
        {
            return await ServeAsync(session, cancellationToken);
        }

        if (!Uri.TryCreate(arguments.Operands[0], UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
        {
            await session.Output.WriteLineAsync($"不是 http 或 https 地址：{arguments.Operands[0]}");
            return CliApp.ExitUsageError;
        }

        return arguments.SubCommand == "card"
            ? await ShowCardAsync(session, address, cancellationToken)
            : await SendAsync(session, address, arguments.Task!, cancellationToken);
    }

    /// <summary>
    /// Whether the exception means the remote agent could not be reached or answered wrongly: A2A errors, HTTP errors, and an
    /// HTTP request that timed out (a <see cref="TaskCanceledException"/> although the user did not cancel).
    /// </summary>
    private static bool IsRemoteFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is A2aException or HttpRequestException
        || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    public static A2aClient CreateClient(CliSession session, HttpClient httpClient, string? apiKey) =>
        new(httpClient, apiKey, PollInterval, PollTimeout, Task.Delay, session.Dependencies.Time);

    private static async Task<int> ServeAsync(CliSession session, CancellationToken cancellationToken)
    {
        var options = session.Options.A2a;
        var publicBaseUrl = options.ListenPrefix.TrimEnd('/');
        // The remote caller gets what the card promises and nothing more: without AllowedTools the backend would have every tool,
        // writing and running commands included, with approvals asked at the server's console.
        var exposed = RemoteCallerTools.Select(session.Dependencies.Tools);
        var card = AgentCardBuilder.Build(options, publicBaseUrl, exposed, "1.0");
        var backend = new LlmAgent(
            new LlmAgentOptions
            {
                Name = AgentName,
                Description = options.Description,
                RolePrompt = options.Description,
                AllowedTools = exposed.Select(tool => tool.Name).ToList(),
                UserId = session.UserId
            },
            session.Runtime);
        var audit = new AuditLog(Path.Combine(session.DataDirectory, CliSessionBuilder.AuditFileName), session.Dependencies.Time);

        await using var server = new A2aServer(options, card, backend, new A2aTaskStore(session.Dependencies.Time), audit, message => session.Output.WriteLine(message));
        try
        {
            server.Start();
        }
        catch (InvalidOperationException exception)
        {
            await session.Output.WriteLineAsync(exception.Message);
            return CliApp.ExitUsageError;
        }

        await session.Output.WriteLineAsync($"A2A 服务器已启动：{publicBaseUrl}（按 Ctrl+C 停止）");
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C is the normal way to stop the server.
        }

        await session.Output.WriteLineAsync("A2A 服务器已停止");
        return CliApp.ExitSuccess;
    }

    private static async Task<int> ShowCardAsync(CliSession session, Uri address, CancellationToken cancellationToken)
    {
        using var httpClient = new HttpClient();
        try
        {
            var card = await CreateClient(session, httpClient, session.Options.A2a.ApiKey).GetAgentCardAsync(address, cancellationToken);
            await session.Output.WriteLineAsync(JsonSerializer.Serialize(card, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return CliApp.ExitSuccess;
        }
        catch (Exception exception) when (IsRemoteFailure(exception, cancellationToken))
        {
            await session.Output.WriteLineAsync($"读不到 Agent Card：{exception.Message}");
            return CliApp.ExitTaskNotCompleted;
        }
    }

    private static async Task<int> SendAsync(CliSession session, Uri address, string text, CancellationToken cancellationToken)
    {
        using var httpClient = new HttpClient();
        var client = CreateClient(session, httpClient, session.Options.A2a.ApiKey);
        try
        {
            var card = await client.GetAgentCardAsync(address, cancellationToken);
            var remote = new RemoteAgent(client, card);
            var outcome = await remote.RunAsync(
                new AgentContext { Input = text, State = new SharedState(), Trace = session.Trace, Depth = 0 },
                cancellationToken);
            await session.Output.WriteLineAsync(outcome.Success ? outcome.Output : $"远程智能体没有完成：{outcome.Error ?? outcome.Output}");
            return outcome.Success ? CliApp.ExitSuccess : CliApp.ExitTaskNotCompleted;
        }
        catch (Exception exception) when (IsRemoteFailure(exception, cancellationToken))
        {
            await session.Output.WriteLineAsync($"发送失败：{exception.Message}");
            return CliApp.ExitTaskNotCompleted;
        }
    }
}
