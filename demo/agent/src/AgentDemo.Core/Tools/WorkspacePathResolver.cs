using System.Runtime.InteropServices;
using System.Text;

namespace AgentDemo.Core.Tools;

/// <summary>
/// Turns paths given by the model into absolute paths that are guaranteed to be inside the workspace.
/// Rejects parent traversal, absolute paths elsewhere, UNC and device paths, NTFS alternate data streams,
/// reserved device names, and anything that reaches outside the workspace through a symbolic link or junction. Given a protected
/// directory (the agent's data directory with sessions, every user's memories, audit records and file backups), it also rejects
/// every path inside it, also when the path gets there through a link or (on Windows) an 8.3 short name: the model's tools must
/// neither read nor change it. Both checks compare real locations (<see cref="ToRealPath"/>), not only the text of the path.
/// </summary>
public sealed class WorkspacePathResolver
{
    private static readonly char[] ForbiddenCharacters = ['<', '>', '|', '"', '*', '?', '\0'];

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "CONIN$", "CONOUT$", "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3"
    };

    private readonly string _realRoot;
    private readonly string? _protectedDirectory;
    private readonly string? _realProtectedDirectory;
    private readonly StringComparison _pathComparison;

    /// <summary>
    /// Creates a resolver for <paramref name="workspaceRoot"/>. <paramref name="protectedDirectory"/> (absolute, or relative to the
    /// workspace) is a directory whose content no path may reach; <c>null</c> protects nothing. A protected directory that is the
    /// workspace itself or one of its parents (a data directory named <c>""</c> or <c>"."</c>) throws <see cref="ArgumentException"/>:
    /// it would forbid every file of the workspace.
    /// </summary>
    public WorkspacePathResolver(string workspaceRoot, string? protectedDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        _realRoot = RealPathOrAsWritten(Root);
        if (protectedDirectory == null)
        {
            return;
        }

        _protectedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Root, protectedDirectory)));
        _realProtectedDirectory = RealPathOrAsWritten(_protectedDirectory);
        if (IsSameOrInside(Root, _protectedDirectory) || IsSameOrInside(_realRoot, _realProtectedDirectory))
        {
            throw new ArgumentException($"数据目录不能是工作区本身或它的上级：{protectedDirectory}", nameof(protectedDirectory));
        }
    }

    /// <summary>Absolute path of the workspace root, without trailing separator.</summary>
    public string Root { get; }

    /// <summary>
    /// Resolves <paramref name="relativeOrAbsolutePath"/> to an absolute path inside the workspace.
    /// Does not change anything on disk (the target does not have to exist); existing links on the way are followed to check
    /// where the path really leads.
    /// </summary>
    /// <param name="relativeOrAbsolutePath">Path as written by the model.</param>
    /// <param name="fullPath">The absolute path when resolving succeeded (as written, links not replaced); otherwise an empty string.</param>
    /// <param name="error">The reason when resolving failed; otherwise an empty string.</param>
    /// <returns><c>true</c> when the path is allowed.</returns>
    public bool TryResolve(string relativeOrAbsolutePath, out string fullPath, out string error)
    {
        fullPath = "";

        var rejection = FindSyntaxProblem(relativeOrAbsolutePath);
        if (rejection != null)
        {
            error = rejection;
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(Root, relativeOrAbsolutePath));
        if (!IsSameOrInside(candidate, Root))
        {
            error = $"路径 '{relativeOrAbsolutePath}' 在工作区之外";
            return false;
        }

        string realPath;
        try
        {
            realPath = ToRealPath(candidate);
        }
        catch (IOException exception)
        {
            error = $"路径 '{relativeOrAbsolutePath}' 里的链接无法解析：{exception.Message}";
            return false;
        }

        if (!IsSameOrInside(realPath, _realRoot))
        {
            error = $"路径 '{relativeOrAbsolutePath}' 经过指向工作区之外的链接";
            return false;
        }

        if (IsProtected(candidate, realPath))
        {
            error = ProtectedDirectoryError(relativeOrAbsolutePath);
            return false;
        }

        fullPath = candidate;
        error = "";
        return true;
    }

    /// <summary>
    /// Whether <paramref name="fullPath"/> is the protected directory or inside it, by its text or by its real location (a path
    /// whose links cannot be resolved counts as protected).
    /// </summary>
    public bool IsInsideProtectedDirectory(string fullPath)
    {
        if (_protectedDirectory == null)
        {
            return false;
        }

        try
        {
            return IsProtected(fullPath, ToRealPath(fullPath));
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>
    /// The real location of <paramref name="fullPath"/> as the operating system resolves it (symbolic links, junctions and a
    /// <c>..</c> after them, and on Windows 8.3 short names): the deepest existing part is resolved by the system
    /// (GetFinalPathNameByHandle on Windows, realpath elsewhere), the missing components below it are appended as written.
    /// Throws <see cref="IOException"/> when the path cannot be resolved (a loop of links, no access) or a missing component is a
    /// link to a place that does not exist.
    /// </summary>
    public string ToRealPath(string fullPath)
    {
        try
        {
            return ToRealPathCore(Path.GetFullPath(fullPath));
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException(exception.Message, exception);
        }
    }

    /// <summary>Converts an absolute path inside the workspace to a relative path with <c>/</c> separators.</summary>
    public string ToRelative(string fullPath)
    {
        var relative = Path.GetRelativePath(Root, fullPath);
        // Only Windows separates with \; on Linux and macOS a \ is part of a file name.
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>Whether <paramref name="name"/> is a Windows device name such as <c>CON</c>, <c>NUL</c> or <c>COM1.txt</c>.</summary>
    public static bool IsReservedDeviceName(string name)
    {
        var baseName = name.Split('.')[0].TrimEnd();
        return ReservedDeviceNames.Contains(baseName);
    }

    private static string? FindSyntaxProblem(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "路径不能为空";
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            return $"不允许网络路径或设备路径 '{path}'";
        }

        if (path.IndexOfAny(ForbiddenCharacters) >= 0)
        {
            return $"路径 '{path}' 含有非法字符";
        }

        // A colon is only valid as the drive separator ("C:\...") at index 1; anywhere else it means an NTFS stream.
        var colonIndex = path.IndexOf(':');
        var hasDriveLetter = colonIndex == 1 && char.IsAsciiLetter(path[0]);
        if (colonIndex >= 0 && !hasDriveLetter)
        {
            return $"路径 '{path}' 含有备用数据流标记 ':'";
        }

        if (hasDriveLetter && path.IndexOf(':', 2) >= 0)
        {
            return $"路径 '{path}' 含有备用数据流标记 ':'";
        }

        foreach (var segment in path.Split('/', '\\'))
        {
            if (IsReservedDeviceName(segment))
            {
                return $"不允许使用设备名 '{segment}'";
            }
        }

        return null;
    }

    private bool IsProtected(string fullPath, string realPath) =>
        _protectedDirectory != null
        && (IsSameOrInside(Path.TrimEndingDirectorySeparator(fullPath), _protectedDirectory)
            || IsSameOrInside(realPath, _realProtectedDirectory!));

    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="directory"/> or inside it (both absolute; without trailing separator,
    /// except a root directory such as <c>D:\</c> or <c>/</c>).
    /// </summary>
    private bool IsSameOrInside(string path, string directory)
    {
        if (string.Equals(path, directory, _pathComparison))
        {
            return true;
        }

        var directoryWithSeparator = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        return path.StartsWith(directoryWithSeparator, _pathComparison);
    }

    /// <summary>
    /// The real path, or the path as written when it cannot be resolved (for example a data directory that is a link to a
    /// missing place): the literal comparisons still hold, and the constructor does not fail.
    /// </summary>
    private string RealPathOrAsWritten(string fullPath)
    {
        try
        {
            return ToRealPath(fullPath);
        }
        catch (IOException)
        {
            return fullPath;
        }
    }

    private static string ProtectedDirectoryError(string path) =>
        $"路径 '{path}' 在智能体的数据目录里（会话、记忆、审计记录、备份），工具不能访问";

    private static string ToRealPathCore(string fullPath)
    {
        // The deepest part that exists is resolved by the operating system (links, junctions, "..", short names); the missing
        // components below it cannot be links and are appended as written.
        var existingPart = Path.TrimEndingDirectorySeparator(fullPath);
        var missingComponents = new Stack<string>();
        while (!File.Exists(existingPart) && !Directory.Exists(existingPart))
        {
            if (IsLink(existingPart))
            {
                // A link to a place that does not exist: writing to it would create its target, wherever that is.
                throw new IOException($"链接指向不存在的位置：{existingPart}");
            }

            var parent = Path.GetDirectoryName(existingPart);
            if (parent == null)
            {
                // Not even the root exists (a missing drive): nothing can be a link.
                return Path.TrimEndingDirectorySeparator(fullPath);
            }

            missingComponents.Push(Path.GetFileName(existingPart));
            existingPart = parent;
        }

        var realPath = OperatingSystem.IsWindows() ? WindowsFinalPath(existingPart) : UnixRealPath(existingPart);
        foreach (var component in missingComponents)
        {
            realPath = Path.Combine(realPath, component);
        }

        return Path.TrimEndingDirectorySeparator(realPath);
    }

    private static bool IsLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget != null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The final path of an existing file or directory on Windows (GetFinalPathNameByHandle), without the <c>\\?\</c> prefix.</summary>
    private static string WindowsFinalPath(string existingPath)
    {
        const uint shareReadWriteDelete = 0x7;
        const uint openExisting = 3;
        // Needed to open a directory; also opens files.
        const uint backupSemantics = 0x02000000;
        // The \\?\ form lifts the 260 character limit that applies without long path support switched on.
        string extendedPath;
        if (existingPath.StartsWith(@"\\?\", StringComparison.Ordinal) || existingPath.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            extendedPath = existingPath;
        }
        else if (existingPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            extendedPath = @"\\?\UNC\" + existingPath[2..];
        }
        else
        {
            extendedPath = @"\\?\" + existingPath;
        }
        using var handle = CreateFileW(extendedPath, 0, shareReadWriteDelete, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new IOException($"无法打开 {existingPath}（错误 {Marshal.GetLastWin32Error()}）");
        }

        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity)
        {
            buffer = new StringBuilder((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }

        if (length == 0 || length >= buffer.Capacity)
        {
            throw new IOException($"无法取得 {existingPath} 的真实路径（错误 {Marshal.GetLastWin32Error()}）");
        }

        var finalPath = buffer.ToString();
        if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + finalPath[@"\\?\UNC\".Length..];
        }

        return finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? finalPath[@"\\?\".Length..] : finalPath;
    }

    /// <summary>The real path of an existing file or directory on Linux and macOS (realpath).</summary>
    private static string UnixRealPath(string existingPath)
    {
        var resolved = realpath(existingPath, IntPtr.Zero);
        if (resolved == IntPtr.Zero)
        {
            throw new IOException($"无法取得 {existingPath} 的真实路径（错误 {Marshal.GetLastWin32Error()}）");
        }

        try
        {
            return Marshal.PtrToStringUTF8(resolved) ?? existingPath;
        }
        finally
        {
            free(resolved);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        Microsoft.Win32.SafeHandles.SafeFileHandle file, StringBuilder filePath, uint filePathLength, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath(string path, IntPtr resolvedPath);

    [DllImport("libc")]
    private static extern void free(IntPtr pointer);
}
