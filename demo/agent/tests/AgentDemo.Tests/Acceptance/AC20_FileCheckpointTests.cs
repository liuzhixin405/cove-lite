using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentDemo.Core.Resilience;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-20")]
[Trait("Card", "L-15")]
public class AC20_FileCheckpointTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private string BackupDirectory => _workspace.PathOf(".agent/checkpoints/run1");

    private static string BackupName(string fullPath) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath))).ToLowerInvariant()[..16];

    [Fact]
    public async Task Rollback_OverwrittenFile_GetsOriginalContentBack()
    {
        _workspace.WriteFile("a.txt", "original");
        var checkpoint = new FileCheckpoint(BackupDirectory);

        await checkpoint.SaveBeforeWriteAsync(_workspace.PathOf("a.txt"), CancellationToken.None);
        _workspace.WriteFile("a.txt", "changed");
        var restored = await checkpoint.RollbackAsync(CancellationToken.None);

        Assert.Equal("original", _workspace.ReadFile("a.txt"));
        Assert.Equal([_workspace.PathOf("a.txt")], restored);
    }

    [Fact]
    public async Task Rollback_FileCreatedDuringRun_IsDeleted()
    {
        var checkpoint = new FileCheckpoint(BackupDirectory);

        await checkpoint.SaveBeforeWriteAsync(_workspace.PathOf("new.txt"), CancellationToken.None);
        _workspace.WriteFile("new.txt", "created");
        var changed = await checkpoint.RollbackAsync(CancellationToken.None);

        Assert.False(_workspace.Exists("new.txt"));
        Assert.Equal([_workspace.PathOf("new.txt")], changed);
    }

    [Fact]
    public async Task Save_SecondTimeForSameFile_KeepsTheFirstBackup()
    {
        _workspace.WriteFile("a.txt", "v1");
        var checkpoint = new FileCheckpoint(BackupDirectory);

        await checkpoint.SaveBeforeWriteAsync(_workspace.PathOf("a.txt"), CancellationToken.None);
        _workspace.WriteFile("a.txt", "v2");
        await checkpoint.SaveBeforeWriteAsync(_workspace.PathOf("a.txt"), CancellationToken.None);
        _workspace.WriteFile("a.txt", "v3");
        var restored = await checkpoint.RollbackAsync(CancellationToken.None);

        Assert.Equal("v1", _workspace.ReadFile("a.txt"));
        Assert.Single(restored);
    }

    [Fact]
    public async Task Rollback_SeveralFiles_InOrderOfFirstSave()
    {
        _workspace.WriteFile("b.txt", "b");
        _workspace.WriteFile("a.txt", "a");
        var checkpoint = new FileCheckpoint(BackupDirectory);

        await checkpoint.SaveBeforeWriteAsync(_workspace.PathOf("b.txt"), CancellationToken.None);
        await checkpoint.SaveBeforeWriteAsync(_workspace.PathOf("a.txt"), CancellationToken.None);
        var restored = await checkpoint.RollbackAsync(CancellationToken.None);

        Assert.Equal([_workspace.PathOf("b.txt"), _workspace.PathOf("a.txt")], restored);
    }

    [Fact]
    public async Task Rollback_Twice_SecondDoesNothing()
    {
        _workspace.WriteFile("a.txt", "original");
        var checkpoint = new FileCheckpoint(BackupDirectory);
        await checkpoint.SaveBeforeWriteAsync(_workspace.PathOf("a.txt"), CancellationToken.None);
        _workspace.WriteFile("a.txt", "changed");
        await checkpoint.RollbackAsync(CancellationToken.None);
        _workspace.WriteFile("a.txt", "changed again");

        var second = await checkpoint.RollbackAsync(CancellationToken.None);

        Assert.Empty(second);
        Assert.Equal("changed again", _workspace.ReadFile("a.txt"));
    }

    [Fact]
    public async Task Save_WritesBackupNamedByHashAndManifest()
    {
        _workspace.WriteFile("a.txt", "original");
        var fullPath = _workspace.PathOf("a.txt");
        var missingPath = _workspace.PathOf("missing.txt");
        var checkpoint = new FileCheckpoint(BackupDirectory);

        await checkpoint.SaveBeforeWriteAsync(fullPath, CancellationToken.None);
        await checkpoint.SaveBeforeWriteAsync(missingPath, CancellationToken.None);

        Assert.Equal("original", File.ReadAllText(Path.Combine(BackupDirectory, BackupName(fullPath))));
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(BackupDirectory, FileCheckpoint.ManifestFileName)))!.AsObject();
        Assert.Equal(BackupName(fullPath), manifest[fullPath]!.GetValue<string>());
        Assert.True(manifest.ContainsKey(missingPath));
        Assert.Null(manifest[missingPath]);
    }

    [Fact]
    public async Task Commit_KeepsChangesAndDeletesBackups()
    {
        _workspace.WriteFile("a.txt", "original");
        var checkpoint = new FileCheckpoint(BackupDirectory);
        await checkpoint.SaveBeforeWriteAsync(_workspace.PathOf("a.txt"), CancellationToken.None);
        _workspace.WriteFile("a.txt", "changed");

        checkpoint.Commit();
        var afterCommit = await checkpoint.RollbackAsync(CancellationToken.None);

        Assert.False(Directory.Exists(BackupDirectory));
        Assert.Empty(afterCommit);
        Assert.Equal("changed", _workspace.ReadFile("a.txt"));
    }

    [Fact]
    public async Task Rollback_BinaryContent_IsRestoredByteForByte()
    {
        var bytes = new byte[] { 0, 255, 13, 10, 0xEF, 0xBB, 0xBF, 42 };
        File.WriteAllBytes(_workspace.PathOf("data.bin"), bytes);
        var checkpoint = new FileCheckpoint(BackupDirectory);

        await checkpoint.SaveBeforeWriteAsync(_workspace.PathOf("data.bin"), CancellationToken.None);
        File.WriteAllBytes(_workspace.PathOf("data.bin"), [1, 2, 3]);
        await checkpoint.RollbackAsync(CancellationToken.None);

        Assert.Equal(bytes, File.ReadAllBytes(_workspace.PathOf("data.bin")));
    }

    [Fact]
    public async Task Save_RelativeLookingPath_IsNormalised()
    {
        _workspace.WriteFile("src/a.txt", "original");
        var checkpoint = new FileCheckpoint(BackupDirectory);

        await checkpoint.SaveBeforeWriteAsync(Path.Combine(_workspace.Root, "src", "..", "src", "a.txt"), CancellationToken.None);
        await checkpoint.SaveBeforeWriteAsync(_workspace.PathOf("src/a.txt"), CancellationToken.None);
        _workspace.WriteFile("src/a.txt", "changed");
        var restored = await checkpoint.RollbackAsync(CancellationToken.None);

        Assert.Equal([Path.GetFullPath(_workspace.PathOf("src/a.txt"))], restored);
        Assert.Equal("original", _workspace.ReadFile("src/a.txt"));
    }
}
