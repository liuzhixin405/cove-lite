using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Resilience;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Llm;

/// <summary>
/// Tries models one after the other (chapter 12, fallback; chapter 16, switching models): when a model keeps failing, the next
/// one is used.
/// </summary>
public sealed class FallbackChatModel : IChatModel
{
    private readonly IReadOnlyList<IChatModel> _models;
    private readonly Func<IChatModel, RetryPolicy> _retryPolicyFor;
    private readonly RunTracer _tracer;

    /// <summary>Creates the fallback chain; no models throws <see cref="ArgumentException"/>.</summary>
    /// <param name="modelsInOrder">The models, preferred first.</param>
    /// <param name="retryPolicyFor">The retry policy of each model.</param>
    /// <param name="trace">Receives a <see cref="TraceKinds.Retry"/> event for every switch.</param>
    /// <param name="runId">Run id for the trace events.</param>
    public FallbackChatModel(IReadOnlyList<IChatModel> modelsInOrder, Func<IChatModel, RetryPolicy> retryPolicyFor, ITraceSink trace, string runId)
    {
        ArgumentNullException.ThrowIfNull(modelsInOrder);
        ArgumentNullException.ThrowIfNull(retryPolicyFor);
        ArgumentNullException.ThrowIfNull(trace);
        if (modelsInOrder.Count == 0)
        {
            throw new ArgumentException("At least one model is required.", nameof(modelsInOrder));
        }
        if (string.IsNullOrWhiteSpace(runId))
        {
            throw new ArgumentException("Run id must not be blank.", nameof(runId));
        }
        _models = modelsInOrder.ToArray();
        _retryPolicyFor = retryPolicyFor;
        _tracer = new RunTracer(trace, TimeProvider.System, runId, "fallback");
    }

    /// <summary>The name of the first model.</summary>
    public string Name => _models[0].Name;

    /// <summary>
    /// Calls the first model through its retry policy. When it still fails with an error that
    /// <see cref="ErrorClassifier"/> calls <see cref="ErrorCategory.Transient"/>, the next model is tried (again through its own
    /// policy), and so on; every switch writes a <see cref="TraceKinds.Retry"/> event whose <c>Data</c> has
    /// <c>"event" = "model_fallback"</c>, <c>"from"</c> and <c>"to"</c> (model names) and <c>"reason"</c> (the exception message).
    /// A <see cref="ErrorCategory.Permanent"/> or <see cref="ErrorCategory.Fatal"/> error (for example HTTP 400, or cancellation)
    /// is thrown at once without trying another model. When every model failed with a transient error, the last exception is thrown.
    /// </summary>
    public async Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Exception? lastException = null;
        for (int index = 0; index < _models.Count; index++)
        {
            IChatModel model = _models[index];
            try
            {
                RetryPolicy policy = _retryPolicyFor(model);
                return await policy.ExecuteAsync(token => model.CompleteAsync(request, token), null, cancellationToken);
            }
            catch (Exception exception)
            {
                if (ErrorClassifier.Classify(exception) != ErrorCategory.Transient)
                {
                    throw;
                }
                lastException = exception;
                if (index < _models.Count - 1)
                {
                    TraceSwitch(model, _models[index + 1], exception);
                }
            }
        }
        ExceptionDispatchInfo.Capture(lastException!).Throw();
        throw lastException!;
    }

    private void TraceSwitch(IChatModel from, IChatModel to, Exception reason)
    {
        var data = new JsonObject
        {
            ["event"] = "model_fallback",
            ["from"] = from.Name,
            ["to"] = to.Name,
            ["reason"] = reason.Message
        };
        _tracer.Write(TraceKinds.Retry, data);
    }
}
