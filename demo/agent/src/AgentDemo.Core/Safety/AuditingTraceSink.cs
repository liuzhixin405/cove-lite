using AgentDemo.Core.Observability;

namespace AgentDemo.Core.Safety;

/// <summary>
/// Passes every trace event on and also writes the events that a security review looks at (approvals, guard decisions, escalations) to the audit log
/// (chapter 13 and 18: every decision of a guard and every approval is recorded).
/// </summary>
public sealed class AuditingTraceSink : ITraceSink
{
    private static readonly HashSet<string> AuditedKinds = [TraceKinds.Approval, TraceKinds.GuardDecision, TraceKinds.Escalation];

    private readonly ITraceSink _inner;
    private readonly AuditLog _audit;

    /// <summary>Creates the sink.</summary>
    public AuditingTraceSink(ITraceSink inner, AuditLog audit)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
    }

    /// <inheritdoc />
    public void Write(TraceEvent traceEvent)
    {
        _inner.Write(traceEvent);
        if (AuditedKinds.Contains(traceEvent.Kind))
        {
            // AuditLog writes under a lock and finishes at once, so waiting here does not block on anything slow.
            _audit.AppendAsync(traceEvent.Kind, traceEvent.RunId, traceEvent.Data, CancellationToken.None).GetAwaiter().GetResult();
        }
    }
}
