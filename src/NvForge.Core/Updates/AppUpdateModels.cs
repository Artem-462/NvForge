namespace NvForge.Core.Updates;

/// <summary>
/// Result of a manual, user-initiated check against the official NvForge GitHub Releases endpoint.
/// </summary>
public sealed record AppUpdateCheckResult
{
    public bool Succeeded { get; init; }
    public bool IsUpdateAvailable { get; init; }
    public bool IsUpToDate { get; init; }
    public bool IsRateLimited { get; init; }
    public bool IsTimeout { get; init; }
    public bool BlockedBySecurity { get; init; }

    public string CurrentVersion { get; init; } = string.Empty;
    public string LatestVersion { get; init; } = string.Empty;
    public string ReleaseTag { get; init; } = string.Empty;
    public string ReleaseUrl { get; init; } = string.Empty;
    public DateTimeOffset? PublishedAtUtc { get; init; }
    public string ReleaseSummary { get; init; } = string.Empty;

    public string? ErrorLocalizationKey { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
}

/// <summary>
/// Checks for newer NvForge releases strictly on explicit user request.
/// </summary>
public interface IAppUpdateService
{
    Task<AppUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default);
}
