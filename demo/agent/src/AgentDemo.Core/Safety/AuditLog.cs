using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.Safety;

/// <summary>An append-only record of guard decisions, approvals and escalations (chapter 18, audit; chapter 19, compliance).</summary>
public sealed class AuditLog
{
    private readonly string _filePath;
    private readonly TimeProvider _timeProvider;
    private readonly object _lock = new();

    /// <summary>Creates the log; the file and its directory are created by the first entry.</summary>
    public AuditLog(string filePath, TimeProvider timeProvider)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path cannot be blank.", nameof(filePath));
        }

        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _filePath = filePath;
    }

    /// <summary>
    /// Appends one line of JSON: <c>{"at":"&lt;ISO 8601&gt;","category":…,"runId":…,"data":{…}}</c> with <c>at</c> from the time
    /// provider. The write happens inside a <c>lock</c> with <c>File.AppendAllText</c> (UTF-8, no BOM, line ends with <c>\n</c>), so
    /// concurrent calls never mix up their lines. The returned task is already completed. A blank category or run id throws
    /// <see cref="ArgumentException"/>. The JSON does not escape non-ASCII text (<c>JavaScriptEncoder.UnsafeRelaxedJsonEscaping</c>).
    /// </summary>
    public Task AppendAsync(string category, string runId, JsonObject data, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            throw new ArgumentException("Category cannot be blank.", nameof(category));
        }

        if (string.IsNullOrWhiteSpace(runId))
        {
            throw new ArgumentException("Run id cannot be blank.", nameof(runId));
        }

        ArgumentNullException.ThrowIfNull(data);
        cancellationToken.ThrowIfCancellationRequested();

        var entry = new JsonObject
        {
            ["at"] = _timeProvider.GetUtcNow().ToString("O"),
            ["category"] = category,
            ["runId"] = runId,
            ["data"] = data.DeepClone()
        };

        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var line = entry.ToJsonString(options);

        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            File.AppendAllText(_filePath, line + "\n", new UTF8Encoding(false));
        }

        return Task.CompletedTask;
    }
}
