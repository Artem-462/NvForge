using NvForge.Core.Tools;
using Xunit;

namespace NvForge.Tests;

public sealed class ExternalToolSecurityPolicyTests
{
    [Theory]
    [InlineData("https://www.7-zip.org/a/7z2606-x64.msi", true)]
    [InlineData("https://7-zip.org/a/7z2606-x64.msi", true)]
    [InlineData("http://www.7-zip.org/a/7z2606-x64.msi", false)]
    [InlineData("https://7-zip.org.evil.com/a/7z2606-x64.msi", false)]
    [InlineData("https://127.0.0.1/a/7z2606-x64.msi", false)]
    [InlineData("https://user@www.7-zip.org/a/7z2606-x64.msi", false)]
    [InlineData("https://www.7-zip.org:8443/a/7z2606-x64.msi", false)]
    [InlineData("https://www.7-zip.org/a/../evil.msi", false)]
    public void ValidateSevenZipUrl_EnforcesStrictAllowlist(string url, bool expectedValid)
    {
        ToolSecurityValidationResult result = ExternalToolSecurityPolicy.ValidateSevenZipUrl(url);
        Assert.Equal(expectedValid, result.IsValid);
    }

    [Theory]
    [InlineData("https://api.github.com/repos/GameTechDev/PresentMon/releases/latest", true)]
    [InlineData("http://api.github.com/repos/GameTechDev/PresentMon/releases/latest", false)]
    [InlineData("https://api.github.com/repos/EvilOrg/PresentMon/releases/latest", false)]
    [InlineData("https://api.github.com.evil.com/repos/GameTechDev/PresentMon/releases/latest", false)]
    public void ValidatePresentMonApiUrl_EnforcesOfficialRepoOnly(string url, bool expectedValid)
    {
        ToolSecurityValidationResult result = ExternalToolSecurityPolicy.ValidatePresentMonApiUrl(url);
        Assert.Equal(expectedValid, result.IsValid);
    }

    [Theory]
    [InlineData("https://github.com/GameTechDev/PresentMon/releases/download/v2.6.1/PresentMon-2.6.1-x64.exe", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/12345", false)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/12345", false)]
    [InlineData("http://objects.githubusercontent.com/file.exe", false)]
    [InlineData("https://github.com/EvilOrg/PresentMon/releases/download/v2.6.1/PresentMon-2.6.1-x64.exe", false)]
    [InlineData("https://evil-github.com/GameTechDev/PresentMon/releases/download/v2.6.1/PresentMon-2.6.1-x64.exe", false)]
    [InlineData("https://github.com/GameTechDev/PresentMon/releases/download/../../evil.exe", false)]
    [InlineData("https://github.com/GameTechDev/PresentMon/releases/download/%252e%252e/evil.exe", false)]
    [InlineData(@"https://github.com/GameTechDev/PresentMon/releases\download/v2.6.1/PresentMon-2.6.1-x64.exe", false)]
    public void ValidatePresentMonDownloadUrl_EnforcesOfficialHosts(string url, bool expectedValid)
    {
        ToolSecurityValidationResult result = ExternalToolSecurityPolicy.ValidatePresentMonDownloadUrl(url);
        Assert.Equal(expectedValid, result.IsValid);
    }

    [Fact]
    public void ValidateRedirects_RejectsEscapesFromAllowlist()
    {
        var sevenZipOrigin = new Uri("https://www.7-zip.org/a/7z2606-x64.msi");
        Assert.True(ExternalToolSecurityPolicy.ValidateSevenZipRedirect(sevenZipOrigin, new Uri("https://7-zip.org/a/7z2606-x64.msi")).IsValid);
        Assert.False(ExternalToolSecurityPolicy.ValidateSevenZipRedirect(sevenZipOrigin, new Uri("https://evil.example.com/7z.msi")).IsValid);

        var pmOrigin = new Uri("https://github.com/GameTechDev/PresentMon/releases/download/v2.6.1/PresentMon-2.6.1-x64.exe");
        Assert.True(ExternalToolSecurityPolicy.ValidatePresentMonRedirect(pmOrigin, new Uri("https://objects.githubusercontent.com/abc")).IsValid);
        Assert.True(ExternalToolSecurityPolicy.ValidatePresentMonRedirect(pmOrigin, new Uri("https://release-assets.githubusercontent.com/abc")).IsValid);
        Assert.False(ExternalToolSecurityPolicy.ValidatePresentMonRedirect(pmOrigin, new Uri("https://evil.example.com/abc")).IsValid);

        // CDN hops are rejected if the redirect did not originate from github.com/GameTechDev/PresentMon/.
        var nonRepoOrigin = new Uri("https://github.com/EvilOrg/OtherRepo/releases/download/v1/a.exe");
        Assert.False(ExternalToolSecurityPolicy.ValidatePresentMonRedirect(nonRepoOrigin, new Uri("https://objects.githubusercontent.com/abc")).IsValid);
    }

    [Theory]
    [InlineData("7z2606-x64.msi", ".msi", true)]
    [InlineData("../evil.msi", ".msi", false)]
    [InlineData("sub/evil.msi", ".msi", false)]
    [InlineData("CON.msi", ".msi", false)]
    [InlineData("CON.1.msi", ".msi", false)]
    [InlineData("NUL.2.exe", ".exe", false)]
    [InlineData("COM1.foo.exe", ".exe", false)]
    [InlineData("PresentMon-2.6.1-x64.exe", ".exe", true)]
    [InlineData("PresentMon-2.6.1-x64.msi", ".exe", false)]
    public void ValidateSafeFileName_BlocksTraversalAndReservedNames(string fileName, string ext, bool expectedValid)
    {
        ToolFileNameValidationResult result = ExternalToolSecurityPolicy.ValidateSafeFileName(fileName, ext);
        Assert.Equal(expectedValid, result.IsValid);
    }
}
