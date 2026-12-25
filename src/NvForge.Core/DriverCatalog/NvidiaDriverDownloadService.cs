using System.Diagnostics;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Services;

namespace NvForge.Core.DriverCatalog;

public interface INvidiaDriverDownloadService
{
    string GetDefaultDownloadsDirectory();
    string? FindExistingInstallerPath(string? fileName, string? targetDirectory = null);

    Task<string?> FindExistingInstallerPathAsync(
        string? fileName,
        string? targetDirectory = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => FindExistingInstallerPath(fileName, targetDirectory), cancellationToken);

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
    public const long MinDownloadFreeSpaceBytes = 2L * 1024 * 1024 * 1024;
    private const string LogCategory = "DriverDownload";
    private const int BufferSizeBytes = 81920;

    private readonly HttpClient _httpClient;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;
    private readonly IAuthenticodeVerifier _authenticodeVerifier;
    private readonly TimeSpan _readIdleTimeout;
    private readonly Func<string, long?> _availableFreeSpaceProvider;

    public NvidiaDriverDownloadService(
        HttpClient httpClient,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger,
        IAuthenticodeVerifier? authenticodeVerifier = null,
        TimeSpan? readIdleTimeout = null,
        Func<string, long?>? availableFreeSpaceProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _authenticodeVerifier = authenticodeVerifier ?? new WindowsAuthenticodeVerifier();
        _readIdleTimeout = readIdleTimeout is { TotalMilliseconds: > 0 }
            ? readIdleTimeout.Value
            : SafeHttpHelper.DefaultStreamReadIdleTimeout;
        _availableFreeSpaceProvider = availableFreeSpaceProvider ?? DriverStripperService.TryGetAvailableFreeSpaceBytes;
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
        if (info.Length <= 0)
        {
            return null;
        }

        if (WindowsFileSystemOperator.IsPathReparsePoint(path))
        {
            _logger.LogError(LogCategory, $"[SECURITY] Ignored cached installer '{path}': file is a reparse point.");
            return null;
        }

        AuthenticodeVerificationResult sigCheck = _authenticodeVerifier.VerifySignature(
            path,
            TrustedAuthenticodePublishers.NvidiaCorporation);
        if (!sigCheck.IsValid)
        {
            _logger.LogError(
                LogCategory,
                $"[SECURITY] Rejected cached installer '{path}': Authenticode verification failed ({sigCheck.FailureReason}).");
            return null;
        }

        return path;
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
                if (!WindowsFileSystemOperator.IsPathReparsePoint(targetPath))
                {
                    AuthenticodeVerificationResult existingSig = await Task.Run(
                        () => _authenticodeVerifier.VerifySignature(
                            targetPath,
                            TrustedAuthenticodePublishers.NvidiaCorporation),
                        cancellationToken).ConfigureAwait(false);
                    if (existingSig.IsValid)
                    {
                        _logger.LogInfo(
                            LogCategory,
                            $"Official installer already present at '{targetPath}' ({existingInfo.Length} bytes, verified signature). Reusing existing file.");
                        return new DriverDownloadResult
                        {
                            Succeeded = true,
                            AlreadyExisted = true,
                            TargetFilePath = targetPath,
                            DownloadUrl = validatedUri.AbsoluteUri,
                            BytesWritten = existingInfo.Length
                        };
                    }

                    _logger.LogError(
                        LogCategory,
                        $"[SECURITY] Existing installer '{targetPath}' failed Authenticode verification ({existingSig.FailureReason}). Deleting and re-downloading.");
                }
                else
                {
                    _logger.LogError(
                        LogCategory,
                        $"[SECURITY] Existing installer '{targetPath}' is a reparse point. Deleting and re-downloading.");
                }

                TryDeleteFileQuietly(targetPath);
            }
        }

        long? availableFreeBytes = _availableFreeSpaceProvider(destinationDir);
        if (availableFreeBytes.HasValue && availableFreeBytes.Value < MinDownloadFreeSpaceBytes)
        {
            string diskMsg = $"InsufficientDiskSpace: Downloading the NVIDIA installer requires at least {ByteSizeFormatter.FormatDetailed(MinDownloadFreeSpaceBytes)} free disk space ({ByteSizeFormatter.FormatDetailed(availableFreeBytes.Value)} available).";
            _logger.LogError(LogCategory, diskMsg);
            return new DriverDownloadResult
            {
                Succeeded = false,
                TargetFilePath = targetPath,
                DownloadUrl = validatedUri.AbsoluteUri,
                ErrorMessage = diskMsg
            };
        }

        Directory.CreateDirectory(destinationDir);
        string partPath = targetPath + ".part";
        TryDeleteFileQuietly(partPath);

        HttpResponseMessage? response = null;
        try
        {
            SafeHttpHelper.SafeHttpSendResult sendResult = await SafeHttpHelper.SendWithValidatedRedirectsAsync(
                _httpClient,
                validatedUri,
                (currentUri, location) =>
                {
                    SecurityValidationResult check = NvidiaDownloadSecurityPolicy.ValidateRedirectTarget(currentUri, location);
                    return (check.IsValid, check.ValidatedUri, check.FailureReason);
                },
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken,
                requestTimeout: _readIdleTimeout).ConfigureAwait(false);

            response = sendResult.Response;
            Uri finalUri = sendResult.FinalUri;

            if (sendResult.SecurityFailureReason is not null)
            {
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] Aborted download on redirect: {sendResult.SecurityFailureReason}");
                return new DriverDownloadResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    TargetFilePath = targetPath,
                    DownloadUrl = validatedUri.AbsoluteUri,
                    ErrorMessage = sendResult.SecurityFailureReason
                };
            }

            if (sendResult.TooManyRedirects || response is null)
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
                _logger.LogError(LogCategory, $"Download failed from '{finalUri}': {statusMsg}");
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
                    int read = await SafeHttpHelper.ReadChunkWithIdleTimeoutAsync(
                        contentStream,
                        buffer.AsMemory(0, buffer.Length),
                        _readIdleTimeout,
                        cancellationToken).ConfigureAwait(false);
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
                _logger.LogError(LogCategory, "Downloaded file was empty (0 bytes).");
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
                _logger.LogError(LogCategory, mismatchMsg);
                return new DriverDownloadResult
                {
                    Succeeded = false,
                    TargetFilePath = targetPath,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ErrorMessage = mismatchMsg
                };
            }

            AuthenticodeVerificationResult sigResult = await Task.Run(
                () => _authenticodeVerifier.VerifySignature(
                    partPath,
                    TrustedAuthenticodePublishers.NvidiaCorporation),
                cancellationToken).ConfigureAwait(false);
            if (!sigResult.IsValid)
            {
                TryDeleteFileQuietly(partPath);
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] Downloaded NVIDIA installer failed Authenticode verification ({sigResult.FailureReason}). Deleted '{partPath}'.");
                return new DriverDownloadResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    TargetFilePath = targetPath,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ErrorMessage = $"Downloaded installer failed NVIDIA Authenticode verification: {sigResult.FailureReason}"
                };
            }

            progress?.Report(BuildProgress(bytesWritten, totalBytes ?? bytesWritten, stopwatch.Elapsed, forceComplete: true));
            File.Move(partPath, targetPath, overwrite: true);

            _logger.LogInfo(
                LogCategory,
                $"Completed verified official installer download ({bytesWritten} bytes) -> '{targetPath}'.");

            return new DriverDownloadResult
            {
                Succeeded = true,
                TargetFilePath = targetPath,
                DownloadUrl = finalUri.AbsoluteUri,
                BytesWritten = bytesWritten
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteFileQuietly(partPath);
            _logger.LogInfo(LogCategory, "Driver download cancelled by user; removed incomplete .part file.");
            return new DriverDownloadResult
            {
                Succeeded = false,
                WasCancelled = true,
                TargetFilePath = targetPath,
                DownloadUrl = validatedUri.AbsoluteUri,
                ErrorMessage = "Download cancelled."
            };
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            TryDeleteFileQuietly(partPath);
            _logger.LogWarning(LogCategory, $"Driver download timed out: {ex.Message}");
            return new DriverDownloadResult
            {
                Succeeded = false,
                WasCancelled = false,
                TargetFilePath = targetPath,
                DownloadUrl = validatedUri.AbsoluteUri,
                ErrorMessage = $"Download timed out: {ex.Message}"
            };
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(partPath);
            _logger.LogError(LogCategory, $"Driver download failed: {ex.Message}");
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
        double mbPerSecond = bytesPerSecond / 1_000_000.0;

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
