using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.Protocols;

/// <summary>An error answer of a JSON-RPC peer, or an error this side sends back (chapter 10, 15: JSON-RPC 2.0).</summary>
public sealed class JsonRpcException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="code">The JSON-RPC error code, for example <c>-32601</c>.</param>
    /// <param name="message">The error message.</param>
    /// <param name="data">The optional <c>data</c> of the error.</param>
    public JsonRpcException(int code, string message, JsonNode? data = null)
        : base(message)
    {
        Code = code;
        ErrorData = data;
    }

    /// <summary>The error code.</summary>
    public int Code { get; }

    /// <summary>The <c>data</c> member of the error, if any.</summary>
    public JsonNode? ErrorData { get; }
}

/// <summary>Answers a request of the peer; the returned node is the <c>result</c>. Throw <see cref="JsonRpcException"/> to answer with an error.</summary>
public delegate Task<JsonNode?> JsonRpcRequestHandler(string method, JsonNode? parameters, CancellationToken cancellationToken);

/// <summary>Receives a notification of the peer.</summary>
public delegate Task JsonRpcNotificationHandler(string method, JsonNode? parameters);

/// <summary>
/// JSON-RPC 2.0 over a pair of streams, one message per line in UTF-8 (the framing of MCP over stdio).
/// Requests of both directions can be open at the same time; responses may come in any order.
/// </summary>
public sealed class JsonRpcConnection : IAsyncDisposable
{
    private static readonly JsonSerializerOptions WriteOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(2);

    private readonly StreamReader _reader;
    private readonly Stream _output;
    private readonly JsonRpcRequestHandler? _requestHandler;
    private readonly JsonRpcNotificationHandler? _notificationHandler;
    private readonly Action<string> _warn;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task _readLoop = Task.CompletedTask;
    private long _lastId;
    private int _started;
    private int _disposed;
    private int _inputEnded;

    /// <summary>Creates the connection. Nothing is read before <see cref="Start"/>.</summary>
    /// <param name="input">The stream messages of the peer come from.</param>
    /// <param name="output">The stream messages to the peer go to.</param>
    /// <param name="requestHandler">Answers requests of the peer; <c>null</c> answers every request with <c>-32601</c>.</param>
    /// <param name="notificationHandler">Receives notifications; <c>null</c> ignores them.</param>
    /// <param name="warn">Called with a text for every input line that is not a valid JSON-RPC message (the line is skipped).</param>
    public JsonRpcConnection(
        Stream input,
        Stream output,
        JsonRpcRequestHandler? requestHandler,
        JsonRpcNotificationHandler? notificationHandler,
        Action<string> warn)
    {
        ArgumentNullException.ThrowIfNull(input);
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _reader = new StreamReader(input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        _requestHandler = requestHandler;
        _notificationHandler = notificationHandler;
        _warn = warn ?? throw new ArgumentNullException(nameof(warn));
    }

    /// <summary>Completes when the input has ended or the connection was disposed. Never faults.</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    /// <summary>Starts the read loop; calling it again does nothing.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _readLoop = Task.Run(() => ReadLoopAsync(_stop.Token));
        Completion = _readLoop;
    }

    /// <summary>
    /// Sends a request and waits for its response. The id is the next whole number (1, 2, …). Returns the <c>result</c> (null for a JSON
    /// <c>null</c>); an error response throws <see cref="JsonRpcException"/>; no response within <paramref name="timeout"/> throws
    /// <see cref="TimeoutException"/> (the late response is dropped); a disposed connection throws <see cref="ObjectDisposedException"/>;
    /// an input that ended before the response throws <see cref="EndOfStreamException"/>.
    /// </summary>
    public async Task<JsonNode?> SendRequestAsync(string method, JsonNode? parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        var id = Interlocked.Increment(ref _lastId);
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            // The read loop marks the end of the input before it fails the pending requests: a request registered after that would
            // otherwise wait for its whole timeout.
            if (Volatile.Read(ref _inputEnded) == 1)
            {
                throw new EndOfStreamException("JSON-RPC 连接的输入已结束");
            }

            var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (parameters != null)
            {
                message["params"] = parameters.DeepClone();
            }

            await WriteAsync(message, cancellationToken);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                return await completion.Task.WaitAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"JSON-RPC 请求 {method} 在 {timeout.TotalSeconds:0.###} 秒内没有收到响应");
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a notification (a message without an id; no answer comes).</summary>
    public Task SendNotificationAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters != null)
        {
            message["params"] = parameters.DeepClone();
        }

        return WriteAsync(message, cancellationToken);
    }

    /// <summary>
    /// Stops the read loop (waiting at most two seconds for it), fails every open request with <see cref="ObjectDisposedException"/>
    /// and releases what the connection holds. The streams themselves are not closed; they belong to the caller.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        FailPending(() => new ObjectDisposedException(nameof(JsonRpcConnection)));
        await _stop.CancelAsync();
        try
        {
            await _readLoop.WaitAsync(DisposeWait);
        }
        catch (TimeoutException)
        {
            // The read is stuck inside a stream that ignores cancellation; closing that stream is the caller's job.
        }

        _stop.Dispose();
        _writeGate.Dispose();
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(cancellationToken);
                if (line == null)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    try
                    {
                        await DispatchAsync(line, cancellationToken);
                    }
                    catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException)
                    {
                        // A line that breaks while it is read (a duplicate key deeper in the object, a field of the wrong type) is
                        // dropped; one bad line must not end the connection.
                        _warn($"忽略无法处理的一行：{Shorten(line)}（{exception.Message}）");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
        catch (IOException)
        {
            // The peer closed the pipe abruptly; the pending requests are failed below.
        }
        catch (ObjectDisposedException)
        {
            // The caller disposed the input stream first; that also ends the input.
        }
        finally
        {
            Volatile.Write(ref _inputEnded, 1);
            FailPending(() => new EndOfStreamException("JSON-RPC 连接的输入已结束"));
        }
    }

    /// <summary>
    /// Handles one incoming line. Requests run concurrently (each on its own task) so a slow answer does not hold up the others.
    /// Notifications are handled here, before the next line is read: their effect (for example <c>notifications/initialized</c>)
    /// must be in place before the requests that the peer sends after them.
    /// </summary>
    private async Task DispatchAsync(string line, CancellationToken cancellationToken)
    {
        JsonObject? message;
        try
        {
            message = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException exception)
        {
            _warn($"忽略不是 JSON 的一行：{Shorten(line)}（{exception.Message}）");
            return;
        }

        if (message == null)
        {
            _warn($"忽略不是 JSON 对象的一行：{Shorten(line)}");
            return;
        }

        if (message["method"] is JsonValue methodValue && methodValue.TryGetValue<string>(out var method))
        {
            bool isNotification = !message.TryGetPropertyValue("id", out var idNode) || idNode == null;
            if (isNotification)
            {
                await HandleNotificationAsync(method, message["params"]);
                return;
            }

            _ = Task.Run(() => HandleRequestAsync(message, method, cancellationToken), CancellationToken.None);
            return;
        }

        if (message.ContainsKey("result") || message.ContainsKey("error"))
        {
            CompletePending(message);
            return;
        }

        _warn($"忽略不是请求也不是响应的一行：{Shorten(line)}");
    }

    private void CompletePending(JsonObject response)
    {
        if (!TryReadId(response["id"], out var id) || !_pending.TryGetValue(id, out var completion))
        {
            _warn($"忽略没有对应请求的响应：{Shorten(response.ToJsonString())}");
            return;
        }

        if (response["error"] is JsonObject error)
        {
            var code = error["code"] is JsonValue codeValue && codeValue.TryGetValue<int>(out var number) ? number : -32603;
            var text = error["message"] is JsonValue messageValue && messageValue.TryGetValue<string>(out var found) ? found : "";
            completion.TrySetException(new JsonRpcException(code, text, error["data"]?.DeepClone()));
            return;
        }

        completion.TrySetResult(response["result"]?.DeepClone());
    }

    private async Task HandleRequestAsync(JsonObject message, string method, CancellationToken cancellationToken)
    {
        var parameters = message["params"];
        var idNode = message["id"];

        JsonObject response;
        try
        {
            if (_requestHandler == null)
            {
                throw new JsonRpcException(-32601, $"Method not found: {method}");
            }

            var result = await _requestHandler(method, parameters, cancellationToken);
            response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode!.DeepClone(), ["result"] = result?.DeepClone() };
        }
        catch (JsonRpcException exception)
        {
            response = ErrorResponse(idNode!, exception.Code, exception.Message, exception.ErrorData);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            response = ErrorResponse(idNode!, -32603, exception.Message, null);
        }

        try
        {
            await WriteAsync(response, cancellationToken);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or IOException or OperationCanceledException)
        {
            // The connection ended while the answer was being written; nobody is left to read it.
        }
    }

    private async Task HandleNotificationAsync(string method, JsonNode? parameters)
    {
        if (_notificationHandler == null)
        {
            return;
        }

        try
        {
            await _notificationHandler(method, parameters);
        }
        catch (Exception exception)
        {
            // Runs inside the read loop: any exception (a cancellation of the handler's own work included) must not stop reading.
            _warn($"处理通知 {method} 时出错：{exception.Message}");
        }
    }

    private static JsonObject ErrorResponse(JsonNode id, int code, string message, JsonNode? data)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data != null)
        {
            error["data"] = data.DeepClone();
        }

        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = error };
    }

    private async Task WriteAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var line = message.ToJsonString(WriteOptions) + "\n";
        var bytes = new UTF8Encoding(false).GetBytes(line);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await _output.WriteAsync(bytes, cancellationToken);
            await _output.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void FailPending(Func<Exception> createException)
    {
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var completion))
            {
                completion.TrySetException(createException());
            }
        }
    }

    private static bool TryReadId(JsonNode? node, out long id)
    {
        id = 0;
        if (node is not JsonValue value)
        {
            return false;
        }

        if (value.TryGetValue<long>(out id))
        {
            return true;
        }

        return value.TryGetValue<string>(out var text) && long.TryParse(text, out id);
    }

    private static string Shorten(string text) => text.Length <= 200 ? text : text[..200] + "…";
}
