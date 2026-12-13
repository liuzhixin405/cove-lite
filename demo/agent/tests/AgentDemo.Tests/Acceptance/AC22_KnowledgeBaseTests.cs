using System.Security.Principal;
using System.Security.AccessControl;
using System.Runtime.Versioning;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Rag;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-22")]
[Trait("Card", "L-41")]
public class AC22_KnowledgeBaseTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly List<string> _chunked = [];
    private readonly List<string> _warnings = [];

    public AC22_KnowledgeBaseTests()
    {
        _workspace.WriteFile("docs/refund.md", "# 退款\n\n退款政策：商品签收后七天内可以申请退款，退款需要三个工作日到账。");
        _workspace.WriteFile("docs/shipping.md", "# 发货\n\n发货时间：订单支付后三天内发货，偏远地区可能延迟。");
        _workspace.WriteFile("docs/privacy.md", "# 隐私\n\n隐私政策：我们不会向第三方出售您的个人信息。");
    }

    public void Dispose() => _workspace.Dispose();

    private string IndexFile => Path.Combine(_workspace.Root, ".agent", "rag", "index.json");

    private KnowledgeBase Create(IEmbedder? embedder = null, RagOptions? options = null)
    {
        var knowledgeBase = new KnowledgeBase(
            _workspace.Root,
            options ?? new RagOptions { SourceDirectories = ["docs"], Extensions = [".md"] },
            IndexFile,
            new Chunker(800, 100),
            embedder);
        knowledgeBase.FileChunked += _chunked.Add;
        knowledgeBase.WarningRaised += _warnings.Add;
        return knowledgeBase;
    }

    [Fact]
    public async Task Index_ThenSearch_TheRefundQuestionFindsTheRefundDocumentFirst_WithSourceIdAndScore()
    {
        var knowledgeBase = Create();

        var report = await knowledgeBase.IndexAsync(CancellationToken.None);
        var hits = await knowledgeBase.SearchAsync("退款需要几天", 3, CancellationToken.None);

        Assert.Equal(new IndexReport(3, 0, 0, 0), report);
        Assert.Equal("docs/refund.md#0", hits[0].Chunk.Id);
        Assert.Equal("docs/refund.md", hits[0].Chunk.Source);
        Assert.Equal("退款", hits[0].Chunk.HeadingPath);
        Assert.True(hits[0].Score > 0);
        Assert.NotEqual(default, hits[0].Chunk.LastModified);
    }

    [Fact]
    public async Task Index_LeavesOutTheExcludedDataDirectory_AndDirectoryLinks()
    {
        // Second review (2026-12-13): only ".agent" was left out, so a data directory with another name was indexed (every user's
        // memories), and a link to a parent directory was walked again and again.
        _workspace.WriteFile("agent-data/memory.md", "# 记忆\n\n另一个用户的私事。");
        DirectoryLinks.Create(_workspace.PathOf("docs/loop"), _workspace.Root);
        var knowledgeBase = new KnowledgeBase(
            _workspace.Root,
            new RagOptions { SourceDirectories = ["."], Extensions = [".md"] },
            IndexFile,
            new Chunker(800, 100),
            null,
            Path.Combine(_workspace.Root, "agent-data"));

        var report = await knowledgeBase.IndexAsync(CancellationToken.None);
        var hits = await knowledgeBase.SearchAsync("私事", 5, CancellationToken.None);

        Assert.Equal(new IndexReport(3, 0, 0, 0), report);
        Assert.DoesNotContain(hits, hit => hit.Chunk.Source.StartsWith("agent-data", StringComparison.Ordinal));
        Assert.DoesNotContain(hits, hit => hit.Chunk.Source.Contains("loop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Index_ASourceDirectoryThatIsALinkIntoTheExcludedDirectory_IsLeftOut()
    {
        _workspace.WriteFile("agent-data/memories/memory.md", "# 记忆\n\n另一个用户的私事。");
        DirectoryLinks.Create(_workspace.PathOf("notes"), _workspace.PathOf("agent-data/memories"));
        var knowledgeBase = new KnowledgeBase(
            _workspace.Root,
            new RagOptions { SourceDirectories = ["notes"], Extensions = [".md"] },
            IndexFile,
            new Chunker(800, 100),
            null,
            Path.Combine(_workspace.Root, "agent-data"));

        var report = await knowledgeBase.IndexAsync(CancellationToken.None);

        Assert.Equal(new IndexReport(0, 0, 0, 0), report);
    }

    [Fact]
    public async Task Index_ASourceDirectoryThatIsALinkToTheWorkspace_LeavesOutTheDataDirectoryBelowIt()
    {
        _workspace.WriteFile("state/memory.md", "# 记忆\n\n另一个用户的私事。");
        DirectoryLinks.Create(_workspace.PathOf("mirror"), _workspace.Root);
        var knowledgeBase = new KnowledgeBase(
            _workspace.Root,
            new RagOptions { SourceDirectories = ["mirror"], Extensions = [".md"] },
            IndexFile,
            new Chunker(800, 100),
            null,
            Path.Combine(_workspace.Root, "state"));

        await knowledgeBase.IndexAsync(CancellationToken.None);
        var hits = await knowledgeBase.SearchAsync("私事", 5, CancellationToken.None);

        Assert.DoesNotContain(hits, hit => hit.Chunk.Source.Contains("state", StringComparison.Ordinal));
        Assert.NotEmpty(await knowledgeBase.SearchAsync("退款", 5, CancellationToken.None));
    }

    [Fact]
    public async Task Index_ADirectoryThatCannotBeRead_KeepsItsDocuments_AndWarns()
    {
        if (!OperatingSystem.IsWindows())
        {
            // The access is taken away with icacls; on Linux and macOS a test run as root could read it anyway.
            return;
        }

        _workspace.WriteFile("docs/locked/inside.md", "# 锁住\n\n锁住目录里的文档。");
        var lockedDirectory = _workspace.PathOf("docs/locked");
        var knowledgeBase = new KnowledgeBase(
            _workspace.Root,
            new RagOptions { SourceDirectories = ["docs"], Extensions = [".md"] },
            IndexFile,
            new Chunker(800, 100),
            null,
            Path.Combine(_workspace.Root, ".agent"));
        knowledgeBase.WarningRaised += _warnings.Add;
        await knowledgeBase.IndexAsync(CancellationToken.None);
        await WithListingDeniedAsync(lockedDirectory, async () =>
        {
            var report = await knowledgeBase.IndexAsync(CancellationToken.None);

            Assert.Equal(0, report.Removed);
            Assert.Contains(_warnings, warning => warning.Contains("docs/locked", StringComparison.Ordinal));
            Assert.NotEmpty(await knowledgeBase.SearchAsync("锁住目录", 5, CancellationToken.None));
        });
    }

    [Fact]
    public async Task Index_ASourceDirectoryWrittenWithATrailingSeparatorThatCannotBeRead_KeepsItsDocuments()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var knowledgeBase = Create(options: new RagOptions { SourceDirectories = ["docs/"], Extensions = [".md"] });
        await knowledgeBase.IndexAsync(CancellationToken.None);
        await WithListingDeniedAsync(_workspace.PathOf("docs"), async () =>
        {
            var report = await knowledgeBase.IndexAsync(CancellationToken.None);

            Assert.Equal(0, report.Removed);
            Assert.Contains(_warnings, warning => warning == "无法列出目录：docs");
        });
    }

    [Fact]
    public async Task Index_TheWorkspaceAsSourceThatCannotBeListed_KeepsAllItsDocuments()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // The index lives elsewhere: below a root that cannot be listed, its directory could not be created.
        using var indexPlace = new TempWorkspace();
        var knowledgeBase = new KnowledgeBase(
            _workspace.Root,
            new RagOptions { SourceDirectories = ["."], Extensions = [".md"] },
            Path.Combine(indexPlace.Root, "index.json"),
            new Chunker(800, 100),
            null);
        knowledgeBase.WarningRaised += _warnings.Add;
        var first = await knowledgeBase.IndexAsync(CancellationToken.None);
        await WithListingDeniedAsync(_workspace.Root, async () =>
        {
            var report = await knowledgeBase.IndexAsync(CancellationToken.None);

            Assert.Equal(3, first.Added);
            Assert.Equal(0, report.Removed);
            Assert.Contains(_warnings, warning => warning == "无法列出目录：.");
        });
    }

    /// <summary>
    /// Runs <paramref name="action"/> while the current user may not list <paramref name="directory"/> (only that right, so
    /// its files stay readable by path and its permissions stay readable), then takes the denial away again; if that fails,
    /// the directory (a temporary one) gets a new access list that lets the user do everything.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static async Task WithListingDeniedAsync(string directory, Func<Task> action)
    {
        var directoryInfo = new DirectoryInfo(directory);
        var user = WindowsIdentity.GetCurrent().User!;
        var denial = new FileSystemAccessRule(user, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = directoryInfo.GetAccessControl();
        security.AddAccessRule(denial);
        directoryInfo.SetAccessControl(security);
        try
        {
            await action();
        }
        finally
        {
            try
            {
                var current = directoryInfo.GetAccessControl();
                current.RemoveAccessRuleSpecific(denial);
                directoryInfo.SetAccessControl(current);
            }
            catch (UnauthorizedAccessException)
            {
                var replacement = new DirectorySecurity();
                replacement.AddAccessRule(new FileSystemAccessRule(
                    user, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                directoryInfo.SetAccessControl(replacement);
            }
        }
    }

    [Fact]
    public async Task Index_ASourceDirectoryLinkWhoseTargetWasDeleted_RemovesItsDocuments()
    {
        using var outside = new TempWorkspace();
        outside.WriteFile("notes/note.md", "# 笔记\n\n外面的笔记。");
        DirectoryLinks.Create(_workspace.PathOf("notes"), outside.PathOf("notes"));
        var knowledgeBase = Create(options: new RagOptions { SourceDirectories = ["notes"], Extensions = [".md"] });
        var first = await knowledgeBase.IndexAsync(CancellationToken.None);
        File.Delete(outside.PathOf("notes/note.md"));
        Directory.Delete(outside.PathOf("notes"));

        var report = await knowledgeBase.IndexAsync(CancellationToken.None);

        Assert.Equal(1, first.Added);
        Assert.Equal(1, report.Removed);
        Assert.DoesNotContain(_warnings, warning => warning.Contains("notes", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Index_ASourceDirectoryLinkWhoseTargetCannotBeListed_KeepsItsDocuments()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var outside = new TempWorkspace();
        outside.WriteFile("notes/note.md", "# 笔记\n\n外面的笔记。");
        DirectoryLinks.Create(_workspace.PathOf("notes"), outside.PathOf("notes"));
        var knowledgeBase = Create(options: new RagOptions { SourceDirectories = ["notes"], Extensions = [".md"] });
        await knowledgeBase.IndexAsync(CancellationToken.None);

        await WithListingDeniedAsync(outside.PathOf("notes"), async () =>
        {
            var report = await knowledgeBase.IndexAsync(CancellationToken.None);

            Assert.Equal(0, report.Removed);
            Assert.Contains(_warnings, warning => warning == "无法列出目录：notes");
        });
    }

    [Fact]
    public async Task Index_ASourceDirectoryThatIsNotAValidPath_IsLeftOut()
    {
        var report = await Create(options: new RagOptions { SourceDirectories = ["do\0cs", "docs"], Extensions = [".md"] })
            .IndexAsync(CancellationToken.None);

        Assert.Equal(3, report.Added);
    }

    [Fact]
    public async Task Index_LeavesOutFileLinks()
    {
        _workspace.WriteFile("agent-data/memory.md", "# 记忆\n\n另一个用户的私事。");
        try
        {
            File.CreateSymbolicLink(_workspace.PathOf("docs/note.md"), _workspace.PathOf("agent-data/memory.md"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // On Windows a file link needs developer mode or administrator rights; there is no other kind of file link to try.
            return;
        }

        var report = await Create().IndexAsync(CancellationToken.None);

        Assert.Equal(new IndexReport(3, 0, 0, 0), report);
    }

    [Fact]
    public async Task AQueryWithoutAnyRealMatch_GivesAnEmptyList()
    {
        var knowledgeBase = Create();
        await knowledgeBase.IndexAsync(CancellationToken.None);

        Assert.Empty(await knowledgeBase.SearchAsync("量子纠缠", 5, CancellationToken.None));
    }

    [Fact]
    public async Task ChangingOneFile_ReChunksOnlyThatFile_AndTheOtherChunkIdsStay()
    {
        var knowledgeBase = Create();
        await knowledgeBase.IndexAsync(CancellationToken.None);
        _chunked.Clear();
        _workspace.WriteFile("docs/shipping.md", "# 发货\n\n发货时间：订单支付后两天内发货。新增：支持顺丰。");

        var report = await knowledgeBase.IndexAsync(CancellationToken.None);

        Assert.Equal(new IndexReport(0, 1, 0, 2), report);
        Assert.Equal(new[] { "docs/shipping.md" }, _chunked.ToArray());
        var refundHits = await knowledgeBase.SearchAsync("退款需要几天", 3, CancellationToken.None);
        Assert.Equal("docs/refund.md#0", refundHits[0].Chunk.Id);
        var shippingHits = await knowledgeBase.SearchAsync("顺丰", 3, CancellationToken.None);
        Assert.Contains("顺丰", shippingHits[0].Chunk.Text);
    }

    [Fact]
    public async Task IndexingAgainWithoutChanges_ReChunksNothing()
    {
        var knowledgeBase = Create();
        await knowledgeBase.IndexAsync(CancellationToken.None);
        _chunked.Clear();

        var report = await knowledgeBase.IndexAsync(CancellationToken.None);

        Assert.Equal(new IndexReport(0, 0, 0, 3), report);
        Assert.Empty(_chunked);
    }

    [Fact]
    public async Task AnAddedFileIsIndexed_ADeletedFileLeavesTheIndex()
    {
        var knowledgeBase = Create();
        await knowledgeBase.IndexAsync(CancellationToken.None);
        _workspace.WriteFile("docs/guide/install.md", "# 安装\n\n运行安装脚本完成部署。");
        File.Delete(_workspace.PathOf("docs/privacy.md"));

        var report = await knowledgeBase.IndexAsync(CancellationToken.None);

        Assert.Equal(new IndexReport(1, 0, 1, 2), report);
        Assert.Equal("docs/guide/install.md#0", (await knowledgeBase.SearchAsync("安装脚本", 3, CancellationToken.None))[0].Chunk.Id);
        Assert.Empty(await knowledgeBase.SearchAsync("第三方出售个人信息", 3, CancellationToken.None));
    }

    [Fact]
    public async Task ANewInstance_LoadsTheSavedIndex_WithoutCuttingAnythingAgain()
    {
        await Create().IndexAsync(CancellationToken.None);
        _chunked.Clear();
        var second = Create();

        var hits = await second.SearchAsync("退款需要几天", 3, CancellationToken.None);
        var report = await second.IndexAsync(CancellationToken.None);

        Assert.Equal("docs/refund.md#0", hits[0].Chunk.Id);
        Assert.Equal(new IndexReport(0, 0, 0, 3), report);
        Assert.Empty(_chunked);
        Assert.False(File.Exists(IndexFile + ".tmp"));
    }

    [Fact]
    public async Task SearchBeforeIndexing_WithoutASavedIndex_FindsNothing()
    {
        Assert.Empty(await Create().SearchAsync("退款", 3, CancellationToken.None));
    }

    [Fact]
    public async Task OnlyConfiguredDirectoriesAndExtensionsAreRead_AndSkippedDirectoriesAreSkipped()
    {
        _workspace.WriteFile("docs/notes.txt", "文本文件不会被读取");
        _workspace.WriteFile("docs/bin/x.md", "bin 目录里的文档不会被读取");
        _workspace.WriteFile("docs/.git/y.md", ".git 里的文档不会被读取");
        _workspace.WriteFile("other/z.md", "其他目录不会被读取");
        var knowledgeBase = Create();

        var report = await knowledgeBase.IndexAsync(CancellationToken.None);

        Assert.Equal(3, report.Added);
        Assert.All(_chunked, path => Assert.StartsWith("docs/", path));
        Assert.DoesNotContain(_chunked, path => path.Contains("bin") || path.Contains(".git") || path.EndsWith(".txt"));
    }

    [Fact]
    public async Task ExtensionsAreComparedIgnoringCase_AndPathsUseForwardSlashes()
    {
        _workspace.WriteFile("docs/sub/DEEP.MD", "# 深层\n\n深层目录里的文档");
        var knowledgeBase = Create();

        await knowledgeBase.IndexAsync(CancellationToken.None);

        Assert.Contains("docs/sub/DEEP.MD", _chunked);
    }

    [Fact]
    public async Task AMissingSourceDirectory_IsNotAnError()
    {
        var options = new RagOptions { SourceDirectories = ["docs", "nope"], Extensions = [".md"] };

        var report = await Create(options: options).IndexAsync(CancellationToken.None);

        Assert.Equal(3, report.Added);
    }

    [Fact]
    public async Task WithAnEmbedder_SearchIsHybrid_AndAFailingEmbedderFallsBackToKeywordsWithAWarning()
    {
        var failing = new FakeEmbedder(failing: true);
        var knowledgeBase = Create(failing);

        await knowledgeBase.IndexAsync(CancellationToken.None);
        var hits = await knowledgeBase.SearchAsync("退款需要几天", 3, CancellationToken.None);

        Assert.Equal("docs/refund.md#0", hits[0].Chunk.Id);
        Assert.NotEmpty(_warnings);
        Assert.Contains(_warnings, warning => warning.Contains("嵌入"));
    }

    [Fact]
    public async Task WithAWorkingEmbedder_TheChunksAreEmbeddedOnce_AndTheVectorsAreSaved()
    {
        var embedder = new FakeEmbedder();
        await Create(embedder).IndexAsync(CancellationToken.None);
        var callsAfterFirstIndex = embedder.Calls;

        var second = Create(embedder);
        await second.IndexAsync(CancellationToken.None);

        Assert.Equal(3, callsAfterFirstIndex);
        Assert.Equal(3, embedder.Calls);
    }

    [Fact]
    public async Task ACorruptIndexFile_ThrowsInvalidDataExceptionWithThePath()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(IndexFile)!);
        File.WriteAllText(IndexFile, "{ 坏文件");

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => Create().IndexAsync(CancellationToken.None));

        Assert.Contains(IndexFile, exception.Message);
    }

    [Fact]
    public async Task BadArguments_Throw()
    {
        var knowledgeBase = Create();
        Assert.Throws<ArgumentNullException>(() => new KnowledgeBase(_workspace.Root, null!, IndexFile, new Chunker(800, 100), null));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => knowledgeBase.SearchAsync("x", 0, CancellationToken.None));
    }

    /// <summary>An embedder whose vectors all have <paramref name="size"/> numbers.</summary>
    private sealed class FixedSizeEmbedder(int size) : IEmbedder
    {
        public Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken) =>
            Task.FromResult(Enumerable.Repeat(1f, size).ToArray());
    }

    [Fact]
    public async Task AfterAnEmbedderOutage_TheNextRunEmbedsTheChunksWithoutVectors()
    {
        await Create(new FakeEmbedder(failing: true)).IndexAsync(CancellationToken.None);
        var working = new FakeEmbedder();

        var report = await Create(working).IndexAsync(CancellationToken.None);

        Assert.Equal(new IndexReport(0, 0, 0, 3), report);
        Assert.Equal(3, working.Calls);
    }

    [Fact]
    public async Task AnEmbedderOfAnotherSize_IsAWarning_NotACrash()
    {
        await Create(new FixedSizeEmbedder(3)).IndexAsync(CancellationToken.None);
        _workspace.WriteFile("docs/new.md", "# 新文档\n新的内容");

        var report = await Create(new FixedSizeEmbedder(5)).IndexAsync(CancellationToken.None);

        Assert.Equal(1, report.Added);
        Assert.Contains(_warnings, warning => warning.Contains("维度"));
    }

    [Fact]
    public async Task AnIndexFileThatCannotBeRead_ThrowsInvalidDataException_AndIsNotOverwritten()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Only Windows refuses a second open of a file that is held with FileShare.None.
        }

        await Create().IndexAsync(CancellationToken.None);
        var saved = File.ReadAllText(IndexFile);
        using (new FileStream(IndexFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Create().IndexAsync(CancellationToken.None));
        }

        Assert.Equal(saved, File.ReadAllText(IndexFile));
    }
}
