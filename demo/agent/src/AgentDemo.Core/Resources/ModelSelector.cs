using AgentDemo.Core.Configuration;

namespace AgentDemo.Core.Resources;


/// <summary>How often a profile succeeded for a kind of task.</summary>
/// <param name="ProfileName">The model profile.</param>
/// <param name="Complexity">The kind of task.</param>
/// <param name="Attempts">How many runs were recorded.</param>
/// <param name="Successes">How many of them succeeded.</param>
public sealed record RoutingStat(string ProfileName, TaskComplexity Complexity, int Attempts, int Successes)
{
    /// <summary>Successes ÷ attempts (0 when there were no attempts).</summary>
    public double SuccessRate => Attempts == 0 ? 0 : (double)Successes / Attempts;
}

/// <summary>Chooses the model profile for a task and keeps score of how the choices worked out (chapter 16, router and critic).</summary>
public sealed class ModelSelector
{
    private readonly ModelsOptions options;
    private readonly Dictionary<(string Profile, TaskComplexity Complexity), (int Attempts, int Successes)> stats = new();
    private readonly object statsLock = new();

    /// <summary>Creates the selector over the configured profiles.</summary>
    public ModelSelector(ModelsOptions options)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// The profile to use. A <paramref name="requestedProfile"/> that is not null or blank is used when a profile of that name
    /// exists (ignoring case); otherwise the default profile is used and the warning is
    /// <c>档位 &lt;name&gt; 不存在，使用默认档位 &lt;default&gt;</c>. Without a request: <see cref="TaskComplexity.Simple"/> takes the
    /// first profile whose <c>Tier</c> is <c>fast</c>, <see cref="TaskComplexity.Reasoning"/> the first whose <c>Tier</c> is
    /// <c>strong</c> (ignoring case); when there is none, the default profile (<c>DefaultProfile</c>) without a warning.
    /// The warning is <c>null</c> when there is nothing to warn about.
    /// </summary>
    public (string ProfileName, string? Warning) SelectProfile(TaskComplexity complexity, string? requestedProfile)
    {
        if (!string.IsNullOrWhiteSpace(requestedProfile))
        {
            var profile = options.Profiles.FirstOrDefault(candidate => string.Equals(candidate.Name, requestedProfile, StringComparison.OrdinalIgnoreCase));
            if (profile != null)
            {
                return (profile.Name, null);
            }
            return (options.DefaultProfile, $"档位 {requestedProfile} 不存在，使用默认档位 {options.DefaultProfile}");
        }

        var wantedTier = complexity == TaskComplexity.Simple ? "fast" : "strong";
        var tierProfile = options.Profiles.FirstOrDefault(candidate => string.Equals(candidate.Tier, wantedTier, StringComparison.OrdinalIgnoreCase));
        return (tierProfile?.Name ?? options.DefaultProfile, null);
    }

    /// <summary>Records that a run with the profile succeeded or not. Safe to call from several threads.</summary>
    public void RecordOutcome(string profileName, TaskComplexity complexity, bool success)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            throw new ArgumentException("Profile name cannot be null or whitespace.", nameof(profileName));
        }

        lock (statsLock)
        {
            var key = (profileName, complexity);
            if (!stats.ContainsKey(key))
            {
                stats[key] = (0, 0);
            }

            var (attempts, successes) = stats[key];
            stats[key] = (attempts + 1, success ? successes + 1 : successes);
        }
    }

    /// <summary>The recorded statistics, one entry per profile and complexity that has attempts, ordered by profile name (ordinal) then complexity.</summary>
    public IReadOnlyList<RoutingStat> GetRoutingStats()
    {
        lock (statsLock)
        {
            return stats.Keys
                .Select(key => new RoutingStat(key.Profile, key.Complexity, stats[key].Attempts, stats[key].Successes))
                .OrderBy(stat => stat.ProfileName, StringComparer.Ordinal)
                .ThenBy(stat => stat.Complexity)
                .ToList();
        }
    }
}
