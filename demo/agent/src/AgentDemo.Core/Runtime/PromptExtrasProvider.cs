using AgentDemo.Core.Configuration;
using AgentDemo.Core.Learning;
using AgentDemo.Core.Memory;

namespace AgentDemo.Core.Runtime;

/// <summary>
/// Gathers what a run should know before it starts (0001 section 4): the project instructions, the long-term memories that fit the task and the
/// earlier runs that look like it. The runtime adds them to the system prompt.
/// </summary>
public sealed class PromptExtrasProvider
{
    /// <summary>The smallest similarity (0 to 1) of an earlier task that makes its experience worth showing.</summary>
    public const double MinimumExperienceSimilarity = 0.2;


    private readonly string _workspaceRoot;
    private readonly MemoryOptions _options;
    private readonly IMemoryStore? _memories;
    private readonly ExperienceStore? _experiences;

    /// <summary>Creates the provider; a store that is <c>null</c> is simply not asked.</summary>
    public PromptExtrasProvider(string workspaceRoot, MemoryOptions options, IMemoryStore? memories, ExperienceStore? experiences)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        _workspaceRoot = workspaceRoot;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _memories = memories;
        _experiences = experiences;
    }

    /// <summary>The namespace of the memories of <paramref name="userId"/> (<see cref="UserMemoryNamespace"/>).</summary>
    public static IReadOnlyList<string> UserNamespace(string userId) => UserMemoryNamespace.For(userId);

    /// <summary>
    /// Project instructions (the first file of <see cref="MemoryOptions.ProjectInstructionFiles"/> that exists), up to
    /// <see cref="MemoryOptions.MaxRecalledMemories"/> memories of the user (<c>key：value</c>, best match first) and up to
    /// <see cref="MemoryOptions.MaxExperienceExamples"/> similar experiences (one text, from <see cref="ExperienceStore.FormatForPrompt"/>).
    /// A limit of 0 turns the source off.
    /// </summary>
    public async Task<PromptExtras> PrepareAsync(string task, string userId, CancellationToken cancellationToken)
    {
        var instructions = ProjectInstructions.Load(_workspaceRoot, _options.ProjectInstructionFiles);
        return new PromptExtras
        {
            ProjectInstructions = instructions,
            Memories = await RecallMemoriesAsync(task, userId, cancellationToken),
            Experiences = await RecallExperiencesAsync(task, cancellationToken)
        };
    }

    private async Task<IReadOnlyList<string>> RecallMemoriesAsync(string task, string userId, CancellationToken cancellationToken)
    {
        if (_memories == null || _options.MaxRecalledMemories <= 0)
        {
            return [];
        }

        var hits = await _memories.SearchAsync(UserNamespace(userId), task, _options.MaxRecalledMemories, null, cancellationToken);
        return hits.Select(hit => $"{hit.Record.Key}：{hit.Record.Value}").ToList();
    }

    private async Task<IReadOnlyList<string>> RecallExperiencesAsync(string task, CancellationToken cancellationToken)
    {
        if (_experiences == null || _options.MaxExperienceExamples <= 0)
        {
            return [];
        }

        var found = await _experiences.FindSimilarAsync(task, _options.MaxExperienceExamples, MinimumExperienceSimilarity, cancellationToken);
        return found.Count == 0 ? [] : [ExperienceStore.FormatForPrompt(found)];
    }
}
