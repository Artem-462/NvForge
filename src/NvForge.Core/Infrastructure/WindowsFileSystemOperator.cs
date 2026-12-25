using System.Runtime.InteropServices;
using System.Text;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Safe filesystem operator that fails closed on reparse points/junctions and skips locked files.
/// </summary>
public sealed class WindowsFileSystemOperator : IFileSystemOperator
{
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileNameNormalized = 0x0;
    private static readonly nint InvalidHandleValue = new(-1);

    private static readonly EnumerationOptions SafeEnumOptions = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        RecurseSubdirectories = false
    };

    public bool DirectoryExists(string path) =>
        !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);

    public bool FileExists(string path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public bool IsReparsePoint(string path) => IsPathReparsePoint(path);

    public long? TryGetFileLength(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch
        {
            return null;
        }
    }

    public DirectoryScanStats ScanDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return new DirectoryScanStats(false, 0, 0);
        }

        if (HasReparsePointInPathOrAncestors(path))
        {
            return new DirectoryScanStats(true, 0, 0);
        }

        int fileCount = 0;
        long totalBytes = 0;

        var pending = new Stack<string>();
        pending.Push(path);

        while (pending.Count > 0)
        {
            string currentDir = pending.Pop();

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(currentDir, "*", SafeEnumOptions))
                {
                    try
                    {
                        if (IsPathReparsePoint(filePath))
                        {
                            continue;
                        }

                        var info = new FileInfo(filePath);
                        fileCount++;
                        totalBytes += info.Length;
                    }
                    catch
                    {
                        // Ignore inaccessible file metadata during read-only scan.
                    }
                }

                foreach (string subDir in Directory.EnumerateDirectories(currentDir, "*", SafeEnumOptions))
                {
                    if (!IsPathReparsePoint(subDir))
                    {
                        pending.Push(subDir);
                    }
                }
            }
            catch
            {
                // Ignore protected subdirectories during read-only scan.
            }
        }

        return new DirectoryScanStats(true, fileCount, totalBytes);
    }

    public IReadOnlyList<string> EnumerateFiles(string path, string searchPattern = "*", bool recursive = false)
    {
        if (!DirectoryExists(path))
        {
            return Array.Empty<string>();
        }

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = recursive
        };
        return Directory.EnumerateFiles(path, searchPattern, options).ToArray();
    }

    public IReadOnlyList<string> EnumerateDirectories(string path)
    {
        if (!DirectoryExists(path))
        {
            return Array.Empty<string>();
        }

        return Directory.EnumerateDirectories(path, "*", SafeEnumOptions).ToArray();
    }

    public void CreateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Directory.CreateDirectory(path);
    }

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public string ReadAllText(string path) => File.ReadAllText(path, Encoding.UTF8);

    public void WriteAllText(string path, string contents) => WriteTextAtomically(path, contents);

    public static void WriteTextAtomically(string path, string contents)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string? parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                writer.Write(contents);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure on write error.
            }

            throw;
        }
    }

    public void CopyFile(string sourcePath, string destinationPath, bool overwrite = true)
    {
        string? parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.Copy(sourcePath, destinationPath, overwrite);
    }

    public bool TryDeleteFile(string path, out string? errorReason, out bool isLocked)
    {
        errorReason = null;
        isLocked = false;

        try
        {
            if (!File.Exists(path))
            {
                return true;
            }

            if (HasReparsePointInPathOrAncestors(path))
            {
                isLocked = true;
                errorReason = "Skipped reparse point or path with reparse-point ancestor.";
                return false;
            }

            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }

            File.Delete(path);
            return true;
        }
        catch (IOException ex)
        {
            isLocked = true;
            errorReason = ex.Message;
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            isLocked = true;
            errorReason = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            isLocked = false;
            errorReason = ex.Message;
            return false;
        }
    }

    public DirectoryCleanupResult CleanDirectoryContents(
        string path,
        bool removeRootDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return new DirectoryCleanupResult(0, 0, 0, 0, Array.Empty<string>(), Array.Empty<string>());
        }

        if (HasReparsePointInPathOrAncestors(path))
        {
            return new DirectoryCleanupResult(
                0,
                1,
                0,
                0,
                [path],
                ["Target directory or one of its ancestors is a reparse point (or could not be verified) and was skipped."]);
        }

        string fullRoot;
        try
        {
            fullRoot = NormalizeDirectoryPath(Path.GetFullPath(path));
        }
        catch (Exception ex)
        {
            return new DirectoryCleanupResult(0, 1, 0, 0, [path], [$"Unable to normalize directory path: {ex.Message}"]);
        }

        if (!TryGetCanonicalFinalPath(fullRoot, out string canonicalRoot) ||
            !TryGetLongPath(fullRoot, out string expectedLongRoot) ||
            !string.Equals(NormalizeDirectoryPath(canonicalRoot), NormalizeDirectoryPath(expectedLongRoot), StringComparison.OrdinalIgnoreCase))
        {
            return new DirectoryCleanupResult(
                0,
                1,
                0,
                0,
                [path],
                ["Canonical path verification failed for target directory; skipped."]);
        }

        string normalizedCanonicalRoot = NormalizeDirectoryPath(canonicalRoot);
        string canonicalRootPrefix = normalizedCanonicalRoot + Path.DirectorySeparatorChar;

        int deletedFiles = 0;
        int skippedFiles = 0;
        int failedFiles = 0;
        long freedBytes = 0;
        var skippedPaths = new List<string>();
        var errorMessages = new List<string>();

        var workStack = new Stack<string>();
        var postOrderDirs = new Stack<(string DirPath, bool IsRoot)>();
        workStack.Push(fullRoot);

        while (workStack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string currentDir = workStack.Pop();
            bool isRoot = string.Equals(NormalizeDirectoryPath(currentDir), fullRoot, StringComparison.OrdinalIgnoreCase);

            if (IsPathReparsePoint(currentDir) ||
                !IsCanonicalPathWithinRoot(currentDir, normalizedCanonicalRoot, canonicalRootPrefix))
            {
                skippedFiles++;
                skippedPaths.Add(currentDir);
                continue;
            }

            postOrderDirs.Push((currentDir, isRoot));

            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(currentDir, "*", SafeEnumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsPathReparsePoint(subDir) ||
                        !IsCanonicalPathWithinRoot(subDir, normalizedCanonicalRoot, canonicalRootPrefix))
                    {
                        skippedFiles++;
                        skippedPaths.Add(subDir);
                        continue;
                    }

                    workStack.Push(subDir);
                }

                foreach (string filePath in Directory.EnumerateFiles(currentDir, "*", SafeEnumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsPathReparsePoint(filePath) ||
                        !IsCanonicalPathWithinRoot(filePath, normalizedCanonicalRoot, canonicalRootPrefix))
                    {
                        skippedFiles++;
                        skippedPaths.Add(filePath);
                        continue;
                    }

                    long fileLength = 0;
                    try
                    {
                        fileLength = new FileInfo(filePath).Length;
                    }
                    catch
                    {
                        // Keep 0 if size cannot be inspected before delete attempt.
                    }

                    if (TryDeleteFile(filePath, out string? errorReason, out bool isLocked))
                    {
                        deletedFiles++;
                        freedBytes += fileLength;
                    }
                    else if (isLocked)
                    {
                        skippedFiles++;
                        skippedPaths.Add(filePath);
                    }
                    else
                    {
                        failedFiles++;
                        if (!string.IsNullOrWhiteSpace(errorReason))
                        {
                            errorMessages.Add($"{filePath}: {errorReason}");
                        }
                    }
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                skippedFiles++;
                skippedPaths.Add(currentDir);
                errorMessages.Add($"{currentDir}: {ex.Message}");
            }
            catch (IOException ex)
            {
                skippedFiles++;
                skippedPaths.Add(currentDir);
                errorMessages.Add($"{currentDir}: {ex.Message}");
            }
        }

        while (postOrderDirs.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string dirPath, bool isRoot) = postOrderDirs.Pop();
            if (isRoot && !removeRootDirectory)
            {
                continue;
            }

            if (IsPathReparsePoint(dirPath) ||
                !IsCanonicalPathWithinRoot(dirPath, normalizedCanonicalRoot, canonicalRootPrefix))
            {
                continue;
            }

            try
            {
                if (!Directory.EnumerateFileSystemEntries(dirPath).Any())
                {
                    Directory.Delete(dirPath, recursive: false);
                }
            }
            catch
            {
                // Directory still contains locked files or is in use.
            }
        }

        return new DirectoryCleanupResult(
            deletedFiles,
            skippedFiles,
            failedFiles,
            freedBytes,
            skippedPaths,
            errorMessages);
    }

    /// <summary>
    /// Fail-closed reparse-point check: returns true if the path cannot be inspected.
    /// </summary>
    public static bool IsPathReparsePoint(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Checks the target path and every ancestor directory up to the volume root for reparse points.
    /// </summary>
    public static bool HasReparsePointInPathOrAncestors(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        string current;
        string? root;
        try
        {
            current = Path.GetFullPath(path);
            root = Path.GetPathRoot(current);
        }
        catch
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(root))
        {
            return true;
        }

        string normalizedRoot = NormalizeDirectoryPath(root);
        while (!string.IsNullOrWhiteSpace(current))
        {
            string normalizedCurrent = NormalizeDirectoryPath(current);
            if (string.Equals(normalizedCurrent, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (IsPathReparsePoint(current))
            {
                return true;
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) ||
                string.Equals(NormalizeDirectoryPath(parent), normalizedCurrent, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }

        return false;
    }

    private static bool IsCanonicalPathWithinRoot(
        string candidatePath,
        string normalizedCanonicalRoot,
        string canonicalRootPrefix)
    {
        if (!TryGetCanonicalFinalPath(candidatePath, out string finalPath))
        {
            return false;
        }

        string normalizedFinal = NormalizeDirectoryPath(finalPath);
        return string.Equals(normalizedFinal, normalizedCanonicalRoot, StringComparison.OrdinalIgnoreCase) ||
               normalizedFinal.StartsWith(canonicalRootPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetCanonicalFinalPath(string path, out string canonicalPath)
    {
        canonicalPath = string.Empty;
        nint handle = InvalidHandleValue;
        try
        {
            // FILE_FLAG_OPEN_REPARSE_POINT opens the target entry itself without following
            // a final-component junction/symlink, while GetFinalPathNameByHandleW still resolves
            // all ancestor links and volume mounts.
            handle = CreateFileW(
                path,
                FileReadAttributes,
                FileShareReadWriteDelete,
                nint.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                nint.Zero);

            if (handle == InvalidHandleValue || handle == nint.Zero)
            {
                return false;
            }

            if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION fileInfo) ||
                (fileInfo.FileAttributes & FileAttributeReparsePoint) != 0)
            {
                return false;
            }

            uint required = GetFinalPathNameByHandleW(handle, null, 0, FileNameNormalized);
            if (required == 0)
            {
                return false;
            }

            var sb = new StringBuilder((int)required + 1);
            uint written = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, FileNameNormalized);
            if (written == 0 || written >= sb.Capacity)
            {
                return false;
            }

            canonicalPath = StripExtendedLengthPrefix(sb.ToString());
            return !string.IsNullOrWhiteSpace(canonicalPath);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (handle != InvalidHandleValue && handle != nint.Zero)
            {
                _ = CloseHandle(handle);
            }
        }
    }

    private static bool TryGetLongPath(string path, out string longPath)
    {
        longPath = string.Empty;
        try
        {
            uint required = GetLongPathNameW(path, null, 0);
            if (required == 0)
            {
                return false;
            }

            var sb = new StringBuilder((int)required + 1);
            uint written = GetLongPathNameW(path, sb, (uint)sb.Capacity);
            if (written == 0 || written >= sb.Capacity)
            {
                return false;
            }

            longPath = sb.ToString();
            return !string.IsNullOrWhiteSpace(longPath);
        }
        catch
        {
            return false;
        }
    }

    private static string StripExtendedLengthPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[@"\\?\UNC\".Length..];
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path[@"\\?\".Length..];
        }

        return path;
    }

    private static string NormalizeDirectoryPath(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return trimmed + Path.DirectorySeparatorChar;
        }

        return trimmed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(
        nint hFile,
        StringBuilder? lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetLongPathNameW(
        string lpszShortPath,
        StringBuilder? lpszLongPath,
        uint cchBuffer);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        nint hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
