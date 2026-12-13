using AgentDemo.Core.Interfaces;

namespace AgentDemo.Core.Services;

/// <summary>
/// Implementation of workspace operations.
/// </summary>
public class WorkspaceService : IWorkspace
{
    private readonly string _rootPath;

    public WorkspaceService(string rootPath)
    {
        _rootPath = rootPath;
        if (!Directory.Exists(_rootPath))
        {
            Directory.CreateDirectory(_rootPath);
        }
    }

    public string RootPath => _rootPath;

    public async Task<string> ReadFileAsync(string relativePath)
    {
        var fullPath = Path.Combine(_rootPath, relativePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"File not found: {relativePath}");
        }
        return await File.ReadAllTextAsync(fullPath);
    }

    public async Task WriteFileAsync(string relativePath, string content)
    {
        var fullPath = Path.Combine(_rootPath, relativePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
        await File.WriteAllTextAsync(fullPath, content);
    }

    public async Task DeleteFileAsync(string relativePath)
    {
        var fullPath = Path.Combine(_rootPath, relativePath);
        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }
    }

    public async Task<List<string>> ListFilesAsync(string relativePath = "", string? pattern = null)
    {
        var searchPath = Path.Combine(_rootPath, relativePath);
        if (!Directory.Exists(searchPath))
        {
            return new List<string>();
        }

        var searchPattern = pattern ?? "*";
        var files = Directory.GetFiles(searchPath, searchPattern, SearchOption.AllDirectories);
        return files.Select(f => Path.GetRelativePath(_rootPath, f)).ToList();
    }

    public async Task<List<SearchResult>> SearchAsync(string pattern, string? filePattern = null)
    {
        var results = new List<SearchResult>();
        var files = await ListFilesAsync("", filePattern);
        
        foreach (var file in files)
        {
            try
            {
                var content = await ReadFileAsync(file);
                var lines = content.Split('\n');
                
                for (int i = 0; i < lines.Length; i++)
                {
                    if (System.Text.RegularExpressions.Regex.IsMatch(lines[i], pattern))
                    {
                        results.Add(new SearchResult
                        {
                            FilePath = file,
                            LineNumber = i + 1,
                            LineContent = lines[i],
                            MatchedText = lines[i]
                        });
                    }
                }
            }
            catch
            {
                // Skip files that can't be read
            }
        }
        
        return results;
    }
}