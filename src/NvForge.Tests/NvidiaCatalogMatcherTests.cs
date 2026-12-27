using NvForge.Core.DriverCatalog;
using NvForge.Core.Models;
using Xunit;

namespace NvForge.Tests;

public sealed class NvidiaCatalogMatcherTests
{
    private static readonly IReadOnlyList<NvidiaCatalogEntry> SampleSeries =
    [
        new(131, "GeForce RTX 40 Series"),
        new(132, "GeForce RTX 40 Series (Notebooks)"),
        new(120, "GeForce RTX 30 Series"),
        new(121, "GeForce RTX 30 Series (Notebooks)"),
        new(112, "GeForce 16 Series"),
        new(103, "GeForce 10 Series"),
        new(104, "GeForce 10 Series (Notebooks)"),
        new(98, "GeForce 900 Series"),
        new(99, "GeForce 900M Series (Notebooks)")
    ];

    private static readonly IReadOnlyList<NvidiaCatalogEntry> SampleRtx40DesktopProducts =
    [
        new(991, "NVIDIA GeForce RTX 4070", 131),
        new(992, "NVIDIA GeForce RTX 4070 SUPER", 131),
        new(993, "NVIDIA GeForce RTX 4070 Ti", 131),
        new(994, "NVIDIA GeForce RTX 4070 Ti SUPER", 131),
        new(995, "NVIDIA GeForce RTX 4060", 131)
    ];

    private static readonly IReadOnlyList<NvidiaCatalogEntry> SampleRtx40NotebookProducts =
    [
        new(1010, "NVIDIA GeForce RTX 4060 Laptop GPU", 132),
        new(1011, "NVIDIA GeForce RTX 4070 Laptop GPU", 132)
    ];

    private static readonly IReadOnlyList<NvidiaCatalogEntry> SampleGtx10DesktopProducts =
    [
        new(811, "NVIDIA GeForce GTX 1060", 103),
        new(812, "NVIDIA GeForce GTX 1070", 103),
        new(813, "NVIDIA GeForce GTX 1080 Ti", 103)
    ];

    private static readonly IReadOnlyList<NvidiaCatalogEntry> SampleOsList =
    [
        new(57, "Windows 10 64-bit"),
        new(56, "Windows 10 32-bit"),
        new(135, "Windows 11"),
        new(141, "Windows 11 ARM64")
    ];

    [Fact]
    public void MatchSeries_KeepsDesktopAndNotebookStrict()
    {
        NvidiaCatalogEntry? gtx1060Desktop = NvidiaCatalogMatcher.MatchSeries("NVIDIA GeForce GTX 1060 6GB", SampleSeries);
        Assert.NotNull(gtx1060Desktop);
        Assert.Equal(103, gtx1060Desktop!.Id);

        NvidiaCatalogEntry? rtx4070Desktop = NvidiaCatalogMatcher.MatchSeries("NVIDIA GeForce RTX 4070 SUPER", SampleSeries);
        Assert.NotNull(rtx4070Desktop);
        Assert.Equal(131, rtx4070Desktop!.Id);

        NvidiaCatalogEntry? rtx4060Laptop = NvidiaCatalogMatcher.MatchSeries("NVIDIA GeForce RTX 4060 Laptop GPU", SampleSeries);
        Assert.NotNull(rtx4060Laptop);
        Assert.Equal(132, rtx4060Laptop!.Id);

        NvidiaCatalogEntry? gtx960M = NvidiaCatalogMatcher.MatchSeries("NVIDIA GeForce GTX 960M", SampleSeries);
        Assert.NotNull(gtx960M);
        Assert.Equal(99, gtx960M!.Id);
    }

    [Fact]
    public void MatchProduct_HandlesVramSuffixAndVariantModifiersAccurately()
    {
        NvidiaCatalogEntry? gtx1060 = NvidiaCatalogMatcher.MatchProduct("NVIDIA GeForce GTX 1060 6GB", SampleGtx10DesktopProducts);
        Assert.NotNull(gtx1060);
        Assert.Equal(811, gtx1060!.Id);

        NvidiaCatalogEntry? rtx4070Super = NvidiaCatalogMatcher.MatchProduct("NVIDIA GeForce RTX 4070 SUPER", SampleRtx40DesktopProducts);
        Assert.NotNull(rtx4070Super);
        Assert.Equal(992, rtx4070Super!.Id);

        NvidiaCatalogEntry? rtx4070Plain = NvidiaCatalogMatcher.MatchProduct("NVIDIA GeForce RTX 4070", SampleRtx40DesktopProducts);
        Assert.NotNull(rtx4070Plain);
        Assert.Equal(991, rtx4070Plain!.Id);

        NvidiaCatalogEntry? rtx4060Laptop = NvidiaCatalogMatcher.MatchProduct("NVIDIA GeForce RTX 4060 Laptop GPU", SampleRtx40NotebookProducts);
        Assert.NotNull(rtx4060Laptop);
        Assert.Equal(1010, rtx4060Laptop!.Id);

        // Desktop GPU must not match a Laptop GPU product entry
        NvidiaCatalogEntry? mismatch = NvidiaCatalogMatcher.MatchProduct("NVIDIA GeForce RTX 4060", SampleRtx40NotebookProducts);
        Assert.Null(mismatch);
    }

    [Fact]
    public void MatchOperatingSystem_DistinguishesWindows10AndWindows11()
    {
        var win10 = new WindowsSystemInfo
        {
            ProductName = "Windows 10 Pro",
            BuildNumber = 19045,
            IsWindows11 = false,
            OsArchitecture = "x64"
        };
        NvidiaCatalogEntry? matchedWin10 = NvidiaCatalogMatcher.MatchOperatingSystem(win10, SampleOsList);
        Assert.NotNull(matchedWin10);
        Assert.Equal(57, matchedWin10!.Id);

        var win11 = new WindowsSystemInfo
        {
            ProductName = "Windows 11 Pro",
            BuildNumber = 22631,
            IsWindows11 = true,
            OsArchitecture = "x64"
        };
        NvidiaCatalogEntry? matchedWin11 = NvidiaCatalogMatcher.MatchOperatingSystem(win11, SampleOsList);
        Assert.NotNull(matchedWin11);
        Assert.Equal(135, matchedWin11!.Id);
    }

    [Theory]
    [InlineData("582.66", "582.80", DriverComparisonStatus.UpdateAvailable)]
    [InlineData("582.08", "582.66", DriverComparisonStatus.UpdateAvailable)]
    [InlineData("582.66", "582.66", DriverComparisonStatus.UpToDate)]
    [InlineData("590.12", "582.66", DriverComparisonStatus.UpToDate)]
    [InlineData("32.0.15.8266", "582.80", DriverComparisonStatus.UpdateAvailable)]
    [InlineData("Unknown", "582.80", DriverComparisonStatus.Unknown)]
    public void EvaluateComparison_ComparesDriverVersionsSemantically(
        string installed,
        string latest,
        DriverComparisonStatus expected)
    {
        (DriverComparisonStatus status, string summary) = NvidiaCatalogMatcher.EvaluateComparison(installed, latest);
        Assert.Equal(expected, status);
        Assert.Contains(latest, summary, StringComparison.Ordinal);
    }

    [Fact]
    public void MatchSeriesAndOs_PrefersWorkstationRulesAndRejectsArm64X64Fallback()
    {
        IReadOnlyList<NvidiaCatalogEntry> mixedSeries =
        [
            new(140, "GeForce RTX 50 Series"),
            new(131, "GeForce RTX 40 Series"),
            new(105, "Quadro RTX Series"),
            new(130, "NVIDIA RTX Series")
        ];
        Assert.Equal(105, NvidiaCatalogMatcher.MatchSeries("NVIDIA Quadro RTX 5000", mixedSeries)?.Id);
        Assert.Equal(130, NvidiaCatalogMatcher.MatchSeries("NVIDIA RTX 5000 Ada Generation", mixedSeries)?.Id);

        var armWin11 = new WindowsSystemInfo { ProductName = "Windows 11 Pro", BuildNumber = 26100, IsWindows11 = true, OsArchitecture = "Arm64" };
        IReadOnlyList<NvidiaCatalogEntry> x64OnlyOs = [new(57, "Windows 10 64-bit"), new(135, "Windows 11")];
        Assert.Null(NvidiaCatalogMatcher.MatchOperatingSystem(armWin11, x64OnlyOs));
    }
}
