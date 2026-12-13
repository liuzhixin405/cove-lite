using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;

namespace AgentDemo.Core.Agents;

/// <summary>
/// A model that hands tasks to worker agents and combines their results (chapter 7, supervisor topology).
/// Each turn the model answers with one JSON object: <c>{"agent":"name","input":"task"}</c> to delegate, or
/// <c>{"final":"answer"}</c> to finish.
/// </summary>
public sealed class SupervisorAgent : IAgent
{
    /// <summary>How many invalid replies in a row (not JSON, or an unknown worker) end the run.</summary>
    public const int MaxConsecutiveInvalidReplies = 3;

    private readonly string _name;
    private readonly string _description;
    private readonly IChatModel _model;
    private readonly IAgent[] _workers;
    private readonly int _maxDelegations;

    /// <summary>Creates the agent.</summary>
    /// <param name="name">Unique name (not blank).</param>
    /// <param name="description">What the agent does (not blank).</param>
    /// <param name="model">The model that decides.</param>
    /// <param name="workers">The agents it may delegate to (at least one, names unique ignoring case).</param>
    /// <param name="maxDelegations">Largest number of delegations in one run (at least 1).</param>
    public SupervisorAgent(string name, string description, IChatModel model, IReadOnlyList<IAgent> workers, int maxDelegations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(workers);
        if (workers.Count == 0)
        {
            throw new ArgumentException("At least one worker is required.", nameof(workers));
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var worker in workers)
        {
            if (!names.Add(worker.Name))
            {
                throw new ArgumentException($"Duplicate worker name: {worker.Name}", nameof(workers));
            }
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDelegations, 1);
        _name = name;
        _description = description;
        _model = model;
        _workers = workers.ToArray();
        _maxDelegations = maxDelegations;
    }

    /// <inheritdoc />
    public string Name => _name;

    /// <inheritdoc />
    public string Description => _description;

    /// <summary>
    /// Runs the conversation with the model. The first request has two messages: a system message (see
    /// <see cref="BuildSystemPrompt"/>) and the user message <c>context.Input</c>; <c>JsonMode</c> is on and the temperature
    /// is 0. After every reply the reply is added as an assistant message, followed by one user message:
    /// the result of a delegation, <c>&lt;worker&gt; 的结果：&lt;output&gt;</c> (a failed worker gives
    /// <c>&lt;worker&gt; 的结果：失败：&lt;error&gt;</c>), or for an invalid reply an error message that says what is wrong and
    /// lists the workers' names. The JSON is read with <c>JsonExtraction</c>; worker names are matched ignoring case. A worker
    /// runs with <c>context.WithInput(input)</c>. The run fails (<c>Success = false</c>) when: the model has been asked to
    /// delegate more than <c>maxDelegations</c> times (<c>超过最大委托次数 N</c>); <see cref="MaxConsecutiveInvalidReplies"/>
    /// invalid replies come in a row (<c>监督者连续 3 次给出无效回复</c>); or the model call fails
    /// (<c>模型调用失败：&lt;message&gt;</c>). Tokens of the model and all workers are added up.
    /// </summary>
    public async Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken)
    {
        var messages = new List<ChatMessage>
        {
            ChatMessage.System(BuildSystemPrompt(_workers)),
            ChatMessage.User(context.Input)
        };
        var usage = TokenUsage.Zero;
        var delegations = 0;
        var invalidInARow = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ChatResponse response;
            try
            {
                response = await _model.CompleteAsync(new ChatRequest
                {
                    Messages = messages.ToArray(),
                    JsonMode = true,
                    Temperature = 0
                }, cancellationToken);
            }
            catch (ModelCallException exception)
            {
                return new AgentOutcome(false, "") { Error = $"模型调用失败：{exception.Message}", Usage = usage };
            }
            usage = usage.Add(response.Usage);
            messages.Add(ChatMessage.Assistant(response.Content));

            var reply = ParseReply(response.Content);
            if (reply.InvalidReason != null)
            {
                invalidInARow++;
                if (invalidInARow >= MaxConsecutiveInvalidReplies)
                {
                    return new AgentOutcome(false, "") { Error = $"监督者连续 {MaxConsecutiveInvalidReplies} 次给出无效回复", Usage = usage };
                }
                messages.Add(ChatMessage.User(reply.InvalidReason));
                continue;
            }

            if (reply.Final != null)
            {
                return new AgentOutcome(true, reply.Final) { Usage = usage };
            }

            var worker = _workers.FirstOrDefault(candidate => string.Equals(candidate.Name, reply.AgentName, StringComparison.OrdinalIgnoreCase));
            if (worker == null)
            {
                invalidInARow++;
                if (invalidInARow >= MaxConsecutiveInvalidReplies)
                {
                    return new AgentOutcome(false, "") { Error = $"监督者连续 {MaxConsecutiveInvalidReplies} 次给出无效回复", Usage = usage };
                }
                var availableNames = string.Join(", ", _workers.Select(candidate => candidate.Name));
                messages.Add(ChatMessage.User($"没有名为 {reply.AgentName} 的工作者。可用的工作者：{availableNames}"));
                continue;
            }

            delegations++;
            if (delegations > _maxDelegations)
            {
                return new AgentOutcome(false, "") { Error = $"超过最大委托次数 {_maxDelegations}", Usage = usage };
            }
            invalidInARow = 0;
            var workerOutcome = await worker.RunAsync(context.WithInput(reply.Input ?? string.Empty), cancellationToken);
            usage = usage.Add(workerOutcome.Usage);
            var observation = workerOutcome.Success
                ? $"{worker.Name} 的结果：{workerOutcome.Output}"
                : $"{worker.Name} 的结果：失败：{workerOutcome.Error ?? workerOutcome.Output}";
            messages.Add(ChatMessage.User(observation));
        }
    }

    /// <summary>
    /// The system prompt: <c>你是监督者，负责把任务分派给下面的工作者，并在完成后给出最终回答。</c>, then <c>工作者：</c>, one line
    /// <c>- &lt;name&gt;：&lt;description&gt;</c> per worker, then
    /// <c>每次只输出一个 JSON 对象，不要输出别的内容：{"agent":"&lt;工作者名称&gt;","input":"&lt;交给它的任务&gt;"} 或 {"final":"&lt;最终回答&gt;"}</c>.
    /// Lines are joined with <c>\n</c>.
    /// </summary>
    public static string BuildSystemPrompt(IReadOnlyList<IAgent> workers)
    {
        var lines = new List<string>
        {
            "你是监督者，负责把任务分派给下面的工作者，并在完成后给出最终回答。",
            "工作者："
        };
        foreach (var worker in workers)
        {
            lines.Add($"- {worker.Name}：{worker.Description}");
        }
        lines.Add("每次只输出一个 JSON 对象，不要输出别的内容：{\"agent\":\"<工作者名称>\",\"input\":\"<交给它的任务>\"} 或 {\"final\":\"<最终回答>\"}");
        return string.Join("\n", lines);
    }

    private sealed record SupervisorReply(string? Final, string? AgentName, string? Input, string? InvalidReason);

    private static SupervisorReply ParseReply(string? content)
    {
        if (!JsonExtraction.TryExtract(content, out var node, out _) || node is not JsonObject parsed)
        {
            return new SupervisorReply(null, null, null, "你的回复不是有效的 JSON 对象。请只输出 {\"agent\":\"…\",\"input\":\"…\"} 或 {\"final\":\"…\"}。");
        }

        if (parsed["final"] is JsonValue finalValue && finalValue.TryGetValue<string>(out var finalString))
        {
            return new SupervisorReply(finalString, null, null, null);
        }

        if (parsed["agent"] is JsonValue agentValue && agentValue.TryGetValue<string>(out var agentName))
        {
            var input = parsed["input"] is JsonValue inputValue && inputValue.TryGetValue<string>(out var inputString)
                ? inputString
                : string.Empty;
            return new SupervisorReply(null, agentName, input, null);
        }

        return new SupervisorReply(null, null, null, "你的回复不是有效的 JSON 对象。请只输出 {\"agent\":\"…\",\"input\":\"…\"} 或 {\"final\":\"…\"}。");
    }
}
