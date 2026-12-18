using NvForge.Core.Models;

namespace NvForge.Core.DriverCatalog;

public enum NvidiaDriverChannel
{
    GameReady = 0,
    Studio = 1
}

public enum DriverComparisonStatus
{
    Unknown = 0,
    UpToDate = 1,
    UpdateAvailable = 2
}

public sealed record NvidiaCatalogEntry(int Id, string Name, int? ParentId = null)
{
    public override string ToString() => Name;
}

public sealed record NvidiaCatalogMatchResult(
    bool IsMatched,
    NvidiaCatalogEntry? Series,
    NvidiaCatalogEntry? Product,
    NvidiaCatalogEntry? OperatingSystem,
    bool IsNotebook,
    string? FailureReason = null);

public sealed record DriverLookupRequest
{
    public GpuInfo? Gpu { get; init; }
    public WindowsSystemInfo? Windows { get; init; }
    public NvidiaDriverChannel Channel { get; init; } = NvidiaDriverChannel.GameReady;
    public int? ManualSeriesId { get; init; }
    public int? ManualProductId { get; init; }
    public int? ManualOsId { get; init; }
    public string? ManualSeriesName { get; init; }
    public string? ManualProductName { get; init; }
}

public sealed record DriverLookupResult
{
    public bool Succeeded { get; init; }
    public bool RequiresManualSelection { get; init; }
    public bool NoDriverFoundForChannel { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string LatestVersion { get; init; } = string.Empty;
    public string InstalledVersion { get; init; } = "Unknown";
    public string ReleaseDate { get; init; } = string.Empty;
    public string FileSizeDisplay { get; init; } = string.Empty;
    public NvidiaDriverChannel Channel { get; init; }
    public bool IsWhql { get; init; }
    public bool IsDch { get; init; }
    public string DriverName { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public string DownloadHost { get; init; } = string.Empty;
    public string SuggestedFileName { get; init; } = string.Empty;
    public string? ReleaseNotesUrl { get; init; }
    public int? MatchedSeriesId { get; init; }
    public string? MatchedSeriesName { get; init; }
    public int? MatchedProductId { get; init; }
    public string? MatchedProductName { get; init; }
    public int? MatchedOsId { get; init; }
    public string? MatchedOsName { get; init; }
    public DriverComparisonStatus ComparisonStatus { get; init; }
    public bool IsUpdateAvailable => ComparisonStatus == DriverComparisonStatus.UpdateAvailable;
    public bool IsUpToDate => ComparisonStatus == DriverComparisonStatus.UpToDate;
    public string ComparisonSummary { get; init; } = string.Empty;
    public DateTime CheckedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed record DriverDownloadProgress(
    long BytesDownloaded,
    long? TotalBytes,
    double Percentage,
    double SpeedMegabytesPerSecond,
    TimeSpan Elapsed,
    TimeSpan? EstimatedRemaining);

public sealed record DriverDownloadResult
{
    public bool Succeeded { get; init; }
    public bool WasDryRun { get; init; }
    public bool WasCancelled { get; init; }
    public bool AlreadyExisted { get; init; }
    public bool BlockedBySecurity { get; init; }
    public string TargetFilePath { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public long BytesWritten { get; init; }
    public string? ErrorMessage { get; init; }
}
