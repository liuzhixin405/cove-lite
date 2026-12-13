using System.Text;
using System.Text.Json.Nodes;
using AgentDemo.Core.Protocols;

namespace AgentDemo.Tests.TestSupport;

/// <summary>
/// The server side of a conversation for client tests: it answers requests with a script and records everything it receives.
/// The handler throws <see cref="JsonRpcException"/> to answer with an error, and may return a task that never ends to stay silent.
/// </summary>
internal sealed class FakeMcpServer : IAsyncDisposable
{
    private readonly JsonRpcConnection _connection;
    private readonly Stream _serverOutput;

    public FakeMcpServer(Func<string, JsonNode?, Task<JsonNode?>> handler)
    {
        var (clientInput, clientOutput, serverInput, serverOutput) = MemoryPipe.CreateDuplex();
        ClientInput = clientInput;
        ClientOutput = clientOutput;
        _serverOutput = serverOutput;
        _connection = new JsonRpcConnection(
            serverInput,
            serverOutput,
            async (method, parameters, cancellationToken) =>
            {
                lock (Requests)
                {
                    Requests.Add((method, parameters?.DeepClone()));
                }

                return await handler(method, parameters);
            },
            (method, parameters) =>
            {
                lock (Notifications)
                {
                    Notifications.Add(method);
                }

                return Task.CompletedTask;
            },
            _ => { });
        _connection.Start();
    }

    public FakeMcpServer(Func<string, JsonNode?, JsonNode?> handler)
        : this((method, parameters) => Task.FromResult(handler(method, parameters)))
    {
    }

    public Stream ClientInput { get; }

    public Stream ClientOutput { get; }

    public List<(string Method, JsonNode? Params)> Requests { get; } = [];

    public List<string> Notifications { get; } = [];

    /// <summary>Writes a line as it is, for example a log line that is not JSON.</summary>
    public Task WriteRawLineAsync(string line) => _serverOutput.WriteAsync(Encoding.UTF8.GetBytes(line + "\n")).AsTask();

    public JsonObject? ParamsOf(string method, int occurrence = 0) =>
        Requests.Where(request => request.Method == method).ElementAtOrDefault(occurrence).Params as JsonObject;

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
}
