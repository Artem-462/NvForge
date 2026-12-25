using System.Globalization;
using NvForge.Core.Models;

namespace NvForge.Core.Services;

/// <summary>
/// Evaluates the detected NVIDIA GPU architecture, Windows version, and installed driver version
/// to recommend an appropriate driver branch and determine whether the current driver is optimal.
/// </summary>
public static class DriverBranchAdvisor
{
    public static DriverBranchRecommendation Advise(GpuInfo? gpu, WindowsSystemInfo windows)
    {
        ArgumentNullException.ThrowIfNull(windows);

        if (gpu is null || !gpu.IsDetected || !gpu.IsNvidia)
        {
            return new DriverBranchRecommendation
            {
                Tier = DriverBranchTier.NoNvidiaGpu,
                RecommendedBranch = "N/A",
                BranchFlavor = "N/A",
                TitleKey = "Advisor_NoGpu_Title",
                SummaryKey = "Advisor_NoGpu_Summary",
                ReasonKey = "Advisor_NoGpu_Reason",
                IsLegacyOrAttentionRequired = true,
                IsCurrentDriverOptimal = false,
                InstalledDriverVersion = "N/A"
            };
        }

        string installedVersion = ResolveInstalledDriverVersion(gpu);

        switch (gpu.Architecture)
        {
            case GpuArchitecture.Kepler:
                return new DriverBranchRecommendation
                {
                    Tier = DriverBranchTier.EndOfLife,
                    RecommendedBranch = "470.xx",
                    BranchFlavor = "Legacy Archive (EOL)",
                    TitleKey = "Advisor_Eol_Title",
                    SummaryKey = "Advisor_Eol_Summary",
                    ReasonKey = "Advisor_Eol_Reason",
                    IsLegacyOrAttentionRequired = true,
                    IsCurrentDriverOptimal = IsDriverOptimalForBranch(installedVersion, "470.xx"),
                    InstalledDriverVersion = installedVersion
                };

            case GpuArchitecture.Maxwell:
            case GpuArchitecture.Pascal:
            case GpuArchitecture.Volta:
                return new DriverBranchRecommendation
                {
                    Tier = DriverBranchTier.LegacySecurity,
                    RecommendedBranch = "582.xx",
                    BranchFlavor = "Legacy Security Branch",
                    TitleKey = "Advisor_LegacyArch_Title",
                    SummaryKey = "Advisor_LegacyArch_Summary",
                    ReasonKey = "Advisor_LegacyArch_Reason",
                    IsLegacyOrAttentionRequired = true,
                    IsCurrentDriverOptimal = IsDriverOptimalForBranch(installedVersion, "582.xx"),
                    InstalledDriverVersion = installedVersion
                };

            case GpuArchitecture.Turing:
            case GpuArchitecture.Ampere:
            case GpuArchitecture.AdaLovelace:
            case GpuArchitecture.Blackwell:
            case GpuArchitecture.Hopper:
            case GpuArchitecture.Unknown:
            default:
                if (!windows.IsWindows11)
                {
                    return new DriverBranchRecommendation
                    {
                        Tier = DriverBranchTier.LegacySecurity,
                        RecommendedBranch = "582.xx",
                        BranchFlavor = "Legacy Security Branch (Windows 10)",
                        TitleKey = "Advisor_LegacyWin10_Title",
                        SummaryKey = "Advisor_LegacyWin10_Summary",
                        ReasonKey = "Advisor_LegacyWin10_Reason",
                        IsLegacyOrAttentionRequired = true,
                        IsCurrentDriverOptimal = IsDriverOptimalForBranch(installedVersion, "582.xx"),
                        InstalledDriverVersion = installedVersion
                    };
                }

                return new DriverBranchRecommendation
                {
                    Tier = DriverBranchTier.CurrentGameReady,
                    RecommendedBranch = "590+",
                    BranchFlavor = "Game Ready / Studio",
                    TitleKey = "Advisor_Current_Title",
                    SummaryKey = "Advisor_Current_Summary",
                    ReasonKey = "Advisor_Current_Reason",
                    IsLegacyOrAttentionRequired = false,
                    IsCurrentDriverOptimal = IsDriverOptimalForBranch(installedVersion, "590+"),
                    InstalledDriverVersion = installedVersion
                };
        }
    }

    public static bool IsDriverOptimalForBranch(string? installedVersion, string recommendedBranch)
    {
        if (!TryParseDriverMajorVersion(installedVersion, out int majorVersion))
        {
            return false;
        }

        return recommendedBranch switch
        {
            "582.xx" => majorVersion == 582,
            "590+" => majorVersion >= 590,
            "470.xx" => majorVersion >= 470 && majorVersion <= 475,
            _ => false
        };
    }

    private static string ResolveInstalledDriverVersion(GpuInfo gpu)
    {
        if (!string.IsNullOrWhiteSpace(gpu.FormattedDriverVersion) &&
            !string.Equals(gpu.FormattedDriverVersion, "Unknown", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(gpu.FormattedDriverVersion, "N/A", StringComparison.OrdinalIgnoreCase))
        {
            return gpu.FormattedDriverVersion.Trim();
        }

        if (!string.IsNullOrWhiteSpace(gpu.RawDriverVersion) &&
            !string.Equals(gpu.RawDriverVersion, "Unknown", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(gpu.RawDriverVersion, "N/A", StringComparison.OrdinalIgnoreCase))
        {
            return NvidiaDriverVersionFormatter.FormatDriverVersion(gpu.RawDriverVersion);
        }

        return "Unknown";
    }

    private static bool TryParseDriverMajorVersion(string? versionText, out int majorVersion)
    {
        majorVersion = 0;
        if (string.IsNullOrWhiteSpace(versionText))
        {
            return false;
        }

        string trimmed = versionText.Trim();
        int dotIndex = trimmed.IndexOf('.');
        string majorPart = dotIndex > 0 ? trimmed[..dotIndex] : trimmed;

        return int.TryParse(majorPart, NumberStyles.None, CultureInfo.InvariantCulture, out majorVersion) &&
               majorVersion >= 100;
    }
}
