using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using NvForge.Core.Abstractions;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Infrastructure;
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
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _httpClient;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;
    private readonly IAuthenticodeVerifier _authenticodeVerifier;
    private readonly TimeSpan _readIdleTimeout;

    public PresentMonProvisioningService(
        HttpClient httpClient,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger,
        IAuthenticodeVerifier? authenticodeVerifier = null,
        TimeSpan? readIdleTimeout = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _authenticodeVerifier = authenticodeVerifier ?? new WindowsAuthenticodeVerifier();
        _readIdleTimeout = readIdleTimeout is { TotalMilliseconds: > 0 }
            ? readIdleTimeout.Value
            : SafeHttpHelper.DefaultStreamReadIdleTimeout;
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

            if (string.IsNullOrEmpty(asset.ExpectedSha256))
            {
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] Aborted PresentMon download for '{asset.AssetName}': release metadata did not provide a valid SHA-256 digest.");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    Version = asset.Version,
                    DownloadUrl = assetUrlCheck.ValidatedUri.AbsoluteUri,
                    ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                    ErrorMessage = "Release metadata is missing a required SHA-256 digest."
                };
            }

            Directory.CreateDirectory(ToolsDirectory);
            partPath = targetPath + ".part";
            TryDeleteFileQuietly(partPath);

            SafeHttpHelper.SafeHttpSendResult sendResult = await SafeHttpHelper.SendWithValidatedRedirectsAsync(
                _httpClient,
                assetUrlCheck.ValidatedUri,
                (currentUri, location) =>
                {
                    ToolSecurityValidationResult check = ExternalToolSecurityPolicy.ValidatePresentMonRedirect(currentUri, location);
                    return (check.IsValid, check.ValidatedUri, check.FailureReason);
                },
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken,
                requestTimeout: _readIdleTimeout).ConfigureAwait(false);

            downloadResponse = sendResult.Response;
            Uri finalUri = sendResult.FinalUri;

            if (sendResult.SecurityFailureReason is not null)
            {
                _logger.LogError(LogCategory, $"[SECURITY] Blocked PresentMon redirect: {sendResult.SecurityFailureReason}");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    Version = asset.Version,
                    DownloadUrl = assetUrlCheck.ValidatedUri.AbsoluteUri,
                    ExpectedSha256 = asset.ExpectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                    ErrorMessage = sendResult.SecurityFailureReason
                };
            }

            if (sendResult.TooManyRedirects || downloadResponse is null)
            {
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    Version = asset.Version,
                    DownloadUrl = assetUrlCheck.ValidatedUri.AbsoluteUri,
                    ExpectedSha256 = asset.ExpectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                    ErrorMessage = "Too many HTTP redirects."
                };
            }

            if (downloadResponse.RequestMessage?.RequestUri is Uri effectiveUri)
            {
                ToolSecurityValidationResult effectiveCheck =
                    ExternalToolSecurityPolicy.ValidatePresentMonFinalUri(
                        assetUrlCheck.ValidatedUri,
                        effectiveUri,
                        sendResult.FollowedRedirect);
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
                        ExpectedSha256 = asset.ExpectedSha256,
                        ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                        ErrorMessage = effectiveCheck.FailureReason ?? "Effective URI left the PresentMon allowlist."
                    };
                }
            }

            if (!downloadResponse.IsSuccessStatusCode)
            {
                string msg = $"HTTP {(int)downloadResponse.StatusCode} ({downloadResponse.ReasonPhrase})";
                _logger.LogError(LogCategory, $"PresentMon download failed: {msg}");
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
            var progressClock = Stopwatch.StartNew();
            TimeSpan lastReport = TimeSpan.FromMilliseconds(-100);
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
                    int read = await SafeHttpHelper.ReadChunkWithIdleTimeoutAsync(
                        contentStream,
                        buffer.AsMemory(0, buffer.Length),
                        _readIdleTimeout,
                        cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    hasher.AppendData(buffer, 0, read);
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    bytesWritten += read;

                    TimeSpan elapsed = progressClock.Elapsed;
                    if (progress is not null && (elapsed - lastReport).TotalMilliseconds >= 100)
                    {
                        double pct = totalBytes is > 0
                            ? Math.Clamp(bytesWritten * 100.0 / totalBytes.Value, 0.0, 100.0)
                            : 0.0;
                        progress.Report(new ToolDownloadProgress(bytesWritten, totalBytes, pct, "downloading"));
                        lastReport = elapsed;
                    }
                }

                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (bytesWritten <= 0 || (totalBytes.HasValue && bytesWritten != totalBytes.Value))
            {
                TryDeleteFileQuietly(partPath);
                const string msg = "Downloaded PresentMon executable was empty or incomplete.";
                _logger.LogError(LogCategory, msg);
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

            if (!string.Equals(computedSha256, asset.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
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

            AuthenticodeVerificationResult sigCheck = _authenticodeVerifier.VerifySignature(
                partPath,
                TrustedAuthenticodePublishers.IntelCorporation);
            if (!sigCheck.IsValid)
            {
                TryDeleteFileQuietly(partPath);
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] Downloaded PresentMon failed Intel Authenticode verification ({sigCheck.FailureReason}). Deleted '{partPath}'.");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    Version = asset.Version,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ComputedSha256 = computedSha256,
                    ExpectedSha256 = asset.ExpectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                    ErrorMessage = $"PresentMon failed Intel Authenticode verification: {sigCheck.FailureReason}"
                };
            }

            File.Move(partPath, targetPath, overwrite: true);
            _logger.LogInfo(
                LogCategory,
                $"[INFO] Downloaded PresentMon {asset.Version} ({bytesWritten} bytes, SHA-256 and Authenticode verified) -> '{targetPath}'.");

            return new ToolProvisioningResult
            {
                Succeeded = true,
                ExecutablePath = targetPath,
                Version = asset.Version,
                DownloadUrl = finalUri.AbsoluteUri,
                ComputedSha256 = computedSha256,
                ExpectedSha256 = asset.ExpectedSha256
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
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
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            if (partPath is not null)
            {
                TryDeleteFileQuietly(partPath);
            }

            _logger.LogWarning(LogCategory, $"PresentMon download timed out: {ex.Message}");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                WasCancelled = false,
                DownloadUrl = LatestReleaseApiUrl,
                ErrorLocalizationKey = "ToolDl_ErrorOffline",
                ErrorMessage = $"Download timed out: {ex.Message}"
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

            _logger.LogError(LogCategory, $"PresentMon provisioning failed: {ex.Message}");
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
        SafeHttpHelper.SafeHttpSendResult sendResult = await SafeHttpHelper.SendWithValidatedRedirectsAsync(
            _httpClient,
            apiUri,
            (currentUri, location) =>
            {
                ToolSecurityValidationResult check = ExternalToolSecurityPolicy.ValidatePresentMonApiRedirect(currentUri, location);
                return (check.IsValid, check.ValidatedUri, check.FailureReason);
            },
            HttpCompletionOption.ResponseContentRead,
            cancellationToken,
            configureRequest: req =>
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                req.Headers.UserAgent.ParseAdd($"NvForge/{AppVersionInfo.Current}");
            },
            requestTimeout: MetadataTimeout).ConfigureAwait(false);

        if (sendResult.SecurityFailureReason is not null)
        {
            _logger.LogError(LogCategory, $"[SECURITY] Blocked PresentMon API redirect: {sendResult.SecurityFailureReason}");
            return PresentMonAssetMetadata.Fail(new ToolProvisioningResult
            {
                Succeeded = false,
                BlockedBySecurity = true,
                DownloadUrl = apiUri.AbsoluteUri,
                ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                ErrorMessage = sendResult.SecurityFailureReason
            });
        }

        if (sendResult.TooManyRedirects || sendResult.Response is null)
        {
            return PresentMonAssetMetadata.Fail(new ToolProvisioningResult
            {
                Succeeded = false,
                DownloadUrl = apiUri.AbsoluteUri,
                ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                ErrorMessage = "Too many HTTP redirects while querying PresentMon release metadata."
            });
        }

        using HttpResponseMessage response = sendResult.Response;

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

        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readTimeoutCts.CancelAfter(MetadataTimeout);
        string json = await response.Content.ReadAsStringAsync(readTimeoutCts.Token).ConfigureAwait(false);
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
