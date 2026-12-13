namespace NvForge.Core.Models;

public enum CacheTargetKind
{
    DxCache = 0,
    GlCache = 1,
    NvCache = 2,
    D3dsCache = 3,
    NvidiaInstallerCache = 4
}

public sealed class CacheTargetInfo
{
    public CacheTargetKind Kind { get; init; }
    public string NameKey { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public bool RequiresAdmin { get; init; }
    public bool Exists { get; init; }
    public int FileCount { get; init; }
    public long TotalBytes { get; init; }
    public string SizeFormatted { get; init; } = "0 B";
    public bool IsSelected { get; set; }
}

public sealed record CacheTargetCleanupOutcome(
    CacheTargetKind Kind,
    string Path,
    bool WasDryRun,
    bool SkippedAdminRequired,
    bool RejectedUnsafe,
    int DeletedFiles,
    int SkippedFiles,
    int FailedFiles,
    long FreedBytes);

public sealed record CacheCleanupSummary(
    bool WasDryRun,
    int TotalDeletedFiles,
    int TotalSkippedFiles,
    int TotalFailedFiles,
    long TotalFreedBytes,
    string TotalFreedFormatted,
    int AdminSkippedTargets,
    int RejectedTargets,
    IReadOnlyList<CacheTargetCleanupOutcome> Outcomes);
