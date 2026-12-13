using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Rag;

/// <summary>
/// The knowledge base of a workspace (chapter 14): reads the documents, cuts them into chunks, keeps the chunks in a
/// keyword index (and a vector index when there is an embedder), updates only what changed, and saves its state in a file so
/// the next start does not cut everything again.
/// </summary>
public sealed class KnowledgeBase
{
    /// <summary>The score under which a keyword hit is ignored.</summary>
    public const double MinimumKeywordScore = 0.3;

    /// <summary>Directory names that are never read.</summary>
    public static readonly IReadOnlySet<string> SkippedDirectoryNames =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj", ".agent" };

    private readonly string _workspaceRoot;
    private readonly RagOptions _options;
    private readonly string _indexFilePath;
    private readonly Chunker _chunker;
    private readonly IEmbedder? _embedder;
    // Not readonly: a failed load of the index file starts both afresh (EnsureLoaded).
    private Bm25Index _keyword = new();
    private VectorIndex? _vectors;
    private readonly Dictionary<string, FileEntry> _files = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _lock = new(1, 1);
    // Per index run: documents that could not be read, and directories (as "path/") that could not be listed. Their entries
    // from earlier runs are kept rather than removed as deleted.
    private readonly HashSet<string> _unreadablePaths = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unlistableDirectories = new(StringComparer.Ordinal);
    private bool _loaded;

    /// <summary>Checks paths against the excluded directory by text and by real location (through links); <c>null</c> when nothing is excluded.</summary>
    private readonly WorkspacePathResolver? _excludedDirectoryCheck;

    private sealed class FileEntry
    {
        public string Sha256 { get; set; } = "";
        public DateTimeOffset LastModified { get; set; }
        public List<Chunk> Chunks { get; set; } = [];
        public List<float[]?> Vectors { get; set; } = [];
    }

    /// <summary>Creates the knowledge base; nothing is read until <see cref="IndexAsync"/> or <see cref="SearchAsync"/>.</summary>
    /// <param name="workspaceRoot">The workspace; documents are looked up below it.</param>
    /// <param name="options">Directories and extensions to read (<see cref="RagOptions.SourceDirectories"/>, <see cref="RagOptions.Extensions"/>).</param>
    /// <param name="indexFilePath">Where the state is saved.</param>
    /// <param name="chunker">Cuts the documents.</param>
    /// <param name="embedder">Embeds chunks and queries, or <c>null</c> for keyword search only.</param>
    /// <param name="excludedDirectory">
    /// A directory whose files are never read (the agent's data directory, with every user's memories and sessions, whatever it
    /// is called), or <c>null</c>.
    /// </param>
    public KnowledgeBase(string workspaceRoot, RagOptions options, string indexFilePath, Chunker chunker, IEmbedder? embedder, string? excludedDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            throw new ArgumentException("Workspace root must not be empty.", nameof(workspaceRoot));
        }

        if (string.IsNullOrWhiteSpace(indexFilePath))
        {
            throw new ArgumentException("Index file path must not be empty.", nameof(indexFilePath));
        }

        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(chunker);
        _workspaceRoot = workspaceRoot;
        _options = options;
        _indexFilePath = indexFilePath;
        _chunker = chunker;
        _embedder = embedder;
        _vectors = embedder == null ? null : new VectorIndex();
        _excludedDirectoryCheck = excludedDirectory == null ? null : new WorkspacePathResolver(workspaceRoot, excludedDirectory);
    }

    /// <summary>Raised with the relative path every time a file is cut into chunks (tests count it to see what was redone).</summary>
    public event Action<string>? FileChunked;

    /// <summary>Raised with the text of a warning, for example when embeddings are not available.</summary>
    public event Action<string>? WarningRaised;

    /// <summary>
    /// Brings the index up to date. Files below the <see cref="RagOptions.SourceDirectories"/> (relative to the workspace,
    /// searched recursively, skipping directories in <see cref="SkippedDirectoryNames"/>) whose extension is in
    /// <see cref="RagOptions.Extensions"/> (ignoring case) are the documents; their relative paths use <c>/</c>. A document is
    /// new, changed (its SHA-256 hash differs from the saved one), unchanged or removed (saved but gone). Only new and changed
    /// documents are cut (<see cref="FileChunked"/>) and embedded; the chunks of changed and removed documents leave the
    /// indexes. The first call loads the saved state, if any, without cutting anything. The state is saved at the end
    /// (written to a <c>.tmp</c> file and moved over the real one). An unreadable index file or one with another format
    /// throws <see cref="InvalidDataException"/> with the path; a file that cannot be read is skipped with a warning, and so is a
    /// directory that may not be listed. If the embedder fails (<see cref="Llm.ModelCallException"/>) or gives vectors of
    /// another size than the saved ones (another embedding model), a warning is raised and the rest of this run is indexed for
    /// keyword search only. Chunks that have no vector yet (an earlier run without the embedder) are embedded on a later run,
    /// also in unchanged documents.
    /// </summary>
    public async Task<IndexReport> IndexAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            EnsureLoaded();
            var current = ScanDocuments();
            var added = 0;
            var updated = 0;
            var removed = 0;
            var unchanged = 0;
            var embedding = new EmbeddingProgress();
            foreach (var key in _files.Keys.ToList())
            {
                if (!current.ContainsKey(key) && !IsUnreadableThisRun(key))
                {
                    _keyword.RemoveSource(key);
                    _vectors?.RemoveSource(key);
                    _files.Remove(key);
                    removed++;
                }
            }

            foreach (var (relativePath, info) in current.OrderBy(document => document.Key, StringComparer.Ordinal))
            {
                if (_files.TryGetValue(relativePath, out var existing))
                {
                    if (existing.Sha256 == info.Sha256)
                    {
                        await EmbedMissingVectorsAsync(relativePath, existing, embedding, cancellationToken);
                        unchanged++;
                        continue;
                    }

                    _keyword.RemoveSource(relativePath);
                    _vectors?.RemoveSource(relativePath);
                    await ProcessNewOrChangedFileAsync(relativePath, info, embedding, cancellationToken);
                    updated++;
                }
                else
                {
                    await ProcessNewOrChangedFileAsync(relativePath, info, embedding, cancellationToken);
                    added++;
                }
            }

            SaveIndexFile();
            return new IndexReport(added, updated, removed, unchanged);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Searches the chunks: loads the saved state if nothing is loaded yet; keyword hits below
    /// <see cref="MinimumKeywordScore"/> do not count; with an embedder the result is hybrid (see <see cref="HybridRetriever"/>),
    /// and its warnings are raised through <see cref="WarningRaised"/>. A query with no hit gives an empty list.
    /// </summary>
    public async Task<IReadOnlyList<RetrievalHit>> SearchAsync(string query, int topK, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<RetrievalHit>();
        }

        if (topK < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), topK, "topK must be at least 1.");
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            EnsureLoaded();
            var vectorIndex = _vectors != null && _vectors.Count > 0 ? _vectors : null;
            var retriever = new HybridRetriever(_keyword, vectorIndex, _embedder, minKeywordScore: MinimumKeywordScore);
            var result = await retriever.SearchAsync(query, topK, cancellationToken);
            foreach (var warning in result.Warnings)
            {
                WarningRaised?.Invoke(warning);
            }

            return result.Hits;
        }
        finally
        {
            _lock.Release();
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        try
        {
            LoadIndexFile();
        }
        catch
        {
            // A failed load must not leave half an index behind that a later run would save over the file.
            _keyword = new Bm25Index();
            _vectors = _embedder == null ? null : new VectorIndex();
            _files.Clear();
            throw;
        }

        _loaded = true;
    }

    private bool IsUnreadableThisRun(string relativePath) =>
        _unreadablePaths.Contains(relativePath)
        || _unlistableDirectories.Any(directory => relativePath.StartsWith(directory, StringComparison.Ordinal));

    private Dictionary<string, (string FullPath, string Sha256, DateTimeOffset LastModified)> ScanDocuments()
    {
        var result = new Dictionary<string, (string, string, DateTimeOffset)>(StringComparer.Ordinal);
        _unreadablePaths.Clear();
        _unlistableDirectories.Clear();
        foreach (var sourceDirectory in _options.SourceDirectories)
        {
            if (string.IsNullOrWhiteSpace(sourceDirectory))
            {
                continue;
            }

            var fullPath = Path.Combine(_workspaceRoot, sourceDirectory);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(fullPath);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or ArgumentException)
            {
                // Not there (any more), or not a valid path: its documents count as deleted.
                continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // There, but not readable: its documents stay (Directory.Exists would have said "missing").
                RememberUnlistable(fullPath);
                continue;
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var linkState = LinkStateOf(fullPath);
                if (linkState == SourceLinkState.TargetMissing)
                {
                    // A link whose target was deleted is still there itself on Windows; it counts as missing too.
                    continue;
                }

                if (linkState == SourceLinkState.Unreadable)
                {
                    RememberUnlistable(fullPath);
                    continue;
                }
            }

            if (!attributes.HasFlag(FileAttributes.Directory) || IsExcluded(fullPath))
            {
                continue;
            }

            ScanDirectory(fullPath, result);
        }

        return result;
    }

    /// <summary>
    /// Adds the documents under <paramref name="sourceDirectory"/> to <paramref name="result"/>, walking the directories one by one
    /// and leaving out <see cref="SkippedDirectoryNames"/>, the excluded directory, directory links (a link to a parent would
    /// be walked again and again) and file links. A directory that may not be listed, or a file that may not be read,
    /// gives a warning and is remembered for this run, so that its documents from earlier runs stay in the index.
    /// </summary>
    private void ScanDirectory(string sourceDirectory, Dictionary<string, (string, string, DateTimeOffset)> result)
    {
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(sourceDirectory);
        while (pendingDirectories.Count > 0)
        {
            var directory = pendingDirectories.Pop();
            string[] files;
            string[] subdirectories;
            try
            {
                files = Directory.GetFiles(directory);
                subdirectories = Directory.GetDirectories(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RememberUnlistable(directory);
                continue;
            }

            foreach (var subdirectory in subdirectories)
            {
                if (!IsSkipped(subdirectory))
                {
                    pendingDirectories.Push(subdirectory);
                }
            }

            foreach (var file in files)
            {
                AddDocument(file, result);
            }
        }
    }

    private bool IsSkipped(string directory)
    {
        if (SkippedDirectoryNames.Contains(Path.GetFileName(directory)))
        {
            return true;
        }

        bool isLink;
        try
        {
            isLink = new DirectoryInfo(directory).LinkTarget != null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RememberUnlistable(directory);
            return true;
        }

        return isLink || IsExcluded(directory);
    }

    /// <summary>
    /// Remembers for this run a directory whose content cannot be read or checked, with a warning: its documents from earlier
    /// runs stay in the index.
    /// </summary>
    private void RememberUnlistable(string directory)
    {
        var relativeDirectory = Path.TrimEndingDirectorySeparator(Path.GetRelativePath(_workspaceRoot, directory))
            .Replace(Path.DirectorySeparatorChar, '/');

        // The workspace itself (a source directory "."): every document is below it, so the prefix is empty; when sources
        // overlap (".", "docs"), documents under the readable one are then kept too, on the safe side. A root of another
        // drive ("E:/") already ends with the separator.
        string prefix;
        if (relativeDirectory == ".")
        {
            prefix = "";
        }
        else if (relativeDirectory.EndsWith('/'))
        {
            prefix = relativeDirectory;
        }
        else
        {
            prefix = relativeDirectory + "/";
        }

        _unlistableDirectories.Add(prefix);
        WarningRaised?.Invoke($"无法列出目录：{relativeDirectory}");
    }

    /// <summary>What a source directory with a reparse point turned out to be.</summary>
    private enum SourceLinkState
    {
        /// <summary>Not a link (for example a cloud placeholder), or a link whose target is there.</summary>
        Usable,

        /// <summary>A link whose final target does not exist (any more).</summary>
        TargetMissing,

        /// <summary>
        /// A link that cannot be checked now (no access, a loop, a network share that does not answer): its documents stay.
        /// A target on a removed drive reports "path not found" and counts as missing, like a source directory there.
        /// </summary>
        Unreadable
    }

    /// <summary>
    /// Checks a source directory that is a reparse point. Directory.Exists says "yes" for a junction whose target was
    /// deleted on Windows, so the final target is looked at; only "not found" counts as missing.
    /// </summary>
    private static SourceLinkState LinkStateOf(string path)
    {
        try
        {
            var directory = new DirectoryInfo(path);
            if (directory.LinkTarget == null)
            {
                return SourceLinkState.Usable;
            }

            // Null only when the link was replaced by a real directory in the meantime: then it is usable.
            var target = directory.ResolveLinkTarget(returnFinalTarget: true);
            if (target == null)
            {
                return SourceLinkState.Usable;
            }

            // A target that became a file is usable here and then fails to be listed (warning, documents kept: the safe side).
            File.GetAttributes(target.FullName);
            return SourceLinkState.Usable;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return SourceLinkState.TargetMissing;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return SourceLinkState.Unreadable;
        }
    }

    /// <summary>Whether <paramref name="entry"/> is a link (to a file or a directory); what cannot be inspected counts as one.</summary>
    private static bool IsLink(FileSystemInfo entry)
    {
        try
        {
            return entry.LinkTarget != null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether <paramref name="directory"/> is the excluded directory or inside it, also when it gets there through a link (a
    /// source directory linked to the workspace or into the data directory). A directory whose real location cannot be found is
    /// left out too, but remembered like one that cannot be listed (<see cref="RememberUnlistable"/>).
    /// </summary>
    private bool IsExcluded(string directory)
    {
        if (_excludedDirectoryCheck == null)
        {
            return false;
        }

        var fullPath = Path.GetFullPath(directory);
        try
        {
            _excludedDirectoryCheck.ToRealPath(fullPath);
        }
        catch (IOException)
        {
            RememberUnlistable(fullPath);
            return true;
        }

        return _excludedDirectoryCheck.IsInsideProtectedDirectory(fullPath);
    }

    private void AddDocument(string file, Dictionary<string, (string, string, DateTimeOffset)> result)
    {
        if (!_options.Extensions.Any(extension => string.Equals(Path.GetExtension(file), extension, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        // A file link could lead anywhere, the data directory included (like search_files, links are not followed).
        if (IsLink(new FileInfo(file)))
        {
            return;
        }

        var relativePath = Path.GetRelativePath(_workspaceRoot, file).Replace(Path.DirectorySeparatorChar, '/');
        if (result.ContainsKey(relativePath))
        {
            return;
        }

        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
            result[relativePath] = (file, hash, modified);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _unreadablePaths.Add(relativePath);
            WarningRaised?.Invoke($"无法读取文件：{relativePath}");
        }
    }

    /// <summary>Whether the embedder failed during this index run; after a failure no more chunks are embedded in the run.</summary>
    private sealed class EmbeddingProgress
    {
        public bool Failed { get; set; }
    }

    private async Task ProcessNewOrChangedFileAsync(
        string relativePath,
        (string FullPath, string Sha256, DateTimeOffset LastModified) info,
        EmbeddingProgress embedding,
        CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = File.ReadAllText(info.FullPath, Encoding.UTF8);
        }
        catch (IOException)
        {
            WarningRaised?.Invoke($"无法读取文件：{relativePath}");
            return;
        }
        catch (UnauthorizedAccessException)
        {
            WarningRaised?.Invoke($"无法读取文件：{relativePath}");
            return;
        }

        var document = new SourceDocument(relativePath, text, info.LastModified);
        var chunks = _chunker.Split(document);
        FileChunked?.Invoke(relativePath);
        var vectors = new List<float[]?>();
        foreach (var chunk in chunks)
        {
            _keyword.Add(chunk);
            vectors.Add(await TryEmbedAsync(relativePath, chunk, embedding, cancellationToken));
        }

        _files[relativePath] = new FileEntry
        {
            Sha256 = info.Sha256,
            LastModified = info.LastModified,
            Chunks = chunks.ToList(),
            Vectors = vectors
        };
    }

    /// <summary>Embeds the chunks of an unchanged document that have no vector yet (an embedder outage in an earlier run).</summary>
    private async Task EmbedMissingVectorsAsync(string relativePath, FileEntry entry, EmbeddingProgress embedding, CancellationToken cancellationToken)
    {
        while (entry.Vectors.Count < entry.Chunks.Count)
        {
            entry.Vectors.Add(null);
        }

        for (var chunkIndex = 0; chunkIndex < entry.Chunks.Count; chunkIndex++)
        {
            if (entry.Vectors[chunkIndex] == null)
            {
                entry.Vectors[chunkIndex] = await TryEmbedAsync(relativePath, entry.Chunks[chunkIndex], embedding, cancellationToken);
            }
        }
    }

    /// <summary>
    /// The vector of the chunk, also added to the vector index; <c>null</c> without an embedder, after a failure in this run, or
    /// when this call fails (the warning is raised once per run).
    /// </summary>
    private async Task<float[]?> TryEmbedAsync(string relativePath, Chunk chunk, EmbeddingProgress embedding, CancellationToken cancellationToken)
    {
        if (_embedder == null || _vectors == null || embedding.Failed)
        {
            return null;
        }

        try
        {
            var vector = await _embedder.EmbedAsync(chunk.SearchText, cancellationToken);
            _vectors.Add(chunk, vector);
            return vector;
        }
        catch (ModelCallException)
        {
            embedding.Failed = true;
            WarningRaised?.Invoke($"嵌入服务不可用：{relativePath}，只使用关键字检索");
            return null;
        }
        catch (ArgumentException exception)
        {
            // The vector index holds vectors of one size; another size means another embedding model than the saved vectors'.
            embedding.Failed = true;
            WarningRaised?.Invoke($"嵌入向量的维度和已保存的不同（换了嵌入模型？）：{exception.Message}；这次只使用关键字检索，删除 {_indexFilePath} 后重建索引可恢复向量检索");
            return null;
        }
    }

    private void LoadIndexFile()
    {
        if (!File.Exists(_indexFilePath))
        {
            return;
        }

        string json;
        try
        {
            json = File.ReadAllText(_indexFilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Going on without it would overwrite the saved index at the end of the run.
            throw new InvalidDataException($"索引文件无法读取：{_indexFilePath}：{exception.Message}", exception);
        }

        IndexFileDto? savedIndex;
        try
        {
            savedIndex = JsonSerializer.Deserialize<IndexFileDto>(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"索引文件损坏：{_indexFilePath}：{exception.Message}", exception);
        }

        if (savedIndex == null || savedIndex.Version != 1)
        {
            throw new InvalidDataException($"索引文件损坏：{_indexFilePath}：版本不支持");
        }

        foreach (var savedFile in savedIndex.Files)
        {
            var chunks = savedFile.Chunks.Select(saved => new Chunk(saved.Id, saved.Source, saved.Text, saved.HeadingPath, saved.LastModified, saved.Index)).ToList();
            var vectors = savedFile.Chunks.Select(saved => saved.Vector != null ? saved.Vector.ToArray() : null).ToList();
            foreach (var chunk in chunks)
            {
                _keyword.Add(chunk);
            }

            if (_vectors != null)
            {
                for (var chunkIndex = 0; chunkIndex < chunks.Count; chunkIndex++)
                {
                    if (vectors[chunkIndex] != null)
                    {
                        try
                        {
                            _vectors.Add(chunks[chunkIndex], vectors[chunkIndex]!);
                        }
                        catch (ArgumentException exception)
                        {
                            throw new InvalidDataException($"索引文件损坏：{_indexFilePath}：向量的维度不一致：{exception.Message}", exception);
                        }
                    }
                }
            }

            _files[savedFile.Path] = new FileEntry
            {
                Sha256 = savedFile.Sha256,
                LastModified = savedFile.LastModified,
                Chunks = chunks,
                Vectors = vectors
            };
        }
    }

    private void SaveIndexFile()
    {
        var directory = Path.GetDirectoryName(_indexFilePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var indexToSave = new IndexFileDto
        {
            Version = 1,
            Files = _files.Select(savedEntry => new FileDto
            {
                Path = savedEntry.Key,
                Sha256 = savedEntry.Value.Sha256,
                LastModified = savedEntry.Value.LastModified,
                Chunks = savedEntry.Value.Chunks.Select((chunk, index) => new ChunkDto
                {
                    Id = chunk.Id,
                    Source = chunk.Source,
                    Text = chunk.Text,
                    HeadingPath = chunk.HeadingPath,
                    LastModified = chunk.LastModified,
                    Index = chunk.Index,
                    Vector = index < savedEntry.Value.Vectors.Count ? savedEntry.Value.Vectors[index] : null
                }).ToList()
            }).ToList()
        };

        var options = new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        var json = JsonSerializer.Serialize(indexToSave, options);
        var tempPath = _indexFilePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _indexFilePath, overwrite: true);
    }

    private sealed class IndexFileDto
    {
        public int Version { get; set; }
        public List<FileDto> Files { get; set; } = [];
    }

    private sealed class FileDto
    {
        public string Path { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public DateTimeOffset LastModified { get; set; }
        public List<ChunkDto> Chunks { get; set; } = [];
    }

    private sealed class ChunkDto
    {
        public string Id { get; set; } = "";
        public string Source { get; set; } = "";
        public string Text { get; set; } = "";
        public string HeadingPath { get; set; } = "";
        public DateTimeOffset LastModified { get; set; }
        public int Index { get; set; }
        public float[]? Vector { get; set; }
    }
}
