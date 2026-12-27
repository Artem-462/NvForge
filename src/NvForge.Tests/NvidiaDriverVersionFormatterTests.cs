using NvForge.Core.DriverCatalog;
using NvForge.Core.Services;
using Xunit;

namespace NvForge.Tests;

public sealed class NvidiaDriverVersionFormatterTests
{
    [Theory]
    [InlineData("32.0.15.6636", "566.36")]
    [InlineData("31.0.15.5186", "551.86")]
    [InlineData("32.0.15.6005", "560.05")]
    [InlineData("27.21.14.5671", "456.71")]
    [InlineData("30.0.14.7212", "472.12")]
    [InlineData("32.0.15.8200", "582.00")]
    [InlineData("32.0.15.9104", "591.04")]
    [InlineData("566.36", "566.36")]
    public void FormatDriverVersion_ConvertsValidVersions(string rawVersion, string expected)
    {
        string result = NvidiaDriverVersionFormatter.FormatDriverVersion(rawVersion);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("invalid.version")]
    [InlineData("1.2.3")]
    public void FormatDriverVersion_ReturnsUnknownForInvalidInputs(string? rawVersion)
    {
        string result = NvidiaDriverVersionFormatter.FormatDriverVersion(rawVersion);
        Assert.Equal("Unknown", result);
    }

    [Theory]
    [InlineData("20241203000000.000000-000", "2024-12-03")]
    [InlineData("20250115", "2025-01-15")]
    [InlineData("", "Unknown")]
    [InlineData(null, "Unknown")]
    public void FormatWmiDriverDate_ConvertsDmtfDates(string? wmiDate, string expected)
    {
        string result = NvidiaDriverVersionFormatter.FormatWmiDriverDate(wmiDate);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(0UL, "Unknown")]
    [InlineData(536870912UL, "512 MB")]
    [InlineData(8589934592UL, "8 GB")]
    [InlineData(12884901888UL, "12 GB")]
    [InlineData(25769803776UL, "24 GB")]
    [InlineData(3758096384UL, "3.5 GB")]
    public void FormatBytes_FormatsExpectedUnits(ulong bytes, string expected)
    {
        string result = NvidiaDriverVersionFormatter.FormatBytes(bytes);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("10.0.19041.3636")]
    [InlineData("10.0.22621.1")]
    [InlineData("10.0.26100.1742")]
    public void FormatDriverVersion_RejectsMicrosoftBasicDisplayVersions(string rawVersion)
    {
        Assert.Equal("Unknown", NvidiaDriverVersionFormatter.FormatDriverVersion(rawVersion));
        Assert.True(NvidiaDriverVersionFormatter.IsMicrosoftBasicDisplayVersion(rawVersion));

        (DriverComparisonStatus status, _) = NvidiaCatalogMatcher.EvaluateComparison(rawVersion, "582.78");
        Assert.Equal(DriverComparisonStatus.Unknown, status);
    }
}
