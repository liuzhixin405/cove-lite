namespace AgentDemo.Core.Observability;

/// <summary>
/// Writes the events of every run into its own file <c>&lt;directory&gt;/&lt;runId&gt;.jsonl</c> (AC-34), with one <see cref="JsonlTraceSink"/> per run.
/// A directory that cannot be written never stops a run: the warning action is called once for the whole sink, not once per run.
/// Safe to use from several threads (parallel tool calls write events at the same time). It holds no open file
/// (<see cref="JsonlTraceSink"/> appends each line and closes the file), so there is nothing to dispose. Every line is written
/// under one lock, so two writers can never write the same file at once; and at most <see cref="MaximumWriters"/> writers are
/// kept (then all are dropped and made again when needed), so a long-running process (<c>a2a serve</c>) does not keep one per
/// run, also for ids that never get a <c>run_end</c> (the events of a router).
/// </summary>
public sealed class PerRunJsonlTraceSink : ITraceSink
{
    /// <summary>The file name used for events whose run id cannot be a file name (blank, or with path characters).</summary>
    public const string UnknownRunFileName = "unknown-run";

    private readonly string _directory;
    private readonly Action<string> _warn;
    private readonly object _lock = new();
    private readonly Dictionary<string, JsonlTraceSink> _sinksByRunId = new(StringComparer.Ordinal);
    private bool _warned;

    /// <summary>Creates the sink; the directory is created by the first event.</summary>
    /// <param name="directory">Where the files go, for example <c>.agent/traces</c>.</param>
    /// <param name="warn">Called once, with the message of the first failed write.</param>
    public PerRunJsonlTraceSink(string directory, Action<string> warn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
        _warn = warn ?? throw new ArgumentNullException(nameof(warn));
    }

    /// <summary>The file that receives the events of <paramref name="runId"/>.</summary>
    public string FilePathFor(string runId) => Path.Combine(_directory, FileNameFor(runId) + ".jsonl");

    /// <inheritdoc />
    public void Write(TraceEvent traceEvent)
    {
        ArgumentNullException.ThrowIfNull(traceEvent);

        lock (_lock)
        {
            string fileName = FileNameFor(traceEvent.RunId);
            if (!_sinksByRunId.TryGetValue(fileName, out var sink))
            {
                if (_sinksByRunId.Count >= MaximumWriters)
                {
                    _sinksByRunId.Clear();
                }

                sink = new JsonlTraceSink(Path.Combine(_directory, fileName + ".jsonl"), WarnOnce);
                _sinksByRunId[fileName] = sink;
            }

            sink.Write(traceEvent);
        }
    }

    /// <summary>The most writers kept at a time (see the class remarks).</summary>
    public const int MaximumWriters = 64;

    private void WarnOnce(string message)
    {
        lock (_lock)
        {
            if (_warned)
            {
                return;
            }

            _warned = true;
        }

        _warn(message);
    }

    private static string FileNameFor(string? runId)
    {
        bool isUsableFileName = !string.IsNullOrWhiteSpace(runId)
            && runId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && runId != "."
            && runId != "..";
        return isUsableFileName ? runId! : UnknownRunFileName;
    }
}
