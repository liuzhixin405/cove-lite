namespace AgentDemo.Core.Workflows;

/// <summary>
/// A workflow as a graph (appendix C, LangGraph): nodes do the work, edges say which node comes next, a conditional edge
/// chooses by looking at the state, and a node may stop to ask a human. The state is explicit (<see cref="GraphState"/>).
/// </summary>
public sealed class GraphWorkflow
{
    private readonly Dictionary<string, Func<GraphState, CancellationToken, Task<NodeResult>>> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _edges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Func<GraphState, string>>> _conditionalEdges = new(StringComparer.Ordinal);
    private string? _start;
    /// <summary>The name that ends the workflow when an edge points to it.</summary>
    public const string End = "END";

    /// <summary>Adds a node. A blank or already used name, or <see cref="End"/>, throws <see cref="ArgumentException"/>.</summary>
    public GraphWorkflow AddNode(string name, Func<GraphState, CancellationToken, Task<NodeResult>> run)
    {
        if (string.IsNullOrWhiteSpace(name) || name == End)
        {
            throw new ArgumentException($"节点名称无效：{name}");
        }

        if (run == null)
        {
            throw new ArgumentNullException(nameof(run));
        }

        if (_nodes.ContainsKey(name))
        {
            throw new ArgumentException($"节点已存在：{name}");
        }

        _nodes[name] = run;
        return this;
    }

    /// <summary>Adds an edge. A node has at most one outgoing edge (checked by <see cref="Validate"/>); the target may be <see cref="End"/>.</summary>
    public GraphWorkflow AddEdge(string from, string to)
    {
        if (string.IsNullOrWhiteSpace(from))
        {
            throw new ArgumentException("边的起点不能为空", nameof(from));
        }

        if (string.IsNullOrWhiteSpace(to))
        {
            throw new ArgumentException("边的终点不能为空", nameof(to));
        }

        if (!_edges.TryGetValue(from, out var targets))
        {
            targets = [];
            _edges[from] = targets;
        }

        targets.Add(to);
        return this;
    }

    /// <summary>Adds an edge whose target is chosen after the node ran: <paramref name="chooseNext"/> gets the new state and returns a node name or <see cref="End"/>.</summary>
    public GraphWorkflow AddConditionalEdge(string from, Func<GraphState, string> chooseNext)
    {
        if (string.IsNullOrWhiteSpace(from))
        {
            throw new ArgumentException("条件边的起点不能为空", nameof(from));
        }

        if (chooseNext == null)
        {
            throw new ArgumentNullException(nameof(chooseNext));
        }

        if (!_conditionalEdges.TryGetValue(from, out var functions))
        {
            functions = [];
            _conditionalEdges[from] = functions;
        }

        functions.Add(chooseNext);
        return this;
    }

    /// <summary>Sets the node the workflow starts with.</summary>
    public GraphWorkflow SetStart(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("起点节点名称不能为空", nameof(name));
        }

        _start = name;
        return this;
    }

    /// <summary>
    /// Checks the graph and throws <see cref="InvalidOperationException"/> (the message names the problem and the node) when:
    /// no start node is set or it does not exist; an edge starts or ends at a node that does not exist (<see cref="End"/> is
    /// allowed as a target); a node has both a plain and a conditional edge, or two edges of one kind.
    /// A node without an outgoing edge ends the workflow after it ran.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(_start))
        {
            throw new InvalidOperationException("未设置起点节点");
        }

        if (!_nodes.ContainsKey(_start))
        {
            throw new InvalidOperationException($"起点节点不存在：{_start}");
        }

        foreach (var (from, targets) in _edges)
        {
            if (!_nodes.ContainsKey(from))
            {
                throw new InvalidOperationException($"边的起点节点不存在：{from}");
            }

            foreach (var to in targets)
            {
                if (to != End && !_nodes.ContainsKey(to))
                {
                    throw new InvalidOperationException($"边指向不存在的节点：{from} → {to}");
                }
            }
        }

        foreach (var (from, _) in _conditionalEdges)
        {
            if (!_nodes.ContainsKey(from))
            {
                throw new InvalidOperationException($"边的起点节点不存在：{from}");
            }
        }

        foreach (var node in _nodes.Keys)
        {
            var hasPlain = _edges.ContainsKey(node);
            var hasConditional = _conditionalEdges.ContainsKey(node);
            var plainCount = hasPlain ? _edges[node].Count : 0;
            var conditionalCount = hasConditional ? _conditionalEdges[node].Count : 0;

            if (hasPlain && hasConditional || plainCount > 1 || conditionalCount > 1)
            {
                throw new InvalidOperationException($"节点 {node} 的出边不唯一：一个节点只能有一条普通边或一条条件边");
            }
        }
    }

    /// <summary>
    /// Validates, then runs from the start node with <paramref name="initial"/>. Each node runs once per step; its output is
    /// stored in the state under the node's name, the node is appended to <see cref="GraphState.Visited"/>, and the next node
    /// is found through its edge (a conditional edge that returns an unknown name fails the run). More than
    /// <paramref name="maxSteps"/> node runs fail the run with <c>Error = "max_steps"</c>. A node that returns
    /// <see cref="NodeResult.NeedsHumanInput"/> pauses the run: status <see cref="WorkflowStatus.Paused"/>, the question, and a
    /// state whose <see cref="GraphState.CurrentNode"/> is that node (it is not added to Visited). A node that throws fails
    /// the run with <c>Error = "节点 &lt;name&gt; 失败：&lt;message&gt;"</c> (cancellation is not caught).
    /// </summary>
    public Task<WorkflowRunResult> RunAsync(GraphState initial, int maxSteps, CancellationToken cancellationToken)
    {
        Validate();

        if (initial == null)
        {
            throw new ArgumentNullException(nameof(initial));
        }

        if (maxSteps < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSteps), maxSteps, "maxSteps 必须大于 0");
        }

        return RunFromAsync(initial.WithCurrent(_start), maxSteps, cancellationToken);
    }

    /// <summary>
    /// Continues a paused run: stores <paramref name="humanAnswer"/> in the state under <c>human:&lt;node&gt;</c> (node =
    /// <see cref="GraphState.CurrentNode"/>) and runs that node again, then goes on as <see cref="RunAsync"/>. A state
    /// without a current node, or one that names an unknown node, throws <see cref="InvalidOperationException"/>.
    /// <paramref name="maxSteps"/> counts the steps of this call only.
    /// </summary>
    public Task<WorkflowRunResult> ResumeAsync(GraphState paused, string humanAnswer, int maxSteps, CancellationToken cancellationToken)
    {
        Validate();

        if (paused.CurrentNode == null || !_nodes.ContainsKey(paused.CurrentNode))
        {
            throw new InvalidOperationException($"暂停状态没有有效的当前节点：{paused.CurrentNode}");
        }

        if (humanAnswer == null)
        {
            throw new ArgumentNullException(nameof(humanAnswer));
        }

        var state = paused.WithValue("human:" + paused.CurrentNode, humanAnswer);
        return RunFromAsync(state, maxSteps, cancellationToken);
    }

    private async Task<WorkflowRunResult> RunFromAsync(GraphState state, int maxSteps, CancellationToken cancellationToken)
    {
        var steps = 0;

        while (true)
        {
            var node = state.CurrentNode!;
            steps++;

            if (steps > maxSteps)
            {
                return new WorkflowRunResult(WorkflowStatus.Failed, state, Error: "max_steps");
            }

            cancellationToken.ThrowIfCancellationRequested();

            NodeResult result;
            try
            {
                result = await _nodes[node](state, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                return new WorkflowRunResult(WorkflowStatus.Failed, state, Error: $"节点 {node} 失败：{exception.Message}");
            }

            if (result.Question != null)
            {
                return new WorkflowRunResult(WorkflowStatus.Paused, state, Question: result.Question);
            }

            state = state.WithValue(node, result.Output ?? "").WithVisited(node);

            string? next;
            try
            {
                next = ChooseNext(node, state);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                return new WorkflowRunResult(WorkflowStatus.Failed, state, Error: $"节点 {node} 失败：{exception.Message}");
            }

            if (next == End || next == null)
            {
                return new WorkflowRunResult(WorkflowStatus.Completed, state.WithCurrent(null));
            }

            if (!_nodes.ContainsKey(next))
            {
                return new WorkflowRunResult(WorkflowStatus.Failed, state, Error: $"节点 {node} 的边指向不存在的节点：{next}");
            }

            state = state.WithCurrent(next);
        }
    }

    private string? ChooseNext(string node, GraphState state)
    {
        if (_edges.TryGetValue(node, out var targets) && targets.Count > 0)
        {
            return targets[0];
        }

        if (_conditionalEdges.TryGetValue(node, out var functions) && functions.Count > 0)
        {
            return functions[0](state);
        }

        return End;
    }
}
