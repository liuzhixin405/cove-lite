using System.Text;
using System.Text.Json.Nodes;
using AgentDemo.Core.Protocols;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-17")]
[Trait("Card", "C-19")]
public class AC17_JsonRpcConnectionTests : IAsyncDisposable
{
    private readonly List<string> _warnings = [];
    private readonly List<(string Method, JsonNode? Parameters)> _notifications = [];
    private readonly List<JsonRpcConnection> _connections = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }
    }

    /// <summary>A connection whose other end is a test-controlled pair of streams.</summary>
    private (JsonRpcConnection Connection, Stream PeerToConnection, Stream ConnectionToPeer) CreateRaw(
        JsonRpcRequestHandler? requestHandler = null)
    {
        var (connectionInput, connectionOutput, peerReads, peerWrites) = MemoryPipe.CreateDuplex();
        var connection = new JsonRpcConnection(
            connectionInput,
            connectionOutput,
            requestHandler,
            (method, parameters) =>
            {
                _notifications.Add((method, parameters));
                return Task.CompletedTask;
            },
            _warnings.Add);
        _connections.Add(connection);
        connection.Start();
        return (connection, peerWrites, peerReads);
    }

    private static async Task WriteLineAsync(Stream stream, string line)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
    }

    private static async Task<JsonObject> ReadMessageAsync(Stream stream)
    {
        var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        return JsonNode.Parse(line!)!.AsObject();
    }

    /// <summary>The peer side of a conversation: one reader that keeps its buffer between messages.</summary>
    private sealed class Peer
    {
        private readonly StreamReader _reader;
        private readonly Stream _writer;

        public Peer(Stream reads, Stream writes)
        {
            _reader = new StreamReader(reads, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            _writer = writes;
        }

        public async Task<JsonObject> ReceiveAsync()
        {
            var line = await _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return JsonNode.Parse(line!)!.AsObject();
        }

        public Task SendAsync(string line) => WriteLineAsync(_writer, line);
    }

    [Fact]
    public async Task ARequest_IsWrittenAsOneLine_AndTheResultOfTheResponseIsReturned()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var call = connection.SendRequestAsync("tools/list", new JsonObject { ["cursor"] = "p2" }, TimeSpan.FromSeconds(5), CancellationToken.None);
        var request = await peer.ReceiveAsync();
        await peer.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":" + request["id"] + ",\"result\":{\"tools\":[]}}");
        var result = await call;

        Assert.Equal("2.0", request["jsonrpc"]!.GetValue<string>());
        Assert.Equal("tools/list", request["method"]!.GetValue<string>());
        Assert.Equal("p2", request["params"]!["cursor"]!.GetValue<string>());
        Assert.Equal(1, request["id"]!.GetValue<long>());
        Assert.NotNull(result!["tools"]);
    }

    [Fact]
    public async Task TheIds_CountUpFromOne()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var first = connection.SendRequestAsync("a", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        var firstRequest = await peer.ReceiveAsync();
        var second = connection.SendRequestAsync("b", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        var secondRequest = await peer.ReceiveAsync();
        await peer.SendAsync("""{"jsonrpc":"2.0","id":1,"result":1}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","id":2,"result":2}""");
        await Task.WhenAll(first, second);

        Assert.Equal((1, 2), (firstRequest["id"]!.GetValue<int>(), secondRequest["id"]!.GetValue<int>()));
        Assert.False(firstRequest.ContainsKey("params"));
    }

    [Fact]
    public async Task ResponsesInAnyOrder_GoToTheirOwnRequest()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var first = connection.SendRequestAsync("a", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await peer.ReceiveAsync();
        var second = connection.SendRequestAsync("b", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await peer.ReceiveAsync();
        await peer.SendAsync("""{"jsonrpc":"2.0","id":2,"result":"second"}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","id":1,"result":"first"}""");

        Assert.Equal("first", (await first)!.GetValue<string>());
        Assert.Equal("second", (await second)!.GetValue<string>());
    }

    [Fact]
    public async Task AnErrorResponse_ThrowsJsonRpcException_WithCodeMessageAndData()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var call = connection.SendRequestAsync("x", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await peer.ReceiveAsync();
        await peer.SendAsync("""{"jsonrpc":"2.0","id":1,"error":{"code":-32022,"message":"unsupported version","data":{"supported":["2025-11-25"]}}}""");

        var error = await Assert.ThrowsAsync<JsonRpcException>(() => call);
        Assert.Equal(-32022, error.Code);
        Assert.Equal("unsupported version", error.Message);
        Assert.Equal("2025-11-25", error.ErrorData!["supported"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task ANullResult_IsReturnedAsNull()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var call = connection.SendRequestAsync("x", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await peer.ReceiveAsync();
        await peer.SendAsync("""{"jsonrpc":"2.0","id":1,"result":null}""");

        Assert.Null(await call);
    }

    [Fact]
    public async Task NoResponse_ThrowsTimeout_AndALateResponseIsDroppedWithAWarning()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var call = connection.SendRequestAsync("slow", null, TimeSpan.FromMilliseconds(200), CancellationToken.None);
        await peer.ReceiveAsync();

        await Assert.ThrowsAsync<TimeoutException>(() => call);
        await peer.SendAsync("""{"jsonrpc":"2.0","id":1,"result":1}""");
        await WaitUntilAsync(() => _warnings.Count > 0);
        Assert.Contains("没有对应请求", _warnings[0]);
    }

    [Fact]
    public async Task CancellingTheCaller_ThrowsOperationCanceled_NotTimeout()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);
        using var source = new CancellationTokenSource();

        var call = connection.SendRequestAsync("x", null, TimeSpan.FromSeconds(30), source.Token);
        await peer.ReceiveAsync();
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task ANonJsonLine_IsSkippedWithAWarning_AndLaterMessagesStillWork()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var call = connection.SendRequestAsync("x", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await peer.ReceiveAsync();
        await peer.SendAsync("Server starting up…");
        await peer.SendAsync("""[1,2]""");
        await peer.SendAsync("""{"jsonrpc":"2.0","id":1,"result":"ok"}""");

        Assert.Equal("ok", (await call)!.GetValue<string>());
        Assert.Equal(2, _warnings.Count);
        Assert.Contains("Server starting up", _warnings[0]);
    }

    [Fact]
    public async Task BlankLines_AreIgnoredWithoutAWarning()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var call = connection.SendRequestAsync("x", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await peer.ReceiveAsync();
        await peer.SendAsync("");
        await peer.SendAsync("   ");
        await peer.SendAsync("""{"jsonrpc":"2.0","id":1,"result":1}""");
        await call;

        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task AMessageSplitIntoSeveralWrites_IsStillOneLine()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var call = connection.SendRequestAsync("x", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await peer.ReceiveAsync();
        await toConnection.WriteAsync(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,"));
        await Task.Delay(20);
        await toConnection.WriteAsync(Encoding.UTF8.GetBytes("\"result\":\"中文\"}\n"));

        Assert.Equal("中文", (await call)!.GetValue<string>());
    }

    [Fact]
    public async Task AnIncomingRequest_IsAnsweredByTheHandler_WithTheSameId()
    {
        var (_, toConnection, fromConnection) = CreateRaw((method, parameters, _) =>
            Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = method + ":" + parameters!["n"] }));
        var peer = new Peer(fromConnection, toConnection);

        await peer.SendAsync("""{"jsonrpc":"2.0","id":"abc","method":"ping","params":{"n":7}}""");
        var response = await peer.ReceiveAsync();

        Assert.Equal("abc", response["id"]!.GetValue<string>());
        Assert.Equal("ping:7", response["result"]!["echo"]!.GetValue<string>());
        Assert.False(response.ContainsKey("error"));
    }

    [Fact]
    public async Task AHandlerThatThrowsJsonRpcException_GivesAnErrorResponseWithItsCode()
    {
        var (_, toConnection, fromConnection) = CreateRaw((_, _, _) => throw new JsonRpcException(-32602, "bad params", new JsonObject { ["field"] = "name" }));
        var peer = new Peer(fromConnection, toConnection);

        await peer.SendAsync("""{"jsonrpc":"2.0","id":5,"method":"x"}""");
        var response = await peer.ReceiveAsync();

        Assert.Equal(5, response["id"]!.GetValue<int>());
        Assert.Equal(-32602, response["error"]!["code"]!.GetValue<int>());
        Assert.Equal("bad params", response["error"]!["message"]!.GetValue<string>());
        Assert.Equal("name", response["error"]!["data"]!["field"]!.GetValue<string>());
    }

    [Fact]
    public async Task AHandlerThatThrowsAnythingElse_GivesInternalError()
    {
        var (_, toConnection, fromConnection) = CreateRaw((_, _, _) => throw new InvalidOperationException("boom"));
        var peer = new Peer(fromConnection, toConnection);

        await peer.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"x"}""");
        var response = await peer.ReceiveAsync();

        Assert.Equal(-32603, response["error"]!["code"]!.GetValue<int>());
        Assert.Contains("boom", response["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithoutAHandler_EveryRequestIsMethodNotFound()
    {
        var (_, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        await peer.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"anything"}""");
        var response = await peer.ReceiveAsync();

        Assert.Equal(-32601, response["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task ANotification_GoesToTheNotificationHandler_AndGetsNoAnswer()
    {
        var (_, toConnection, fromConnection) = CreateRaw((_, _, _) => Task.FromResult<JsonNode?>(null));
        var peer = new Peer(fromConnection, toConnection);

        await peer.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized","params":{"a":1}}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","id":9,"method":"after"}""");
        var next = await peer.ReceiveAsync();

        Assert.Equal(9, next["id"]!.GetValue<int>());
        var notification = Assert.Single(_notifications);
        Assert.Equal("notifications/initialized", notification.Method);
        Assert.Equal(1, notification.Parameters!["a"]!.GetValue<int>());
    }

    [Fact]
    public async Task SendNotification_WritesAMessageWithoutAnId()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        await connection.SendNotificationAsync("notifications/initialized", null, CancellationToken.None);
        var message = await peer.ReceiveAsync();

        Assert.Equal("notifications/initialized", message["method"]!.GetValue<string>());
        Assert.False(message.ContainsKey("id"));
    }

    [Fact]
    public async Task ASlowRequestHandler_DoesNotBlockTheRestOfTheInput()
    {
        var release = new TaskCompletionSource();
        var (_, toConnection, fromConnection) = CreateRaw(async (method, _, _) =>
        {
            if (method == "slow")
            {
                await release.Task;
            }

            return JsonValue.Create(method);
        });
        var peer = new Peer(fromConnection, toConnection);

        await peer.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"slow"}""");
        await peer.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"fast"}""");
        var first = await peer.ReceiveAsync();
        release.SetResult();
        var second = await peer.ReceiveAsync();

        Assert.Equal(2, first["id"]!.GetValue<int>());
        Assert.Equal(1, second["id"]!.GetValue<int>());
    }

    [Fact]
    public async Task WhenTheInputEnds_OpenRequestsFail_AndCompletionIsDone()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var call = connection.SendRequestAsync("x", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await peer.ReceiveAsync();
        await toConnection.DisposeAsync();

        await Assert.ThrowsAsync<EndOfStreamException>(() => call);
        await connection.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Dispose_FailsOpenRequests_StopsTheLoop_AndLaterCallsThrow()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);
        var call = connection.SendRequestAsync("x", null, TimeSpan.FromSeconds(30), CancellationToken.None);
        await peer.ReceiveAsync();

        await connection.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => connection.SendRequestAsync("y", null, TimeSpan.FromSeconds(1), CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => connection.SendNotificationAsync("y", null, CancellationToken.None));
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task ParallelRequests_AreAllWrittenAsWholeLines()
    {
        var (connection, toConnection, fromConnection) = CreateRaw();
        var peer = new Peer(fromConnection, toConnection);

        var calls = Enumerable.Range(0, 50)
            .Select(index => connection.SendRequestAsync("m" + index, new JsonObject { ["text"] = new string('字', 400) }, TimeSpan.FromSeconds(10), CancellationToken.None))
            .ToArray();
        for (var index = 0; index < 50; index++)
        {
            var request = await peer.ReceiveAsync();
            await peer.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":" + request["id"] + ",\"result\":\"" + request["method"]!.GetValue<string>() + "\"}");
        }

        var results = (await Task.WhenAll(calls)).Select(result => result!.GetValue<string>()).OrderBy(text => text).ToArray();
        Assert.Equal(50, results.Distinct().Count());
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var pipe = new MemoryPipe();

        Assert.Throws<ArgumentNullException>(() => new JsonRpcConnection(null!, pipe.Writer, null, null, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new JsonRpcConnection(pipe.Reader, null!, null, null, _ => { }));
        Assert.Throws<ArgumentNullException>(() => new JsonRpcConnection(pipe.Reader, pipe.Writer, null, null, null!));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "条件在 5 秒内没有满足");
    }

    [Fact]
    public async Task ARequestAfterTheInputEnded_FailsAtOnce_InsteadOfWaitingForItsTimeout()
    {
        var (connection, toConnection, _) = CreateRaw();
        await toConnection.DisposeAsync();
        await connection.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        var call = connection.SendRequestAsync("x", null, TimeSpan.FromMinutes(5), CancellationToken.None);

        await Assert.ThrowsAsync<EndOfStreamException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ALineWithADuplicateKey_IsIgnored_AndTheConnectionGoesOn()
    {
        var (connection, toConnection, _) = CreateRaw();

        await WriteLineAsync(toConnection, """{"jsonrpc":"2.0","method":"first","method":"second"}""");
        await WriteLineAsync(toConnection, """{"jsonrpc":"2.0","id":1,"error":{"code":1,"code":2}}""");
        await WriteLineAsync(toConnection, """{"jsonrpc":"2.0","method":"after"}""");
        await toConnection.DisposeAsync();
        await connection.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "after" }, _notifications.Select(notification => notification.Method).ToArray());
        Assert.Equal(2, _warnings.Count);
    }
}
