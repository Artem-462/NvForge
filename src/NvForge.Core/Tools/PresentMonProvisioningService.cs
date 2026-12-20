using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using NvForge.Core.Abstractions;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Logging;

namespace NvForge.Core.Tools;

/// <summary>
/// Downloads the latest official standalone Intel PresentMon x64 executable from GitHub Releases
/// with strict host allowlisting, redirect checking, and SHA-256 verification.
/// </summary>
public sealed partial class PresentMonProvisioningService : IPresentMonProvisioningService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/GameTechDev/PresentMon/releases/latest";

    private const string LogCategory = "ToolProvisioning.PresentMon";
    private const int BufferSizeBytes = 65536;
    private const int MaxRedirects = 5;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _httpClient;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;

    public PresentMonProvisioningService(
        HttpClient httpClient,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string ToolsDirectory => Path.Combine(_env.LocalAppData, "NvForge", "Tools", "PresentMon");

    public async Task<ToolProvisioningResult> ProvisionAsync(
        bool isDryRun,
        IProgress<ToolDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ToolSecurityValidationResult apiCheck = ExternalToolSecurityPolicy.ValidatePresentMonApiUrl(LatestReleaseApiUrl);
        if (!apiCheck.IsValid || apiCheck.ValidatedUri is null)
        {
            _logger.LogError(LogCategory, $"[SECURITY] Blocked PresentMon API URL: {apiCheck.FailureReason}");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                BlockedBySecurity = true,
                DownloadUrl = LatestReleaseApiUrl,
                ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                ErrorMessage = apiCheck.FailureReason ?? "Security policy blocked PresentMon API URL."
            };
        }

        if (isDryRun)
        {
            string plannedPath = Path.Combine(ToolsDirectory, "PresentMon-x64.exe");
            _logger.LogInfo(
                LogCategory,
                $"[DRY-RUN] Planned Intel PresentMon release lookup '{LatestReleaseApiUrl}' and x64 CLI download into '{ToolsDirectory}'. No network calls or file writes performed.");

            return new ToolProvisioningResult
            {
                Succeeded = true,
                WasDryRun = true,
                ExecutablePath = plannedPath,
                DownloadUrl = LatestReleaseApiUrl
            };
        }

        string? partPath = null;
        HttpResponseMessage? downloadResponse = null;

        try
        {
            PresentMonAssetMetadata asset = await FetchLatestAssetMetadataAsync(apiCheck.ValidatedUri, cancellationToken)
                .ConfigureAwait(false);

            if (!asset.Succeeded)
            {
                return asset.FailureResult!;
            }

            ToolSecurityValidationResult assetUrlCheck =
                ExternalToolSecurityPolicy.ValidatePresentMonDownloadUrl(asset.DownloadUrl);
            if (!assetUrlCheck.IsValid || assetUrlCheck.ValidatedUri is null)
            {
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] Blocked PresentMon asset URL '{asset.DownloadUrl}': {assetUrlCheck.FailureReason}");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    Version = asset.Version,
                    DownloadUrl = asset.DownloadUrl,
                    ExpectedSha256 = asset.ExpectedSha256 ?? string.Empty,
                    ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                    ErrorMessage = assetUrlCheck.FailureReason ?? "Untrusted PresentMon asset URL."
                };
            }

            ToolFileNameValidationResult fileCheck =
                ExternalToolSecurityPolicy.ValidateSafeFileName(asset.AssetName, ".exe");
            if (!fileCheck.IsValid || string.IsNullOrEmpty(fileCheck.ValidatedFileName))
            {
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] Rejected PresentMon asset filename '{asset.AssetName}': {fileCheck.FailureReason}");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    Version = asset.Version,
                    DownloadUrl = assetUrlCheck.ValidatedUri.AbsoluteUri,
                    ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                    ErrorMessage = fileCheck.FailureReason ?? "Unsafe PresentMon filename."
                };
            }

            string targetPath = ExternalToolSecurityPolicy.ResolveSafeDestinationPath(
                ToolsDirectory,
                fileCheck.ValidatedFileName,
                ".exe");

            (bool exeValid, string? exeError) = PresentMonCaptureService.ValidateExecutablePath(targetPath);
            if (!exeValid)
            {
                _logger.LogError(LogCategory, $"[SECURITY] PresentMon destination failed validation: {exeError}");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    Version = asset.Version,
                    DownloadUrl = assetUrlCheck.ValidatedUri.AbsoluteUri,
                    ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                    ErrorMessage = exeError ?? "Invalid PresentMon executable path."
                };
            }

            Directory.CreateDirectory(ToolsDirectory);
            partPath = targetPath + ".part";
            TryDeleteFileQuietly(partPath);

            (downloadResponse, Uri finalUri, ToolSecurityValidationResult? redirectFailure) =
                await SendWithValidatedRedirectsAsync(assetUrlCheck.ValidatedUri, cancellationToken).ConfigureAwait(false);

            if (redirectFailure is not null)
            {
                _logger.LogError(LogCategory, $"[SECURITY] Blocked PresentMon redirect: {redirectFailure.FailureReason}");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    Version = asset.Version,
                    DownloadUrl = assetUrlCheck.ValidatedUri.AbsoluteUri,
                    ExpectedSha256 = asset.ExpectedSha256 ?? string.Empty,
                    ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                    ErrorMessage = redirectFailure.FailureReason ?? "Redirect left the PresentMon allowlist."
                };
            }

            if (downloadResponse is null)
            {
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    Version = asset.Version,
                    DownloadUrl = assetUrlCheck.ValidatedUri.AbsoluteUri,
                    ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                    ErrorMessage = "Too many HTTP redirects."
                };
            }

            if (downloadResponse.RequestMessage?.RequestUri is Uri effectiveUri)
            {
                ToolSecurityValidationResult effectiveCheck =
                    ExternalToolSecurityPolicy.ValidatePresentMonDownloadUrl(effectiveUri.AbsoluteUri);
                if (!effectiveCheck.IsValid)
                {
                    _logger.LogError(
                        LogCategory,
                        $"[SECURITY] Aborted PresentMon download because effective URI '{effectiveUri}' left the allowlist.");
                    return new ToolProvisioningResult
                    {
                        Succeeded = false,
                        BlockedBySecurity = true,
                        Version = asset.Version,
                        DownloadUrl = effectiveUri.AbsoluteUri,
                        ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                        ErrorMessage = effectiveCheck.FailureReason ?? "Effective URI left the PresentMon allowlist."
                    };
                }
            }

            if (!downloadResponse.IsSuccessStatusCode)
            {
                string msg = $"HTTP {(int)downloadResponse.StatusCode} ({downloadResponse.ReasonPhrase})";
                _logger.LogError(LogCategory, $"[ERROR] PresentMon download failed: {msg}");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    Version = asset.Version,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ErrorLocalizationKey = downloadResponse.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
                        ? "ToolDl_ErrorRateLimited"
                        : "ToolDl_ErrorGeneric",
                    ErrorMessage = msg
                };
            }

            long? totalBytes = downloadResponse.Content.Headers.ContentLength;
            long bytesWritten = 0;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (Stream contentStream = await downloadResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                BufferSizeBytes,
                useAsync: true))
            {
                byte[] buffer = new byte[BufferSizeBytes];
                while (true)
                {
                    int read = await contentStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    hasher.AppendData(buffer, 0, read);
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    bytesWritten += read;

                    double pct = totalBytes is > 0
                        ? Math.Clamp(bytesWritten * 100.0 / totalBytes.Value, 0.0, 100.0)
                        : 0.0;
                    progress?.Report(new ToolDownloadProgress(bytesWritten, totalBytes, pct, "downloading"));
                }

                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (bytesWritten <= 0 || (totalBytes.HasValue && bytesWritten != totalBytes.Value))
            {
                TryDeleteFileQuietly(partPath);
                const string msg = "Downloaded PresentMon executable was empty or incomplete.";
                _logger.LogError(LogCategory, $"[ERROR] {msg}");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    Version = asset.Version,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                    ErrorMessage = msg
                };
            }

            progress?.Report(new ToolDownloadProgress(bytesWritten, totalBytes ?? bytesWritten, 100.0, "verifying"));
            string computedSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();

            if (!string.IsNullOrEmpty(asset.ExpectedSha256) &&
                !string.Equals(computedSha256, asset.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFileQuietly(partPath);
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] PresentMon SHA-256 mismatch! Expected '{asset.ExpectedSha256}', got '{computedSha256}'. Deleted downloaded file.");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    Version = asset.Version,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ComputedSha256 = computedSha256,
                    ExpectedSha256 = asset.ExpectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorSha256Mismatch",
                    ErrorMessage = $"SHA-256 mismatch (expected {asset.ExpectedSha256}, got {computedSha256})."
                };
            }

            File.Move(partPath, targetPath, overwrite: true);
            _logger.LogInfo(
                LogCategory,
                $"[INFO] Downloaded PresentMon {asset.Version} ({bytesWritten} bytes, SHA-256: {computedSha256}) -> '{targetPath}'.");

            return new ToolProvisioningResult
            {
                Succeeded = true,
                ExecutablePath = targetPath,
                Version = asset.Version,
                DownloadUrl = finalUri.AbsoluteUri,
                ComputedSha256 = computedSha256,
                ExpectedSha256 = asset.ExpectedSha256 ?? string.Empty
            };
        }
        catch (OperationCanceledException)
        {
            if (partPath is not null)
            {
                TryDeleteFileQuietly(partPath);
            }

            _logger.LogInfo(LogCategory, "PresentMon download cancelled by user.");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                WasCancelled = true,
                DownloadUrl = LatestReleaseApiUrl,
                ErrorLocalizationKey = "ToolDl_Cancelled",
                ErrorMessage = "Download cancelled."
            };
        }
        catch (HttpRequestException ex)
        {
            if (partPath is not null)
            {
                TryDeleteFileQuietly(partPath);
            }

            _logger.LogWarning(LogCategory, $"PresentMon download failed (network): {ex.Message}");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                DownloadUrl = LatestReleaseApiUrl,
                ErrorLocalizationKey = "ToolDl_ErrorOffline",
                ErrorMessage = ex.Message
            };
        }
        catch (Exception ex)
        {
            if (partPath is not null)
            {
                TryDeleteFileQuietly(partPath);
            }

            _logger.LogError(LogCategory, $"[ERROR] PresentMon provisioning failed: {ex.Message}");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                DownloadUrl = LatestReleaseApiUrl,
                ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            downloadResponse?.Dispose();
        }
    }

    private async Task<PresentMonAssetMetadata> FetchLatestAssetMetadataAsync(
        Uri apiUri,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(MetadataTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, apiUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd($"NvForge/{AppVersionInfo.Current}");

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
            .ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            string msg = $"GitHub API rate limit reached (HTTP {(int)response.StatusCode}).";
            _logger.LogWarning(LogCategory, msg);
            return PresentMonAssetMetadata.Fail(new ToolProvisioningResult
            {
                Succeeded = false,
                DownloadUrl = apiUri.AbsoluteUri,
                ErrorLocalizationKey = "ToolDl_ErrorRateLimited",
                ErrorMessage = msg
            });
        }

        if (!response.IsSuccessStatusCode)
        {
            string msg = $"PresentMon release lookup failed with HTTP {(int)response.StatusCode}.";
            _logger.LogWarning(LogCategory, msg);
            return PresentMonAssetMetadata.Fail(new ToolProvisioningResult
            {
                Succeeded = false,
                DownloadUrl = apiUri.AbsoluteUri,
                ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                ErrorMessage = msg
            });
        }

        string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        string tagName = root.TryGetProperty("tag_name", out JsonElement tagProp) && tagProp.ValueKind == JsonValueKind.String
            ? (tagProp.GetString() ?? string.Empty).Trim()
            : string.Empty;

        if (!root.TryGetProperty("assets", out JsonElement assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
        {
            return PresentMonAssetMetadata.Fail(new ToolProvisioningResult
            {
                Succeeded = false,
                Version = tagName,
                DownloadUrl = apiUri.AbsoluteUri,
                ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                ErrorMessage = "PresentMon release metadata contains no assets."
            });
        }

        foreach (JsonElement asset in assetsProp.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out JsonElement nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? (nameProp.GetString() ?? string.Empty).Trim()
                : string.Empty;

            if (!PresentMonX64AssetRegex().IsMatch(name))
            {
                continue;
            }

            string downloadUrl = asset.TryGetProperty("browser_download_url", out JsonElement urlProp) && urlProp.ValueKind == JsonValueKind.String
                ? (urlProp.GetString() ?? string.Empty).Trim()
                : string.Empty;

            string? expectedSha256 = null;
            if (asset.TryGetProperty("digest", out JsonElement digestProp) && digestProp.ValueKind == JsonValueKind.String)
            {
                string rawDigest = (digestProp.GetString() ?? string.Empty).Trim();
                if (rawDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    string hex = rawDigest["sha256:".Length..].Trim().ToLowerInvariant();
                    if (hex.Length == 64 && hex.All(Uri.IsHexDigit))
                    {
                        expectedSha256 = hex;
                    }
                }
            }

            return PresentMonAssetMetadata.Ok(tagName, name, downloadUrl, expectedSha256);
        }

        return PresentMonAssetMetadata.Fail(new ToolProvisioningResult
        {
            Succeeded = false,
            Version = tagName,
            DownloadUrl = apiUri.AbsoluteUri,
            ErrorLocalizationKey = "ToolDl_ErrorGeneric",
            ErrorMessage = "No matching PresentMon-*-x64.exe asset was found in the latest release."
        });
    }

    private async Task<(HttpResponseMessage? Response, Uri FinalUri, ToolSecurityValidationResult? SecurityFailure)>
        SendWithValidatedRedirectsAsync(Uri initialUri, CancellationToken cancellationToken)
    {
        Uri currentUri = initialUri;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            int status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                Uri? location = response.Headers.Location;
                response.Dispose();

                ToolSecurityValidationResult redirectCheck =
                    ExternalToolSecurityPolicy.ValidatePresentMonRedirect(currentUri, location);
                if (!redirectCheck.IsValid || redirectCheck.ValidatedUri is null)
                {
                    return (null, currentUri, redirectCheck);
                }

                currentUri = redirectCheck.ValidatedUri;
                continue;
            }

            return (response, currentUri, null);
        }

        return (null, currentUri, null);
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of incomplete .part artifacts.
        }
    }

    [GeneratedRegex(@"^PresentMon-.*-x64\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PresentMonX64AssetRegex();

    private sealed record PresentMonAssetMetadata(
        bool Succeeded,
        string Version,
        string AssetName,
        string DownloadUrl,
        string? ExpectedSha256,
        ToolProvisioningResult? FailureResult)
    {
        public static PresentMonAssetMetadata Ok(string version, string assetName, string downloadUrl, string? expectedSha256) =>
            new(true, version, assetName, downloadUrl, expectedSha256, null);

        public static PresentMonAssetMetadata Fail(ToolProvisioningResult failure) =>
            new(false, string.Empty, string.Empty, string.Empty, null, failure);
    }
}
