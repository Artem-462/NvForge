using System.Net;
using System.Text;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using Xunit;

namespace NvForge.Tests;

public sealed class NvidiaDriverCatalogServiceTests
{
    private const string SeriesXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <LookupValueSearch>
          <LookupValues>
            <LookupValue ParentID="1"><Name>GeForce RTX 40 Series</Name><Value>131</Value></LookupValue>
            <LookupValue ParentID="1"><Name>GeForce 10 Series</Name><Value>103</Value></LookupValue>
            <LookupValue ParentID="1"><Name>GeForce 10 Series (Notebooks)</Name><Value>104</Value></LookupValue>
          </LookupValues>
        </LookupValueSearch>
        """;

    private const string Products10Xml = """
        <?xml version="1.0" encoding="utf-8"?>
        <LookupValueSearch>
          <LookupValues>
            <LookupValue ParentID="103"><Name>NVIDIA GeForce GTX 1060</Name><Value>811</Value></LookupValue>
            <LookupValue ParentID="103"><Name>NVIDIA GeForce GTX 1080 Ti</Name><Value>813</Value></LookupValue>
          </LookupValues>
        </LookupValueSearch>
        """;

    private const string OsXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <LookupValueSearch>
          <LookupValues>
            <LookupValue><Name>Windows 10 64-bit</Name><Value>57</Value></LookupValue>
            <LookupValue><Name>Windows 11</Name><Value>135</Value></LookupValue>
          </LookupValues>
        </LookupValueSearch>
        """;

    [Fact]
    public async Task LookupLatestDriverAsync_ParsesValidCatalogAndCachesLookupLists()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            requestedUrls.Add(url);

            if (url.Contains("TypeID=2", StringComparison.Ordinal))
            {
                return XmlResponse(SeriesXml);
            }

            if (url.Contains("TypeID=3&ParentID=103", StringComparison.Ordinal))
            {
                return XmlResponse(Products10Xml);
            }

            if (url.Contains("TypeID=4", StringComparison.Ordinal))
            {
                return XmlResponse(OsXml);
            }

            if (url.Contains("AjaxDriverService.php", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "Success": "3",
                      "IDS": [
                        {
                          "downloadInfo": {
                            "ID": "280034",
                            "Name": "GeForce%20Security%20Update%20Driver",
                            "Version": "582.78",
                            "ReleaseDateTime": "Wed Sep 30, 2026",
                            "DetailsURL": "https://www.nvidia.com/en-us/drivers/details/280034/",
                            "DownloadURL": "https://us.download.nvidia.com/Windows/582.78/582.78-desktop-win10-win11-64bit-international-dch-whql.exe",
                            "DownloadURLFileSize": "912.74 MB",
                            "IsWHQL": "1",
                            "IsDC": "1",
                            "IsCRD": "0"
                          }
                        }
                      ]
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverCatalogService(httpClient, logger);

        var request = new DriverLookupRequest
        {
            Gpu = new GpuInfo
            {
                IsDetected = true,
                IsNvidia = true,
                Name = "NVIDIA GeForce GTX 1060 6GB",
                FormattedDriverVersion = "582.66"
            },
            Windows = new WindowsSystemInfo
            {
                ProductName = "Windows 11 Pro",
                BuildNumber = 22631,
                IsWindows11 = true,
                OsArchitecture = "x64"
            },
            Channel = NvidiaDriverChannel.GameReady
        };

        DriverLookupResult first = await service.LookupLatestDriverAsync(request);
        Assert.True(first.Succeeded);
        Assert.Equal("582.78", first.LatestVersion);
        Assert.Equal("582.66", first.InstalledVersion);
        Assert.Equal("Wed Sep 30, 2026", first.ReleaseDate);
        Assert.Equal("912.74 MB", first.FileSizeDisplay);
        Assert.True(first.IsWhql);
        Assert.True(first.IsDch);
        Assert.Equal("us.download.nvidia.com", first.DownloadHost);
        Assert.Equal("582.78-desktop-win10-win11-64bit-international-dch-whql.exe", first.SuggestedFileName);
        Assert.Equal("https://www.nvidia.com/en-us/drivers/details/280034/", first.ReleaseNotesUrl);
        Assert.Equal(DriverComparisonStatus.UpdateAvailable, first.ComparisonStatus);

        int lookupCallsAfterFirst = requestedUrls.Count(u => u.Contains("lookupValueSearch.aspx", StringComparison.Ordinal));
        Assert.Equal(3, lookupCallsAfterFirst);

        // Second lookup must reuse cached XML lists (only AjaxDriverService.php called)
        DriverLookupResult second = await service.LookupLatestDriverAsync(request);
        Assert.True(second.Succeeded);
        int lookupCallsAfterSecond = requestedUrls.Count(u => u.Contains("lookupValueSearch.aspx", StringComparison.Ordinal));
        Assert.Equal(3, lookupCallsAfterSecond);
    }

    [Fact]
    public async Task LookupLatestDriverAsync_RejectsUntrustedDownloadHostAndLogsSecurity()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("TypeID=2", StringComparison.Ordinal)) return XmlResponse(SeriesXml);
            if (url.Contains("TypeID=3", StringComparison.Ordinal)) return XmlResponse(Products10Xml);
            if (url.Contains("TypeID=4", StringComparison.Ordinal)) return XmlResponse(OsXml);

            return JsonResponse("""
                {
                  "Success": "1",
                  "IDS": [
                    {
                      "downloadInfo": {
                        "ID": "1",
                        "Version": "582.80",
                        "DownloadURL": "https://mirror.evil-site.test/582.80.exe",
                        "DownloadURLFileSize": "680 MB"
                      }
                    }
                  ]
                }
                """);
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverCatalogService(httpClient, logger);

        DriverLookupResult result = await service.LookupLatestDriverAsync(new DriverLookupRequest
        {
            ManualSeriesId = 103,
            ManualProductId = 811,
            ManualOsId = 135,
            Channel = NvidiaDriverChannel.GameReady
        });

        Assert.False(result.Succeeded);
        Assert.Equal("SecurityRejected", result.ErrorCode);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LookupLatestDriverAsync_HandlesEmptyStudioResultsGracefully()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("TypeID=4", StringComparison.Ordinal)) return XmlResponse(OsXml);
            return JsonResponse("""{ "Success": "0", "IDS": [] }""");
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverCatalogService(httpClient, logger, TimeSpan.Zero);

        DriverLookupResult result = await service.LookupLatestDriverAsync(new DriverLookupRequest
        {
            ManualSeriesId = 103,
            ManualProductId = 811,
            ManualOsId = 135,
            Channel = NvidiaDriverChannel.Studio
        });

        Assert.False(result.Succeeded);
        Assert.True(result.NoDriverFoundForChannel);
        Assert.Equal("NoDriverForChannel", result.ErrorCode);
    }

    [Fact]
    public async Task LookupLatestDriverAsync_FallsBackToRelaxedQueryAndFiltersOutStudioForGameReady()
    {
        var ajaxUrls = new List<string>();
        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("TypeID=4", StringComparison.Ordinal)) return XmlResponse(OsXml);

            ajaxUrls.Add(url);
            if (url.Contains("upCRD=0", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "Success": "0", "IDS": [{}] }""");
            }

            return JsonResponse("""
                {
                  "Success": "2",
                  "IDS": [
                    {
                      "downloadInfo": {
                        "ID": "999001",
                        "Name": "NVIDIA%20Studio%20Driver",
                        "Version": "590.10",
                        "DownloadURL": "https://us.download.nvidia.com/Windows/590.10/590.10-desktop-win10-win11-64bit-international-nsd-dch-whql.exe",
                        "DownloadURLFileSize": "920 MB",
                        "IsWHQL": "1",
                        "IsDC": "1",
                        "IsCRD": "1"
                      }
                    },
                    {
                      "downloadInfo": {
                        "ID": "280034",
                        "Name": "GeForce%20Security%20Update%20Driver",
                        "Version": "582.78",
                        "ReleaseDateTime": "Wed Sep 30, 2026",
                        "DownloadURL": "https://de.download.nvidia.com/Windows/582.78/582.78-desktop-win10-win11-64bit-international-dch-whql.exe",
                        "DownloadURLFileSize": "912.74 MB",
                        "IsWHQL": "1",
                        "IsDC": "1",
                        "IsCRD": "0"
                      }
                    }
                  ]
                }
                """);
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverCatalogService(httpClient, logger, TimeSpan.Zero);

        DriverLookupResult result = await service.LookupLatestDriverAsync(new DriverLookupRequest
        {
            ManualSeriesId = 101,
            ManualProductId = 817,
            ManualOsId = 57,
            Channel = NvidiaDriverChannel.GameReady
        });

        Assert.True(result.Succeeded);
        Assert.Equal("582.78", result.LatestVersion);
        Assert.Equal("de.download.nvidia.com", result.DownloadHost);
        Assert.True(result.IsDch);
        Assert.Equal(3, ajaxUrls.Count); // primary + 1 transient retry + 1 relaxed fallback
        Assert.DoesNotContain("upCRD=", ajaxUrls[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task LookupLatestDriverAsync_RetriesOnceOnTransientEmptyResponse()
    {
        int ajaxAttempts = 0;
        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("TypeID=4", StringComparison.Ordinal)) return XmlResponse(OsXml);

            ajaxAttempts++;
            if (ajaxAttempts == 1)
            {
                return JsonResponse("""{ "Success": "0", "IDS": [] }""");
            }

            return JsonResponse("""
                {
                  "Success": "3",
                  "IDS": [
                    {
                      "downloadInfo": {
                        "ID": "300001",
                        "Name": "NVIDIA%20Studio%20Driver",
                        "Version": "621.47",
                        "DownloadURL": "https://us.download.nvidia.com/Windows/621.47/621.47-desktop-win10-win11-64bit-international-nsd-dch-whql.exe",
                        "DownloadURLFileSize": "950 MB",
                        "IsWHQL": "1",
                        "IsDC": "1",
                        "IsCRD": "1"
                      }
                    }
                  ]
                }
                """);
        });

        using var httpClient = new HttpClient(handler);
        var service = new NvidiaDriverCatalogService(httpClient, new DiagnosticLogger(), TimeSpan.Zero);

        DriverLookupResult result = await service.LookupLatestDriverAsync(new DriverLookupRequest
        {
            ManualSeriesId = 127,
            ManualProductId = 1015,
            ManualOsId = 135,
            Channel = NvidiaDriverChannel.Studio
        });

        Assert.True(result.Succeeded);
        Assert.Equal("621.47", result.LatestVersion);
        Assert.Equal(2, ajaxAttempts);
    }

    [Fact]
    public async Task LookupLatestDriverAsync_HandlesOfflineAndTimeoutGracefully()
    {
        var offlineHandler = new StubHttpMessageHandler(_ => throw new HttpRequestException("No network"));
        using var offlineClient = new HttpClient(offlineHandler);
        var offlineService = new NvidiaDriverCatalogService(offlineClient, new DiagnosticLogger());

        DriverLookupResult offlineResult = await offlineService.LookupLatestDriverAsync(new DriverLookupRequest
        {
            ManualSeriesId = 103,
            ManualProductId = 811,
            ManualOsId = 135
        });
        Assert.False(offlineResult.Succeeded);
        Assert.Equal("Offline", offlineResult.ErrorCode);

        var timeoutHandler = new StubHttpMessageHandler(_ => throw new TaskCanceledException("Timed out"));
        using var timeoutClient = new HttpClient(timeoutHandler);
        var timeoutService = new NvidiaDriverCatalogService(timeoutClient, new DiagnosticLogger());

        DriverLookupResult timeoutResult = await timeoutService.LookupLatestDriverAsync(new DriverLookupRequest
        {
            ManualSeriesId = 103,
            ManualProductId = 811,
            ManualOsId = 135
        });
        Assert.False(timeoutResult.Succeeded);
        Assert.Equal("Timeout", timeoutResult.ErrorCode);
    }

    [Fact]
    public async Task LookupLatestDriverAsync_BlocksUntrustedRedirectWithSecurityRejected()
    {
        var handler = new StubHttpMessageHandler(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://evil.example.com/api/lookup");
            return redirect;
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverCatalogService(httpClient, logger);

        DriverLookupResult result = await service.LookupLatestDriverAsync(new DriverLookupRequest
        {
            ManualSeriesId = 103,
            ManualProductId = 811,
            ManualOsId = 135
        });

        Assert.False(result.Succeeded);
        Assert.Equal("SecurityRejected", result.ErrorCode);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    private static HttpResponseMessage XmlResponse(string xml) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(xml, Encoding.UTF8, "application/xml")
        };

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
}

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_responder(request));
    }
}
