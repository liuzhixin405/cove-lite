using AgentDemo.Core.Services;
using Xunit;

namespace AgentDemo.Tests;

public class WorkspaceServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly WorkspaceService _service;

    public WorkspaceServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        _service = new WorkspaceService(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    [Fact]
    public async Task WriteFileAsync_CreatesFile()
    {
        var filePath = Path.Combine(_tempDir, "test.txt");
        await _service.WriteFileAsync(filePath, "hello");

        Assert.True(File.Exists(filePath));
        Assert.Equal("hello", await File.ReadAllTextAsync(filePath));
    }

    [Fact]
    public async Task ReadFileAsync_ExistingFile_ReturnsContent()
    {
        var filePath = Path.Combine(_tempDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "line1\nline2");

        var content = await _service.ReadFileAsync(filePath);
        Assert.Equal("line1\nline2", content);
    }

    [Fact]
    public async Task ReadFileAsync_MissingFile_Throws()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(
            () => _service.ReadFileAsync(Path.Combine(_tempDir, "nope.txt")));
    }

    [Fact]
    public async Task DeleteFileAsync_ExistingFile_RemovesIt()
    {
        var filePath = Path.Combine(_tempDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "data");

        await _service.DeleteFileAsync(filePath);
        Assert.False(File.Exists(filePath));
    }

    [Fact]
    public async Task ListFilesAsync_ReturnsFiles()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "a.txt"), "a");
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "b.txt"), "b");

        var files = await _service.ListFilesAsync();
        Assert.Contains("a.txt", files);
        Assert.Contains("b.txt", files);
    }

    [Fact]
    public async Task SearchAsync_FindsPattern()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "search.txt"), "foo bar\nbaz foo");

        var results = await _service.SearchAsync("foo");
        Assert.NotEmpty(results);
        Assert.All(results, r => Assert.Contains("foo", r.LineContent));
    }

    [Fact]
    public async Task SearchAsync_NoMatch_ReturnsEmpty()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "search.txt"), "nothing here");

        var results = await _service.SearchAsync("xyz");
        Assert.Empty(results);
    }
}
