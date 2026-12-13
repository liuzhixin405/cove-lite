using AgentDemo.Core.Agents;

namespace AgentDemo.Tests.TestSupport;

/// <summary>Builds agent contexts for tests.</summary>
public static class AgentTestContext
{
    public static AgentContext Create(string input, RecordingTraceSink? trace = null, SharedState? state = null, int depth = 0) => new()
    {
        Input = input,
        State = state ?? new SharedState(),
        Trace = trace ?? new RecordingTraceSink(),
        Depth = depth
    };
}
