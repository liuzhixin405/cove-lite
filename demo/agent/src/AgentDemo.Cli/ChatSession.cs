using AgentDemo.Core.Llm;
using AgentDemo.Core.Memory;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Cli;

/// <summary>One chat: the session on disk, the messages the next turn sees, and the facts that are stored when the chat ends.</summary>
internal sealed class ChatSession
{
    /// <summary>The application name of the sessions.</summary>
    public const string AppName = "agentdemo";

    private readonly CliSession _cli;
    private readonly SessionRecorder _recorder;
    private Session _session;
    private IReadOnlyList<ChatMessage> _history;

    private ChatSession(CliSession cli, Session session)
    {
        _cli = cli;
        _session = session;
        _recorder = new SessionRecorder(cli.Sessions, cli.Dependencies.Time);
        _history = SessionRecorder.ToMessages(session);
    }

    /// <summary>Starts a new session, or opens the one with <paramref name="sessionId"/>; <c>null</c> when there is none with that id.</summary>
    public static async Task<ChatSession?> OpenAsync(CliSession cli, string? sessionId, CancellationToken cancellationToken)
    {
        Session? session;
        if (sessionId == null)
        {
            session = await cli.Sessions.CreateAsync(AppName, cli.UserId, null, cancellationToken);
        }
        else
        {
            session = await cli.Sessions.GetAsync(AppName, cli.UserId, sessionId, cancellationToken);
        }

        if (session == null)
        {
            return null;
        }

        cli.CurrentState = await cli.Sessions.GetStateAsync(session, cancellationToken);
        await cli.Output.WriteLineAsync($"会话：{session.Id}");
        return new ChatSession(cli, session);
    }

    /// <summary>
    /// Runs one line of the chat, writes it into the session and keeps what the next line needs to see. A line that the input
    /// guard refused (<see cref="RunResult.TaskRefused"/>; not a plan that stopped at a refused step) does not reach later turns: the history stays as it was, and the session
    /// (which a resumed chat and the memory extraction read) gets <see cref="CliApp.BlockedChatLineText"/> instead of the line.
    /// </summary>
    public async Task<RunResult> RunTurnAsync(CliArguments arguments, string line, CancellationToken cancellationToken)
    {
        var request = new RunRequest { Task = line, PriorMessages = _history };
        var result = await _cli.RunOnceAsync(arguments, request, cancellationToken);
        var taskWasRefused = result.TaskRefused;
        if (!taskWasRefused)
        {
            _history = ChatHistory.After(line, result);
        }

        _session = await _recorder.RecordRunAsync(_session, taskWasRefused ? CliApp.BlockedChatLineText : line, result, cancellationToken);
        _cli.CurrentState = await _cli.Sessions.GetStateAsync(_session, cancellationToken);
        return result;
    }

    /// <summary>
    /// Stores the long-term facts of the conversation (when it had any turn). A replayed run does not store any: its script has no reply for the
    /// extractor's model call.
    /// </summary>
    public async Task FinishAsync(CancellationToken cancellationToken)
    {
        if (_session.Events.Count == 0 || _cli.Replay != null)
        {
            return;
        }

        var extractor = new MemoryExtractor(
            _cli.Model("fast"),
            _cli.Memory,
            _cli.Prompts,
            _cli.Trace,
            Guid.NewGuid().ToString("N")[..12]);
        int stored;
        try
        {
            stored = await extractor.ExtractAndStoreAsync(_session.Events, _cli.UserId, cancellationToken);
        }
        catch (ModelCallException exception)
        {
            // The conversation is over and its session is saved; a failing extraction must not turn the exit into an error.
            await _cli.Output.WriteLineAsync($"[警告] 没能整理长期记忆：{exception.Message}");
            return;
        }

        if (stored > 0)
        {
            await _cli.Output.WriteLineAsync($"已记住 {stored} 条长期记忆");
        }
    }
}
