using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using AgentDemo.Core.Learning;

namespace AgentDemo.Core.Hitl;

/// <summary>One piece of feedback from the user.</summary>
/// <param name="At">When it was given.</param>
/// <param name="RunId">The run it is about.</param>
/// <param name="ExperienceId">The experience it rates, if any.</param>
/// <param name="Rating">-1 (bad), 0 (neutral) or 1 (good).</param>
/// <param name="Comment">What the user wrote, if anything.</param>
public sealed record FeedbackEntry(DateTimeOffset At, string RunId, string? ExperienceId, int Rating, string? Comment);

/// <summary>Collects the user's ratings and passes them on to the experience store (chapter 13, learning from feedback; chapter 9).</summary>
public sealed class FeedbackStore
{
    private readonly string _filePath;
    private readonly ExperienceStore _experiences;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates the store; the file is created by the first entry.</summary>
    public FeedbackStore(string filePath, ExperienceStore experiences, TimeProvider timeProvider)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        _filePath = filePath;
        _experiences = experiences ?? throw new ArgumentNullException(nameof(experiences));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>
    /// Appends one line of JSON <c>{"at","runId","experienceId","rating","comment"}</c> (no BOM, <c>\n</c> at the end, non-ASCII text
    /// not escaped; null values are written as <c>null</c>). A rating other than -1, 0 or 1 throws
    /// <see cref="ArgumentOutOfRangeException"/> (nothing is written); a blank run id throws <see cref="ArgumentException"/>.
    /// When <paramref name="experienceId"/> is not blank, <c>experiences.SetFeedbackAsync(experienceId, rating)</c> is called
    /// (an unknown id throws <see cref="KeyNotFoundException"/> and nothing is written). Calls of one store run one at a time.
    /// </summary>
    public async Task RecordAsync(string runId, string? experienceId, int rating, string? comment, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            throw new ArgumentException("Run id must not be empty.", nameof(runId));
        }

        if (rating < -1 || rating > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(rating), rating, "Must be -1, 0 or 1.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(experienceId))
            {
                await _experiences.SetFeedbackAsync(experienceId, rating, cancellationToken);
            }

            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var entry = new JsonObject
            {
                ["at"] = _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
                ["runId"] = runId,
                ["experienceId"] = string.IsNullOrWhiteSpace(experienceId) ? null : experienceId,
                ["rating"] = rating,
                ["comment"] = string.IsNullOrWhiteSpace(comment) ? null : comment,
            };

            var options = new System.Text.Json.JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = false };
            var line = entry.ToJsonString(options);
            await File.AppendAllTextAsync(_filePath, line + "\n", new UTF8Encoding(false), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The newest <paramref name="limit"/> entries, newest first. No file gives an empty list; a line that is not valid JSON
    /// throws <see cref="InvalidDataException"/> with the file path and the line number. A limit below 1 throws <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    public async Task<IReadOnlyList<FeedbackEntry>> ListAsync(int limit, CancellationToken cancellationToken)
    {
        if (limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "Must be at least 1.");
        }

        if (!File.Exists(_filePath))
        {
            return Array.Empty<FeedbackEntry>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var lines = await File.ReadAllLinesAsync(_filePath, cancellationToken);
            var entries = new List<FeedbackEntry>();
            for (var index = 0; index < lines.Length; index++)
            {
                if (string.IsNullOrWhiteSpace(lines[index]))
                {
                    continue;
                }

                var lineNumber = index + 1;
                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(lines[index]);
                }
                catch (Exception exception)
                {
                    throw new InvalidDataException($"反馈文件损坏：{_filePath}，第 {lineNumber} 行：{exception.Message}", exception);
                }

                if (node is not JsonObject entry)
                {
                    throw new InvalidDataException($"反馈文件损坏：{_filePath}，第 {lineNumber} 行：不是 JSON 对象");
                }

                try
                {
                    var at = DateTimeOffset.Parse(entry["at"]!.GetValue<string>(), CultureInfo.InvariantCulture);
                    var runId = entry["runId"]!.GetValue<string>();
                    var experienceId = entry["experienceId"]?.GetValue<string>();
                    var rating = entry["rating"]!.GetValue<int>();
                    var comment = entry["comment"]?.GetValue<string>();
                    entries.Add(new FeedbackEntry(at, runId, experienceId, rating, comment));
                }
                catch (Exception exception)
                {
                    throw new InvalidDataException($"反馈文件损坏：{_filePath}，第 {lineNumber} 行：{exception.Message}", exception);
                }
            }

            entries.Reverse();
            return entries.Take(limit).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }
}
