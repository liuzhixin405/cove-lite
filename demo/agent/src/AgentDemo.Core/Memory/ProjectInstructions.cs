using System;
using System.IO;

namespace AgentDemo.Core.Memory;

/// <summary>Reads the project instruction file (<c>AGENT.md</c>) that is put into the system prompt.</summary>
public static class ProjectInstructions
{
    /// <summary>
    /// Returns the text of the first file of <paramref name="fileNames"/> that exists in <paramref name="workspaceRoot"/>,
    /// or <c>null</c> when none exists or the file cannot be read. A text longer than <paramref name="maxCharacters"/> is cut
    /// there and <c>…（已截断，原文 N 字符）</c> is added, where N is the original length.
    /// </summary>
    public static string? Load(string workspaceRoot, IReadOnlyList<string> fileNames, int maxCharacters = 8000)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new ArgumentException("Workspace root must not be empty.", nameof(workspaceRoot));
        }

        if (fileNames is null)
        {
            throw new ArgumentNullException(nameof(fileNames));
        }

        if (maxCharacters < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCharacters), "Max characters must be at least 1.");
        }

        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));

        foreach (string fileName in fileNames)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                continue;
            }

            string fullPath = Path.GetFullPath(Path.Combine(workspaceRoot, fileName));

            if (!fullPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!File.Exists(fullPath))
            {
                continue;
            }

            try
            {
                string content = File.ReadAllText(fullPath);
                return TruncateIfNeeded(content, maxCharacters);
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        return null;
    }

    private static string TruncateIfNeeded(string content, int maxCharacters)
    {
        if (content.Length > maxCharacters)
        {
            return content[..maxCharacters] + $"…（已截断，原文 {content.Length} 字符）";
        }

        return content;
    }
}
