using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgentDemo.Core.Resilience;

/// <summary>
/// Backs up files before the agent changes them so a failed run can be rolled back (chapters 12 and 18).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Paths are normalised with <see cref="Path.GetFullPath(string)"/>.</item>
/// <item>Only the first save of a file counts: it keeps the content from before the first change in this run.</item>
/// <item>Backup file name: the first 16 characters of the lowercase hexadecimal SHA-256 of the full path (UTF-8).</item>
/// <item>After every save, <c>manifest.json</c> in the backup directory is rewritten: a JSON object mapping each full
/// path to its backup file name, or to <c>null</c> when the file did not exist before.</item>
/// </list>
/// </remarks>
public sealed class FileCheckpoint
{
    /// <summary>Name of the manifest file inside the backup directory.</summary>
    public const string ManifestFileName = "manifest.json";

    private readonly string _backupDirectory;
    private readonly List<string> _savedPaths = new();
    private readonly Dictionary<string, string?> _backupNames = new();

    /// <summary>Creates a checkpoint that stores backups in <paramref name="backupDirectory"/> (created on first save).</summary>
    public FileCheckpoint(string backupDirectory)
    {
        _backupDirectory = backupDirectory;
    }

    /// <summary>Backs up <paramref name="fullPath"/> unless it was already saved in this checkpoint.</summary>
    public async Task SaveBeforeWriteAsync(string fullPath, CancellationToken cancellationToken)
    {
        var normalizedPath = Path.GetFullPath(fullPath);
        if (_backupNames.ContainsKey(normalizedPath))
        {
            return;
        }

        Directory.CreateDirectory(_backupDirectory);
        string? backupName = null;
        if (File.Exists(normalizedPath))
        {
            backupName = ComputeBackupName(normalizedPath);
            var bytes = await File.ReadAllBytesAsync(normalizedPath, cancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(_backupDirectory, backupName), bytes, cancellationToken);
        }

        _savedPaths.Add(normalizedPath);
        _backupNames[normalizedPath] = backupName;
        await WriteManifestAsync(cancellationToken);
    }

    /// <summary>
    /// Restores every saved file to its backed-up content, and deletes files that did not exist before.
    /// Returns the full paths that were restored or deleted, in the order they were first saved.
    /// Afterwards the checkpoint is empty, so a second rollback does nothing and returns an empty list.
    /// </summary>
    public async Task<IReadOnlyList<string>> RollbackAsync(CancellationToken cancellationToken)
    {
        var restoredPaths = new List<string>();
        foreach (var fullPath in _savedPaths)
        {
            var backupName = _backupNames[fullPath];
            if (backupName != null)
            {
                var backupPath = Path.Combine(_backupDirectory, backupName);
                var directory = Path.GetDirectoryName(fullPath)!;
                Directory.CreateDirectory(directory);
                var bytes = await File.ReadAllBytesAsync(backupPath, cancellationToken);
                await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken);
                restoredPaths.Add(fullPath);
            }
            else if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
                restoredPaths.Add(fullPath);
            }
        }

        _savedPaths.Clear();
        _backupNames.Clear();
        return restoredPaths;
    }

    /// <summary>Keeps the changes: forgets all saved files and deletes the backup directory.</summary>
    public void Commit()
    {
        _savedPaths.Clear();
        _backupNames.Clear();
        if (Directory.Exists(_backupDirectory))
        {
            Directory.Delete(_backupDirectory, recursive: true);
        }
    }

    private static string ComputeBackupName(string fullPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath));
        return Convert.ToHexString(hash).ToLowerInvariant()[..16];
    }

    private async Task WriteManifestAsync(CancellationToken cancellationToken)
    {
        var options = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var json = JsonSerializer.Serialize(_backupNames, options);
        await File.WriteAllTextAsync(Path.Combine(_backupDirectory, ManifestFileName), json, cancellationToken);
    }
}
