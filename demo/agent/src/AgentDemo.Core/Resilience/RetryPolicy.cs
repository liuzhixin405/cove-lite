namespace AgentDemo.Core.Resilience;

/// <summary>Retries transient failures with exponential backoff and jitter (chapter 12).</summary>
public sealed class RetryPolicy
{
    private readonly int _maxAttempts;
    private readonly TimeSpan _baseDelay;
    private readonly double _jitterRatio;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Random _random;

    /// <summary>Creates the policy.</summary>
    /// <param name="maxAttempts">Total attempts including the first one (at least 1).</param>
    /// <param name="baseDelay">Wait before the first retry; doubles for each following retry.</param>
    /// <param name="jitterRatio">Random spread, e.g. 0.2 means ±20%.</param>
    /// <param name="delay">The wait function (tests pass one that does not really wait).</param>
    /// <param name="random">Source of the jitter.</param>
    public RetryPolicy(int maxAttempts, TimeSpan baseDelay, double jitterRatio, Func<TimeSpan, CancellationToken, Task> delay, Random random)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        _maxAttempts = maxAttempts;
        _baseDelay = baseDelay;
        _jitterRatio = jitterRatio;
        _delay = delay;
        _random = random;
    }

    /// <summary>
    /// Runs <paramref name="operation"/>. When it throws an exception that <see cref="ErrorClassifier"/> calls
    /// <see cref="ErrorCategory.Transient"/> and attempts remain, calls <paramref name="onRetry"/>(retry number starting at 1,
    /// exception), waits <c>baseDelay × 2^(n-1) × (1 + jitterRatio × (2 × random.NextDouble() - 1))</c> for retry n,
    /// and tries again. Permanent and Fatal errors, and the error of the last attempt, are rethrown unchanged.
    /// </summary>
    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, Action<int, Exception>? onRetry, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(cancellationToken);
            }
            catch (Exception exception)
            {
                if (!ShouldRetry(exception, attempt))
                {
                    throw;
                }

                onRetry?.Invoke(attempt, exception);
                await _delay(ComputeDelay(attempt), cancellationToken);
            }
        }
    }

    private bool ShouldRetry(Exception exception, int attempt)
    {
        return ErrorClassifier.Classify(exception) == ErrorCategory.Transient && attempt < _maxAttempts;
    }

    private TimeSpan ComputeDelay(int retryNumber)
    {
        double exponentialFactor = Math.Pow(2, retryNumber - 1);
        double jitter = 1 + _jitterRatio * (2 * _random.NextDouble() - 1);
        return TimeSpan.FromMilliseconds(_baseDelay.TotalMilliseconds * exponentialFactor * jitter);
    }
}
