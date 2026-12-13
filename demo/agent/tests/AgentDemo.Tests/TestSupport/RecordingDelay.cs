namespace AgentDemo.Tests.TestSupport;

/// <summary>A delay function that does not wait. It records the requested delays and can advance a manual clock.</summary>
public sealed class RecordingDelay
{
    private readonly ManualTimeProvider? _clock;

    /// <summary>Creates the delay; when <paramref name="clock"/> is given, each delay advances it.</summary>
    public RecordingDelay(ManualTimeProvider? clock = null)
    {
        _clock = clock;
    }

    /// <summary>Every delay requested, in order.</summary>
    public List<TimeSpan> Delays { get; } = [];

    /// <summary>The function to pass wherever the production code takes a delay.</summary>
    public Task Wait(TimeSpan delay, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Delays.Add(delay);
        _clock?.Advance(delay);
        return Task.CompletedTask;
    }
}
