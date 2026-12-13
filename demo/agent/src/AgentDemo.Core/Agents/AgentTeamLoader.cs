using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Agents;

/// <summary>Builds a runnable agent from a team definition (chapter 7, CrewAI: agents, tasks, process).</summary>
public static class AgentTeamLoader
{
    /// <summary>Name of the manager when the definition gives none.</summary>
    public const string DefaultManagerName = "manager";

    /// <summary>Largest number of delegations of the manager in the hierarchical process.</summary>
    public const int ManagerMaxDelegations = 10;

    /// <summary>The prefix of the input of a task that depends on others.</summary>
    public const string ContextHeading = "以下是前置任务的结果：";

    /// <summary>The prefix of the expected output in a task's input.</summary>
    public const string ExpectedOutputHeading = "期望输出：";

    /// <summary>
    /// Checks the definition and builds the agent. Problems throw <see cref="InvalidDataException"/> whose message names the
    /// culprit: no agents or no tasks; a duplicate agent name or task id; an unknown <c>process</c>; a task whose agent does
    /// not exist (<c>任务 &lt;id&gt; 引用了不存在的智能体 &lt;name&gt;</c>); an agent with a tool that is not in
    /// <paramref name="knownToolNames"/> (<c>智能体 &lt;name&gt; 引用了不存在的工具 &lt;tool&gt;</c>); a <c>context</c> entry that is not
    /// a task id (<c>任务 &lt;id&gt; 的 context 引用了不存在的任务 &lt;x&gt;</c>); tasks that depend on each other in a circle
    /// (<c>任务依赖有循环：&lt;ids&gt;</c>).
    /// <para>
    /// Sequential: the tasks are put in dependency order (a task comes after its context tasks; otherwise the order of the
    /// file) and run by a <see cref="SequentialAgent"/> without passing outputs on. A task runs its agent
    /// (made by <paramref name="createLlmAgent"/>) with the input
    /// <c>总任务：&lt;input&gt;\n\n&lt;description&gt;\n期望输出：&lt;expectedOutput&gt;</c> and, when the task has context,
    /// <c>\n\n以下是前置任务的结果：\n[&lt;id&gt;] &lt;output&gt;</c> (one line per context task, in the order of <c>context</c>). The output of
    /// each successful task is kept in the shared state under <c>task:&lt;id&gt;</c>.
    /// </para>
    /// <para>
    /// Hierarchical: a <see cref="SupervisorAgent"/> named after <c>manager</c> (default <see cref="DefaultManagerName"/>) with all
    /// agents as workers (the description of a worker is <c>&lt;role&gt;：&lt;goal&gt;</c>) and <see cref="ManagerMaxDelegations"/> delegations;
    /// its input is the task input followed by <c>\n\n任务清单：</c> and one line <c>- &lt;id&gt;：&lt;description&gt;（负责人：&lt;agent&gt;）</c> per task.
    /// </para>
    /// </summary>
    /// <param name="definition">The team.</param>
    /// <param name="createLlmAgent">Makes the agent of a role (the role's tools, profile and prompt are its business).</param>
    /// <param name="managerModel">Model of the manager in the hierarchical process.</param>
    /// <param name="knownToolNames">Names of the tools that exist.</param>
    public static IAgent Load(
        TeamDefinition definition,
        Func<TeamAgentDefinition, IAgent> createLlmAgent,
        IChatModel managerModel,
        IReadOnlySet<string> knownToolNames)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(createLlmAgent);
        ArgumentNullException.ThrowIfNull(managerModel);
        ArgumentNullException.ThrowIfNull(knownToolNames);
        Validate(definition, knownToolNames);
        return string.Equals(definition.Process, TeamDefinition.SequentialProcess, StringComparison.OrdinalIgnoreCase)
            ? BuildSequential(definition, createLlmAgent)
            : BuildHierarchical(definition, createLlmAgent, managerModel);
    }

    private static void Validate(TeamDefinition definition, IReadOnlySet<string> knownToolNames)
    {
        if (definition.Agents.Count == 0)
        {
            throw new InvalidDataException("团队没有定义任何智能体");
        }
        if (definition.Tasks.Count == 0)
        {
            throw new InvalidDataException("团队没有定义任何任务");
        }
        // Ignoring case, like SupervisorAgent (which would otherwise throw ArgumentException for "Writer" and "writer").
        var agentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in definition.Agents)
        {
            if (!agentNames.Add(agent.Name))
            {
                throw new InvalidDataException($"智能体名字重复：{agent.Name}");
            }
        }
        var taskIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in definition.Tasks)
        {
            if (!taskIds.Add(task.Id))
            {
                throw new InvalidDataException($"任务 id 重复：{task.Id}");
            }
        }
        if (!string.Equals(definition.Process, TeamDefinition.SequentialProcess, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(definition.Process, TeamDefinition.HierarchicalProcess, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"未知的 process：{definition.Process}");
        }
        foreach (var agent in definition.Agents)
        {
            foreach (var tool in agent.Tools)
            {
                if (!knownToolNames.Contains(tool))
                {
                    throw new InvalidDataException($"智能体 {agent.Name} 引用了不存在的工具 {tool}");
                }
            }
        }
        foreach (var task in definition.Tasks)
        {
            if (!agentNames.Contains(task.Agent))
            {
                throw new InvalidDataException($"任务 {task.Id} 引用了不存在的智能体 {task.Agent}");
            }
            foreach (var contextId in task.Context)
            {
                if (!taskIds.Contains(contextId))
                {
                    throw new InvalidDataException($"任务 {task.Id} 的 context 引用了不存在的任务 {contextId}");
                }
            }
        }
        SortByDependencies(definition.Tasks);
    }

    private static TeamTaskDefinition[] SortByDependencies(IReadOnlyList<TeamTaskDefinition> tasks)
    {
        var taskIds = new HashSet<string>(tasks.Select(candidate => candidate.Id), StringComparer.Ordinal);
        var inDegree = tasks.ToDictionary(candidate => candidate.Id, _ => 0);
        var dependents = tasks.ToDictionary(candidate => candidate.Id, _ => new List<string>());
        foreach (var task in tasks)
        {
            foreach (var contextId in task.Context)
            {
                if (taskIds.Contains(contextId))
                {
                    inDegree[task.Id]++;
                    dependents[contextId].Add(task.Id);
                }
            }
        }
        var queue = new Queue<string>(tasks.Where(candidate => inDegree[candidate.Id] == 0).Select(candidate => candidate.Id));
        var sorted = new List<TeamTaskDefinition>();
        while (queue.Count > 0)
        {
            var currentId = queue.Dequeue();
            sorted.Add(tasks.First(candidate => candidate.Id == currentId));
            foreach (var dependentId in dependents[currentId])
            {
                if (--inDegree[dependentId] == 0)
                {
                    queue.Enqueue(dependentId);
                }
            }
        }
        if (sorted.Count != tasks.Count)
        {
            var cycleIds = tasks.Where(candidate => !sorted.Any(sortedTask => sortedTask.Id == candidate.Id)).Select(candidate => candidate.Id);
            throw new InvalidDataException($"任务依赖有循环：{string.Join(", ", cycleIds)}");
        }
        return sorted.ToArray();
    }

    private static IAgent BuildSequential(TeamDefinition definition, Func<TeamAgentDefinition, IAgent> createLlmAgent)
    {
        var sortedTasks = SortByDependencies(definition.Tasks);
        var agentMap = definition.Agents.ToDictionary(agentDefinition => agentDefinition.Name, createLlmAgent, StringComparer.OrdinalIgnoreCase);
        var taskAgents = new List<IAgent>();
        foreach (var task in sortedTasks)
        {
            var agent = agentMap[task.Agent];
            taskAgents.Add(new FunctionAgent(task.Id, task.Description, async (context, cancellationToken) =>
            {
                var taskInput = BuildTaskInput(task, context.Input, context.State);
                var outcome = await agent.RunAsync(context.WithInput(taskInput), cancellationToken);
                if (outcome.Success)
                {
                    context.State.Set("task:" + task.Id, outcome.Output);
                }
                return outcome;
            }));
        }
        return new SequentialAgent("team", $"按依赖顺序执行 {sortedTasks.Length} 个任务", taskAgents, passOutputAsNextInput: false);
    }

    private static IAgent BuildHierarchical(TeamDefinition definition, Func<TeamAgentDefinition, IAgent> createLlmAgent, IChatModel managerModel)
    {
        var agentMap = definition.Agents.ToDictionary(agentDefinition => agentDefinition.Name, createLlmAgent, StringComparer.OrdinalIgnoreCase);
        var workers = definition.Agents.Select(agentDefinition => new FunctionAgent(agentDefinition.Name, $"{agentDefinition.Role}：{agentDefinition.Goal}", (context, cancellationToken) => agentMap[agentDefinition.Name].RunAsync(context, cancellationToken))).ToList<IAgent>();
        var managerName = definition.Manager ?? DefaultManagerName;
        var manager = new SupervisorAgent(managerName, "团队经理", managerModel, workers, ManagerMaxDelegations);
        var taskList = string.Join("\n", definition.Tasks.Select(teamTask => $"- {teamTask.Id}：{teamTask.Description}（负责人：{teamTask.Agent}）"));
        return new FunctionAgent(managerName, "团队经理", (context, cancellationToken) =>
        {
            var newInput = $"{context.Input}\n\n任务清单：\n{taskList}";
            return manager.RunAsync(new AgentContext { Input = newInput, State = context.State, Trace = context.Trace, Depth = context.Depth }, cancellationToken);
        });
    }

    private static string BuildTaskInput(TeamTaskDefinition task, string overallInput, SharedState state)
    {
        var input = $"总任务：{overallInput}\n\n{task.Description}";
        if (!string.IsNullOrWhiteSpace(task.ExpectedOutput))
        {
            input += $"\n{ExpectedOutputHeading}{task.ExpectedOutput}";
        }
        if (task.Context.Count > 0)
        {
            input += $"\n\n{ContextHeading}\n";
            var lines = task.Context.Select(id =>
            {
                var result = state.Get("task:" + id);
                return $"[{id}] {result ?? "（无结果）"}";
            });
            input += string.Join("\n", lines);
        }
        return input;
    }
}
