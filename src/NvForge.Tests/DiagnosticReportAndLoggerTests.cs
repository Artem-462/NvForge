using NvForge.Core;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using Xunit;

namespace NvForge.Tests;

public sealed class DiagnosticReportAndLoggerTests
{
    [Fact]
    public void DiagnosticLogger_RecordsAndClearsEntries()
    {
        var logger = new DiagnosticLogger();
        int loggedEvents = 0;
        logger.EntryLogged += (_, _) => loggedEvents++;

        logger.LogInfo("GPU", "Detected RTX 4070");
        logger.LogWarning("HAGS", "HwSchMode missing");

        Assert.Equal(2, loggedEvents);
        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains("[INFO] [GPU] Detected RTX 4070", logger.ExportPlainText());

        logger.Clear();
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void DiagnosticReportFormatter_ProducesCleanMarkdownReport()
    {
        var report = new SystemDiagnosticReport
        {
            CollectedAtUtc = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc),
            AppVersion = "0.1.0",
            PrimaryGpu = new GpuInfo
            {
                IsDetected = true,
                IsNvidia = true,
                Name = "NVIDIA GeForce RTX 4070",
                Architecture = GpuArchitecture.AdaLovelace,
                RawDriverVersion = "32.0.15.6636",
                FormattedDriverVersion = "566.36",
                DriverDate = "2024-12-03",
                VramFormatted = "12 GB",
                PciIdDisplay = "10DE:2786"
            },
            Windows = new WindowsSystemInfo
            {
                FullDisplayString = "Windows 11 Pro 24H2 (Build 26100.2033)",
                OsArchitecture = "X64",
                IsWindows11 = true,
                BuildNumber = 26100
            },
            Features = new FeatureReadinessInfo
            {
                HagsStatus = HagsStatus.Enabled,
                HagsRawRegistryValue = 2,
                ResizableBarStatus = ResizableBarStatus.Enabled,
                ResizableBarDetails = "Max BAR allocation: 16 GB"
            },
            DriverRecommendation = new DriverBranchRecommendation
            {
                Tier = DriverBranchTier.CurrentGameReady,
                RecommendedBranch = "590+",
                BranchFlavor = "Game Ready / Studio"
            },
            OtherAdapters =
            [
                new SecondaryAdapterInfo("AMD Radeon(TM) Graphics", "1002", "164E", "512 MB")
            ]
        };

        string markdown = DiagnosticReportFormatter.ToMarkdown(report);

        Assert.Contains("## NvForge System Diagnostic Report", markdown);
        Assert.Contains("NVIDIA GeForce RTX 4070", markdown);
        Assert.Contains("Ada Lovelace", markdown);
        Assert.Contains("566.36 (`32.0.15.6636`)", markdown);
        Assert.Contains("`590+`", markdown);
        Assert.Contains("Read-Only Mode", markdown);
        Assert.Contains("AMD Radeon(TM) Graphics", markdown);
    }

    [Fact]
    public async Task HardwareDiagnosticService_CollectDiagnosticsAsync_CompletesSafelyInReadOnlyMode()
    {
        var logger = new DiagnosticLogger();
        var service = new HardwareDiagnosticService(logger, "0.1.0");

        SystemDiagnosticReport report = await service.CollectDiagnosticsAsync();

        Assert.NotNull(report);
        Assert.NotNull(report.PrimaryGpu);
        Assert.NotNull(report.Windows);
        Assert.True(report.Windows.BuildNumber > 0);
        Assert.NotNull(report.Features);
        Assert.NotNull(report.DriverRecommendation);
        Assert.NotEmpty(logger.Entries);
    }

    [Fact]
    public void AppVersionInfo_ResolvesCurrentVersionAndStripsCommitSuffix()
    {
        string expectedVersion = AppVersionInfo.GetVersion(typeof(AppVersionInfo).Assembly);
        Assert.False(string.IsNullOrWhiteSpace(expectedVersion));
        Assert.NotEqual(AppVersionInfo.FallbackVersion, expectedVersion);
        Assert.Equal(expectedVersion, AppVersionInfo.Current);
        Assert.Equal(AppVersionInfo.Current, new SystemDiagnosticReport().AppVersion);
        Assert.Equal("0.4.0", AppVersionInfo.NormalizeVersionString("0.4.0+abcdef1234"));
        Assert.Equal("0.4.0-rc.1", AppVersionInfo.NormalizeVersionString(" v0.4.0-rc.1+deadbeef "));
        Assert.Null(AppVersionInfo.NormalizeVersionString(null));
        Assert.Null(AppVersionInfo.NormalizeVersionString("   "));
        Assert.Null(AppVersionInfo.NormalizeVersionString("+abc"));
        Assert.Equal(AppVersionInfo.FallbackVersion, AppVersionInfo.GetVersion(null));
    }
}
