using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Memory;

/// <summary>Writes what happens in a run into the session (chapter 8) and reads the conversation back for the next run.</summary>
public sealed class SessionRecorder
{
    /// <summary>The author of the events that hold what the user wrote.</summary>
    public const string UserAuthor = "user";

    /// <summary>The author of the events that hold the answer of the agent.</summary>
    public const string AssistantAuthor = "assistant";

    /// <summary>The start of the author of the events that hold a tool result: <c>tool:&lt;name&gt;</c>.</summary>
    public const string ToolAuthorPrefix = "tool:";

    private readonly ISessionService _sessions;
    private readonly TimeProvider _time;

    /// <summary>Creates the recorder.</summary>
    public SessionRecorder(ISessionService sessions, TimeProvider time)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <summary>
    /// Appends, in this order: one event of the user with <paramref name="task"/>; one event per tool call of the result
    /// (<c>tool:&lt;name&gt;</c>, the preview of the observation); one event of the assistant with the final answer (when the run did not complete: the stop
    /// reason as <c>（运行未完成：&lt;status&gt; &lt;reason&gt;）</c>). Returns the session after the last event.
    /// </summary>
    public async Task<Session> RecordRunAsync(Session session, string task, RunResult result, CancellationToken cancellationToken)
    {
        session = await AppendAsync(session, UserAuthor, task, cancellationToken);
        foreach (var call in result.Trajectory)
        {
            session = await AppendAsync(session, ToolAuthorPrefix + call.Name, call.ObservationPreview, cancellationToken);
        }

        var answer = result.Status == RunStatus.Completed || result.FinalAnswer.Length > 0
            ? result.FinalAnswer
            : $"（运行未完成：{result.Status} {result.StopReason}）";
        return await AppendAsync(session, AssistantAuthor, answer, cancellationToken);
    }

    /// <summary>
    /// The conversation of the session as chat messages: the events of the user and of the assistant, in order, as <see cref="ChatRole.User"/> and
    /// <see cref="ChatRole.Assistant"/> messages (tool events are left out: the answer already says what they gave).
    /// </summary>
    public static IReadOnlyList<ChatMessage> ToMessages(Session session) =>
        session.Events
            .Where(item => item.Author is UserAuthor or AssistantAuthor)
            .Select(item => item.Author == UserAuthor ? ChatMessage.User(item.Content) : ChatMessage.Assistant(item.Content, []))
            .ToList();

    private Task<Session> AppendAsync(Session session, string author, string content, CancellationToken cancellationToken) =>
        _sessions.AppendEventAsync(
            session,
            new SessionEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                Author = author,
                Timestamp = _time.GetUtcNow(),
                Content = content
            },
            cancellationToken);
}
