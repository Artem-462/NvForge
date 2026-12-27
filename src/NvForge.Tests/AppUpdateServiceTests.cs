using System.Net;
using System.Text;
using NvForge.Core.Logging;
using NvForge.Core.Updates;
using Xunit;

namespace NvForge.Tests;

public sealed class AppUpdateServiceTests
{
    [Theory]
    [InlineData("0.4.0", "0.5.0", -1)]
    [InlineData("0.4.0", "0.4.0", 0)]
    [InlineData("0.4.0", "v0.4.1", -1)]
    [InlineData("v0.5.0", "0.4.0", 1)]
    [InlineData("0.5.0-beta.1", "0.5.0", -1)]
    [InlineData("0.5.0", "0.5.0-rc.1", 1)]
    public void CompareSemanticVersions_OrdersReleasesAccurately(string left, string right, int expectedSign)
    {
        int actual = AppUpdateService.CompareSemanticVersions(left, right);
        Assert.Equal(expectedSign, Math.Sign(actual));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_NewerRelease_ReturnsUpdateAvailableWithSummary()
    {
        const string json = """
            {
              "tag_name": "v0.5.0",
              "html_url": "https://github.com/Artem-462/NvForge/releases/tag/v0.5.0",
              "published_at": "2026-12-20T12:00:00Z",
              "draft": false,
              "prerelease": false,
              "body": "## Highlights\n- Added update checker\n- Improved Game Profiles UI"
            }
            """;

        string? capturedUserAgent = null;
        var handler = new AsyncStubHttpMessageHandler((req, _) =>
        {
            capturedUserAgent = req.Headers.UserAgent.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        using var client = new HttpClient(handler);
        var service = new AppUpdateService(client, new DiagnosticLogger(), currentVersion: "0.4.0");

        AppUpdateCheckResult result = await service.CheckForUpdatesAsync();

        Assert.True(result.Succeeded);
        Assert.True(result.IsUpdateAvailable);
        Assert.False(result.IsUpToDate);
        Assert.Equal("0.5.0", result.LatestVersion);
        Assert.Equal("https://github.com/Artem-462/NvForge/releases/tag/v0.5.0", result.ReleaseUrl);
        Assert.NotNull(result.PublishedAtUtc);
        Assert.Contains("Highlights", result.ReleaseSummary, StringComparison.Ordinal);
        Assert.Equal("NvForge/0.4.0", capturedUserAgent);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_SameVersionOrPrerelease_ReportsUpToDate()
    {
        const string sameJson = """
            {
              "tag_name": "v0.4.0",
              "html_url": "https://github.com/Artem-462/NvForge/releases/tag/v0.4.0",
              "draft": false,
              "prerelease": false,
              "body": "Current release"
            }
            """;

        var handlerSame = new AsyncStubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sameJson, Encoding.UTF8, "application/json")
            }));

        using var clientSame = new HttpClient(handlerSame);
        var serviceSame = new AppUpdateService(clientSame, new DiagnosticLogger(), currentVersion: "0.4.0");
        AppUpdateCheckResult resSame = await serviceSame.CheckForUpdatesAsync();

        Assert.True(resSame.Succeeded);
        Assert.True(resSame.IsUpToDate);
        Assert.False(resSame.IsUpdateAvailable);

        const string draftJson = """
            {
              "tag_name": "v0.9.0",
              "html_url": "https://github.com/Artem-462/NvForge/releases/tag/v0.9.0",
              "draft": false,
              "prerelease": true,
              "body": "Preview"
            }
            """;

        var handlerDraft = new AsyncStubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(draftJson, Encoding.UTF8, "application/json")
            }));

        using var clientDraft = new HttpClient(handlerDraft);
        var serviceDraft = new AppUpdateService(clientDraft, new DiagnosticLogger(), currentVersion: "0.4.0");
        AppUpdateCheckResult resDraft = await serviceDraft.CheckForUpdatesAsync();

        Assert.True(resDraft.Succeeded);
        Assert.True(resDraft.IsUpToDate);
        Assert.False(resDraft.IsUpdateAvailable);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task CheckForUpdatesAsync_RateLimited_ReturnsLocalizedError(HttpStatusCode statusCode)
    {
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)));

        using var client = new HttpClient(handler);
        var service = new AppUpdateService(client, new DiagnosticLogger(), currentVersion: "0.4.0");

        AppUpdateCheckResult result = await service.CheckForUpdatesAsync();

        Assert.False(result.Succeeded);
        Assert.True(result.IsRateLimited);
        Assert.Equal("About_UpdateRateLimited", result.ErrorLocalizationKey);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_OfflineNetworkError_ReturnsOfflineKey()
    {
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("No internet connection"));

        using var client = new HttpClient(handler);
        var service = new AppUpdateService(client, new DiagnosticLogger(), currentVersion: "0.4.0");

        AppUpdateCheckResult result = await service.CheckForUpdatesAsync();

        Assert.False(result.Succeeded);
        Assert.Equal("About_UpdateOfflineError", result.ErrorLocalizationKey);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_UntrustedHtmlUrl_IsBlockedBySecurity()
    {
        const string badJson = """
            {
              "tag_name": "v9.9.9",
              "html_url": "https://evil.example.com/Artem-462/NvForge/releases/tag/v9.9.9",
              "draft": false,
              "prerelease": false
            }
            """;

        var handler = new AsyncStubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(badJson, Encoding.UTF8, "application/json")
            }));

        using var client = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new AppUpdateService(client, logger, currentVersion: "0.4.0");

        AppUpdateCheckResult result = await service.CheckForUpdatesAsync();

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedBySecurity);
        Assert.Equal("About_UpdateSecurityError", result.ErrorLocalizationKey);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http://github.com/Artem-462/NvForge/releases/tag/v0.5.0", false)]
    [InlineData("https://github.com.evil.com/Artem-462/NvForge/releases/tag/v0.5.0", false)]
    [InlineData("https://github.com/OtherUser/NvForge/releases/tag/v0.5.0", false)]
    [InlineData("https://user@github.com/Artem-462/NvForge/releases/tag/v0.5.0", false)]
    [InlineData("https://github.com/Artem-462/NvForge/../Other/repo", false)]
    [InlineData("https://github.com/Artem-462/NvForge/releases/%252e%252e/issues/1", false)]
    [InlineData(@"https://github.com/Artem-462/NvForge/releases\tag/v0.5.0", false)]
    [InlineData("https://github.com/Artem-462/NvForge/issues/1", false)]
    [InlineData("https://github.com/Artem-462/NvForge/releases/tag/v0.5.0", true)]
    public void ValidateReleasePageUrl_EnforcesStrictHostAndPath(string url, bool expectedValid)
    {
        AppUpdateUrlValidationResult result = AppUpdateService.ValidateReleasePageUrl(url);
        Assert.Equal(expectedValid, result.IsValid);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_UntrustedRedirect_IsBlockedBySecurity()
    {
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://evil.example.com/latest");
            return Task.FromResult(redirect);
        });

        using var client = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new AppUpdateService(client, logger, currentVersion: "0.5.0");

        AppUpdateCheckResult result = await service.CheckForUpdatesAsync();

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedBySecurity);
        Assert.Equal("About_UpdateSecurityError", result.ErrorLocalizationKey);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public void CompareSemanticVersions_ComparesNumericPrereleaseIdentifiersNumerically()
    {
        Assert.True(AppUpdateService.CompareSemanticVersions("0.6.0-rc.10", "0.6.0-rc.2") > 0);
        Assert.True(AppUpdateService.CompareSemanticVersions("0.6.0-rc.2", "0.6.0-rc.10") < 0);
        Assert.True(AppUpdateService.CompareSemanticVersions("0.6.0", "0.6.0-rc.10") > 0);
    }
}
