using NvForge.Core.DriverCatalog;
using Xunit;

namespace NvForge.Tests;

public sealed class NvidiaDownloadSecurityPolicyTests : IDisposable
{
    private readonly string _tempRoot;

    public NvidiaDownloadSecurityPolicyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_SecTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("https://us.download.nvidia.com/Windows/582.80/582.80-desktop-win10-win11-64bit-international-dch-whql.exe")]
    [InlineData("https://international.download.nvidia.com/Windows/590.12/590.12-desktop-win10-win11-64bit-international-dch-whql.exe")]
    [InlineData("https://uk.download.nvidia.com/Windows/582.80/582.80-notebook-win10-win11-64bit-international-dch-whql.exe")]
    [InlineData("https://de.download.nvidia.com/Windows/582.80/582.80-desktop-win10-win11-64bit-international-dch-whql.exe")]
    [InlineData("https://ru.download.nvidia.com/Windows/582.80/582.80-desktop-win10-win11-64bit-international-dch-whql.exe")]
    [InlineData("https://cn.download.nvidia.com/Windows/582.80/582.80-desktop-win10-win11-64bit-international-dch-whql.exe")]
    [InlineData("https://download.nvidia.com/Windows/582.80/582.80-desktop-win10-win11-64bit-international-dch-whql.exe")]
    public void ValidateDownloadUrl_AllowsVerifiedHttpsNvidiaHosts(string url)
    {
        SecurityValidationResult result = NvidiaDownloadSecurityPolicy.ValidateDownloadUrl(url);

        Assert.True(result.IsValid);
        Assert.NotNull(result.ValidatedUri);
        Assert.Equal("https", result.ValidatedUri!.Scheme);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://us.download.nvidia.com/Windows/582.80/driver.exe")]
    [InlineData("ftp://us.download.nvidia.com/Windows/582.80/driver.exe")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("https://evil.com/582.80.exe")]
    [InlineData("https://download.nvidia.com.evil.com/582.80.exe")]
    [InlineData("https://evil.download.nvidia.com/582.80.exe")]
    [InlineData("https://sub.us.download.nvidia.com/582.80.exe")]
    [InlineData("https://12.download.nvidia.com/582.80.exe")]
    [InlineData("https://1.2.3.4/582.80.exe")]
    [InlineData("https://[2606:4700:4700::1111]/582.80.exe")]
    [InlineData("https://user@us.download.nvidia.com/582.80.exe")]
    [InlineData("https://us.download.nvidia.com:8443/582.80.exe")]
    [InlineData("https://us.download.nvidia.com/582.80.exe\n")]
    [InlineData("https://us.download.nvidia.com/Windows/%252e%252e/582.80.exe")]
    [InlineData(@"https://us.download.nvidia.com/Windows\582.80\driver.exe")]
    [InlineData("https://us.download.nvidia.com/Windows/%255c582.80.exe")]
    public void ValidateDownloadUrl_RejectsUntrustedSchemesHostsAndPayloads(string url)
    {
        SecurityValidationResult result = NvidiaDownloadSecurityPolicy.ValidateDownloadUrl(url);

        Assert.False(result.IsValid);
        Assert.Null(result.ValidatedUri);
    }

    [Theory]
    [InlineData("https://www.nvidia.com/en-us/drivers/details/240123/", true)]
    [InlineData("https://nvidia.com/en-us/drivers/details/240123/", true)]
    [InlineData("https://us.download.nvidia.com/Windows/582.80/582.80-win10-win11-release-notes.pdf", true)]
    [InlineData("http://www.nvidia.com/en-us/drivers/details/240123/", false)]
    [InlineData("https://www.nvidia.com.attacker.tld/details/", false)]
    public void ValidateReleaseNotesUrl_EnforcesNvidiaHttpsAllowlist(string url, bool expectedValid)
    {
        SecurityValidationResult result = NvidiaDownloadSecurityPolicy.ValidateReleaseNotesUrl(url);
        Assert.Equal(expectedValid, result.IsValid);
    }

    [Fact]
    public void ValidateRedirectTarget_AllowsNvidiaToNvidiaHttpsAndRejectsEscapes()
    {
        var source = new Uri("https://download.nvidia.com/Windows/582.80/582.80-driver.exe");

        SecurityValidationResult validRedirect = NvidiaDownloadSecurityPolicy.ValidateRedirectTarget(
            source,
            new Uri("https://international.download.nvidia.com/Windows/582.80/582.80-driver.exe"));
        Assert.True(validRedirect.IsValid);

        SecurityValidationResult thirdPartyEscape = NvidiaDownloadSecurityPolicy.ValidateRedirectTarget(
            source,
            new Uri("https://cdn.thirdparty.example/582.80-driver.exe"));
        Assert.False(thirdPartyEscape.IsValid);

        SecurityValidationResult downgradeToHttp = NvidiaDownloadSecurityPolicy.ValidateRedirectTarget(
            source,
            new Uri("http://us.download.nvidia.com/Windows/582.80/582.80-driver.exe"));
        Assert.False(downgradeToHttp.IsValid);
    }

    [Theory]
    [InlineData("582.80-desktop-win10-win11-64bit-international-dch-whql.exe", true)]
    [InlineData("driver.EXE", true)]
    [InlineData("..\\evil.exe", false)]
    [InlineData("../evil.exe", false)]
    [InlineData("sub/driver.exe", false)]
    [InlineData("sub\\driver.exe", false)]
    [InlineData("C:driver.exe", false)]
    [InlineData(".exe", false)]
    [InlineData("driver.msi", false)]
    [InlineData("CON.exe", false)]
    [InlineData("CON.1.exe", false)]
    [InlineData("NUL.foo.exe", false)]
    [InlineData("LPT1.bar.exe", false)]
    [InlineData(" driver.exe", false)]
    public void ValidateInstallerFileName_EnforcesStrictSingleSegmentExe(string fileName, bool expectedValid)
    {
        FileNameValidationResult result = NvidiaDownloadSecurityPolicy.ValidateInstallerFileName(fileName);
        Assert.Equal(expectedValid, result.IsValid);
    }

    [Fact]
    public void ResolveSafeDestinationPath_ReturnsNormalizedChildPathAndRejectsTraversal()
    {
        string safe = NvidiaDownloadSecurityPolicy.ResolveSafeDestinationPath(_tempRoot, "582.80.exe");
        Assert.Equal(Path.Combine(_tempRoot, "582.80.exe"), safe);

        Assert.Throws<InvalidOperationException>(() =>
            NvidiaDownloadSecurityPolicy.ResolveSafeDestinationPath(_tempRoot, "..\\escape.exe"));
    }
}
