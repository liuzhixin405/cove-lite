using System.Text.Json.Nodes;
using AgentDemo.Core.Observability;

namespace AgentDemo.Core.Runtime;

/// <summary>Writes trace events of one run with the run id, agent name and timestamp filled in.</summary>
public sealed class RunTracer
{
    private readonly ITraceSink _sink;
    private readonly TimeProvider _time;
    private readonly string _runId;
    private readonly string _agentName;

    /// <summary>Creates a tracer for one run.</summary>
    public RunTracer(ITraceSink sink, TimeProvider time, string runId, string agentName)
    {
        _sink = sink;
        _time = time;
        _runId = runId;
        _agentName = agentName;
    }

    /// <summary>Writes one event; <paramref name="kind"/> is one of <see cref="TraceKinds"/>.</summary>
    public void Write(string kind, JsonObject data)
    {
        _sink.Write(new TraceEvent(_time.GetUtcNow(), _runId, _agentName, kind, data));
    }
}
