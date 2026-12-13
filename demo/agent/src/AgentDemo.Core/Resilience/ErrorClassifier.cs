using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Resilience;

/// <summary>How an error should be handled (chapter 12).</summary>
public enum ErrorCategory
{
    /// <summary>Temporary (network, overload, timeout): retrying may help.</summary>
    Transient,

    /// <summary>Retrying the same call will fail again (bad request, bad arguments).</summary>
    Permanent,

    /// <summary>Stop immediately (cancellation).</summary>
    Fatal
}

/// <summary>Sorts exceptions into <see cref="ErrorCategory"/> values.</summary>
public static class ErrorClassifier
{
    /// <summary>
    /// Classifies <paramref name="exception"/>:
    /// <c>ModelCallException</c> with status 408, 429, 500, 502, 503 or 504, or a timeout, or a connection failure → Transient;
    /// <c>ModelCallException</c> with another status → Permanent;
    /// <c>OperationCanceledException</c> (and subclasses) → Fatal;
    /// <c>IOException</c> (and subclasses) → Transient;
    /// everything else (including <c>ArgumentException</c>, <c>JsonException</c>, <c>InvalidOperationException</c>) → Permanent.
    /// </summary>
    public static ErrorCategory Classify(Exception exception)
    {
        if (exception is ModelCallException modelCallException)
        {
            if (modelCallException.IsTimeout || modelCallException.IsConnectionFailure)
            {
                return ErrorCategory.Transient;
            }

            if (modelCallException.StatusCode is int statusCode &&
                (statusCode == 408 || statusCode == 429 || statusCode == 500 ||
                 statusCode == 502 || statusCode == 503 || statusCode == 504))
            {
                return ErrorCategory.Transient;
            }

            return ErrorCategory.Permanent;
        }

        if (exception is OperationCanceledException)
        {
            return ErrorCategory.Fatal;
        }

        if (exception is IOException)
        {
            return ErrorCategory.Transient;
        }

        return ErrorCategory.Permanent;
    }
}
