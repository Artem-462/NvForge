using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Safe filesystem operator that avoids symlink/reparse traversal and gracefully skips locked files.
/// </summary>
public sealed class WindowsFileSystemOperator : IFileSystemOperator
{
    public bool DirectoryExists(string path) =>
        !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);

    public bool FileExists(string path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public DirectoryScanStats ScanDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return new DirectoryScanStats(false, 0, 0);
        }

        if (IsReparsePoint(path))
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
                foreach (string filePath in Directory.EnumerateFiles(currentDir))
                {
                    try
                    {
                        var info = new FileInfo(filePath);
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        fileCount++;
                        totalBytes += info.Length;
                    }
                    catch
                    {
                        // Ignore inaccessible file metadata during read-only scan.
                    }
                }

                foreach (string subDir in Directory.EnumerateDirectories(currentDir))
                {
                    if (!IsReparsePoint(subDir))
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

        SearchOption option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        return Directory.EnumerateFiles(path, searchPattern, option).ToArray();
    }

    public IReadOnlyList<string> EnumerateDirectories(string path)
    {
        if (!DirectoryExists(path))
        {
            return Array.Empty<string>();
        }

        return Directory.EnumerateDirectories(path).ToArray();
    }

    public void CreateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Directory.CreateDirectory(path);
    }

    public string ReadAllText(string path) => File.ReadAllText(path);

    public void WriteAllText(string path, string contents)
    {
        string? parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllText(path, contents);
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

            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                isLocked = true;
                errorReason = "Skipped reparse point.";
                return false;
            }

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

        if (IsReparsePoint(path))
        {
            return new DirectoryCleanupResult(
                0,
                1,
                0,
                0,
                [path],
                ["Root directory is a reparse point and was skipped."]);
        }

        int deletedFiles = 0;
        int skippedFiles = 0;
        int failedFiles = 0;
        long freedBytes = 0;
        var skippedPaths = new List<string>();
        var errorMessages = new List<string>();

        CleanRecursive(path, isRoot: true, removeRootDirectory, cancellationToken,
            ref deletedFiles, ref skippedFiles, ref failedFiles, ref freedBytes, skippedPaths, errorMessages);

        return new DirectoryCleanupResult(
            deletedFiles,
            skippedFiles,
            failedFiles,
            freedBytes,
            skippedPaths,
            errorMessages);
    }

    private void CleanRecursive(
        string dirPath,
        bool isRoot,
        bool removeRootDirectory,
        CancellationToken cancellationToken,
        ref int deletedFiles,
        ref int skippedFiles,
        ref int failedFiles,
        ref long freedBytes,
        List<string> skippedPaths,
        List<string> errorMessages)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(dirPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsReparsePoint(subDir))
                {
                    skippedFiles++;
                    skippedPaths.Add(subDir);
                    continue;
                }

                CleanRecursive(
                    subDir,
                    isRoot: false,
                    removeRootDirectory: true,
                    cancellationToken,
                    ref deletedFiles,
                    ref skippedFiles,
                    ref failedFiles,
                    ref freedBytes,
                    skippedPaths,
                    errorMessages);
            }

            foreach (string filePath in Directory.EnumerateFiles(dirPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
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

            if (!isRoot || removeRootDirectory)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dirPath).Any())
                    {
                        Directory.Delete(dirPath, recursive: false);
                    }
                }
                catch
                {
                    // Directory still contains locked files or is in use; keep cleanly.
                }
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            skippedFiles++;
            skippedPaths.Add(dirPath);
            errorMessages.Add($"{dirPath}: {ex.Message}");
        }
        catch (IOException ex)
        {
            skippedFiles++;
            skippedPaths.Add(dirPath);
            errorMessages.Add($"{dirPath}: {ex.Message}");
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }
}
