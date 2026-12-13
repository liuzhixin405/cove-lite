using System.Text.Json;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Resilience;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-20")]
[Trait("Card", "L-13")]
public class AC20_RetryPolicyTests
{
    /// <summary>A <see cref="Random"/> that always returns the same value from <see cref="NextDouble"/>.</summary>
    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
    }

    private static RetryPolicy Policy(RecordingDelay delay, double randomValue = 0.5, int maxAttempts = 3) =>
        new(maxAttempts, TimeSpan.FromSeconds(1), 0.2, delay.Wait, new FixedRandom(randomValue));

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public void Classify_RetryableStatusCodes_AreTransient(int statusCode)
    {
        Assert.Equal(ErrorCategory.Transient, ErrorClassifier.Classify(new ModelCallException("x", statusCode: statusCode)));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(404)]
    public void Classify_OtherClientErrors_ArePermanent(int statusCode)
    {
        Assert.Equal(ErrorCategory.Permanent, ErrorClassifier.Classify(new ModelCallException("x", statusCode: statusCode)));
    }

    [Fact]
    public void Classify_OtherExceptions_FollowTheTable()
    {
        Assert.Equal(ErrorCategory.Transient, ErrorClassifier.Classify(new ModelCallException("x", isTimeout: true)));
        Assert.Equal(ErrorCategory.Transient, ErrorClassifier.Classify(new ModelCallException("x", isConnectionFailure: true)));
        Assert.Equal(ErrorCategory.Fatal, ErrorClassifier.Classify(new OperationCanceledException()));
        Assert.Equal(ErrorCategory.Fatal, ErrorClassifier.Classify(new TaskCanceledException()));
        Assert.Equal(ErrorCategory.Transient, ErrorClassifier.Classify(new IOException("disk")));
        Assert.Equal(ErrorCategory.Transient, ErrorClassifier.Classify(new FileNotFoundException("x")));
        Assert.Equal(ErrorCategory.Permanent, ErrorClassifier.Classify(new ArgumentException("x")));
        Assert.Equal(ErrorCategory.Permanent, ErrorClassifier.Classify(new JsonException("x")));
        Assert.Equal(ErrorCategory.Permanent, ErrorClassifier.Classify(new InvalidOperationException("x")));
        Assert.Equal(ErrorCategory.Permanent, ErrorClassifier.Classify(new NotSupportedException("x")));
    }

    [Fact]
    public async Task Execute_TwoTransientFailuresThenSuccess_RetriesWithDoublingDelays()
    {
        var delay = new RecordingDelay();
        var calls = 0;
        var retries = new List<int>();

        var result = await Policy(delay).ExecuteAsync(
            _ => ++calls < 3 ? throw new ModelCallException("busy", statusCode: 503) : Task.FromResult("ok"),
            (retry, _) => retries.Add(retry),
            CancellationToken.None);

        Assert.Equal("ok", result);
        Assert.Equal(3, calls);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], delay.Delays);
        Assert.Equal([1, 2], retries);
    }

    [Theory]
    [InlineData(0.0, 0.8)]
    [InlineData(1.0, 1.2)]
    public async Task Execute_Jitter_StaysWithinRatio(double randomValue, double expectedFactor)
    {
        var delay = new RecordingDelay();
        var calls = 0;

        await Policy(delay, randomValue).ExecuteAsync(
            _ => ++calls < 2 ? throw new ModelCallException("busy", statusCode: 503) : Task.FromResult(1),
            null,
            CancellationToken.None);

        Assert.Equal(expectedFactor, Assert.Single(delay.Delays).TotalSeconds, 6);
    }

    [Fact]
    public async Task Execute_PermanentError_IsNotRetried()
    {
        var delay = new RecordingDelay();
        var calls = 0;

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => Policy(delay).ExecuteAsync<int>(
            _ => { calls++; throw new ModelCallException("bad", statusCode: 400); }, null, CancellationToken.None));

        Assert.Equal(400, exception.StatusCode);
        Assert.Equal(1, calls);
        Assert.Empty(delay.Delays);
    }

    [Fact]
    public async Task Execute_Cancellation_IsRethrownWithoutRetry()
    {
        var delay = new RecordingDelay();
        var calls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Policy(delay).ExecuteAsync<int>(
            _ => { calls++; throw new OperationCanceledException(); }, null, CancellationToken.None));

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Execute_AllAttemptsFail_RethrowsTheLastError()
    {
        var delay = new RecordingDelay();
        var calls = 0;

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => Policy(delay, maxAttempts: 3).ExecuteAsync<int>(
            _ => throw new ModelCallException($"busy {++calls}", statusCode: 503), null, CancellationToken.None));

        Assert.Equal("busy 3", exception.Message);
        Assert.Equal(2, delay.Delays.Count);
    }

    [Fact]
    public async Task Execute_PassesTheCancellationTokenToOperationAndDelay()
    {
        using var cancellation = new CancellationTokenSource();
        var seenTokens = new List<CancellationToken>();
        var delayTokens = new List<CancellationToken>();
        var calls = 0;
        var policy = new RetryPolicy(2, TimeSpan.FromSeconds(1), 0, (_, token) => { delayTokens.Add(token); return Task.CompletedTask; }, new Random(1));

        await policy.ExecuteAsync(
            token => { seenTokens.Add(token); return ++calls < 2 ? throw new IOException("x") : Task.FromResult(0); },
            null,
            cancellation.Token);

        Assert.All(seenTokens, token => Assert.Equal(cancellation.Token, token));
        Assert.Equal([cancellation.Token], delayTokens);
    }
}
