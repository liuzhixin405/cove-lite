using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.Observability;

/// <summary>
/// Writes trace events to a file, one JSON object per line (chapter 19, structured logs). A broken log never stops a run:
/// the first failed write calls the warning action once and every later event is dropped without a sound.
/// </summary>
public sealed class JsonlTraceSink : ITraceSink, IDisposable
{
    /// <summary>The longest string value kept in an event, in characters.</summary>
    public const int MaxStringLength = 2000;

    private readonly string _filePath;
    private readonly Action<string> _warn;
    private readonly object _lock = new();
    private bool _closed;

    /// <summary>Creates the sink. The file and its directory are created by the first event; an existing file is appended to.</summary>
    /// <param name="filePath">The log file.</param>
    /// <param name="warn">Called once, with a message that names the file and the problem, when writing fails.</param>
    /// <exception cref="ArgumentException"><paramref name="filePath"/> is blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="warn"/> is <c>null</c>.</exception>
    public JsonlTraceSink(string filePath, Action<string> warn)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path cannot be blank.", nameof(filePath));
        }

        _warn = warn ?? throw new ArgumentNullException(nameof(warn));
        _filePath = filePath;
    }

    /// <summary>
    /// Appends one line <c>{"timestamp":"&lt;ISO 8601 round-trip&gt;","runId":…,"agent":…,"kind":…,"data":{…}}</c> (UTF-8 without BOM,
    /// <c>\n</c> at the end, non-ASCII text not escaped, no indentation). Every string value anywhere inside <c>data</c> (also inside
    /// nested objects and arrays) that is longer than <see cref="MaxStringLength"/> is cut to its first 2000 characters followed by
    /// <c>…（原长 N）</c> (N is the original length); the event itself is not changed. The write runs under a <c>lock</c> with
    /// <c>File.AppendAllText</c>. When it throws (<see cref="IOException"/>, <see cref="UnauthorizedAccessException"/>) the sink
    /// is switched off: <c>warn</c> is called once and later events are dropped. A <c>null</c> event throws <see cref="ArgumentNullException"/>.
    /// </summary>
    public void Write(TraceEvent traceEvent)
    {
        ArgumentNullException.ThrowIfNull(traceEvent);

        if (_closed)
        {
            return;
        }

        var data = traceEvent.Data.DeepClone().AsObject();
        TruncateNode(data);

        var lineObject = new JsonObject
        {
            ["timestamp"] = traceEvent.Timestamp.ToString("O"),
            ["runId"] = traceEvent.RunId,
            ["agent"] = traceEvent.Agent,
            ["kind"] = traceEvent.Kind,
            ["data"] = data
        };

        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var line = lineObject.ToJsonString(options);

        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            try
            {
                var directory = Path.GetDirectoryName(_filePath);
                if (directory != null)
                {
                    Directory.CreateDirectory(directory);
                }

                File.AppendAllText(_filePath, line + "\n", new UTF8Encoding(false));
            }
            catch (IOException exception)
            {
                _closed = true;
                _warn($"日志文件 {_filePath} 无法写入，后续事件不再记录：{exception.Message}");
            }
            catch (UnauthorizedAccessException exception)
            {
                _closed = true;
                _warn($"日志文件 {_filePath} 无法写入，后续事件不再记录：{exception.Message}");
            }
        }
    }

    /// <summary>Nothing is kept open, so there is nothing to release; the method exists so callers can use <c>using</c>.</summary>
    public void Dispose()
    {
    }

    private static void TruncateNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject jsonObject:
                var keys = new List<string>();
                foreach (var property in jsonObject)
                {
                    keys.Add(property.Key);
                }

                foreach (var key in keys)
                {
                    var value = jsonObject[key];
                    if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var stringValue))
                    {
                        if (stringValue.Length > MaxStringLength)
                        {
                            jsonObject[key] = stringValue[..MaxStringLength] + $"…（原长 {stringValue.Length}）";
                        }
                    }
                    else
                    {
                        TruncateNode(value);
                    }
                }

                break;

            case JsonArray jsonArray:
                for (int elementIndex = 0; elementIndex < jsonArray.Count; elementIndex++)
                {
                    var element = jsonArray[elementIndex];
                    if (element is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var stringValue))
                    {
                        if (stringValue.Length > MaxStringLength)
                        {
                            jsonArray[elementIndex] = stringValue[..MaxStringLength] + $"…（原长 {stringValue.Length}）";
                        }
                    }
                    else
                    {
                        TruncateNode(element);
                    }
                }

                break;
        }
    }
}

/// <summary>What the events of one run add up to (chapter 19: latency, token use, success of tool calls).</summary>
/// <param name="Turns">Number of <c>model_call</c> events.</param>
/// <param name="ToolCalls">Number of <c>tool_result</c> events.</param>
/// <param name="FailedToolCalls">Number of <c>tool_result</c> events whose <c>success</c> is false.</param>
/// <param name="PromptTokens">Sum of <c>prompt_tokens</c> of the <c>model_call</c> events.</param>
/// <param name="CompletionTokens">Sum of <c>completion_tokens</c> of the <c>model_call</c> events.</param>
/// <param name="TotalDuration">Last timestamp minus first timestamp of the events (zero for fewer than two events).</param>
/// <param name="AverageModelLatencyMs">Mean of <c>latency_ms</c> of the <c>model_call</c> events (0 when there are none).</param>
public sealed record RunMetrics(
    int Turns,
    int ToolCalls,
    int FailedToolCalls,
    int PromptTokens,
    int CompletionTokens,
    TimeSpan TotalDuration,
    double AverageModelLatencyMs)
{
    /// <summary>
    /// Adds the events up. A missing or non-numeric value counts as 0 (and a <c>model_call</c> without <c>latency_ms</c> still counts
    /// in the mean, with 0); a <c>tool_result</c> without <c>success</c> counts as failed. Events of every run in the list are
    /// added together: the caller filters by run id. <c>null</c> throws <see cref="ArgumentNullException"/>.
    /// </summary>
    public static RunMetrics From(IEnumerable<TraceEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        int turns = 0;
        int toolCalls = 0;
        int failedToolCalls = 0;
        int promptTokens = 0;
        int completionTokens = 0;
        double totalLatencyMs = 0;
        DateTimeOffset? minTimestamp = null;
        DateTimeOffset? maxTimestamp = null;

        foreach (var traceEvent in events)
        {
            if (traceEvent.Kind == TraceKinds.ModelCall)
            {
                turns++;
                if (traceEvent.Data["prompt_tokens"] is JsonValue promptValue && promptValue.TryGetValue<int>(out int prompt))
                {
                    promptTokens += prompt;
                }

                if (traceEvent.Data["completion_tokens"] is JsonValue completionValue && completionValue.TryGetValue<int>(out int completion))
                {
                    completionTokens += completion;
                }

                if (traceEvent.Data["latency_ms"] is JsonValue latencyValue)
                {
                    if (latencyValue.TryGetValue<double>(out double latency))
                    {
                        totalLatencyMs += latency;
                    }
                    else if (latencyValue.TryGetValue<int>(out int intLatency))
                    {
                        totalLatencyMs += intLatency;
                    }
                }
            }
            else if (traceEvent.Kind == TraceKinds.ToolResult)
            {
                toolCalls++;
                if (traceEvent.Data["success"] is not JsonValue successValue || !successValue.TryGetValue<bool>(out bool success) || !success)
                {
                    failedToolCalls++;
                }
            }

            if (minTimestamp == null || traceEvent.Timestamp < minTimestamp.Value)
            {
                minTimestamp = traceEvent.Timestamp;
            }

            if (maxTimestamp == null || traceEvent.Timestamp > maxTimestamp.Value)
            {
                maxTimestamp = traceEvent.Timestamp;
            }
        }

        var totalDuration = (minTimestamp != null && maxTimestamp != null)
            ? maxTimestamp.Value - minTimestamp.Value
            : TimeSpan.Zero;

        var averageLatency = turns > 0 ? totalLatencyMs / turns : 0;

        return new RunMetrics(turns, toolCalls, failedToolCalls, promptTokens, completionTokens, totalDuration, averageLatency);
    }
}
