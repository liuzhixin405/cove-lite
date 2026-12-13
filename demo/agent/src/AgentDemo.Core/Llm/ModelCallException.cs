namespace AgentDemo.Core.Llm;

/// <summary>A model call failed. Carries what the error classifier needs to decide about retries.</summary>
public sealed class ModelCallException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What went wrong.</param>
    /// <param name="statusCode">HTTP status code, when the server answered.</param>
    /// <param name="isTimeout">The call timed out.</param>
    /// <param name="isConnectionFailure">The server could not be reached.</param>
    /// <param name="innerException">Underlying exception.</param>
    public ModelCallException(
        string message,
        int? statusCode = null,
        bool isTimeout = false,
        bool isConnectionFailure = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        IsTimeout = isTimeout;
        IsConnectionFailure = isConnectionFailure;
    }

    /// <summary>HTTP status code, when the server answered.</summary>
    public int? StatusCode { get; }

    /// <summary>The call timed out.</summary>
    public bool IsTimeout { get; }

    /// <summary>The server could not be reached.</summary>
    public bool IsConnectionFailure { get; }
}
