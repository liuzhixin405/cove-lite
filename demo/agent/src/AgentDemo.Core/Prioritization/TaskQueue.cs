namespace AgentDemo.Core.Prioritization;

/// <summary>A list of tasks that always knows which one to do next (chapter 20, prioritisation and dynamic re-ordering). Not thread-safe.</summary>
public sealed class TaskQueue
{
    /// <summary>The worker that gets a task when none is named.</summary>
    public const string DefaultWorker = "worker-a";

    /// <summary>Creates an empty queue; <paramref name="timeProvider"/> gives "now" for the deadline bonus.</summary>
    public TaskQueue(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _items = new List<WorkItem>();
        _highestNumber = 0;
    }

    /// <summary>
    /// Adds an open task with the next id: <c>TASK-</c> and a number of at least three digits, one more than the highest
    /// number in the queue (<c>TASK-001</c> for the first). The priority is <paramref name="priority"/> or, when <c>null</c>,
    /// <see cref="PriorityScorer.InferPriority"/>; the worker is <see cref="DefaultWorker"/>. A blank description throws
    /// <see cref="ArgumentException"/>; a dependency on an id that is not in the queue throws <see cref="KeyNotFoundException"/>.
    /// </summary>
    public WorkItem Create(string description, Priority? priority = null, DateTimeOffset? deadline = null, IReadOnlyList<string>? dependsOn = null)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            throw new ArgumentException("Description cannot be blank.", nameof(description));
        }

        if (dependsOn != null)
        {
            foreach (string dependencyId in dependsOn)
            {
                if (!_items.Any(item => item.Id == dependencyId))
                {
                    throw new KeyNotFoundException($"Dependency {dependencyId} not found in queue.");
                }
            }
        }

        string id = $"TASK-{++_highestNumber:D3}";
        WorkItem item = new()
        {
            Id = id,
            Description = description.Trim(),
            Priority = priority ?? PriorityScorer.InferPriority(description),
            Deadline = deadline,
            DependsOn = dependsOn ?? [],
            AssignedTo = DefaultWorker
        };

        _items.Add(item);
        return item;
    }

    /// <summary>Changes the priority. An unknown id throws <see cref="KeyNotFoundException"/> (also for the methods below).</summary>
    public WorkItem SetPriority(string id, Priority priority)
    {
        return Replace(id, item => item with { Priority = priority });
    }

    public WorkItem Reprioritize(string id, Priority priority)
    {
        return SetPriority(id, priority);
    }

    /// <summary>Gives the task to a worker (a blank name throws <see cref="ArgumentException"/>).</summary>
    public WorkItem Assign(string id, string worker)
    {
        if (string.IsNullOrWhiteSpace(worker))
        {
            throw new ArgumentException("Worker name cannot be blank.", nameof(worker));
        }

        return Replace(id, item => item with { AssignedTo = worker.Trim() });
    }

    public WorkItem Complete(string id)
    {
        return Replace(id, item => item with { Status = WorkStatus.Done });
    }

    /// <summary>
    /// The task to do next: the first of the open tasks whose dependencies are all done, in the order of <see cref="List"/>;
    /// <c>null</c> when there is none.
    /// </summary>
    public WorkItem? NextReady()
    {
        var sortedList = List();
        return sortedList.FirstOrDefault(item =>
            item.Status == WorkStatus.Open &&
            item.DependsOn.All(dependencyId =>
            {
                var dependency = _items.FirstOrDefault(candidate => candidate.Id == dependencyId);
                return dependency == null || dependency.Status == WorkStatus.Done;
            }));
    }

    /// <summary>
    /// All tasks. Unfinished tasks come before done ones; each group is ordered by priority (P0 first, whatever the score), then
    /// score (higher first, see <see cref="PriorityScorer.Score"/>), then deadline (sooner first, none last), then id (ordinal).
    /// </summary>
    public IReadOnlyList<WorkItem> List()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        var unfinished = _items.Where(item => item.Status != WorkStatus.Done).ToList();
        var done = _items.Where(item => item.Status == WorkStatus.Done).ToList();

        var sortedUnfinished = unfinished
            .OrderBy(item => item.Priority)
            .ThenByDescending(item => PriorityScorer.Score(item, _items, now))
            .ThenBy(item => item.Deadline.HasValue ? item.Deadline.Value : DateTimeOffset.MaxValue)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToList();

        var sortedDone = done
            .OrderBy(item => item.Priority)
            .ThenByDescending(item => PriorityScorer.Score(item, _items, now))
            .ThenBy(item => item.Deadline.HasValue ? item.Deadline.Value : DateTimeOffset.MaxValue)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToList();

        sortedUnfinished.AddRange(sortedDone);
        return sortedUnfinished;
    }

    public void Load(IEnumerable<WorkItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        _items.Clear();
        _items.AddRange(items);
        _highestNumber = _items
            .Where(item => item.Id.StartsWith("TASK-", StringComparison.Ordinal))
            .Select(item => int.TryParse(item.Id.Substring(5), out int number) ? number : 0)
            .DefaultIfEmpty(0)
            .Max();
    }

    public IReadOnlyList<WorkItem> Export()
    {
        return _items.ToList();
    }

    private readonly List<WorkItem> _items;
    private int _highestNumber;
    private readonly TimeProvider _timeProvider;

    private WorkItem Replace(string id, Func<WorkItem, WorkItem> change)
    {
        int index = _items.FindIndex(item => item.Id == id);
        if (index < 0)
        {
            throw new KeyNotFoundException($"没有任务 {id}");
        }

        WorkItem updated = change(_items[index]);
        _items[index] = updated;
        return updated;
    }
}
