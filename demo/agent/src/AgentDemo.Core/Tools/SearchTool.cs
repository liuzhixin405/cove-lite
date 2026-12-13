using System.Text.RegularExpressions;
using AgentDemo.Core.Models;
using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Core.Tools;

/// <summary>
/// The search tool behind <c>search_files</c>: finds the lines matching a regular expression in a file or under a directory and
/// returns them as <c>path:line: text</c> (at most <see cref="MaxResults"/> lines from at most <see cref="MaxFiles"/> files).
/// A directory search skips the directories that <c>list_dir</c> hides (<see cref="ListDirTool.HiddenDirectoryNames"/>) and the
/// directory given as parameter <see cref="ExcludedDirectoryParameter"/> (the adapter passes the agent's data directory: its file
/// backups would otherwise be found as if they were the current content, and it holds the memories of every user). It does not
/// follow symbolic links or junctions, which can lead out of the workspace. A pattern that takes longer than
/// <see cref="MatchTimeout"/> on one line ends the search with an error.
/// </summary>
public class SearchTool : ITool
{
    /// <summary>The <see cref="AgentAction.Parameters"/> key of a directory (absolute path) the search must not enter.</summary>
    public const string ExcludedDirectoryParameter = "excluded_directory";

    /// <summary>The most files a directory search reads.</summary>
    public const int MaxFiles = 100;

    /// <summary>The most matching lines a search returns.</summary>
    public const int MaxResults = 50;

    /// <summary>How long the pattern may take on one line.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    public string ActionType => "search";

    public bool Validate(AgentAction action)
    {
        return !string.IsNullOrEmpty(action.Pattern);
    }

    public async Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken cancellationToken = default)
    {
        if (!Validate(action))
        {
            return LegacyToolResults.Failure("Pattern is required for search");
        }

        Regex pattern;
        try
        {
            pattern = new Regex(action.Pattern!, RegexOptions.None, MatchTimeout);
        }
        catch (ArgumentException exception)
        {
            return LegacyToolResults.Failure($"Invalid pattern '{action.Pattern}': {exception.Message}");
        }

        var searchPath = action.Path ?? ".";
        var excludedDirectory = action.Parameters.TryGetValue(ExcludedDirectoryParameter, out var excluded) ? excluded.ToString() : null;
        var results = new List<string>();
        try
        {
            if (Directory.Exists(searchPath))
            {
                foreach (var file in FilesToSearch(searchPath, excludedDirectory).Take(MaxFiles))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await AddMatchesAsync(file, pattern, results, cancellationToken);
                    if (results.Count >= MaxResults)
                    {
                        break;
                    }
                }
            }
            else if (File.Exists(searchPath))
            {
                await AddMatchesAsync(searchPath, pattern, results, cancellationToken);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return LegacyToolResults.Failure($"Search failed: pattern '{action.Pattern}' took longer than {MatchTimeout.TotalSeconds} s on one line; use a simpler pattern");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return LegacyToolResults.Failure($"Search failed: {exception.Message}");
        }

        var output = results.Count > 0
            ? string.Join("\n", results)
            : $"No matches found for pattern '{action.Pattern}'. The workspace may be empty or the pattern does not match any file content.";
        return LegacyToolResults.Success(output);
    }

    /// <summary>Adds the matching lines of <paramref name="file"/> to <paramref name="results"/> until there are <see cref="MaxResults"/>.</summary>
    private static async Task AddMatchesAsync(string file, Regex pattern, List<string> results, CancellationToken cancellationToken)
    {
        var lines = await File.ReadAllLinesAsync(file, cancellationToken);
        for (var lineIndex = 0; lineIndex < lines.Length && results.Count < MaxResults; lineIndex++)
        {
            if (pattern.IsMatch(lines[lineIndex]))
            {
                results.Add($"{file}:{lineIndex + 1}: {lines[lineIndex]}");
            }
        }
    }

    /// <summary>
    /// The files under <paramref name="root"/>, level by level (the files of a directory before those of its subdirectories),
    /// without links and without descending into a hidden directory, a link, or <paramref name="excludedDirectory"/>.
    /// </summary>
    private static IEnumerable<string> FilesToSearch(string root, string? excludedDirectory)
    {
        var hiddenNames = new HashSet<string>(ListDirTool.HiddenDirectoryNames, StringComparer.OrdinalIgnoreCase);
        var excludedFullPath = excludedDirectory == null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(excludedDirectory));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var pendingDirectories = new Queue<string>();
        pendingDirectories.Enqueue(root);
        while (pendingDirectories.Count > 0)
        {
            var directory = pendingDirectories.Dequeue();
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (new FileInfo(file).LinkTarget == null)
                {
                    yield return file;
                }
            }

            foreach (var subdirectory in Directory.EnumerateDirectories(directory))
            {
                var isHidden = hiddenNames.Contains(Path.GetFileName(subdirectory));
                var isExcluded = excludedFullPath != null
                    && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(subdirectory)), excludedFullPath, pathComparison);
                var isLink = new DirectoryInfo(subdirectory).LinkTarget != null;
                if (!isHidden && !isExcluded && !isLink)
                {
                    pendingDirectories.Enqueue(subdirectory);
                }
            }
        }
    }
}
