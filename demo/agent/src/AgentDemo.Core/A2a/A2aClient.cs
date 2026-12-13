using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.A2a;

/// <summary>
/// An A2A client over JSON-RPC and HTTP (chapter 15: discovery, synchronous requests, asynchronous polling). The <see cref="HttpClient"/> is
/// given by the caller; the client never creates one.
/// </summary>
public sealed class A2aClient
{
    private readonly HttpClient _httpClient;
    private readonly string? _apiKey;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _pollTimeout;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeProvider _timeProvider;
    private long _lastRequestId;

    /// <summary>Where each card that this client read came from (its origin: scheme, host and port).</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<AgentCard, Uri> _cardOrigins = new();

    /// <summary>Creates the client.</summary>
    /// <param name="httpClient">Sends every request.</param>
    /// <param name="apiKey">Sent as <c>X-API-Key</c> when it is not empty.</param>
    /// <param name="pollInterval">Wait between two <c>GetTask</c> calls of <see cref="WaitForCompletionAsync"/>.</param>
    /// <param name="pollTimeout">How long <see cref="WaitForCompletionAsync"/> waits in total.</param>
    /// <param name="delay">Waits (tests pass a fake that does not wait).</param>
    /// <param name="timeProvider">Measures the time spent waiting (<c>GetUtcNow()</c>).</param>
    public A2aClient(
        HttpClient httpClient,
        string? apiKey,
        TimeSpan pollInterval,
        TimeSpan pollTimeout,
        Func<TimeSpan, CancellationToken, Task> delay,
        TimeProvider timeProvider)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _apiKey = apiKey;
        _pollInterval = pollInterval;
        _pollTimeout = pollTimeout;
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    /// Reads the agent card: <c>GET &lt;baseUrl&gt;/.well-known/agent-card.json</c> (the path is added to the address with the path rules of URLs: the address
    /// <c>http://host:8765/</c> and <c>http://host:8765</c> give the same request). The request carries <c>A2A-Version: 1.0</c>. An HTTP status that is not
    /// 2xx throws <see cref="A2aException"/> with the code <c>-&lt;status&gt;</c> (404 gives <c>-404</c>) and a message that contains the status number; a body that is not
    /// a card throws <see cref="A2aException"/> with <see cref="A2aErrorCodes.InvalidAgentResponse"/>. The client remembers where the card came from:
    /// the calls with it go only to an endpoint of the same origin (see <see cref="FindEndpoint"/>).
    /// </summary>
    public async Task<AgentCard> GetAgentCardAsync(Uri baseUrl, CancellationToken cancellationToken)
    {
        var address = new Uri(baseUrl, A2aProtocol.WellKnownCardPath);
        using var message = new HttpRequestMessage(HttpMethod.Get, address);
        AddHeaders(message);
        using var response = await _httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        ThrowForStatus(response.StatusCode, body);
        AgentCard card;
        try
        {
            card = JsonSerializer.Deserialize<AgentCard>(body) ?? throw new A2aException(A2aErrorCodes.InvalidAgentResponse, "Agent Card 是空的");
        }
        catch (JsonException exception)
        {
            throw new A2aException(A2aErrorCodes.InvalidAgentResponse, $"Agent Card 的格式不对：{exception.Message}");
        }

        _cardOrigins.AddOrUpdate(card, new Uri(address.GetLeftPart(UriPartial.Authority)));
        return card;
    }

    /// <summary>
    /// Sends <c>text</c> as a user message (new <c>messageId</c> = <c>Guid.NewGuid().ToString("N")</c>, the given <c>contextId</c> when it is not null,
    /// <c>Parts = [A2aPart.FromText(text)]</c>) with the method <see cref="A2aMethods.SendMessage"/>; <c>Configuration.ReturnImmediately</c> is
    /// <c>true</c> when <paramref name="returnImmediately"/> is true and the whole <c>Configuration</c> is left out otherwise. Reads the result as a
    /// <see cref="SendMessageResponse"/>; when its <c>Validate()</c> says it is wrong, throws <see cref="A2aException"/> with
    /// <see cref="A2aErrorCodes.InvalidAgentResponse"/>. A result with a <c>task</c> is returned as it is; a result with a <c>message</c> is wrapped into a
    /// completed task: <c>Id = message.TaskId ?? ""</c>, <c>ContextId = message.ContextId ?? contextId ?? ""</c>, <c>Status = { Completed, Message = message }</c>,
    /// one artifact (<c>ArtifactId = "message"</c>) whose parts are the parts of the message.
    /// </summary>
    public async Task<A2aTask> SendMessageAsync(AgentCard card, string text, string? contextId, bool returnImmediately, CancellationToken cancellationToken)
    {
        var request = new SendMessageRequest
        {
            Message = new A2aMessage { MessageId = Guid.NewGuid().ToString("N"), ContextId = contextId, Role = A2aRole.User, Parts = [A2aPart.FromText(text)] },
            Configuration = returnImmediately ? new SendMessageConfiguration { ReturnImmediately = true } : null
        };
        var response = await RpcAsync<SendMessageResponse>(card, A2aMethods.SendMessage, request, cancellationToken);
        var problem = response.Validate();
        if (problem != null)
        {
            throw new A2aException(A2aErrorCodes.InvalidAgentResponse, problem);
        }

        if (response.Task != null)
        {
            return response.Task;
        }

        var message = response.Message!;
        return new A2aTask
        {
            Id = message.TaskId ?? "",
            ContextId = message.ContextId ?? contextId ?? "",
            Status = new A2aTaskStatus { State = A2aTaskState.Completed, Message = message },
            Artifacts = [new Artifact { ArtifactId = "message", Parts = message.Parts }]
        };
    }

    /// <summary>Reads a task (<see cref="A2aMethods.GetTask"/>); <paramref name="historyLength"/> is sent when it is not null.</summary>
    public Task<A2aTask> GetTaskAsync(AgentCard card, string taskId, int? historyLength, CancellationToken cancellationToken) =>
        RpcAsync<A2aTask>(card, A2aMethods.GetTask, new GetTaskRequest { Id = taskId, HistoryLength = historyLength }, cancellationToken);

    /// <summary>Cancels a task (<see cref="A2aMethods.CancelTask"/>) and returns the task as the server says it now is.</summary>
    public Task<A2aTask> CancelTaskAsync(AgentCard card, string taskId, CancellationToken cancellationToken) =>
        RpcAsync<A2aTask>(card, A2aMethods.CancelTask, new CancelTaskRequest { Id = taskId }, cancellationToken);

    /// <summary>
    /// Asks <c>GetTask</c> again and again until the task is in a terminal state (<see cref="A2aTaskStates.IsTerminal"/>) or waits for the caller
    /// (<see cref="A2aTaskStates.IsInterrupted"/>), and returns it. Between two asks it waits <c>pollInterval</c> with the injected delay. The time spent is
    /// <c>timeProvider.GetUtcNow()</c> now minus the value at the start; when a task is still going and the time spent has reached <c>pollTimeout</c>
    /// (checked after each ask, before the wait), it calls <see cref="CancelTaskAsync"/> once (an <see cref="A2aException"/> from it is ignored) and throws
    /// <see cref="TimeoutException"/>. A cancelled token throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task<A2aTask> WaitForCompletionAsync(AgentCard card, string taskId, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetUtcNow();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var task = await GetTaskAsync(card, taskId, null, cancellationToken);
            if (A2aTaskStates.IsTerminal(task.Status.State) || A2aTaskStates.IsInterrupted(task.Status.State))
            {
                return task;
            }

            if (_timeProvider.GetUtcNow() - started >= _pollTimeout)
            {
                try
                {
                    await CancelTaskAsync(card, taskId, cancellationToken);
                }
                catch (A2aException)
                {
                    // The task could not be cancelled; the caller still gets the timeout.
                }

                throw new TimeoutException($"远程任务 {taskId} 在 {_pollTimeout.TotalSeconds:0.###} 秒内没有结束");
            }

            await _delay(_pollInterval, cancellationToken);
        }
    }

    /// <summary>
    /// The address of the JSON-RPC interface of the card: the first entry of <c>SupportedInterfaces</c> whose <c>ProtocolBinding</c> is <c>JSONRPC</c>
    /// (ignoring case); none gives <see cref="A2aException"/> with <see cref="A2aErrorCodes.UnsupportedOperation"/>. For a card that this client read
    /// with <see cref="GetAgentCardAsync"/>, the endpoint must have the card's origin (scheme, host, port): otherwise
    /// <see cref="A2aException"/> with <see cref="A2aErrorCodes.InvalidAgentResponse"/>, so that a card cannot send the requests (and the
    /// <c>X-API-Key</c>) to another host. A card the caller made itself is used as it is.
    /// </summary>
    private string FindEndpoint(AgentCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        var jsonRpcInterface = card.SupportedInterfaces.FirstOrDefault(item =>
            string.Equals(item.ProtocolBinding, A2aProtocol.JsonRpcBinding, StringComparison.OrdinalIgnoreCase));
        var endpoint = jsonRpcInterface?.Url ?? throw new A2aException(A2aErrorCodes.UnsupportedOperation, "Agent Card 没有 JSONRPC 接口");
        if (_cardOrigins.TryGetValue(card, out var origin))
        {
            var isSameOrigin = Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri)
                && Uri.Compare(endpointUri, origin, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
            if (!isSameOrigin)
            {
                throw new A2aException(A2aErrorCodes.InvalidAgentResponse, $"Agent Card 的接口地址 {endpoint} 与卡片来源 {origin} 不同源，不会向它发送请求");
            }
        }

        return endpoint;
    }

    /// <summary>
    /// Sends one JSON-RPC request to the card's endpoint and returns its <c>result</c> as <typeparamref name="TResult"/>. The id counts up from 1;
    /// the headers are <c>A2A-Version: 1.0</c> and (when there is a key) <c>X-API-Key</c>. HTTP status outside 2xx → <see cref="A2aException"/> with the code
    /// <c>-&lt;status&gt;</c>; a JSON-RPC <c>error</c> → <see cref="A2aException"/> with its code and message; a body that is not a JSON-RPC response or a
    /// result that does not fit the type → <see cref="A2aException"/> with <see cref="A2aErrorCodes.InvalidAgentResponse"/>.
    /// </summary>
    private async Task<TResult> RpcAsync<TResult>(AgentCard card, string method, object parameters, CancellationToken cancellationToken)
        where TResult : class
    {
        var endpoint = FindEndpoint(card);
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = Interlocked.Increment(ref _lastRequestId),
            ["method"] = method,
            ["params"] = JsonSerializer.SerializeToNode(parameters)
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json")
        };
        AddHeaders(message);

        using var response = await _httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        ThrowForStatus(response.StatusCode, body);

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException exception)
        {
            throw new A2aException(A2aErrorCodes.InvalidAgentResponse, $"响应不是 JSON：{exception.Message}");
        }

        if (node is not JsonObject envelope)
        {
            throw new A2aException(A2aErrorCodes.InvalidAgentResponse, "响应不是 JSON-RPC 对象");
        }

        if (envelope["error"] is JsonObject error)
        {
            var code = error["code"] is JsonValue codeValue && codeValue.TryGetValue<int>(out var number) ? number : A2aErrorCodes.InternalError;
            var text = error["message"] is JsonValue textValue && textValue.TryGetValue<string>(out var found) ? found : "";
            throw new A2aException(code, text);
        }

        try
        {
            return envelope["result"].Deserialize<TResult>() ?? throw new A2aException(A2aErrorCodes.InvalidAgentResponse, "响应里没有 result");
        }
        catch (JsonException exception)
        {
            throw new A2aException(A2aErrorCodes.InvalidAgentResponse, $"result 的格式不对：{exception.Message}");
        }
    }

    private void AddHeaders(HttpRequestMessage message)
    {
        message.Headers.TryAddWithoutValidation(A2aHeaders.Version, A2aProtocol.Version);
        if (!string.IsNullOrEmpty(_apiKey))
        {
            message.Headers.TryAddWithoutValidation(A2aHeaders.ApiKey, _apiKey);
        }
    }

    private static void ThrowForStatus(HttpStatusCode status, string body)
    {
        if ((int)status is >= 200 and < 300)
        {
            return;
        }

        var excerpt = body.Length <= 200 ? body : body[..200] + "…";
        throw new A2aException(-(int)status, $"HTTP {(int)status} {status}：{excerpt}");
    }
}
