namespace NvForge.Core.Abstractions;

/// <summary>
/// Read-only file count and total size statistics for a directory.
/// </summary>
public sealed record DirectoryScanStats(
    bool Exists,
    int FileCount,
    long TotalBytes);

/// <summary>
/// Summary of a safe directory cleanup pass, including locked-file skips.
/// </summary>
public sealed record DirectoryCleanupResult(
    int DeletedFiles,
    int SkippedFiles,
    int FailedFiles,
    long FreedBytes,
    IReadOnlyList<string> SkippedPaths,
    IReadOnlyList<string> ErrorMessages);

/// <summary>
/// Abstracts filesystem reads, writes, scans, and graceful locked-file-aware deletions.
/// </summary>
public interface IFileSystemOperator
{
    bool DirectoryExists(string path);
    bool FileExists(string path);
    bool IsReparsePoint(string path);
    long? TryGetFileLength(string path);
    DirectoryScanStats ScanDirectory(string path);
    IReadOnlyList<string> EnumerateFiles(string path, string searchPattern = "*", bool recursive = false);
    IReadOnlyList<string> EnumerateDirectories(string path);
    void CreateDirectory(string path);
    string ReadAllText(string path);
    void WriteAllText(string path, string contents);
    void CopyFile(string sourcePath, string destinationPath, bool overwrite = true);
    bool TryDeleteFile(string path, out string? errorReason, out bool isLocked);

    DirectoryCleanupResult CleanDirectoryContents(
        string path,
        bool removeRootDirectory,
        CancellationToken cancellationToken = default);
}
