using System.Text.Encodings.Web;
using System.Text.Json;
using AgentDemo.Core.Text;

namespace AgentDemo.Core.Learning;

/// <summary>What the agent learned from one finished run (chapter 9).</summary>
/// <param name="Id">Unique id.</param>
/// <param name="Task">The task that was run.</param>
/// <param name="Success">Whether the run completed its task.</param>
/// <param name="ToolsUsed">Names of the tools used, in order of first use, without repeats.</param>
/// <param name="Summary">What was done or what went wrong, in a sentence or two.</param>
/// <param name="Lesson">What to do differently next time (usually for failures); may be <c>null</c>.</param>
/// <param name="Feedback">The user's rating: positive, 0 for none, negative.</param>
/// <param name="At">When the run ended.</param>
public sealed record Experience(
    string Id,
    string Task,
    bool Success,
    IReadOnlyList<string> ToolsUsed,
    string Summary,
    string? Lesson,
    int Feedback,
    DateTimeOffset At);

/// <summary>
/// Remembers finished runs in a JSON file and finds the ones most like a new task, so the agent can repeat what worked
/// and avoid what failed (chapter 9, learning). The file is read again for every call and written through a
/// <c>&lt;file&gt;.tmp</c> file; a file that is not valid throws <see cref="InvalidDataException"/> with the file path.
/// </summary>
public sealed class ExperienceStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Creates the store; the file is created on the first write.</summary>
    public ExperienceStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        _filePath = filePath;
    }

    /// <summary>Adds the experience; an experience with the same <see cref="Experience.Id"/> is replaced.</summary>
    public async Task RecordAsync(Experience experience, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(experience);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var experiences = await ReadExperiencesAsync(cancellationToken);
            var index = experiences.FindIndex(stored => stored.Id == experience.Id);
            if (index >= 0)
            {
                experiences[index] = experience;
            }
            else
            {
                experiences.Add(experience);
            }

            await WriteExperiencesAsync(experiences, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The <paramref name="topK"/> experiences most like <paramref name="task"/>, best first. Similarity is the Jaccard
    /// similarity of the unique tokens (<see cref="TextTokenizer.UniqueTokens"/>); only those with at least
    /// <paramref name="minSimilarity"/> (and more than 0) are returned. Equal similarity: a negative <see cref="Experience.Feedback"/>
    /// goes after the others, then the newer <see cref="Experience.At"/> first.
    /// </summary>
    public async Task<IReadOnlyList<Experience>> FindSimilarAsync(
        string task,
        int topK,
        double minSimilarity,
        CancellationToken cancellationToken)
    {
        if (topK < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), topK, "Must be at least 1.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var experiences = await ReadExperiencesAsync(cancellationToken);
            var taskTokens = TextTokenizer.UniqueTokens(task);
            var scored = ScoreAndFilter(experiences, taskTokens, minSimilarity);
            return scored.Take(topK).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Sets the user's rating of an experience; an unknown id throws <see cref="KeyNotFoundException"/>.</summary>
    public async Task SetFeedbackAsync(string experienceId, int feedback, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var experiences = await ReadExperiencesAsync(cancellationToken);
            var index = experiences.FindIndex(stored => stored.Id == experienceId);
            if (index < 0)
            {
                throw new KeyNotFoundException($"Experience not found: {experienceId}");
            }

            experiences[index] = experiences[index] with { Feedback = feedback };
            await WriteExperiencesAsync(experiences, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Text for the system prompt, lines joined with <c>\n</c>: first a line <c>成功经验：</c> and one line
    /// <c>- &lt;任务&gt;：&lt;摘要&gt;（工具：a, b）</c> per successful experience, then <c>失败教训：</c> and the same lines for failures
    /// (a failure with a lesson adds <c>；教训：&lt;教训&gt;</c> after the summary). A group without entries is left out;
    /// "（工具：…）" is left out when no tool was used. An empty list gives an empty string.
    /// </summary>
    public static string FormatForPrompt(IReadOnlyList<Experience> experiences)
    {
        ArgumentNullException.ThrowIfNull(experiences);
        if (experiences.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>();
        var successes = experiences.Where(experience => experience.Success).ToList();
        var failures = experiences.Where(experience => !experience.Success).ToList();

        if (successes.Count > 0)
        {
            lines.Add("成功经验：");
            foreach (var experience in successes)
            {
                lines.Add(FormatExperienceLine(experience));
            }
        }

        if (failures.Count > 0)
        {
            lines.Add("失败教训：");
            foreach (var experience in failures)
            {
                lines.Add(FormatExperienceLine(experience));
            }
        }

        return string.Join("\n", lines);
    }

    private static string FormatExperienceLine(Experience experience)
    {
        var line = $"- {experience.Task}：{experience.Summary}";
        if (experience.ToolsUsed.Count > 0)
        {
            line += $"（工具：{string.Join(", ", experience.ToolsUsed)}）";
        }

        if (!experience.Success && !string.IsNullOrWhiteSpace(experience.Lesson))
        {
            line += $"；教训：{experience.Lesson}";
        }

        return line;
    }

    private static List<Experience> ScoreAndFilter(List<Experience> experiences, IReadOnlySet<string> taskTokens, double minSimilarity)
    {
        var scored = new List<(Experience Experience, double Similarity)>();
        foreach (var experience in experiences)
        {
            var experienceTokens = TextTokenizer.UniqueTokens(experience.Task);
            var intersection = taskTokens.Intersect(experienceTokens).Count();
            var union = taskTokens.Union(experienceTokens).Count();
            var similarity = union == 0 ? 0.0 : (double)intersection / union;
            if (similarity > 0 && similarity >= minSimilarity)
            {
                scored.Add((experience, similarity));
            }
        }

        return scored
            .OrderByDescending(candidate => candidate.Similarity)
            .ThenBy(candidate => candidate.Experience.Feedback < 0 ? 1 : 0)
            .ThenByDescending(candidate => candidate.Experience.At)
            .Select(candidate => candidate.Experience)
            .ToList();
    }

    private async Task<List<Experience>> ReadExperiencesAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
        {
            return new List<Experience>();
        }

        var json = await File.ReadAllTextAsync(_filePath, cancellationToken);
        try
        {
            var storedExperiences = JsonSerializer.Deserialize<List<ExperienceDto>>(json, SerializerOptions);
            if (storedExperiences is null)
            {
                throw new InvalidDataException($"经验文件损坏：{_filePath}：根不是数组");
            }

            return storedExperiences.Select(ToExperience).ToList();
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"经验文件损坏：{_filePath}：{exception.Message}", exception);
        }
    }

    private async Task WriteExperiencesAsync(List<Experience> experiences, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_filePath)!;
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var storedExperiences = experiences.Select(ToRecord).ToList();
        var json = JsonSerializer.Serialize(storedExperiences, SerializerOptions);
        var temporaryPath = _filePath + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, json, cancellationToken);
        File.Move(temporaryPath, _filePath, overwrite: true);
    }

    private Experience ToExperience(ExperienceDto storedExperience)
    {
        return new Experience(
            storedExperience.Id ?? throw new InvalidDataException($"经验文件损坏：{_filePath}：缺少 id 字段"),
            storedExperience.Task ?? throw new InvalidDataException($"经验文件损坏：{_filePath}：缺少 task 字段"),
            storedExperience.Success,
            storedExperience.ToolsUsed?.ToList() ?? new List<string>(),
            storedExperience.Summary ?? throw new InvalidDataException($"经验文件损坏：{_filePath}：缺少 summary 字段"),
            storedExperience.Lesson,
            storedExperience.Feedback,
            storedExperience.At);
    }

    private static ExperienceDto ToRecord(Experience experience)
    {
        return new ExperienceDto
        {
            Id = experience.Id,
            Task = experience.Task,
            Success = experience.Success,
            ToolsUsed = experience.ToolsUsed.ToList(),
            Summary = experience.Summary,
            Lesson = experience.Lesson,
            Feedback = experience.Feedback,
            At = experience.At,
        };
    }

    private sealed class ExperienceDto
    {
        public string? Id { get; set; }
        public string? Task { get; set; }
        public bool Success { get; set; }
        public List<string>? ToolsUsed { get; set; }
        public string? Summary { get; set; }
        public string? Lesson { get; set; }
        public int Feedback { get; set; }
        public DateTimeOffset At { get; set; }
    }
}
