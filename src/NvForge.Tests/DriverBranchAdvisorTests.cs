using NvForge.Core.Models;
using NvForge.Core.Services;
using Xunit;

namespace NvForge.Tests;

public sealed class DriverBranchAdvisorTests
{
    private static WindowsSystemInfo Win11 => new()
    {
        ProductName = "Windows 11 Pro",
        DisplayVersion = "24H2",
        BuildNumber = 26100,
        IsWindows11 = true
    };

    private static WindowsSystemInfo Win10 => new()
    {
        ProductName = "Windows 10 Pro",
        DisplayVersion = "22H2",
        BuildNumber = 19045,
        IsWindows11 = false
    };

    [Theory]
    [InlineData(GpuArchitecture.Turing)]
    [InlineData(GpuArchitecture.Ampere)]
    [InlineData(GpuArchitecture.AdaLovelace)]
    [InlineData(GpuArchitecture.Blackwell)]
    public void Advise_ModernGpuOnWindows11_Recommends590Plus(GpuArchitecture arch)
    {
        var gpu = new GpuInfo { IsDetected = true, IsNvidia = true, Architecture = arch };
        DriverBranchRecommendation rec = DriverBranchAdvisor.Advise(gpu, Win11);

        Assert.Equal(DriverBranchTier.CurrentGameReady, rec.Tier);
        Assert.Equal("590+", rec.RecommendedBranch);
        Assert.False(rec.IsLegacyOrAttentionRequired);
    }

    [Theory]
    [InlineData(GpuArchitecture.Turing)]
    [InlineData(GpuArchitecture.Ampere)]
    [InlineData(GpuArchitecture.AdaLovelace)]
    public void Advise_ModernGpuOnWindows10_RecommendsLegacySecurity582(GpuArchitecture arch)
    {
        var gpu = new GpuInfo { IsDetected = true, IsNvidia = true, Architecture = arch };
        DriverBranchRecommendation rec = DriverBranchAdvisor.Advise(gpu, Win10);

        Assert.Equal(DriverBranchTier.LegacySecurity, rec.Tier);
        Assert.Equal("582.xx", rec.RecommendedBranch);
        Assert.True(rec.IsLegacyOrAttentionRequired);
        Assert.Equal("Advisor_LegacyWin10_Title", rec.TitleKey);
    }

    [Theory]
    [InlineData(GpuArchitecture.Maxwell)]
    [InlineData(GpuArchitecture.Pascal)]
    [InlineData(GpuArchitecture.Volta)]
    public void Advise_PreTuringGpuEvenOnWindows11_RecommendsLegacySecurity582(GpuArchitecture arch)
    {
        var gpu = new GpuInfo { IsDetected = true, IsNvidia = true, Architecture = arch };
        DriverBranchRecommendation rec = DriverBranchAdvisor.Advise(gpu, Win11);

        Assert.Equal(DriverBranchTier.LegacySecurity, rec.Tier);
        Assert.Equal("582.xx", rec.RecommendedBranch);
        Assert.True(rec.IsLegacyOrAttentionRequired);
        Assert.Equal("Advisor_LegacyArch_Title", rec.TitleKey);
    }

    [Fact]
    public void Advise_KeplerGpu_RecommendsEndOfLife470()
    {
        var gpu = new GpuInfo { IsDetected = true, IsNvidia = true, Architecture = GpuArchitecture.Kepler };
        DriverBranchRecommendation rec = DriverBranchAdvisor.Advise(gpu, Win10);

        Assert.Equal(DriverBranchTier.EndOfLife, rec.Tier);
        Assert.Equal("470.xx", rec.RecommendedBranch);
        Assert.True(rec.IsLegacyOrAttentionRequired);
    }

    [Fact]
    public void Advise_NoNvidiaGpu_ReturnsNoNvidiaTier()
    {
        DriverBranchRecommendation rec = DriverBranchAdvisor.Advise(GpuInfo.NotDetected(), Win11);

        Assert.Equal(DriverBranchTier.NoNvidiaGpu, rec.Tier);
        Assert.Equal("N/A", rec.RecommendedBranch);
        Assert.True(rec.IsLegacyOrAttentionRequired);
        Assert.False(rec.IsCurrentDriverOptimal);
    }

    [Theory]
    [InlineData(GpuArchitecture.Pascal, true, "582.66", true)]
    [InlineData(GpuArchitecture.Maxwell, false, "582.12", true)]
    [InlineData(GpuArchitecture.Pascal, true, "566.36", false)]
    [InlineData(GpuArchitecture.Pascal, true, "591.04", false)]
    [InlineData(GpuArchitecture.AdaLovelace, false, "582.66", true)]
    [InlineData(GpuArchitecture.AdaLovelace, true, "582.66", false)]
    [InlineData(GpuArchitecture.AdaLovelace, true, "590.10", true)]
    [InlineData(GpuArchitecture.Blackwell, true, "591.04", true)]
    [InlineData(GpuArchitecture.Kepler, false, "474.82", true)]
    [InlineData(GpuArchitecture.Kepler, false, "391.35", false)]
    public void Advise_SetsIsCurrentDriverOptimalAccurately(
        GpuArchitecture arch,
        bool isWin11,
        string formattedDriverVersion,
        bool expectedOptimal)
    {
        var gpu = new GpuInfo
        {
            IsDetected = true,
            IsNvidia = true,
            Architecture = arch,
            FormattedDriverVersion = formattedDriverVersion
        };

        WindowsSystemInfo windows = isWin11 ? Win11 : Win10;
        DriverBranchRecommendation rec = DriverBranchAdvisor.Advise(gpu, windows);

        Assert.Equal(expectedOptimal, rec.IsCurrentDriverOptimal);
        Assert.Equal(formattedDriverVersion, rec.InstalledDriverVersion);
    }

    [Fact]
    public void Advise_FallsBackToRawWmiDriverVersionForOptimalCheck()
    {
        var gpu = new GpuInfo
        {
            IsDetected = true,
            IsNvidia = true,
            Architecture = GpuArchitecture.Pascal,
            FormattedDriverVersion = "Unknown",
            RawDriverVersion = "32.0.15.8266"
        };

        DriverBranchRecommendation rec = DriverBranchAdvisor.Advise(gpu, Win11);

        Assert.True(rec.IsCurrentDriverOptimal);
        Assert.Equal("582.66", rec.InstalledDriverVersion);
    }
}
