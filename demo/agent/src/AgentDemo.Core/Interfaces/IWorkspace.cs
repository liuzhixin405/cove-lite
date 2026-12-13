namespace AgentDemo.Core.Interfaces;

/// <summary>
/// Interface for workspace operations.
/// </summary>
public interface IWorkspace
{
    /// <summary>Root path of the workspace.</summary>
    string RootPath { get; }
    
    /// <summary>
    /// Read a file from the workspace.
    /// </summary>
    /// <param name="relativePath">Relative path from workspace root.</param>
    /// <returns>File content.</returns>
    Task<string> ReadFileAsync(string relativePath);
    
    /// <summary>
    /// Write a file to the workspace.
    /// </summary>
    /// <param name="relativePath">Relative path from workspace root.</param>
    /// <param name="content">File content.</param>
    Task WriteFileAsync(string relativePath, string content);
    
    /// <summary>
    /// Delete a file from the workspace.
    /// </summary>
    /// <param name="relativePath">Relative path from workspace root.</param>
    Task DeleteFileAsync(string relativePath);
    
    /// <summary>
    /// List files in a directory.
    /// </summary>
    /// <param name="relativePath">Relative path from workspace root.</param>
    /// <param name="pattern">Optional glob pattern.</param>
    /// <returns>List of file paths.</returns>
    Task<List<string>> ListFilesAsync(string relativePath = "", string? pattern = null);
    
    /// <summary>
    /// Search for a pattern in files.
    /// </summary>
    /// <param name="pattern">Search pattern (regex).</param>
    /// <param name="filePattern">Optional file glob pattern.</param>
    /// <returns>Search results.</returns>
    Task<List<SearchResult>> SearchAsync(string pattern, string? filePattern = null);
}

/// <summary>
/// Search result from workspace search.
/// </summary>
public class SearchResult
{
    /// <summary>File path.</summary>
    public string FilePath { get; set; } = string.Empty;
    
    /// <summary>Line number.</summary>
    public int LineNumber { get; set; }
    
    /// <summary>Line content.</summary>
    public string LineContent { get; set; } = string.Empty;
    
    /// <summary>Matched text.</summary>
    public string MatchedText { get; set; } = string.Empty;
}