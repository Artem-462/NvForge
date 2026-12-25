using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;

namespace NvForge.Core.DriverCatalog;

public interface INvidiaDriverCatalogService
{
    Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductSeriesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductsForSeriesAsync(int seriesId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<NvidiaCatalogEntry>> GetOperatingSystemsAsync(CancellationToken cancellationToken = default);
    Task<DriverLookupResult> LookupLatestDriverAsync(DriverLookupRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Queries official NVIDIA driver catalog and AjaxDriverService endpoints on explicit user request,
/// caches lookup lists for the session, and validates returned URLs against NvidiaDownloadSecurityPolicy.
/// </summary>
public sealed class NvidiaDriverCatalogService : INvidiaDriverCatalogService, IDisposable
{
    private const string LogCategory = "DriverCatalog";
    private const string LookupBaseUrl = "https://www.nvidia.com/Download/API/lookupValueSearch.aspx";
    private const string AjaxDriverBaseUrl = "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php";

    private readonly HttpClient _httpClient;
    private readonly IDiagnosticLogger _logger;
    private readonly TimeSpan _transientRetryDelay;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private bool _disposed;

    private IReadOnlyList<NvidiaCatalogEntry>? _cachedSeries;
    private IReadOnlyList<NvidiaCatalogEntry>? _cachedOperatingSystems;
    private readonly ConcurrentDictionary<int, IReadOnlyList<NvidiaCatalogEntry>> _cachedProductsBySeries = new();

    public NvidiaDriverCatalogService(
        HttpClient httpClient,
        IDiagnosticLogger logger,
        TimeSpan? transientRetryDelay = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _transientRetryDelay = transientRetryDelay ?? TimeSpan.FromMilliseconds(200);
    }

    public async Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductSeriesAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedSeries is not null)
        {
            return _cachedSeries;
        }

        await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedSeries is not null)
            {
                return _cachedSeries;
            }

            string xml = await FetchStringAsync($"{LookupBaseUrl}?TypeID=2", cancellationToken).ConfigureAwait(false);
            IReadOnlyList<NvidiaCatalogEntry> parsed = ParseLookupValuesXml(xml);
            _cachedSeries = parsed;
            return parsed;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductsForSeriesAsync(
        int seriesId,
        CancellationToken cancellationToken = default)
    {
        if (seriesId <= 0)
        {
            return Array.Empty<NvidiaCatalogEntry>();
        }

        if (_cachedProductsBySeries.TryGetValue(seriesId, out IReadOnlyList<NvidiaCatalogEntry>? existing))
        {
            return existing;
        }

        await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedProductsBySeries.TryGetValue(seriesId, out existing))
            {
                return existing;
            }

            string url = $"{LookupBaseUrl}?TypeID=3&ParentID={seriesId.ToString(CultureInfo.InvariantCulture)}";
            string xml = await FetchStringAsync(url, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<NvidiaCatalogEntry> parsed = ParseLookupValuesXml(xml, defaultParentId: seriesId);
            _cachedProductsBySeries[seriesId] = parsed;
            return parsed;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<IReadOnlyList<NvidiaCatalogEntry>> GetOperatingSystemsAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedOperatingSystems is not null)
        {
            return _cachedOperatingSystems;
        }

        await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedOperatingSystems is not null)
            {
                return _cachedOperatingSystems;
            }

            string xml = await FetchStringAsync($"{LookupBaseUrl}?TypeID=4", cancellationToken).ConfigureAwait(false);
            IReadOnlyList<NvidiaCatalogEntry> parsed = ParseLookupValuesXml(xml);
            _cachedOperatingSystems = parsed;
            return parsed;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<DriverLookupResult> LookupLatestDriverAsync(
        DriverLookupRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string installedVersion = NvidiaCatalogMatcher.ResolveInstalledVersionString(
            !string.IsNullOrWhiteSpace(request.Gpu?.FormattedDriverVersion) &&
            !string.Equals(request.Gpu.FormattedDriverVersion, "Unknown", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(request.Gpu.FormattedDriverVersion, "N/A", StringComparison.OrdinalIgnoreCase)
                ? request.Gpu.FormattedDriverVersion
                : request.Gpu?.RawDriverVersion);

        bool hasManualPair = request.ManualSeriesId is > 0 && request.ManualProductId is > 0;
        if (!hasManualPair && (request.Gpu is null || !request.Gpu.IsDetected || !request.Gpu.IsNvidia))
        {
            return new DriverLookupResult
            {
                Succeeded = false,
                RequiresManualSelection = true,
                ErrorCode = "NoNvidiaGpu",
                ErrorMessage = "No NVIDIA GPU detected for automatic catalog matching. Use manual selection.",
                InstalledVersion = installedVersion,
                Channel = request.Channel
            };
        }

        try
        {
            IReadOnlyList<NvidiaCatalogEntry> osList = await GetOperatingSystemsAsync(cancellationToken).ConfigureAwait(false);

            int seriesId;
            string? seriesName = request.ManualSeriesName;
            int productId;
            string? productName = request.ManualProductName;
            int? osId = request.ManualOsId;
            string? osName = null;

            if (osId is > 0)
            {
                osName = osList.FirstOrDefault(o => o.Id == osId.Value)?.Name;
            }
            else
            {
                NvidiaCatalogEntry? matchedOs = NvidiaCatalogMatcher.MatchOperatingSystem(request.Windows, osList);
                if (matchedOs is null)
                {
                    return new DriverLookupResult
                    {
                        Succeeded = false,
                        RequiresManualSelection = true,
                        ErrorCode = "AutoMatchFailed",
                        ErrorMessage = "Unable to match Windows OS version in the NVIDIA catalog.",
                        InstalledVersion = installedVersion,
                        Channel = request.Channel
                    };
                }

                osId = matchedOs.Id;
                osName = matchedOs.Name;
            }

            if (hasManualPair)
            {
                seriesId = request.ManualSeriesId!.Value;
                productId = request.ManualProductId!.Value;
                _logger.LogInfo(
                    LogCategory,
                    $"Querying NVIDIA catalog using manual selection (psid={seriesId}, pfid={productId}, osID={osId}, channel={request.Channel}).");
            }
            else
            {
                IReadOnlyList<NvidiaCatalogEntry> seriesList = await GetProductSeriesAsync(cancellationToken).ConfigureAwait(false);
                NvidiaCatalogEntry? matchedSeries = NvidiaCatalogMatcher.MatchSeries(request.Gpu!.Name, seriesList);
                if (matchedSeries is null)
                {
                    _logger.LogWarning(
                        LogCategory,
                        $"Automatic series match failed for GPU '{request.Gpu.Name}'. Falling back to manual selection.");
                    return new DriverLookupResult
                    {
                        Succeeded = false,
                        RequiresManualSelection = true,
                        ErrorCode = "AutoMatchFailed",
                        ErrorMessage = $"Automatic GPU series match failed for '{request.Gpu.Name}'. Please select your GPU manually.",
                        InstalledVersion = installedVersion,
                        Channel = request.Channel,
                        MatchedOsId = osId,
                        MatchedOsName = osName
                    };
                }

                IReadOnlyList<NvidiaCatalogEntry> products = await GetProductsForSeriesAsync(matchedSeries.Id, cancellationToken).ConfigureAwait(false);
                NvidiaCatalogEntry? matchedProduct = NvidiaCatalogMatcher.MatchProduct(request.Gpu.Name, products);
                if (matchedProduct is null)
                {
                    _logger.LogWarning(
                        LogCategory,
                        $"Automatic product match failed for '{request.Gpu.Name}' within series '{matchedSeries.Name}'.");
                    return new DriverLookupResult
                    {
                        Succeeded = false,
                        RequiresManualSelection = true,
                        ErrorCode = "AutoMatchFailed",
                        ErrorMessage = $"Automatic GPU model match failed for '{request.Gpu.Name}'. Please select your GPU manually.",
                        InstalledVersion = installedVersion,
                        Channel = request.Channel,
                        MatchedSeriesId = matchedSeries.Id,
                        MatchedSeriesName = matchedSeries.Name,
                        MatchedOsId = osId,
                        MatchedOsName = osName
                    };
                }

                seriesId = matchedSeries.Id;
                seriesName = matchedSeries.Name;
                productId = matchedProduct.Id;
                productName = matchedProduct.Name;

                _logger.LogInfo(
                    LogCategory,
                    $"Matched '{request.Gpu.Name}' -> {seriesName} ({seriesId}) / {productName} ({productId}), OS={osName} ({osId}).");
            }

            string searchUrl = BuildDriverSearchUrl(seriesId, productId, osId.Value, request.Channel);
            (int httpStatus, string json) = await FetchStringWithStatusAsync(searchUrl, cancellationToken).ConfigureAwait(false);

            DriverLookupResult result = ParseDriverSearchResponse(
                json,
                httpStatus,
                request.Channel,
                installedVersion,
                seriesId,
                seriesName,
                productId,
                productName,
                osId.Value,
                osName,
                isRelaxedFallback: false);

            // Retry once on transient empty Success == 0 responses (known NVIDIA AJAX quirk).
            if (!result.Succeeded && result.NoDriverFoundForChannel)
            {
                if (_transientRetryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_transientRetryDelay, cancellationToken).ConfigureAwait(false);
                }

                (httpStatus, json) = await FetchStringWithStatusAsync(searchUrl, cancellationToken).ConfigureAwait(false);
                result = ParseDriverSearchResponse(
                    json,
                    httpStatus,
                    request.Channel,
                    installedVersion,
                    seriesId,
                    seriesName,
                    productId,
                    productName,
                    osId.Value,
                    osName,
                    isRelaxedFallback: false);
            }

            // Relaxed fallback for Game Ready / Legacy Security branches when strict upCRD=0 returns empty.
            if (!result.Succeeded && result.NoDriverFoundForChannel && request.Channel == NvidiaDriverChannel.GameReady)
            {
                string relaxedUrl = BuildRelaxedDriverSearchUrl(seriesId, productId, osId.Value);
                _logger.LogInfo(
                    LogCategory,
                    $"Strict GameReady query returned empty for psid={seriesId}, pfid={productId}, osID={osId}; retrying with relaxed query.");

                (httpStatus, json) = await FetchStringWithStatusAsync(relaxedUrl, cancellationToken).ConfigureAwait(false);
                result = ParseDriverSearchResponse(
                    json,
                    httpStatus,
                    request.Channel,
                    installedVersion,
                    seriesId,
                    seriesName,
                    productId,
                    productName,
                    osId.Value,
                    osName,
                    isRelaxedFallback: true);
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            _logger.LogWarning(LogCategory, "NVIDIA driver catalog request timed out.");
            return new DriverLookupResult
            {
                Succeeded = false,
                ErrorCode = "Timeout",
                ErrorMessage = "NVIDIA driver catalog request timed out.",
                InstalledVersion = installedVersion,
                Channel = request.Channel
            };
        }
        catch (CatalogRedirectSecurityException ex)
        {
            _logger.LogError(LogCategory, $"[SECURITY] Rejected NVIDIA catalog redirect: {ex.Message}");
            return new DriverLookupResult
            {
                Succeeded = false,
                ErrorCode = "SecurityRejected",
                ErrorMessage = ex.Message,
                InstalledVersion = installedVersion,
                Channel = request.Channel
            };
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(LogCategory, $"Unable to reach NVIDIA driver catalog: {ex.Message}");
            return new DriverLookupResult
            {
                Succeeded = false,
                ErrorCode = "Offline",
                ErrorMessage = $"Unable to reach NVIDIA driver catalog: {ex.Message}",
                InstalledVersion = installedVersion,
                Channel = request.Channel
            };
        }
        catch (Exception ex) when (ex is XmlException or JsonException)
        {
            _logger.LogError(LogCategory, $"Invalid NVIDIA catalog response format: {ex.Message}");
            return new DriverLookupResult
            {
                Succeeded = false,
                ErrorCode = "InvalidResponse",
                ErrorMessage = $"Unexpected NVIDIA catalog response format: {ex.Message}",
                InstalledVersion = installedVersion,
                Channel = request.Channel
            };
        }
    }

    public static string BuildDriverSearchUrl(int seriesId, int productId, int osId, NvidiaDriverChannel channel)
    {
        int upCrd = channel == NvidiaDriverChannel.Studio ? 1 : 0;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{AjaxDriverBaseUrl}?func=DriverManualLookup&psid={seriesId}&pfid={productId}&osID={osId}&languageCode=1033&beta=0&isWHQL=1&dch=1&upCRD={upCrd}&sort1=0&numberOfResults=3");
    }

    public static string BuildRelaxedDriverSearchUrl(int seriesId, int productId, int osId)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{AjaxDriverBaseUrl}?func=DriverManualLookup&psid={seriesId}&pfid={productId}&osID={osId}&languageCode=1033&isWHQL=1&dch=1&sort1=0&numberOfResults=5");
    }

    public static IReadOnlyList<NvidiaCatalogEntry> ParseLookupValuesXml(string xml, int? defaultParentId = null)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return Array.Empty<NvidiaCatalogEntry>();
        }

        var xmlSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        };
        using var stringReader = new StringReader(xml);
        using var xmlReader = XmlReader.Create(stringReader, xmlSettings);
        XDocument doc = XDocument.Load(xmlReader);
        var entries = new List<NvidiaCatalogEntry>();
        var seenIds = new HashSet<int>();

        foreach (XElement element in doc.Descendants("LookupValue"))
        {
            string? name = element.Element("Name")?.Value?.Trim();
            string? valueText = element.Element("Value")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(name) ||
                !int.TryParse(valueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ||
                id <= 0)
            {
                continue;
            }

            int? parentId = defaultParentId;
            string? parentAttr = element.Attribute("ParentID")?.Value?.Trim();
            if (int.TryParse(parentAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedParent) &&
                parsedParent > 0)
            {
                parentId = parsedParent;
            }

            if (seenIds.Add(id))
            {
                entries.Add(new NvidiaCatalogEntry(id, name, parentId));
            }
        }

        return entries;
    }

    private DriverLookupResult ParseDriverSearchResponse(
        string json,
        int httpStatus,
        NvidiaDriverChannel channel,
        string installedVersion,
        int seriesId,
        string? seriesName,
        int productId,
        string? productName,
        int osId,
        string? osName,
        bool isRelaxedFallback)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        string rawSuccess = GetStringProperty(root, "Success");
        int successCount = GetSuccessCount(root);
        int idsLength = root.TryGetProperty("IDS", out JsonElement idsElement) &&
                        idsElement.ValueKind == JsonValueKind.Array
            ? idsElement.GetArrayLength()
            : 0;

        if (successCount <= 0 || idsLength == 0)
        {
            _logger.LogInfo(
                LogCategory,
                $"No driver found in NVIDIA catalog for channel {channel} (psid={seriesId}, pfid={productId}, osID={osId}, HTTP={httpStatus}, Success='{rawSuccess}', IDS={idsLength}, relaxed={isRelaxedFallback}).");

            return CreateNoDriverResult(
                channel,
                installedVersion,
                seriesId,
                seriesName,
                productId,
                productName,
                osId,
                osName);
        }

        string? securityRejectReason = null;
        string? securityRejectedUrl = null;
        int channelFilteredCount = 0;

        foreach (JsonElement item in idsElement.EnumerateArray())
        {
            if (!item.TryGetProperty("downloadInfo", out JsonElement downloadInfo) ||
                downloadInfo.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string rawDownloadUrl = GetStringProperty(downloadInfo, "DownloadURL");
            string latestVersion = GetStringProperty(downloadInfo, "Version");
            if (string.IsNullOrWhiteSpace(rawDownloadUrl) || string.IsNullOrWhiteSpace(latestVersion))
            {
                continue;
            }

            string driverName = Uri.UnescapeDataString(GetStringProperty(downloadInfo, "Name"));
            bool isStudioEntry = IsStudioDriverEntry(downloadInfo, driverName, rawDownloadUrl);

            if (channel == NvidiaDriverChannel.GameReady && isStudioEntry)
            {
                channelFilteredCount++;
                continue;
            }

            if (channel == NvidiaDriverChannel.Studio && !isStudioEntry)
            {
                channelFilteredCount++;
                continue;
            }

            SecurityValidationResult downloadCheck = NvidiaDownloadSecurityPolicy.ValidateDownloadUrl(rawDownloadUrl);
            if (!downloadCheck.IsValid || downloadCheck.ValidatedUri is null)
            {
                securityRejectedUrl = rawDownloadUrl;
                securityRejectReason = downloadCheck.FailureReason;
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] Rejected NVIDIA catalog download URL '{rawDownloadUrl}': {downloadCheck.FailureReason}");
                continue;
            }

            FileNameValidationResult fileNameCheck = NvidiaDownloadSecurityPolicy.ExtractAndValidateFileNameFromUrl(downloadCheck.ValidatedUri);
            if (!fileNameCheck.IsValid || string.IsNullOrEmpty(fileNameCheck.ValidatedFileName))
            {
                securityRejectedUrl = downloadCheck.ValidatedUri.AbsoluteUri;
                securityRejectReason = fileNameCheck.FailureReason;
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] Rejected installer filename from URL '{downloadCheck.ValidatedUri}': {fileNameCheck.FailureReason}");
                continue;
            }

            string? releaseNotesUrl = ResolveVerifiedReleaseNotesUrl(downloadInfo);

            string releaseDate = GetStringProperty(downloadInfo, "ReleaseDateTime");
            string fileSize = GetStringProperty(downloadInfo, "DownloadURLFileSize");
            bool isWhql = IsFlagEnabled(downloadInfo, "IsWHQL");
            bool isDch = IsFlagEnabled(downloadInfo, "IsDC") ||
                         IsFlagEnabled(downloadInfo, "IsDCH") ||
                         fileNameCheck.ValidatedFileName.Contains("-dch-", StringComparison.OrdinalIgnoreCase);

            (DriverComparisonStatus cmpStatus, string cmpSummary) =
                NvidiaCatalogMatcher.EvaluateComparison(installedVersion, latestVersion);

            _logger.LogInfo(
                LogCategory,
                $"Found official NVIDIA driver {latestVersion} ({channel}, {fileSize}) on '{downloadCheck.ValidatedUri.Host}'. Status: {cmpSummary}");

            return new DriverLookupResult
            {
                Succeeded = true,
                LatestVersion = latestVersion,
                InstalledVersion = installedVersion,
                ReleaseDate = releaseDate,
                FileSizeDisplay = fileSize,
                Channel = channel,
                IsWhql = isWhql,
                IsDch = isDch,
                DriverName = driverName,
                DownloadUrl = downloadCheck.ValidatedUri.AbsoluteUri,
                DownloadHost = downloadCheck.ValidatedUri.Host,
                SuggestedFileName = fileNameCheck.ValidatedFileName,
                ReleaseNotesUrl = releaseNotesUrl,
                MatchedSeriesId = seriesId,
                MatchedSeriesName = seriesName,
                MatchedProductId = productId,
                MatchedProductName = productName,
                MatchedOsId = osId,
                MatchedOsName = osName,
                ComparisonStatus = cmpStatus,
                ComparisonSummary = cmpSummary,
                CheckedAtUtc = DateTime.UtcNow
            };
        }

        if (!string.IsNullOrWhiteSpace(securityRejectReason))
        {
            return new DriverLookupResult
            {
                Succeeded = false,
                ErrorCode = "SecurityRejected",
                ErrorMessage = $"Security policy rejected download URL '{securityRejectedUrl}': {securityRejectReason}",
                InstalledVersion = installedVersion,
                Channel = channel
            };
        }

        _logger.LogInfo(
            LogCategory,
            $"No matching driver entry remained for channel {channel} (psid={seriesId}, pfid={productId}, osID={osId}, HTTP={httpStatus}, Success='{rawSuccess}', IDS={idsLength}, channelFiltered={channelFilteredCount}, relaxed={isRelaxedFallback}).");

        return CreateNoDriverResult(
            channel,
            installedVersion,
            seriesId,
            seriesName,
            productId,
            productName,
            osId,
            osName);
    }

    private static DriverLookupResult CreateNoDriverResult(
        NvidiaDriverChannel channel,
        string installedVersion,
        int seriesId,
        string? seriesName,
        int productId,
        string? productName,
        int osId,
        string? osName) => new()
        {
            Succeeded = false,
            NoDriverFoundForChannel = true,
            ErrorCode = "NoDriverForChannel",
            ErrorMessage = $"No {channel} driver was returned by NVIDIA for the selected GPU and OS.",
            InstalledVersion = installedVersion,
            Channel = channel,
            MatchedSeriesId = seriesId,
            MatchedSeriesName = seriesName,
            MatchedProductId = productId,
            MatchedProductName = productName,
            MatchedOsId = osId,
            MatchedOsName = osName
        };

    private static bool IsStudioDriverEntry(JsonElement downloadInfo, string driverName, string downloadUrl)
    {
        if (IsFlagEnabled(downloadInfo, "IsCRD"))
        {
            return true;
        }

        if (driverName.Contains("Studio", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return downloadUrl.Contains("-nsd-", StringComparison.OrdinalIgnoreCase);
    }

    private string? ResolveVerifiedReleaseNotesUrl(JsonElement downloadInfo)
    {
        string rawDetailsUrl = GetStringProperty(downloadInfo, "DetailsURL");
        if (string.IsNullOrWhiteSpace(rawDetailsUrl))
        {
            string driverId = GetStringProperty(downloadInfo, "ID");
            if (!string.IsNullOrWhiteSpace(driverId) && driverId.All(char.IsDigit))
            {
                rawDetailsUrl = $"https://www.nvidia.com/en-us/drivers/details/{driverId}/";
            }
        }
        else if (rawDetailsUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            rawDetailsUrl = "https://" + rawDetailsUrl["http://".Length..];
        }

        if (string.IsNullOrWhiteSpace(rawDetailsUrl))
        {
            return null;
        }

        SecurityValidationResult notesCheck = NvidiaDownloadSecurityPolicy.ValidateReleaseNotesUrl(rawDetailsUrl);
        if (!notesCheck.IsValid || notesCheck.ValidatedUri is null)
        {
            _logger.LogWarning(
                LogCategory,
                $"[SECURITY] Ignored untrusted release notes URL '{rawDetailsUrl}': {notesCheck.FailureReason}");
            return null;
        }

        return notesCheck.ValidatedUri.AbsoluteUri;
    }

    private async Task<string> FetchStringAsync(string url, CancellationToken cancellationToken)
    {
        (_, string body) = await FetchStringWithStatusAsync(url, cancellationToken).ConfigureAwait(false);
        return body;
    }

    private async Task<(int StatusCode, string Body)> FetchStringWithStatusAsync(string url, CancellationToken cancellationToken)
    {
        SecurityValidationResult initialCheck = NvidiaDownloadSecurityPolicy.ValidateCatalogUrl(url);
        if (!initialCheck.IsValid || initialCheck.ValidatedUri is null)
        {
            throw new CatalogRedirectSecurityException(initialCheck.FailureReason ?? "Untrusted NVIDIA catalog URL.");
        }

        SafeHttpHelper.SafeHttpSendResult sendResult = await SafeHttpHelper.SendWithValidatedRedirectsAsync(
            _httpClient,
            initialCheck.ValidatedUri,
            (currentUri, location) =>
            {
                SecurityValidationResult check = NvidiaDownloadSecurityPolicy.ValidateCatalogRedirect(currentUri, location);
                return (check.IsValid, check.ValidatedUri, check.FailureReason);
            },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken,
            requestTimeout: TimeSpan.FromSeconds(15)).ConfigureAwait(false);

        if (sendResult.SecurityFailureReason is not null)
        {
            throw new CatalogRedirectSecurityException(sendResult.SecurityFailureReason);
        }

        if (sendResult.TooManyRedirects || sendResult.Response is null)
        {
            throw new HttpRequestException("Too many HTTP redirects while querying NVIDIA catalog.");
        }

        using HttpResponseMessage response = sendResult.Response;
        response.EnsureSuccessStatusCode();
        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        string body = await response.Content.ReadAsStringAsync(readTimeoutCts.Token).ConfigureAwait(false);
        return ((int)response.StatusCode, body);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cacheLock.Dispose();
    }

    private sealed class CatalogRedirectSecurityException(string message) : Exception(message);

    private static int GetSuccessCount(JsonElement root)
    {
        if (!root.TryGetProperty("Success", out JsonElement prop))
        {
            return 0;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String when int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => parsed,
            JsonValueKind.String when string.Equals(prop.GetString(), "true", StringComparison.OrdinalIgnoreCase) => 1,
            JsonValueKind.Number when prop.TryGetInt32(out int num) => num,
            JsonValueKind.True => 1,
            _ => 0
        };
    }

    private static bool IsFlagEnabled(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
        {
            return false;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => string.Equals(prop.GetString(), "1", StringComparison.Ordinal) ||
                                    string.Equals(prop.GetString(), "true", StringComparison.OrdinalIgnoreCase),
            JsonValueKind.Number => prop.TryGetInt32(out int num) && num == 1,
            JsonValueKind.True => true,
            _ => false
        };
    }

    private static string GetStringProperty(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
        {
            return string.Empty;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => prop.GetRawText(),
            _ => string.Empty
        };
    }
}
