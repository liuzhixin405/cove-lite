using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Safety;

namespace AgentDemo.Core.A2a;

/// <summary>
/// Offers an <see cref="IAgent"/> to other agents with A2A v1.0 over JSON-RPC and HTTP (chapter 15). <c>GET /.well-known/agent-card.json</c> gives the card,
/// <c>POST /a2a</c> takes the requests. Every message becomes a task that the agent works on in the background; the task store keeps its life cycle.
/// </summary>
public sealed class A2aServer : IAsyncDisposable
{
    private const int MaximumBodyBytes = 1024 * 1024;
    private const string RpcPath = "/a2a";

    private readonly A2aOptions _options;
    private readonly AgentCard _card;
    private readonly IAgent _backend;
    private readonly A2aTaskStore _store;
    private readonly AuditLog? _audit;
    private readonly Action<string> _log;
    private readonly string _cardJson;
    private readonly string _cardETag;
    private readonly ConcurrentDictionary<string, SharedState> _contexts = new();
    private readonly ConcurrentDictionary<string, RunningTask> _running = new();
    private readonly CancellationTokenSource _stop = new();
    private HttpListener? _listener;
    private Task _acceptLoop = Task.CompletedTask;
    private int _stopped;

    /// <summary>Creates the server (nothing is listened to before <see cref="Start"/>).</summary>
    /// <param name="options">Prefix to listen on, API key.</param>
    /// <param name="card">The card to publish.</param>
    /// <param name="backend">The agent that does the work.</param>
    /// <param name="store">Keeps the tasks.</param>
    /// <param name="audit">Receives one entry per request; <c>null</c> writes none.</param>
    /// <param name="log">Where diagnostics go.</param>
    public A2aServer(A2aOptions options, AgentCard card, IAgent backend, A2aTaskStore store, AuditLog? audit, Action<string> log)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _card = card ?? throw new ArgumentNullException(nameof(card));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _audit = audit;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _cardJson = JsonSerializer.Serialize(card);
        _cardETag = "\"" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_cardJson)))[..16].ToLowerInvariant() + "\"";
    }

    /// <summary>Starts listening on <see cref="A2aOptions.ListenPrefix"/> and returns at once; requests are served in the background.</summary>
    /// <exception cref="InvalidOperationException">The prefix cannot be listened on.</exception>
    public void Start()
    {
        var listener = new HttpListener();
        listener.Prefixes.Add(_options.ListenPrefix);
        try
        {
            listener.Start();
        }
        catch (HttpListenerException exception)
        {
            throw new InvalidOperationException($"无法监听 {_options.ListenPrefix}：{exception.Message}", exception);
        }

        _listener = listener;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener));
    }

    /// <summary>Stops listening, cancels the tasks that still run and waits until everything has ended.</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        await _stop.CancelAsync();
        _listener?.Close();
        await _acceptLoop;
        await Task.WhenAll(_running.Values.Select(item => item.Completion).ToArray());
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task AcceptLoopAsync(HttpListener listener)
    {
        var handlers = new ConcurrentDictionary<Task, byte>();
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                break;
            }

            var handler = Task.Run(() => HandleHttpAsync(context));
            handlers[handler] = 0;
            _ = handler.ContinueWith(done => handlers.TryRemove(done, out _), TaskScheduler.Default);
        }

        await Task.WhenAll(handlers.Keys);
    }

    private async Task HandleHttpAsync(HttpListenerContext context)
    {
        try
        {
            var path = context.Request.Url?.AbsolutePath ?? "";
            if (context.Request.HttpMethod == "GET" && path == A2aProtocol.WellKnownCardPath)
            {
                ServeCard(context);
            }
            else if (context.Request.HttpMethod == "POST" && path == RpcPath)
            {
                await HandleRpcAsync(context);
            }
            else
            {
                Respond(context, HttpStatusCode.NotFound, "text/plain", "not found");
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // The server is stopping while a request waits (a SendMessage without returnImmediately): it ends without faulting
            // the handler, which StopAsync waits for.
            TryRespond(context, HttpStatusCode.ServiceUnavailable, "text/plain", "server stopping");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _log($"处理请求时出错：{exception.Message}");
            TryRespond(context, HttpStatusCode.InternalServerError, "text/plain", "internal error");
        }
    }

    private void ServeCard(HttpListenerContext context)
    {
        context.Response.Headers["Cache-Control"] = "max-age=300";
        context.Response.Headers["ETag"] = _cardETag;
        if (context.Request.Headers["If-None-Match"] == _cardETag)
        {
            Respond(context, HttpStatusCode.NotModified, "application/json", "");
            return;
        }

        Respond(context, HttpStatusCode.OK, "application/json", _cardJson);
    }

    private async Task HandleRpcAsync(HttpListenerContext context)
    {
        if (!IsAuthorised(context.Request))
        {
            await WriteAuditAsync("unauthorized", "-", new JsonObject());
            Respond(context, HttpStatusCode.Unauthorized, "text/plain", "unauthorized");
            return;
        }

        var body = await ReadBodyAsync(context.Request);
        if (body == null)
        {
            Respond(context, HttpStatusCode.RequestEntityTooLarge, "text/plain", "request too large");
            return;
        }

        var version = context.Request.Headers[A2aHeaders.Version];
        JsonNode? id = null;
        JsonNode? result = null;
        A2aException? error = null;
        string method = "";
        string runId = "-";
        try
        {
            if (version != A2aProtocol.Version)
            {
                throw new A2aException(A2aErrorCodes.VersionNotSupported, $"不支持的协议版本：{(string.IsNullOrEmpty(version) ? "0.3（没有 A2A-Version 头）" : version)}，支持 {A2aProtocol.Version}");
            }

            var request = ParseRequest(body);
            id = request["id"]?.DeepClone();
            method = request["method"]!.GetValue<string>();
            result = await DispatchAsync(method, request["params"], _stop.Token);
            runId = (result as JsonObject)?["task"]?["id"]?.GetValue<string>() ?? runId;
        }
        catch (A2aException exception)
        {
            error = exception;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _log($"{method} 内部错误：{exception}");
            error = new A2aException(A2aErrorCodes.InternalError, "内部错误");
        }

        // The audit entry is written before the answer leaves, so a caller that has the answer can rely on the entry.
        await WriteAuditAsync(method.Length == 0 ? "invalid" : method, runId, new JsonObject { ["version"] = version });
        RespondRpc(context, id, result, error);
    }

    private bool IsAuthorised(HttpListenerRequest request)
    {
        if (string.IsNullOrEmpty(_options.ApiKey))
        {
            return true;
        }

        var given = Encoding.UTF8.GetBytes(request.Headers[A2aHeaders.ApiKey] ?? "");
        var expected = Encoding.UTF8.GetBytes(_options.ApiKey);
        return given.Length == expected.Length && CryptographicOperations.FixedTimeEquals(given, expected);
    }

    private static async Task<string?> ReadBodyAsync(HttpListenerRequest request)
    {
        if (request.ContentLength64 > MaximumBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.InputStream.ReadAsync(chunk)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaximumBodyBytes)
            {
                return null;
            }
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static JsonObject ParseRequest(string body)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException exception)
        {
            throw new A2aException(A2aErrorCodes.ParseError, $"不是有效的 JSON：{exception.Message}");
        }

        if (node is not JsonObject request || request["method"] is not JsonValue method || !method.TryGetValue<string>(out _))
        {
            throw new A2aException(A2aErrorCodes.InvalidRequest, "不是有效的 JSON-RPC 请求");
        }

        return request;
    }

    private async Task<JsonNode?> DispatchAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        switch (method)
        {
            case A2aMethods.SendMessage:
                return await SendMessageAsync(ReadParams<SendMessageRequest>(parameters), cancellationToken);
            case A2aMethods.GetTask:
                var get = ReadParams<GetTaskRequest>(parameters);
                var task = Guard(() => _store.TryGet(get.Id, get.HistoryLength))
                    ?? throw new A2aException(A2aErrorCodes.TaskNotFound, $"没有这个任务：{get.Id}");
                return JsonSerializer.SerializeToNode(task);
            case A2aMethods.ListTasks:
                var list = ReadParams<ListTasksRequest>(parameters);
                return JsonSerializer.SerializeToNode(Guard(() => _store.List(list)));
            case A2aMethods.CancelTask:
                return CancelTask(ReadParams<CancelTaskRequest>(parameters));
            case A2aMethods.SendStreamingMessage:
            case A2aMethods.SubscribeToTask:
                throw new A2aException(A2aErrorCodes.UnsupportedOperation, "这个服务器不支持流式传输");
            case A2aMethods.GetExtendedAgentCard:
                throw new A2aException(A2aErrorCodes.ExtendedAgentCardNotConfigured, "没有扩展的 Agent Card");
            default:
                throw new A2aException(A2aErrorCodes.MethodNotFound, $"没有这个方法：{method}");
        }
    }

    private static T ReadParams<T>(JsonNode? parameters)
        where T : class, new()
    {
        if (parameters == null)
        {
            return new T();
        }

        try
        {
            return parameters.Deserialize<T>() ?? new T();
        }
        catch (JsonException exception)
        {
            throw new A2aException(A2aErrorCodes.InvalidParams, $"参数格式不对：{exception.Message}");
        }
    }

    /// <summary>Runs a store call and turns the store's argument errors into <c>-32602</c>.</summary>
    private static T Guard<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (Exception exception) when (exception is ArgumentException)
        {
            throw new A2aException(A2aErrorCodes.InvalidParams, exception.Message);
        }
    }

    private async Task<JsonNode?> SendMessageAsync(SendMessageRequest request, CancellationToken cancellationToken)
    {
        var message = request.Message;
        var problem = message.Parts.Count == 0 ? "message.parts 不能为空" : message.Parts.Select(part => part.Validate()).FirstOrDefault(text => text != null);
        if (problem != null)
        {
            throw new A2aException(A2aErrorCodes.InvalidParams, problem);
        }

        // Checked before the task starts: a wrong value must not leave a running task behind an error answer.
        if (request.Configuration?.HistoryLength < 0)
        {
            throw new A2aException(A2aErrorCodes.InvalidParams, "configuration.historyLength 不能是负数");
        }

        var text = string.Join("\n", message.Parts.Where(part => part.Text != null).Select(part => part.Text));
        if (text.Length == 0)
        {
            throw new A2aException(A2aErrorCodes.ContentTypeNotSupported, "这个服务器只接受文本内容");
        }

        var task = ResumeOrCreate(message);
        var running = StartTask(task.Id, task.ContextId, text);
        var returnImmediately = request.Configuration?.ReturnImmediately == true;
        if (!returnImmediately)
        {
            await running.Settled.Task.WaitAsync(cancellationToken);
        }

        var current = _store.TryGet(task.Id, request.Configuration?.HistoryLength)!;
        return new JsonObject { ["task"] = JsonSerializer.SerializeToNode(current) };
    }

    /// <summary>A message for an existing task that waits for input continues that task; every other message starts a new one.</summary>
    private A2aTask ResumeOrCreate(A2aMessage message)
    {
        if (!string.IsNullOrEmpty(message.TaskId))
        {
            var existing = _store.TryGet(message.TaskId, 0) ?? throw new A2aException(A2aErrorCodes.TaskNotFound, $"没有这个任务：{message.TaskId}");
            if (A2aTaskStates.IsTerminal(existing.Status.State))
            {
                throw new A2aException(A2aErrorCodes.UnsupportedOperation, "任务已经结束，不能再发消息");
            }

            if (existing.Status.State != A2aTaskState.InputRequired)
            {
                throw new A2aException(A2aErrorCodes.UnsupportedOperation, "任务正在处理，现在不能再发消息");
            }

            _store.AppendHistory(existing.Id, message);
            return existing;
        }

        return _store.Create(message);
    }

    private RunningTask StartTask(string taskId, string contextId, string text)
    {
        var running = new RunningTask();
        running.Source = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _running[taskId] = running;
        running.Completion = Task.Run(() => RunTaskAsync(taskId, contextId, text, running));
        return running;
    }

    private async Task RunTaskAsync(string taskId, string contextId, string text, RunningTask running)
    {
        try
        {
            if (!TryMove(taskId, A2aTaskState.Working, null))
            {
                return;
            }

            var state = _contexts.GetOrAdd(contextId, _ => new SharedState());
            var agentContext = new AgentContext { Input = text, State = state, Trace = NullTraceSink.Instance, Depth = 0 };
            var outcome = await _backend.RunAsync(agentContext, running.Source.Token);

            if (outcome.Success)
            {
                if (!running.Source.IsCancellationRequested)
                {
                    _store.AddArtifact(taskId, new Artifact { ArtifactId = "result", Name = "result", Parts = [A2aPart.FromText(outcome.Output)] });
                }

                TryMove(taskId, A2aTaskState.Completed, null);
            }
            else
            {
                var reason = string.IsNullOrEmpty(outcome.Error) ? outcome.Output : outcome.Error;
                TryMove(taskId, A2aTaskState.Failed, AgentMessage(reason));
            }
        }
        catch (OperationCanceledException) when (running.Source.IsCancellationRequested)
        {
            // Cancelled: CancelTask has moved the task to Canceled, or the server is stopping.
        }
        catch (Exception exception)
        {
            _log($"任务 {taskId} 出错：{exception}");
            TryMove(taskId, A2aTaskState.Failed, AgentMessage("智能体内部错误"));
        }
        finally
        {
            // Removed before the source is disposed, so that CancelTask finds either a usable source or none.
            _running.TryRemove(taskId, out _);
            running.Settled.TrySetResult();
            running.Source.Dispose();
        }
    }

    /// <summary>
    /// Moves the task; false when the store refuses: the task has ended meanwhile (for example because it was cancelled), or the
    /// store has already forgotten it (a cancelled task can be dropped when the store is full).
    /// </summary>
    private bool TryMove(string taskId, A2aTaskState next, A2aMessage? message)
    {
        try
        {
            _store.Transition(taskId, next, message);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (A2aException exception) when (exception.Code == A2aErrorCodes.TaskNotFound)
        {
            return false;
        }
    }

    private JsonNode CancelTask(CancelTaskRequest request)
    {
        if (!_store.TryCancel(request.Id, out var task, out var code))
        {
            throw new A2aException(code, code == A2aErrorCodes.TaskNotFound ? $"没有这个任务：{request.Id}" : "任务已经结束，不能取消");
        }

        if (_running.TryGetValue(request.Id, out var running))
        {
            try
            {
                running.Source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run ended between the lookup and the cancel; the store already has the task as cancelled.
            }

            running.Settled.TrySetResult();
        }

        return JsonSerializer.SerializeToNode(task)!;
    }

    private static A2aMessage AgentMessage(string text) => new()
    {
        MessageId = Guid.NewGuid().ToString("N"),
        Role = A2aRole.Agent,
        Parts = [A2aPart.FromText(text)]
    };

    private static void RespondRpc(HttpListenerContext context, JsonNode? id, JsonNode? result, A2aException? error)
    {
        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone() };
        if (error != null)
        {
            response["error"] = new JsonObject { ["code"] = error.Code, ["message"] = error.Message };
            if (error.Code == A2aErrorCodes.VersionNotSupported)
            {
                response["error"]!["data"] = new JsonObject { ["supported"] = new JsonArray(A2aProtocol.Version) };
            }
        }
        else
        {
            response["result"] = result?.DeepClone();
        }

        Respond(context, HttpStatusCode.OK, "application/json", response.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    private static void Respond(HttpListenerContext context, HttpStatusCode status, string contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.StatusCode = (int)status;
        context.Response.ContentType = contentType + "; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
        context.Response.Close();
    }

    private static void TryRespond(HttpListenerContext context, HttpStatusCode status, string contentType, string body)
    {
        try
        {
            Respond(context, status, contentType, body);
        }
        catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            // The client has gone.
        }
    }

    private async Task WriteAuditAsync(string method, string runId, JsonObject data)
    {
        if (_audit == null)
        {
            return;
        }

        try
        {
            data["method"] = method;
            await _audit.AppendAsync("a2a_request", runId, data, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log($"审计日志写入失败：{exception.Message}");
        }
    }

    private sealed class RunningTask
    {
        public CancellationTokenSource Source { get; set; } = null!;

        public Task Completion { get; set; } = Task.CompletedTask;

        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
