namespace AgentDemo.Tests.TestSupport;

/// <summary>Finds files of the repository from the test output directory.</summary>
public static class RepoPaths
{
    /// <summary>The <c>agent/prompts</c> directory with the prompt files that are shipped with the agent.</summary>
    public static string PromptsDirectory { get; } = FindPromptsDirectory();

    /// <summary>The <c>agent/evals</c> directory with the evaluation sets of the repository (it is not copied to the test output).</summary>
    public static string EvalsDirectory { get; } = FindDirectoryAbove("evals", "basic.json", "agent/evals");

    private static string FindPromptsDirectory() => FindDirectoryAbove("prompts", "planner.md", "agent/prompts");

    /// <summary>The first directory named <paramref name="name"/> that holds <paramref name="markerFile"/>, looking upwards from the test output directory.</summary>
    private static string FindDirectoryAbove(string name, string markerFile, string description)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            var candidate = Path.Combine(directory.FullName, name);
            if (File.Exists(Path.Combine(candidate, markerFile)))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"没有找到 {description} 目录（应在测试输出目录的某一级父目录下）");
    }
}
