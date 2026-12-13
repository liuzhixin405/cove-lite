using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Prioritization;

namespace AgentDemo.Core.Tools.Builtin;

/// <summary>
/// Keeps the task queue in <c>tasks.json</c> inside the data directory. Every operation loads the file, changes the queue and
/// writes the file back (to a <c>.tmp</c> file first, then moved over the real one), so several processes and restarts see the
/// same tasks. A file that is not valid JSON of the expected shape throws <see cref="InvalidDataException"/> with the path.
/// </summary>
public sealed class TaskStore
{
    private static readonly object FileLock = new();

    private readonly string _filePath;
    private readonly TimeProvider _timeProvider;

    /// <summary>The file name inside the data directory.</summary>
    public const string FileName = "tasks.json";

    /// <summary>Creates the store for <c>&lt;dataDirectory&gt;/tasks.json</c>.</summary>
    public TaskStore(string dataDirectory, TimeProvider timeProvider)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            throw new ArgumentException("Data directory cannot be blank.", nameof(dataDirectory));
        }

        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _filePath = Path.Combine(dataDirectory, FileName);
    }

    /// <summary>
    /// Loads the queue, lets <paramref name="change"/> work on it, saves it and returns what <paramref name="change"/> returned.
    /// Nothing is saved when <paramref name="change"/> throws. The calls of one store run one at a time. A missing file is an empty queue.
    /// </summary>
    public T Update<T>(Func<TaskQueue, T> change)
    {
        lock (FileLock)
        {
            string json = File.Exists(_filePath) ? File.ReadAllText(_filePath) : "[]";
            TaskQueue queue = new TaskQueue(_timeProvider);
            queue.Load(DeserializeTasks(json));
            T result = change(queue);
            SaveTasks(queue);
            return result;
        }
    }

    /// <summary>Loads the queue without saving.</summary>
    public T Read<T>(Func<TaskQueue, T> read)
    {
        lock (FileLock)
        {
            string json = File.Exists(_filePath) ? File.ReadAllText(_filePath) : "[]";
            TaskQueue queue = new TaskQueue(_timeProvider);
            queue.Load(DeserializeTasks(json));
            return read(queue);
        }
    }

    private IReadOnlyList<WorkItem> DeserializeTasks(string json)
    {
        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            };
            var storedTasks = JsonSerializer.Deserialize<List<TaskDto>>(json, options);
            if (storedTasks is null)
            {
                throw new InvalidDataException($"任务文件损坏：{_filePath}：根不是数组");
            }

            var items = new List<WorkItem>();
            foreach (var storedTask in storedTasks)
            {
                items.Add(new WorkItem
                {
                    Id = storedTask.Id ?? throw new InvalidDataException($"任务文件损坏：{_filePath}：缺少 id"),
                    Description = storedTask.Description ?? throw new InvalidDataException($"任务文件损坏：{_filePath}：缺少 description"),
                    Priority = storedTask.Priority,
                    Importance = storedTask.Importance,
                    Effort = storedTask.Effort,
                    Deadline = storedTask.Deadline,
                    DependsOn = storedTask.DependsOn ?? (IReadOnlyList<string>)Array.Empty<string>(),
                    Status = storedTask.Status,
                    AssignedTo = storedTask.AssignedTo ?? "worker-a"
                });
            }

            return items;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidDataException($"任务文件损坏：{_filePath}：{exception.Message}", exception);
        }
    }

    private void SaveTasks(TaskQueue queue)
    {
        var storedTasks = queue.List().Select(item => new TaskDto
        {
            Id = item.Id,
            Description = item.Description,
            Priority = item.Priority,
            Importance = item.Importance,
            Effort = item.Effort,
            Deadline = item.Deadline,
            DependsOn = item.DependsOn,
            Status = item.Status,
            AssignedTo = item.AssignedTo
        }).ToList();

        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        string json = JsonSerializer.Serialize(storedTasks, options);
        string? directory = Path.GetDirectoryName(_filePath);
        if (directory is not null && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = _filePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _filePath, overwrite: true);
    }

    private sealed class TaskDto
    {
        public string? Id { get; set; }
        public string? Description { get; set; }
        public Priority Priority { get; set; }
        public int Importance { get; set; }
        public int Effort { get; set; }
        public DateTimeOffset? Deadline { get; set; }
        public IReadOnlyList<string>? DependsOn { get; set; }
        public WorkStatus Status { get; set; }
        public string? AssignedTo { get; set; }
    }
}

/// <summary>Shared helpers of the four task tools and of the <c>tasks</c> command.</summary>
public static class TaskToolSupport
{
    /// <summary>The line that describes a task: <c>TASK-001 [P0] 紧急修复登录失败（worker-a，Open）</c>.</summary>
    public static string FormatLine(WorkItem item)
    {
        return $"{item.Id} [{item.Priority}] {item.Description}（{item.AssignedTo}，{item.Status}）";
    }

    /// <summary>Tries to parse a priority string (P0, P1, P2, case-insensitive).</summary>
    public static bool TryParsePriority(string text, out Priority priority)
    {
        string trimmed = text.Trim();
        if (string.Equals(trimmed, "P0", StringComparison.OrdinalIgnoreCase))
        {
            priority = Priority.P0;
            return true;
        }

        if (string.Equals(trimmed, "P1", StringComparison.OrdinalIgnoreCase))
        {
            priority = Priority.P1;
            return true;
        }

        if (string.Equals(trimmed, "P2", StringComparison.OrdinalIgnoreCase))
        {
            priority = Priority.P2;
            return true;
        }

        priority = default;
        return false;
    }
}

/// <summary><c>task_create {"description","priority","deadline","depends_on"}</c>: adds a task and returns its line.</summary>
public sealed class TaskCreateTool : IAgentTool
{
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the tool.</summary>
    public TaskCreateTool(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <inheritdoc />
    public string Name => "task_create";

    /// <inheritdoc />
    public string Description => "Adds a task to the task list. The priority (P0, P1, P2) is guessed from the description when not given.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "description":{"type":"string","description":"what to do"},
          "priority":{"type":"string","enum":["P0","P1","P2"],"description":"optional; P0 is the most urgent"},
          "deadline":{"type":"string","description":"optional ISO 8601 date or date and time"},
          "depends_on":{"type":"array","items":{"type":"string"},"description":"optional ids of tasks that must be done first"}},
         "required":["description"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.Write;

    /// <summary>
    /// Uses <c>context.DataDirectory</c> for the store. <c>priority</c> that is not <c>P0</c>, <c>P1</c> or <c>P2</c> (ignoring
    /// case), a <c>deadline</c> that is not a date, or a blank description is <c>InvalidArguments</c>; a dependency that does
    /// not exist is <c>NotFound</c>. Success returns <see cref="TaskToolSupport.FormatLine"/> of the new task.
    /// </summary>
    public Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        string description = arguments.GetRequiredString("description");
        if (string.IsNullOrWhiteSpace(description))
        {
                return Task.FromResult(ToolResult.Fail(ToolErrorKind.InvalidArguments, "description 不能为空"));
        }

        string? priorityText = arguments.GetOptionalString("priority");
        Priority? priority = null;
        if (priorityText is not null)
        {
            if (!TaskToolSupport.TryParsePriority(priorityText, out Priority parsed))
            {
                return Task.FromResult(ToolResult.Fail(ToolErrorKind.InvalidArguments, "优先级必须是 P0、P1、P2 之一"));
            }

            priority = parsed;
        }

        string? deadlineText = arguments.GetOptionalString("deadline");
        DateTimeOffset? deadline = null;
        if (deadlineText is not null)
        {
            if (!DateTimeOffset.TryParse(deadlineText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsedDeadline))
            {
                return Task.FromResult(ToolResult.Fail(ToolErrorKind.InvalidArguments, $"截止时间格式不对：{deadlineText}"));
            }

            deadline = parsedDeadline;
        }

        IReadOnlyList<string> dependsOn = arguments.GetStringList("depends_on");
        var store = new TaskStore(context.DataDirectory, _timeProvider);
        try
        {
            WorkItem item = store.Update(queue => queue.Create(description, priority, deadline, dependsOn));
            return Task.FromResult(ToolResult.Ok(TaskToolSupport.FormatLine(item)));
        }
        catch (KeyNotFoundException exception)
        {
            return Task.FromResult(ToolResult.Fail(ToolErrorKind.NotFound, exception.Message));
        }
    }
}

/// <summary><c>task_set_priority {"id","priority"}</c>.</summary>
public sealed class TaskSetPriorityTool : IAgentTool
{
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the tool.</summary>
    public TaskSetPriorityTool(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <inheritdoc />
    public string Name => "task_set_priority";

    /// <inheritdoc />
    public string Description => "Changes the priority of a task (P0 is the most urgent).";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "id":{"type":"string","description":"task id such as TASK-001"},
          "priority":{"type":"string","enum":["P0","P1","P2"]}},
         "required":["id","priority"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.Write;

    /// <summary>
    /// A priority that is not P0, P1 or P2 is <c>InvalidArguments</c> with the message <c>优先级必须是 P0、P1、P2 之一</c>; an unknown id is
    /// <c>NotFound</c>. Success returns the task's line.
    /// </summary>
    public Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        string id = arguments.GetRequiredString("id");
        string priorityText = arguments.GetRequiredString("priority");
        if (!TaskToolSupport.TryParsePriority(priorityText, out Priority priority))
        {
            return Task.FromResult(ToolResult.Fail(ToolErrorKind.InvalidArguments, "优先级必须是 P0、P1、P2 之一"));
        }

        var store = new TaskStore(context.DataDirectory, _timeProvider);
        try
        {
            WorkItem item = store.Update(queue => queue.SetPriority(id, priority));
            return Task.FromResult(ToolResult.Ok(TaskToolSupport.FormatLine(item)));
        }
        catch (KeyNotFoundException exception)
        {
            return Task.FromResult(ToolResult.Fail(ToolErrorKind.NotFound, exception.Message));
        }
    }
}

/// <summary><c>task_assign {"id","worker"}</c>.</summary>
public sealed class TaskAssignTool : IAgentTool
{
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the tool.</summary>
    public TaskAssignTool(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <inheritdoc />
    public string Name => "task_assign";

    /// <inheritdoc />
    public string Description => "Gives a task to a worker.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "id":{"type":"string","description":"task id such as TASK-001"},
          "worker":{"type":"string","description":"name of the worker"}},
         "required":["id","worker"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.Write;

    /// <summary>A blank worker is <c>InvalidArguments</c>; an unknown id is <c>NotFound</c>. Success returns the task's line.</summary>
    public Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        string id = arguments.GetRequiredString("id");
        string worker = arguments.GetRequiredString("worker");
        if (string.IsNullOrWhiteSpace(worker))
        {
            return Task.FromResult(ToolResult.Fail(ToolErrorKind.InvalidArguments, "worker 不能为空"));
        }

        var store = new TaskStore(context.DataDirectory, _timeProvider);
        try
        {
            WorkItem item = store.Update(queue => queue.Assign(id, worker));
            return Task.FromResult(ToolResult.Ok(TaskToolSupport.FormatLine(item)));
        }
        catch (KeyNotFoundException exception)
        {
            return Task.FromResult(ToolResult.Fail(ToolErrorKind.NotFound, exception.Message));
        }
    }
}

/// <summary><c>task_list {}</c>: all tasks, the one to do next first.</summary>
public sealed class TaskListTool : IAgentTool
{
    private readonly TimeProvider _timeProvider;

    /// <summary>The result when there is no task.</summary>
    public const string NoTasksText = "没有任务";

    /// <summary>Creates the tool.</summary>
    public TaskListTool(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <inheritdoc />
    public string Name => "task_list";

    /// <inheritdoc />
    public string Description => "Lists all tasks in the order they should be done.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""{"type":"object","properties":{}}""")!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.ReadOnly;

    /// <summary>One <see cref="TaskToolSupport.FormatLine"/> line per task in the order of <c>TaskQueue.List()</c>, or <see cref="NoTasksText"/>.</summary>
    public Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var store = new TaskStore(context.DataDirectory, _timeProvider);
        IReadOnlyList<WorkItem> items = store.Read(queue => queue.List());
        if (items.Count == 0)
        {
            return Task.FromResult(ToolResult.Ok(NoTasksText));
        }

        string output = string.Join("\n", items.Select(item => TaskToolSupport.FormatLine(item)));
        return Task.FromResult(ToolResult.Ok(output));
    }
}
