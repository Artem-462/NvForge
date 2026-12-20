namespace NvForge.Core.Tools;

public sealed record ToolDownloadProgress(
    long BytesDownloaded,
    long? TotalBytes,
    double Percentage,
    string Stage);

public sealed record ToolProvisioningResult
{
    public bool Succeeded { get; init; }
    public bool WasDryRun { get; init; }
    public bool WasCancelled { get; init; }
    public bool BlockedBySecurity { get; init; }

    public string ExecutablePath { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public string ComputedSha256 { get; init; } = string.Empty;
    public string ExpectedSha256 { get; init; } = string.Empty;

    public string? ErrorLocalizationKey { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
}

public interface ISevenZipProvisioningService
{
    string ToolsDirectory { get; }
    string TargetExecutablePath { get; }

    Task<ToolProvisioningResult> ProvisionAsync(
        bool isDryRun,
        IProgress<ToolDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IPresentMonProvisioningService
{
    string ToolsDirectory { get; }

    Task<ToolProvisioningResult> ProvisionAsync(
        bool isDryRun,
        IProgress<ToolDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
