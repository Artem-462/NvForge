using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;

namespace NvForge.Core.Updates;

public sealed record AppUpdateUrlValidationResult(
    bool IsValid,
    Uri? ValidatedUri = null,
    string? FailureReason = null);

/// <summary>
/// Queries the official NvForge GitHub Releases API only when invoked explicitly by the user.
/// Enforces HTTPS host validation, rate-limit handling, and semantic version comparison.
/// </summary>
public sealed class AppUpdateService : IAppUpdateService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/Artem-462/NvForge/releases/latest";
    public const string AllowedApiHost = "api.github.com";
    public const string AllowedApiPathPrefix = "/repos/Artem-462/NvForge/";
    public const string AllowedReleaseHost = "github.com";
    public const string AllowedReleasePathPrefix = "/Artem-462/NvForge/releases/";

    private const string LogCategory = "AppUpdates";
    private const int MaxSummaryLength = 260;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _httpClient;
    private readonly IDiagnosticLogger _logger;
    private readonly string _currentVersion;

    public AppUpdateService(
        HttpClient httpClient,
        IDiagnosticLogger logger,
        string? currentVersion = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _currentVersion = AppVersionInfo.NormalizeVersionString(currentVersion) ?? AppVersionInfo.Current;
    }

    public static AppUpdateUrlValidationResult ValidateApiUrl(string? url) =>
        ValidateHttpsHostAndPrefix(url, AllowedApiHost, AllowedApiPathPrefix, "API");

    public static AppUpdateUrlValidationResult ValidateApiRedirect(Uri currentUri, Uri? locationHeader)
    {
        ArgumentNullException.ThrowIfNull(currentUri);

        if (locationHeader is null)
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: "Redirect Location header is missing.");
        }

        Uri resolved;
        try
        {
            resolved = locationHeader.IsAbsoluteUri
                ? locationHeader
                : new Uri(currentUri, locationHeader);
        }
        catch (UriFormatException ex)
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"Malformed redirect target: {ex.Message}");
        }

        return ValidateApiUrl(resolved.AbsoluteUri);
    }

    public static AppUpdateUrlValidationResult ValidateReleasePageUrl(string? url) =>
        ValidateHttpsHostAndPrefix(url, AllowedReleaseHost, AllowedReleasePathPrefix, "release page");

    /// <summary>
    /// Compares two semantic version strings (ignoring leading 'v' and '+metadata' suffixes).
    /// Returns negative if left &lt; right, zero if equal, positive if left &gt; right.
    /// </summary>
    public static int CompareSemanticVersions(string? leftVersion, string? rightVersion)
    {
        ParsedVersion left = ParseVersion(leftVersion);
        ParsedVersion right = ParseVersion(rightVersion);

        int maxCoreLength = Math.Max(left.CoreSegments.Length, right.CoreSegments.Length);
        for (int i = 0; i < maxCoreLength; i++)
        {
            int l = i < left.CoreSegments.Length ? left.CoreSegments[i] : 0;
            int r = i < right.CoreSegments.Length ? right.CoreSegments[i] : 0;
            int cmp = l.CompareTo(r);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        if (string.IsNullOrEmpty(left.Prerelease) && string.IsNullOrEmpty(right.Prerelease))
        {
            return 0;
        }

        // Stable release is newer than a prerelease sharing the same core version.
        if (string.IsNullOrEmpty(left.Prerelease))
        {
            return 1;
        }

        if (string.IsNullOrEmpty(right.Prerelease))
        {
            return -1;
        }

        return ComparePrereleaseIdentifiers(left.Prerelease, right.Prerelease);
    }

    private static int ComparePrereleaseIdentifiers(string left, string right)
    {
        string[] leftParts = left.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] rightParts = right.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int common = Math.Min(leftParts.Length, rightParts.Length);

        for (int i = 0; i < common; i++)
        {
            bool leftIsNum = int.TryParse(leftParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int leftNum);
            bool rightIsNum = int.TryParse(rightParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int rightNum);

            if (leftIsNum && rightIsNum)
            {
                int numCmp = leftNum.CompareTo(rightNum);
                if (numCmp != 0)
                {
                    return numCmp;
                }
            }
            else if (leftIsNum != rightIsNum)
            {
                // SemVer 2.0.0: numeric identifiers always have lower precedence than non-numeric identifiers.
                return leftIsNum ? -1 : 1;
            }
            else
            {
                int textCmp = string.Compare(leftParts[i], rightParts[i], StringComparison.OrdinalIgnoreCase);
                if (textCmp != 0)
                {
                    return textCmp;
                }
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        AppUpdateUrlValidationResult apiCheck = ValidateApiUrl(LatestReleaseApiUrl);
        if (!apiCheck.IsValid || apiCheck.ValidatedUri is null)
        {
            _logger.LogError(LogCategory, $"[SECURITY] Rejected update API URL: {apiCheck.FailureReason}");
            return new AppUpdateCheckResult
            {
                Succeeded = false,
                BlockedBySecurity = true,
                CurrentVersion = _currentVersion,
                ErrorLocalizationKey = "About_UpdateSecurityError",
                ErrorMessage = apiCheck.FailureReason ?? "Invalid update API URL."
            };
        }

        _logger.LogInfo(LogCategory, $"Checking GitHub Releases for updates (current v{_currentVersion})...");

        try
        {
            SafeHttpHelper.SafeHttpSendResult sendResult = await SafeHttpHelper.SendWithValidatedRedirectsAsync(
                _httpClient,
                apiCheck.ValidatedUri,
                (currentUri, location) =>
                {
                    AppUpdateUrlValidationResult check = ValidateApiRedirect(currentUri, location);
                    return (check.IsValid, check.ValidatedUri, check.FailureReason);
                },
                HttpCompletionOption.ResponseContentRead,
                cancellationToken,
                configureRequest: req =>
                {
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                    req.Headers.UserAgent.ParseAdd($"NvForge/{_currentVersion}");
                },
                requestTimeout: RequestTimeout).ConfigureAwait(false);

            if (sendResult.SecurityFailureReason is not null)
            {
                _logger.LogError(LogCategory, $"[SECURITY] Blocked update API redirect: {sendResult.SecurityFailureReason}");
                return new AppUpdateCheckResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    CurrentVersion = _currentVersion,
                    ErrorLocalizationKey = "About_UpdateSecurityError",
                    ErrorMessage = sendResult.SecurityFailureReason
                };
            }

            if (sendResult.TooManyRedirects || sendResult.Response is null)
            {
                const string msg = "Too many HTTP redirects while checking GitHub Releases.";
                _logger.LogWarning(LogCategory, msg);
                return new AppUpdateCheckResult
                {
                    Succeeded = false,
                    CurrentVersion = _currentVersion,
                    ErrorLocalizationKey = "About_UpdateGenericError",
                    ErrorMessage = msg
                };
            }

            using HttpResponseMessage response = sendResult.Response;

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                string msg = $"GitHub API rate limit reached (HTTP {(int)response.StatusCode}).";
                _logger.LogWarning(LogCategory, msg);
                return new AppUpdateCheckResult
                {
                    Succeeded = false,
                    IsRateLimited = true,
                    CurrentVersion = _currentVersion,
                    ErrorLocalizationKey = "About_UpdateRateLimited",
                    ErrorMessage = msg
                };
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                const string msg = "No published GitHub release was found.";
                _logger.LogInfo(LogCategory, msg);
                return new AppUpdateCheckResult
                {
                    Succeeded = false,
                    CurrentVersion = _currentVersion,
                    ErrorLocalizationKey = "About_UpdateNoReleases",
                    ErrorMessage = msg
                };
            }

            if (!response.IsSuccessStatusCode)
            {
                string msg = $"GitHub Releases check failed with HTTP {(int)response.StatusCode}.";
                _logger.LogWarning(LogCategory, msg);
                return new AppUpdateCheckResult
                {
                    Succeeded = false,
                    CurrentVersion = _currentVersion,
                    ErrorLocalizationKey = "About_UpdateGenericError",
                    ErrorMessage = msg
                };
            }

            using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readTimeoutCts.CancelAfter(RequestTimeout);
            string json = await response.Content.ReadAsStringAsync(readTimeoutCts.Token).ConfigureAwait(false);
            return ParseReleasePayload(json);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            const string msg = "Update check timed out after 15 seconds.";
            _logger.LogWarning(LogCategory, msg);
            return new AppUpdateCheckResult
            {
                Succeeded = false,
                IsTimeout = true,
                CurrentVersion = _currentVersion,
                ErrorLocalizationKey = "About_UpdateTimeout",
                ErrorMessage = msg
            };
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(LogCategory, $"Update check failed (network): {ex.Message}");
            return new AppUpdateCheckResult
            {
                Succeeded = false,
                CurrentVersion = _currentVersion,
                ErrorLocalizationKey = "About_UpdateOfflineError",
                ErrorMessage = ex.Message
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(LogCategory, $"Update check failed: {ex.Message}");
            return new AppUpdateCheckResult
            {
                Succeeded = false,
                CurrentVersion = _currentVersion,
                ErrorLocalizationKey = "About_UpdateGenericError",
                ErrorMessage = ex.Message
            };
        }
    }

    private AppUpdateCheckResult ParseReleasePayload(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return BuildParseError("GitHub release payload is not a JSON object.");
            }

            bool isDraft = root.TryGetProperty("draft", out JsonElement draftProp) &&
                           draftProp.ValueKind == JsonValueKind.True;
            bool isPrerelease = root.TryGetProperty("prerelease", out JsonElement preProp) &&
                                preProp.ValueKind == JsonValueKind.True;

            if (isDraft || isPrerelease)
            {
                _logger.LogInfo(LogCategory, "Latest GitHub release entry is a draft or prerelease; ignoring.");
                return new AppUpdateCheckResult
                {
                    Succeeded = true,
                    IsUpToDate = true,
                    IsUpdateAvailable = false,
                    CurrentVersion = _currentVersion,
                    LatestVersion = _currentVersion,
                    ReleaseTag = $"v{_currentVersion}"
                };
            }

            string rawTag = GetStringProperty(root, "tag_name");
            string? normalizedLatest = AppVersionInfo.NormalizeVersionString(rawTag);
            if (string.IsNullOrWhiteSpace(normalizedLatest))
            {
                return BuildParseError("Missing or empty tag_name in GitHub release response.");
            }

            string htmlUrl = GetStringProperty(root, "html_url");
            AppUpdateUrlValidationResult releaseUrlCheck = ValidateReleasePageUrl(htmlUrl);
            if (!releaseUrlCheck.IsValid || releaseUrlCheck.ValidatedUri is null)
            {
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] Rejected release URL '{htmlUrl}': {releaseUrlCheck.FailureReason}");
                return new AppUpdateCheckResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    CurrentVersion = _currentVersion,
                    ErrorLocalizationKey = "About_UpdateSecurityError",
                    ErrorMessage = releaseUrlCheck.FailureReason ?? "Untrusted release page URL."
                };
            }

            DateTimeOffset? publishedAt = null;
            string publishedRaw = GetStringProperty(root, "published_at");
            if (DateTimeOffset.TryParse(publishedRaw, out DateTimeOffset parsedDate))
            {
                publishedAt = parsedDate.ToUniversalTime();
            }

            string body = GetStringProperty(root, "body");
            string summary = ExtractConciseSummary(body);

            int comparison = CompareSemanticVersions(_currentVersion, normalizedLatest);
            bool updateAvailable = comparison < 0;

            _logger.LogInfo(
                LogCategory,
                updateAvailable
                    ? $"Update available: v{normalizedLatest} (current v{_currentVersion})."
                    : $"NvForge is up to date (current v{_currentVersion}, latest v{normalizedLatest}).");

            return new AppUpdateCheckResult
            {
                Succeeded = true,
                IsUpdateAvailable = updateAvailable,
                IsUpToDate = !updateAvailable,
                CurrentVersion = _currentVersion,
                LatestVersion = normalizedLatest,
                ReleaseTag = rawTag,
                ReleaseUrl = releaseUrlCheck.ValidatedUri.AbsoluteUri,
                PublishedAtUtc = publishedAt,
                ReleaseSummary = summary
            };
        }
        catch (JsonException ex)
        {
            return BuildParseError($"Invalid JSON from GitHub Releases API: {ex.Message}");
        }
    }

    private AppUpdateCheckResult BuildParseError(string detail)
    {
        _logger.LogWarning(LogCategory, detail);
        return new AppUpdateCheckResult
        {
            Succeeded = false,
            CurrentVersion = _currentVersion,
            ErrorLocalizationKey = "About_UpdateParseError",
            ErrorMessage = detail
        };
    }

    private static string ExtractConciseSummary(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        var lines = new List<string>(3);
        foreach (string rawLine in body.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            trimmed = trimmed.TrimStart('#', '-', '*', ' ').Trim();
            if (string.IsNullOrWhiteSpace(trimmed) ||
                trimmed.StartsWith("![", StringComparison.Ordinal) ||
                trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                continue;
            }

            lines.Add(trimmed);
            if (lines.Count >= 3)
            {
                break;
            }
        }

        if (lines.Count == 0)
        {
            return string.Empty;
        }

        string combined = string.Join(" | ", lines)
            .Replace("**", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal);
        return combined.Length <= MaxSummaryLength
            ? combined
            : combined[..(MaxSummaryLength - 3)].TrimEnd() + "...";
    }

    private static AppUpdateUrlValidationResult ValidateHttpsHostAndPrefix(
        string? url,
        string allowedHost,
        string allowedPathPrefix,
        string urlKind)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"Empty {urlKind} URL.");
        }

        foreach (char c in url)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return new AppUpdateUrlValidationResult(false, FailureReason: $"Invalid whitespace or control character in {urlKind} URL.");
            }
        }

        if (SafeHttpHelper.ContainsPathTraversal(url, forbidBackslash: true))
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"Path traversal rejected in {urlKind} URL.");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"Malformed {urlKind} URL.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"Non-HTTPS scheme '{uri.Scheme}' rejected for {urlKind} URL.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Authority.Contains('@', StringComparison.Ordinal))
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"Userinfo (@) is prohibited in {urlKind} URL.");
        }

        if (uri.HostNameType != UriHostNameType.Dns || IPAddress.TryParse(uri.Host, out _))
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"IP address or non-DNS host rejected for {urlKind} URL.");
        }

        if (!uri.IsDefaultPort || uri.Port != 443)
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"Non-standard port {uri.Port} rejected for {urlKind} URL.");
        }

        if (!string.Equals(uri.Host, allowedHost, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.IdnHost, allowedHost, StringComparison.OrdinalIgnoreCase))
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"Host '{uri.Host}' is not allowed for {urlKind} URL.");
        }

        if (SafeHttpHelper.ContainsPathTraversal(uri.AbsolutePath, forbidBackslash: true))
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"Path traversal rejected in {urlKind} URL.");
        }

        if (!uri.AbsolutePath.StartsWith(allowedPathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new AppUpdateUrlValidationResult(false, FailureReason: $"Path '{uri.AbsolutePath}' is outside '{allowedPathPrefix}'.");
        }

        return new AppUpdateUrlValidationResult(true, uri);
    }

    private static string GetStringProperty(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString()?.Trim() ?? string.Empty;
        }

        return string.Empty;
    }

    private static ParsedVersion ParseVersion(string? rawVersion)
    {
        string normalized = AppVersionInfo.NormalizeVersionString(rawVersion) ?? "0.0.0";
        string prerelease = string.Empty;

        int dashIndex = normalized.IndexOf('-');
        if (dashIndex >= 0)
        {
            prerelease = normalized[(dashIndex + 1)..].Trim();
            normalized = normalized[..dashIndex].Trim();
        }

        string[] parts = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var segments = new List<int>(Math.Max(parts.Length, 3));
        foreach (string part in parts)
        {
            segments.Add(int.TryParse(part, out int num) && num >= 0 ? num : 0);
        }

        while (segments.Count < 3)
        {
            segments.Add(0);
        }

        return new ParsedVersion(segments.ToArray(), prerelease);
    }

    private readonly record struct ParsedVersion(int[] CoreSegments, string Prerelease);
}
