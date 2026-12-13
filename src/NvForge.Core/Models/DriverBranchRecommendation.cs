namespace NvForge.Core.Models;

/// <summary>
/// Categorized NVIDIA driver branch recommendation tier.
/// </summary>
public enum DriverBranchTier
{
    CurrentGameReady = 0,
    LegacySecurity = 1,
    EndOfLife = 2,
    NoNvidiaGpu = 3
}

/// <summary>
/// Result of the Smart Driver Branch Advisor evaluation.
/// </summary>
public sealed record DriverBranchRecommendation
{
    public DriverBranchTier Tier { get; init; }
    public string RecommendedBranch { get; init; } = "N/A";
    public string BranchFlavor { get; init; } = "N/A";
    public string TitleKey { get; init; } = string.Empty;
    public string SummaryKey { get; init; } = string.Empty;
    public string ReasonKey { get; init; } = string.Empty;
    public bool IsLegacyOrAttentionRequired { get; init; }
    public bool IsCurrentDriverOptimal { get; init; }
    public string InstalledDriverVersion { get; init; } = "Unknown";
}
