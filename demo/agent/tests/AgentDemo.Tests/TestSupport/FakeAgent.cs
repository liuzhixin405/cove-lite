using AgentDemo.Core.Agents;
using AgentDemo.Core.Llm;

namespace AgentDemo.Tests.TestSupport;

/// <summary>An agent for tests: answers by a function of the call number, and records its inputs.</summary>
public sealed class FakeAgent : IAgent
{
    private readonly Func<AgentContext, int, AgentOutcome> _respond;
    private readonly List<string> _inputs = [];
    private readonly List<int> _depths = [];
    private int _calls;

    public FakeAgent(string name, Func<AgentContext, int, AgentOutcome> respond, string description = "")
    {
        Name = name;
        Description = description.Length > 0 ? description : $"{name} 的说明";
        _respond = respond;
    }

    public string Name { get; }

    public string Description { get; }

    /// <summary>The inputs it was run with, in order.</summary>
    public IReadOnlyList<string> Inputs
    {
        get
        {
            lock (_inputs)
            {
                return _inputs.ToArray();
            }
        }
    }

    /// <summary>The depths of the contexts it was run with.</summary>
    public IReadOnlyList<int> Depths
    {
        get
        {
            lock (_inputs)
            {
                return _depths.ToArray();
            }
        }
    }

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Waits this long before answering (honours cancellation).</summary>
    public TimeSpan Delay { get; init; }

    /// <summary>Awaited before answering, after <see cref="Delay"/>; lets a test hold the agent until something else happened.</summary>
    public Func<CancellationToken, Task>? WaitBeforeAnswer { get; init; }

    public static FakeAgent Returning(string name, string output, string description = "") =>
        new(name, (_, _) => new AgentOutcome(true, output), description);

    public static FakeAgent Failing(string name, string error) =>
        new(name, (_, _) => new AgentOutcome(false, "") { Error = error });

    /// <summary>Succeeds with <paramref name="output"/> and asks the loop to stop on call number <paramref name="escalateOnCall"/>.</summary>
    public static FakeAgent Escalating(string name, string output, int escalateOnCall) =>
        new(name, (_, call) => new AgentOutcome(true, output) { Escalate = call == escalateOnCall });

    /// <summary>Succeeds with the input it got, prefixed by its name.</summary>
    public static FakeAgent Echoing(string name) =>
        new(name, (context, _) => new AgentOutcome(true, $"{name}:{context.Input}"));

    public async Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken)
    {
        int call;
        lock (_inputs)
        {
            _inputs.Add(context.Input);
            _depths.Add(context.Depth);
            call = ++_calls;
        }

        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken);
        }

        if (WaitBeforeAnswer is not null)
        {
            await WaitBeforeAnswer(cancellationToken);
        }

        return _respond(context, call);
    }

    /// <summary>The same outcome with token usage added.</summary>
    public static AgentOutcome WithUsage(AgentOutcome outcome, int promptTokens, int completionTokens) =>
        outcome with { Usage = new TokenUsage(promptTokens, completionTokens) };
}
