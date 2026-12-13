using System.Diagnostics;

namespace AgentDemo.Core.Workflows;

/// <summary>The result of one branch of a parallel run.</summary>
/// <param name="Key">The key the branch was started with.</param>
/// <param name="Success"><c>false</c> when the branch threw or ran out of time.</param>
/// <param name="Output">The branch's output (empty on failure).</param>
/// <param name="Error">Why the branch failed; <c>null</c> on success.</param>
/// <param name="Duration">How long the branch ran (not counting the wait for a free slot).</param>
public sealed record BranchResult(string Key, bool Success, string Output, string? Error, TimeSpan Duration);

/// <summary>
/// Runs independent branches at the same time, at most <c>maxConcurrency</c> at once (chapter 3, parallelisation).
/// A failing branch does not stop the others.
/// </summary>
public static class ParallelRunner
{
    /// <summary>
    /// Runs all branches and returns their results in the order of <paramref name="branches"/>. A branch that throws, or
    /// runs longer than <paramref name="perBranchTimeout"/>, becomes a failed <see cref="BranchResult"/>; this method does not
    /// throw for that. When <paramref name="cancellationToken"/> is cancelled, branches that have not started do not start and
    /// <see cref="OperationCanceledException"/> is thrown once the running ones have stopped.
    /// </summary>
    /// <param name="branches">Key and work of each branch; keys must be unique.</param>
    /// <param name="maxConcurrency">Largest number of branches running at the same time (at least 1).</param>
    /// <param name="perBranchTimeout">Time limit of each branch, or <c>null</c> for none.</param>
    /// <param name="cancellationToken">Cancels everything.</param>
    public static async Task<IReadOnlyList<BranchResult>> RunAsync(
        IReadOnlyList<(string Key, Func<CancellationToken, Task<string>> Work)> branches,
        int maxConcurrency,
        TimeSpan? perBranchTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(branches);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        ValidateBranches(branches, perBranchTimeout);

        using var slots = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var running = branches.Select(branch => RunBranchAsync(branch.Key, branch.Work, slots, perBranchTimeout, cancellationToken));
        return await Task.WhenAll(running);
    }

    private static void ValidateBranches(
        IReadOnlyList<(string Key, Func<CancellationToken, Task<string>> Work)> branches,
        TimeSpan? perBranchTimeout)
    {
        if (perBranchTimeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(perBranchTimeout), "超时时间必须大于 0");
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, work) in branches)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            ArgumentNullException.ThrowIfNull(work);
            if (!seenKeys.Add(key))
            {
                throw new ArgumentException($"分支键重复：{key}", nameof(branches));
            }
        }
    }

    private static async Task<BranchResult> RunBranchAsync(
        string key,
        Func<CancellationToken, Task<string>> work,
        SemaphoreSlim slots,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        await slots.WaitAsync(cancellationToken);
        try
        {
            // A slot freed by a branch that stopped because of the cancellation can be handed to this waiter before
            // its own wait notices the cancellation, so check again: a branch must not start after cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            return await RunStartedBranchAsync(key, work, timeout, cancellationToken);
        }
        finally
        {
            slots.Release();
        }
    }

    private static async Task<BranchResult> RunStartedBranchAsync(
        string key,
        Func<CancellationToken, Task<string>> work,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        using var branchSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } limit)
        {
            branchSource.CancelAfter(limit);
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            var output = await work(branchSource.Token);
            return new BranchResult(key, true, output, null, Stopwatch.GetElapsedTime(started));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.HasValue && branchSource.IsCancellationRequested)
        {
            return Failed(key, $"超时（{timeout.Value.TotalSeconds:0.##} 秒）", started);
        }
        catch (OperationCanceledException exception)
        {
            // Cancelled inside the branch, not by its time limit nor by the caller (an HTTP request that timed out, for example).
            return Failed(key, $"已取消：{exception.Message}", started);
        }
        catch (Exception exception)
        {
            return Failed(key, exception.Message, started);
        }
    }

    private static BranchResult Failed(string key, string error, long started) =>
        new(key, false, "", error, Stopwatch.GetElapsedTime(started));
}
