using System.Globalization;
using System.Text.Json;

namespace AgentDemo.Core.A2a;

/// <summary>
/// The tasks of the A2A server, in memory (card L-69). Every method works on copies, so a caller cannot change a stored task, and
/// is safe to call from several threads. At most <see cref="MaximumStoredTasks"/> tasks are kept: when a new task would exceed
/// it, the finished tasks with the oldest status are forgotten first (running tasks are never forgotten).
/// </summary>
public sealed class A2aTaskStore
{
    /// <summary>The page size of <see cref="List"/> when the request gives none.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>The largest page size a request may ask for.</summary>
    public const int MaximumPageSize = 100;

    /// <summary>The most tasks the store keeps (see the class remarks).</summary>
    public const int MaximumStoredTasks = 1000;

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, A2aTask> _tasks = new(StringComparer.Ordinal);

    /// <summary>Creates an empty store; <paramref name="timeProvider"/> gives the status timestamps.</summary>
    public A2aTaskStore(TimeProvider timeProvider)
    {
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    /// Creates a task in state <c>TASK_STATE_SUBMITTED</c> with the message as its first history entry; the context id is the
    /// message's, or a new one.
    /// </summary>
    public A2aTask Create(A2aMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_gate)
        {
            var id = NewId();
            var contextId = message.ContextId ?? NewId();
            var copy = Clone(message);
            copy.TaskId = id;
            copy.ContextId = contextId;
            var task = new A2aTask
            {
                Id = id,
                ContextId = contextId,
                Status = new A2aTaskStatus { State = A2aTaskState.Submitted, Timestamp = _time.GetUtcNow() },
                Artifacts = [],
                History = [copy]
            };
            _tasks[id] = task;
            ForgetOldFinishedTasks();
            return Snapshot(task, null, true);
        }
    }

    /// <summary>
    /// The task, with at most <paramref name="historyLength"/> of its newest history entries (0: none; <c>null</c>: all), or
    /// <c>null</c> when there is no such task. A negative length throws <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    public A2aTask? TryGet(string id, int? historyLength)
    {
        if (historyLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(historyLength));
        }

        lock (_gate)
        {
            return _tasks.TryGetValue(id, out var task) ? Snapshot(task, historyLength, true) : null;
        }
    }

    /// <summary>
    /// Moves the task to <paramref name="next"/> with a new status timestamp. A move the task's life cycle does not allow throws
    /// <see cref="InvalidOperationException"/>; an unknown id throws <see cref="A2aException"/> with <see cref="A2aErrorCodes.TaskNotFound"/>.
    /// </summary>
    public A2aTask Transition(string id, A2aTaskState next, A2aMessage? statusMessage)
    {
        lock (_gate)
        {
            var task = Find(id);
            if (!Allowed(task.Status.State, next))
            {
                throw new InvalidOperationException($"任务不能从 {task.Status.State} 迁移到 {next}");
            }

            task.Status = new A2aTaskStatus
            {
                State = next,
                Message = statusMessage == null ? null : Clone(statusMessage),
                Timestamp = _time.GetUtcNow()
            };
            return Snapshot(task, null, true);
        }
    }

    /// <summary>Adds an artifact to the task.</summary>
    public void AddArtifact(string id, Artifact artifact)
    {
        lock (_gate)
        {
            (Find(id).Artifacts ??= []).Add(Clone(artifact));
        }
    }

    /// <summary>Adds a message to the history of a task that has not ended (an ended one throws <see cref="A2aException"/> -32004).</summary>
    public void AppendHistory(string id, A2aMessage message)
    {
        lock (_gate)
        {
            var task = Find(id);
            if (A2aTaskStates.IsTerminal(task.Status.State))
            {
                throw new A2aException(A2aErrorCodes.UnsupportedOperation, "任务已经结束，不能再追加消息");
            }

            var copy = Clone(message);
            copy.TaskId = task.Id;
            copy.ContextId = task.ContextId;
            (task.History ??= []).Add(copy);
        }
    }

    /// <summary>
    /// The tasks that match the filters, newest status first (ties by id), one page at a time. The page token of the response
    /// stands for the sort position of the last task of the page, and the next page starts after that position: a task whose
    /// status changes while a client pages moves to the front, but the pages it already passed neither repeat nor skip tasks.
    /// The last page has an empty token. A page size outside 1 to <see cref="MaximumPageSize"/> or a token this store did not
    /// write throws <see cref="ArgumentException"/>.
    /// </summary>
    public ListTasksResponse List(ListTasksRequest request)
    {
        var pageSize = request.PageSize ?? DefaultPageSize;
        if (pageSize is < 1 or > MaximumPageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "pageSize 必须是 1 到 100");
        }

        lock (_gate)
        {
            var matches = _tasks.Values
                .Where(task => request.ContextId == null || task.ContextId == request.ContextId)
                .Where(task => request.Status == null || task.Status.State == request.Status)
                .Where(task => request.StatusTimestampAfter == null || task.Status.Timestamp >= request.StatusTimestampAfter)
                .OrderByDescending(task => task.Status.Timestamp)
                .ThenBy(task => task.Id, StringComparer.Ordinal)
                .ToList();
            var start = 0;
            if (!string.IsNullOrEmpty(request.PageToken))
            {
                var (ticks, lastId) = ReadPageToken(request.PageToken);
                var firstAfter = matches.FindIndex(task => ComesAfter(task, ticks, lastId));
                start = firstAfter < 0 ? matches.Count : firstAfter;
            }

            var page = matches.Skip(start).Take(pageSize).ToList();
            var hasMore = start + page.Count < matches.Count;
            return new ListTasksResponse
            {
                Tasks = page.Select(task => Snapshot(task, request.HistoryLength, request.IncludeArtifacts == true)).ToList(),
                NextPageToken = hasMore ? WritePageToken(page[^1]) : "",
                PageSize = pageSize,
                TotalSize = matches.Count
            };
        }
    }

    /// <summary>
    /// Cancels a task that has not ended. <c>false</c> with <see cref="A2aErrorCodes.TaskNotFound"/> for an unknown id, or with
    /// <see cref="A2aErrorCodes.TaskNotCancelable"/> (and the task) for an ended one.
    /// </summary>
    public bool TryCancel(string id, out A2aTask? task, out int errorCode)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var stored))
            {
                task = null;
                errorCode = A2aErrorCodes.TaskNotFound;
                return false;
            }

            if (A2aTaskStates.IsTerminal(stored.Status.State))
            {
                task = Snapshot(stored, null, true);
                errorCode = A2aErrorCodes.TaskNotCancelable;
                return false;
            }

            stored.Status = new A2aTaskStatus { State = A2aTaskState.Canceled, Timestamp = _time.GetUtcNow() };
            task = Snapshot(stored, null, true);
            errorCode = 0;
            return true;
        }
    }

    private static bool Allowed(A2aTaskState from, A2aTaskState to) => from switch
    {
        A2aTaskState.Submitted => to is A2aTaskState.Working or A2aTaskState.Canceled or A2aTaskState.Rejected or A2aTaskState.Failed,
        A2aTaskState.Working => to is A2aTaskState.Completed or A2aTaskState.Failed or A2aTaskState.Canceled or A2aTaskState.InputRequired or A2aTaskState.AuthRequired,
        A2aTaskState.InputRequired or A2aTaskState.AuthRequired => to is A2aTaskState.Working or A2aTaskState.Canceled or A2aTaskState.Failed,
        _ => false
    };

    /// <summary>Forgets finished tasks, oldest status first, while the store holds more than <see cref="MaximumStoredTasks"/>.</summary>
    private void ForgetOldFinishedTasks()
    {
        var excess = _tasks.Count - MaximumStoredTasks;
        if (excess <= 0)
        {
            return;
        }

        var oldestFinished = _tasks.Values
            .Where(task => A2aTaskStates.IsTerminal(task.Status.State))
            .OrderBy(task => task.Status.Timestamp)
            .Take(excess)
            .Select(task => task.Id)
            .ToList();
        foreach (var id in oldestFinished)
        {
            _tasks.Remove(id);
        }
    }

    /// <summary>Whether <paramref name="task"/> sorts after the position (status time, id) of a page token.</summary>
    private static bool ComesAfter(A2aTask task, long ticks, string lastId)
    {
        var taskTicks = SortTicks(task);
        return taskTicks < ticks || (taskTicks == ticks && string.CompareOrdinal(task.Id, lastId) > 0);
    }

    private static string WritePageToken(A2aTask task) =>
        SortTicks(task).ToString(CultureInfo.InvariantCulture) + ":" + task.Id;

    /// <summary>The status time as sort key; the store always sets it, a missing one would sort as the oldest.</summary>
    private static long SortTicks(A2aTask task) => (task.Status.Timestamp ?? DateTimeOffset.MinValue).UtcTicks;

    private static (long Ticks, string LastId) ReadPageToken(string token)
    {
        var separator = token.IndexOf(':');
        if (separator <= 0
            || separator == token.Length - 1
            || !long.TryParse(token.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
        {
            throw new ArgumentException("未知的 pageToken", nameof(token));
        }

        return (ticks, token[(separator + 1)..]);
    }

    private A2aTask Find(string id) =>
        _tasks.TryGetValue(id, out var task) ? task : throw new A2aException(A2aErrorCodes.TaskNotFound, $"没有这个任务：{id}");

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static A2aTask Snapshot(A2aTask task, int? historyLength, bool includeArtifacts)
    {
        var copy = Clone(task);
        if (!includeArtifacts)
        {
            copy.Artifacts = null;
        }

        if (historyLength == 0)
        {
            copy.History = null;
        }
        else if (historyLength > 0 && copy.History != null)
        {
            copy.History = copy.History.TakeLast(historyLength.Value).ToList();
        }

        return copy;
    }
}
