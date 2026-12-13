using AgentDemo.Core.Observability;

namespace AgentDemo.Tests.TestSupport;

/// <summary>A trace sink that keeps all events in memory so tests can inspect them.</summary>
public sealed class RecordingTraceSink : ITraceSink
{
    private readonly object _gate = new();
    private readonly List<TraceEvent> _events = [];

    /// <summary>All events written so far.</summary>
    public IReadOnlyList<TraceEvent> Events
    {
        get
        {
            lock (_gate)
            {
                return _events.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public void Write(TraceEvent traceEvent)
    {
        lock (_gate)
        {
            _events.Add(traceEvent);
        }
    }

    /// <summary>Events of one kind (see <see cref="TraceKinds"/>), in order.</summary>
    public IReadOnlyList<TraceEvent> OfKind(string kind) => Events.Where(e => e.Kind == kind).ToArray();
}
