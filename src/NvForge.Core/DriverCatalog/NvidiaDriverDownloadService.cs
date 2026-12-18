using System.Diagnostics;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.DriverCatalog;

public interface INvidiaDriverDownloadService
{
    string GetDefaultDownloadsDirectory();
    string? FindExistingInstallerPath(string? fileName, string? targetDirectory = null);

    Task<DriverDownloadResult> DownloadDriverAsync(
        DriverLookupResult lookup,
        bool isDryRun,
        string? targetDirectory = null,
        IProgress<DriverDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Streams verified official NVIDIA driver installers into %LOCALAPPDATA%\NvForge\Downloads
/// using an atomic .part temporary file, strict redirect validation, and Dry-Run compliance.
/// </summary>
public sealed class NvidiaDriverDownloadService : INvidiaDriverDownloadService
{
    private const string LogCategory = "DriverDownload";
    private const int BufferSizeBytes = 81920;
    private const int MaxRedirects = 5;

    private readonly HttpClient _httpClient;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;

    public NvidiaDriverDownloadService(
        HttpClient httpClient,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string GetDefaultDownloadsDirectory() =>
        Path.Combine(_env.LocalAppData, "NvForge", "Downloads");

    public string? FindExistingInstallerPath(string? fileName, string? targetDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        FileNameValidationResult check = NvidiaDownloadSecurityPolicy.ValidateInstallerFileName(fileName);
        if (!check.IsValid || string.IsNullOrEmpty(check.ValidatedFileName))
        {
            return null;
        }

        string dir = string.IsNullOrWhiteSpace(targetDirectory)
            ? GetDefaultDownloadsDirectory()
            : targetDirectory;

        string path = NvidiaDownloadSecurityPolicy.ResolveSafeDestinationPath(dir, check.ValidatedFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        return info.Length > 0 ? path : null;
    }

    public async Task<DriverDownloadResult> DownloadDriverAsync(
        DriverLookupResult lookup,
        bool isDryRun,
        string? targetDirectory = null,
        IProgress<DriverDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lookup);

        SecurityValidationResult urlCheck = NvidiaDownloadSecurityPolicy.ValidateDownloadUrl(lookup.DownloadUrl);
        if (!urlCheck.IsValid || urlCheck.ValidatedUri is null)
        {
            _logger.LogError(
                LogCategory,
                $"[SECURITY] Aborted download for untrusted URL '{lookup.DownloadUrl}': {urlCheck.FailureReason}");
            return new DriverDownloadResult
            {
                Succeeded = false,
                BlockedBySecurity = true,
                DownloadUrl = lookup.DownloadUrl,
                ErrorMessage = $"Security policy blocked download URL: {urlCheck.FailureReason}"
            };
        }

        Uri validatedUri = urlCheck.ValidatedUri;

        string candidateFileName = !string.IsNullOrWhiteSpace(lookup.SuggestedFileName)
            ? lookup.SuggestedFileName
            : (NvidiaDownloadSecurityPolicy.ExtractAndValidateFileNameFromUrl(validatedUri).ValidatedFileName ?? string.Empty);

        FileNameValidationResult fileNameCheck = NvidiaDownloadSecurityPolicy.ValidateInstallerFileName(candidateFileName);
        if (!fileNameCheck.IsValid || string.IsNullOrEmpty(fileNameCheck.ValidatedFileName))
        {
            _logger.LogError(
                LogCategory,
                $"[SECURITY] Aborted download for unsafe filename '{candidateFileName}': {fileNameCheck.FailureReason}");
            return new DriverDownloadResult
            {
                Succeeded = false,
                BlockedBySecurity = true,
                DownloadUrl = validatedUri.AbsoluteUri,
                ErrorMessage = $"Security policy blocked target filename: {fileNameCheck.FailureReason}"
            };
        }

        string destinationDir = string.IsNullOrWhiteSpace(targetDirectory)
            ? GetDefaultDownloadsDirectory()
            : Path.GetFullPath(targetDirectory);

        string targetPath;
        try
        {
            targetPath = NvidiaDownloadSecurityPolicy.ResolveSafeDestinationPath(
                destinationDir,
                fileNameCheck.ValidatedFileName);
        }
        catch (Exception ex)
        {
            _logger.LogError(LogCategory, $"[SECURITY] Aborted download for unsafe path: {ex.Message}");
            return new DriverDownloadResult
            {
                Succeeded = false,
                BlockedBySecurity = true,
                DownloadUrl = validatedUri.AbsoluteUri,
                ErrorMessage = ex.Message
            };
        }

        if (isDryRun)
        {
            string sizeLabel = string.IsNullOrWhiteSpace(lookup.FileSizeDisplay) ? "Unknown size" : lookup.FileSizeDisplay;
            string versionLabel = string.IsNullOrWhiteSpace(lookup.LatestVersion) ? "Unknown" : lookup.LatestVersion;
            _logger.LogInfo(
                LogCategory,
                $"[DRY-RUN] Verified official HTTPS download for v{versionLabel} ({sizeLabel}): '{validatedUri.AbsoluteUri}' -> '{targetPath}'. No network stream or disk write executed.");

            return new DriverDownloadResult
            {
                Succeeded = true,
                WasDryRun = true,
                TargetFilePath = targetPath,
                DownloadUrl = validatedUri.AbsoluteUri,
                BytesWritten = 0
            };
        }

        if (File.Exists(targetPath))
        {
            var existingInfo = new FileInfo(targetPath);
            if (existingInfo.Length > 0)
            {
                _logger.LogInfo(
                    LogCategory,
                    $"[INFO] Official installer already present at '{targetPath}' ({existingInfo.Length} bytes). Reusing existing file.");
                return new DriverDownloadResult
                {
                    Succeeded = true,
                    AlreadyExisted = true,
                    TargetFilePath = targetPath,
                    DownloadUrl = validatedUri.AbsoluteUri,
                    BytesWritten = existingInfo.Length
                };
            }
        }

        Directory.CreateDirectory(destinationDir);
        string partPath = targetPath + ".part";
        TryDeleteFileQuietly(partPath);

        HttpResponseMessage? response = null;
        try
        {
            (response, Uri finalUri, SecurityValidationResult? redirectSecurityFailure) =
                await SendWithValidatedRedirectsAsync(validatedUri, cancellationToken).ConfigureAwait(false);

            if (redirectSecurityFailure is not null)
            {
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] Aborted download on redirect: {redirectSecurityFailure.FailureReason}");
                return new DriverDownloadResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    TargetFilePath = targetPath,
                    DownloadUrl = validatedUri.AbsoluteUri,
                    ErrorMessage = redirectSecurityFailure.FailureReason
                };
            }

            if (response is null)
            {
                return new DriverDownloadResult
                {
                    Succeeded = false,
                    TargetFilePath = targetPath,
                    DownloadUrl = validatedUri.AbsoluteUri,
                    ErrorMessage = "Too many HTTP redirects."
                };
            }

            // Defense-in-depth check in case an injected HttpMessageHandler rewrote RequestUri.
            if (response.RequestMessage?.RequestUri is Uri effectiveUri)
            {
                SecurityValidationResult effectiveCheck =
                    NvidiaDownloadSecurityPolicy.ValidateDownloadUrl(effectiveUri.AbsoluteUri);
                if (!effectiveCheck.IsValid)
                {
                    _logger.LogError(
                        LogCategory,
                        $"[SECURITY] Aborted download because effective URI '{effectiveUri}' left the NVIDIA allowlist: {effectiveCheck.FailureReason}");
                    return new DriverDownloadResult
                    {
                        Succeeded = false,
                        BlockedBySecurity = true,
                        TargetFilePath = targetPath,
                        DownloadUrl = effectiveUri.AbsoluteUri,
                        ErrorMessage = effectiveCheck.FailureReason
                    };
                }
            }

            if (!response.IsSuccessStatusCode)
            {
                string statusMsg = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})";
                _logger.LogError(LogCategory, $"[ERROR] Download failed from '{finalUri}': {statusMsg}");
                return new DriverDownloadResult
                {
                    Succeeded = false,
                    TargetFilePath = targetPath,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ErrorMessage = $"Download failed with {statusMsg}."
                };
            }

            long? totalBytes = response.Content.Headers.ContentLength;
            _logger.LogInfo(LogCategory, $"Downloading '{finalUri.AbsoluteUri}' to '{targetPath}'...");

            long bytesWritten = 0;
            var stopwatch = Stopwatch.StartNew();
            TimeSpan lastReport = TimeSpan.Zero;

            await using (Stream contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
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

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    bytesWritten += read;

                    TimeSpan elapsed = stopwatch.Elapsed;
                    if (progress is not null && (elapsed - lastReport).TotalMilliseconds >= 100)
                    {
                        progress.Report(BuildProgress(bytesWritten, totalBytes, elapsed));
                        lastReport = elapsed;
                    }
                }

                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (bytesWritten <= 0)
            {
                TryDeleteFileQuietly(partPath);
                _logger.LogError(LogCategory, "[ERROR] Downloaded file was empty (0 bytes).");
                return new DriverDownloadResult
                {
                    Succeeded = false,
                    TargetFilePath = targetPath,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ErrorMessage = "Downloaded installer file was empty."
                };
            }

            if (totalBytes.HasValue && bytesWritten != totalBytes.Value)
            {
                TryDeleteFileQuietly(partPath);
                string mismatchMsg = $"Incomplete download: received {bytesWritten} of {totalBytes.Value} bytes.";
                _logger.LogError(LogCategory, $"[ERROR] {mismatchMsg}");
                return new DriverDownloadResult
                {
                    Succeeded = false,
                    TargetFilePath = targetPath,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ErrorMessage = mismatchMsg
                };
            }

            progress?.Report(BuildProgress(bytesWritten, totalBytes ?? bytesWritten, stopwatch.Elapsed, forceComplete: true));
            File.Move(partPath, targetPath, overwrite: true);

            _logger.LogInfo(
                LogCategory,
                $"[INFO] Completed official installer download ({bytesWritten} bytes) -> '{targetPath}'.");

            return new DriverDownloadResult
            {
                Succeeded = true,
                TargetFilePath = targetPath,
                DownloadUrl = finalUri.AbsoluteUri,
                BytesWritten = bytesWritten
            };
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileQuietly(partPath);
            _logger.LogInfo(LogCategory, "[INFO] Driver download cancelled by user; removed incomplete .part file.");
            return new DriverDownloadResult
            {
                Succeeded = false,
                WasCancelled = true,
                TargetFilePath = targetPath,
                DownloadUrl = validatedUri.AbsoluteUri,
                ErrorMessage = "Download cancelled."
            };
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(partPath);
            _logger.LogError(LogCategory, $"[ERROR] Driver download failed: {ex.Message}");
            return new DriverDownloadResult
            {
                Succeeded = false,
                TargetFilePath = targetPath,
                DownloadUrl = validatedUri.AbsoluteUri,
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task<(HttpResponseMessage? Response, Uri FinalUri, SecurityValidationResult? SecurityFailure)>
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

                SecurityValidationResult redirectCheck =
                    NvidiaDownloadSecurityPolicy.ValidateRedirectTarget(currentUri, location);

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

    private static DriverDownloadProgress BuildProgress(
        long bytesDownloaded,
        long? totalBytes,
        TimeSpan elapsed,
        bool forceComplete = false)
    {
        double percentage = 0;
        if (forceComplete)
        {
            percentage = 100.0;
        }
        else if (totalBytes is > 0)
        {
            percentage = Math.Clamp(bytesDownloaded * 100.0 / totalBytes.Value, 0.0, 100.0);
        }

        double seconds = Math.Max(elapsed.TotalSeconds, 0.05);
        double bytesPerSecond = bytesDownloaded / seconds;
        double mbPerSecond = bytesPerSecond / (1024.0 * 1024.0);

        TimeSpan? eta = null;
        if (!forceComplete && totalBytes is > 0 && bytesPerSecond > 1024.0 && totalBytes.Value > bytesDownloaded)
        {
            double remainingSeconds = (totalBytes.Value - bytesDownloaded) / bytesPerSecond;
            eta = TimeSpan.FromSeconds(Math.Min(remainingSeconds, 86400));
        }

        return new DriverDownloadProgress(
            bytesDownloaded,
            totalBytes,
            percentage,
            mbPerSecond,
            elapsed,
            eta);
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
}
