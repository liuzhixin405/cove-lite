using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentDemo.Tests.TestSupport;

/// <summary>
/// A tiny OpenAI-compatible chat server on localhost for command-line tests that need real HTTP model profiles: it records the
/// <c>model</c> of every request, answers with a fixed text per model, and fails the models in <see cref="FailingModels"/> with 503.
/// </summary>
public sealed class FakeOpenAiServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly ConcurrentQueue<string> _requestedModels = new();
    private readonly ConcurrentQueue<JsonNode> _requestBodies = new();
    private readonly ConcurrentQueue<Exception> _responderFailures = new();
    private readonly Task _serving;

    public FakeOpenAiServer()
    {
        // The free port can be taken by a parallel test between the probe and the start: then another port is tried.
        for (var attempt = 1; ; attempt++)
        {
            var port = FreePort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                _listener = listener;
                BaseUrl = $"http://127.0.0.1:{port}/v1";
                break;
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                listener.Close();
            }
        }

        _serving = Task.Run(ServeAsync);
    }

    /// <summary>The base URL to put into a model profile.</summary>
    public string BaseUrl { get; }

    /// <summary>Models whose requests get <c>503 Service Unavailable</c>.</summary>
    public HashSet<string> FailingModels { get; } = new(StringComparer.Ordinal);

    /// <summary>The <c>model</c> of every chat request, in arrival order.</summary>
    public IReadOnlyList<string> RequestedModels => _requestedModels.ToArray();

    /// <summary>The JSON body of every chat request, in arrival order.</summary>
    public IReadOnlyList<JsonNode> RequestBodies => _requestBodies.ToArray();

    /// <summary>
    /// Chooses the answer text from the request body; <c>null</c> (the default) answers <see cref="AnswerOf"/> the model.
    /// Called for one request at a time.
    /// </summary>
    public Func<JsonNode, string>? Responder { get; set; }

    /// <summary>The answer text of a model: <c>来自 &lt;model&gt; 的回答</c>.</summary>
    public static string AnswerOf(string model) => $"来自 {model} 的回答";

    /// <summary>
    /// Stops the server. When the test's <see cref="Responder"/> threw (those requests got <c>500</c>), the exceptions are thrown
    /// here, so the test fails with their cause instead of a confusing model error.
    /// </summary>
    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
        try
        {
            _serving.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The listener was stopped while waiting for a request.
        }

        if (!_responderFailures.IsEmpty)
        {
            throw new AggregateException("FakeOpenAiServer.Responder 抛出了异常", _responderFailures);
        }
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            await AnswerAsync(context);
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        using var response = context.Response;
        if (!context.Request.Url!.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
        {
            response.StatusCode = 404;
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var body = JsonNode.Parse(await reader.ReadToEndAsync())!;
        var model = (string?)body["model"] ?? "";
        _requestedModels.Enqueue(model);
        _requestBodies.Enqueue(body);

        if (FailingModels.Contains(model))
        {
            response.StatusCode = 503;
            return;
        }

        string content;
        try
        {
            content = Responder?.Invoke(body) ?? AnswerOf(model);
        }
        catch (Exception exception)
        {
            // The server goes on serving; Dispose reports the failure.
            _responderFailures.Enqueue(exception);
            response.StatusCode = 500;
            return;
        }

        var reply = new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
            {
                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = content },
                ["finish_reason"] = "stop"
            }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 5 }
        };
        var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
