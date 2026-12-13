using System.Globalization;
using System.Text;
using NvForge.Core.Models;

namespace NvForge.Core.Services;

/// <summary>
/// Produces a clean, English-only Markdown diagnostic summary suitable for GitHub Issues.
/// </summary>
public static class DiagnosticReportFormatter
{
    public static string ToMarkdown(SystemDiagnosticReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        sb.AppendLine("## NvForge System Diagnostic Report");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **App Version:** `NvForge v{report.AppVersion}` (Read-Only Mode)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Generated (UTC):** `{report.CollectedAtUtc:yyyy-MM-dd HH:mm:ss}Z`");
        sb.AppendLine();

        sb.AppendLine("### Primary NVIDIA GPU");
        sb.AppendLine("| Property | Value |");
        sb.AppendLine("| --- | --- |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Model | {EscapePipe(report.PrimaryGpu.Name)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Architecture | {report.PrimaryGpu.Architecture.ToDisplayName()} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Driver Version | {report.PrimaryGpu.FormattedDriverVersion} (`{report.PrimaryGpu.RawDriverVersion}`) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Driver Date | {report.PrimaryGpu.DriverDate} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| VRAM | {report.PrimaryGpu.VramFormatted} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| PCI Vendor/Device ID | `{report.PrimaryGpu.PciIdDisplay}` |");
        sb.AppendLine();

        sb.AppendLine("### Windows & Feature Readiness");
        sb.AppendLine("| Check | Status / Details |");
        sb.AppendLine("| --- | --- |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Operating System | {EscapePipe(report.Windows.FullDisplayString)} ({report.Windows.OsArchitecture}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| HAGS (Hardware GPU Scheduling) | {report.Features.HagsStatus} {(report.Features.HagsRawRegistryValue.HasValue ? $"(HwSchMode={report.Features.HagsRawRegistryValue.Value})" : string.Empty)} |");
        string rebarDetail = string.IsNullOrWhiteSpace(report.Features.ResizableBarDetails)
            ? report.Features.ResizableBarStatus.ToString()
            : $"{report.Features.ResizableBarStatus} ({report.Features.ResizableBarDetails})";
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Resizable BAR | {EscapePipe(rebarDetail)} |");
        sb.AppendLine();

        sb.AppendLine("### Smart Driver Branch Advisor");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Recommended Branch:** `{report.DriverRecommendation.RecommendedBranch}` ({report.DriverRecommendation.BranchFlavor})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Tier:** `{report.DriverRecommendation.Tier}`");

        if (report.OtherAdapters.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Other Detected Display Adapters");
            foreach (SecondaryAdapterInfo adapter in report.OtherAdapters)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {adapter.Name} (`{adapter.VendorIdHex}:{adapter.DeviceIdHex}`, {adapter.VramFormatted})");
            }
        }

        sb.AppendLine();
        sb.AppendLine("_Collected by NvForge in Read-Only Mode (Zero System Changes)._");
        return sb.ToString();
    }

    private static string EscapePipe(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : text.Replace("|", "\\|", StringComparison.Ordinal);
}
