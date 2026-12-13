namespace AgentDemo.Core.Observability;

/// <summary>Receives trace events. Implementations must be thread-safe and must not throw.</summary>
public interface ITraceSink
{
    /// <summary>Records one event.</summary>
    void Write(TraceEvent traceEvent);
}

/// <summary>A sink that discards every event.</summary>
public sealed class NullTraceSink : ITraceSink
{
    /// <summary>The shared instance.</summary>
    public static NullTraceSink Instance { get; } = new();

    /// <inheritdoc />
    public void Write(TraceEvent traceEvent)
    {
    }
}
