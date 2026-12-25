using System.Diagnostics;
using System.Security.Cryptography;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;

namespace NvForge.Core.Tools;

/// <summary>
/// Downloads the official 7-Zip x64 MSI with HTTPS and SHA-256 verification,
/// then extracts 7z.exe and 7z.dll without admin rights using msiexec /a into
/// %LOCALAPPDATA%\NvForge\Tools\7-Zip\.
/// </summary>
public sealed class SevenZipProvisioningService : ISevenZipProvisioningService
{
    public const string PinnedVersion = "26.06";
    public const string PinnedMsiFileName = "7z2606-x64.msi";
    public const string PinnedDownloadUrl = "https://www.7-zip.org/a/7z2606-x64.msi";
    public const string PinnedSha256 = "6dc822569e777d9a3ecd5ffcbc22b55600af87e6c5d9810a64e8566cf5a4af9f";

    private const string LogCategory = "ToolProvisioning.7Zip";
    private const int BufferSizeBytes = 65536;

    private readonly HttpClient _httpClient;
    private readonly ISystemCommandRunner _commandRunner;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;
    private readonly string _downloadUrl;
    private readonly string _expectedSha256;
    private readonly TimeSpan _readIdleTimeout;

    public SevenZipProvisioningService(
        HttpClient httpClient,
        ISystemCommandRunner commandRunner,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger,
        string? downloadUrlOverride = null,
        string? expectedSha256Override = null,
        TimeSpan? readIdleTimeout = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _downloadUrl = string.IsNullOrWhiteSpace(downloadUrlOverride) ? PinnedDownloadUrl : downloadUrlOverride.Trim();
        _expectedSha256 = string.IsNullOrWhiteSpace(expectedSha256Override)
            ? PinnedSha256
            : expectedSha256Override.Trim().ToLowerInvariant();
        _readIdleTimeout = readIdleTimeout is { TotalMilliseconds: > 0 }
            ? readIdleTimeout.Value
            : SafeHttpHelper.DefaultStreamReadIdleTimeout;
    }

    public string ToolsDirectory => Path.Combine(_env.LocalAppData, "NvForge", "Tools", "7-Zip");
    public string TargetExecutablePath => Path.Combine(ToolsDirectory, "7z.exe");

    /// <summary>
    /// Formats a raw msiexec /a argument string so TARGETDIR="&lt;dir&gt;" works when paths contain spaces.
    /// ProcessStartInfo.ArgumentList wraps the entire TARGETDIR=... token in outer quotes, causing exit code 1639.
    /// </summary>
    public static string BuildMsiAdminExtractArguments(string msiPath, string extractDirectory)
    {
        string cleanMsi = ValidateMsiPathArgument(msiPath, nameof(msiPath));
        string cleanTargetDir = ValidateMsiPathArgument(extractDirectory, nameof(extractDirectory));
        return $"/a \"{cleanMsi}\" /qn TARGETDIR=\"{cleanTargetDir}\"";
    }

    public async Task<ToolProvisioningResult> ProvisionAsync(
        bool isDryRun,
        IProgress<ToolDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ToolSecurityValidationResult urlCheck = ExternalToolSecurityPolicy.ValidateSevenZipUrl(_downloadUrl);
        if (!urlCheck.IsValid || urlCheck.ValidatedUri is null)
        {
            _logger.LogError(
                LogCategory,
                $"[SECURITY] Blocked 7-Zip download URL '{_downloadUrl}': {urlCheck.FailureReason}");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                BlockedBySecurity = true,
                Version = PinnedVersion,
                DownloadUrl = _downloadUrl,
                ExpectedSha256 = _expectedSha256,
                ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                ErrorMessage = urlCheck.FailureReason ?? "Security policy blocked 7-Zip URL."
            };
        }

        Uri validatedUri = urlCheck.ValidatedUri;

        string msiPath;
        try
        {
            msiPath = ExternalToolSecurityPolicy.ResolveSafeDestinationPath(
                ToolsDirectory,
                PinnedMsiFileName,
                ".msi");
        }
        catch (Exception ex)
        {
            _logger.LogError(LogCategory, $"[SECURITY] Rejected 7-Zip destination path: {ex.Message}");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                BlockedBySecurity = true,
                Version = PinnedVersion,
                DownloadUrl = validatedUri.AbsoluteUri,
                ExpectedSha256 = _expectedSha256,
                ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                ErrorMessage = ex.Message
            };
        }

        if (isDryRun)
        {
            _logger.LogInfo(
                LogCategory,
                $"[DRY-RUN] Planned 7-Zip v{PinnedVersion} MSI download: '{validatedUri.AbsoluteUri}' (SHA-256: {_expectedSha256}) -> msiexec /a extract 7z.exe + 7z.dll into '{ToolsDirectory}'. No download or process execution performed.");

            return new ToolProvisioningResult
            {
                Succeeded = true,
                WasDryRun = true,
                ExecutablePath = TargetExecutablePath,
                Version = PinnedVersion,
                DownloadUrl = validatedUri.AbsoluteUri,
                ExpectedSha256 = _expectedSha256
            };
        }

        Directory.CreateDirectory(ToolsDirectory);
        string partPath = msiPath + ".part";
        string extractDir = Path.Combine(ToolsDirectory, $"_extract_{Guid.NewGuid():N}");
        string stagedExePath = Path.Combine(ToolsDirectory, $"7z.exe.{Guid.NewGuid():N}.tmp");
        string stagedDllPath = Path.Combine(ToolsDirectory, $"7z.dll.{Guid.NewGuid():N}.tmp");
        TryDeleteFileQuietly(partPath);
        TryDeleteFileQuietly(msiPath);

        HttpResponseMessage? response = null;
        try
        {
            SafeHttpHelper.SafeHttpSendResult sendResult = await SafeHttpHelper.SendWithValidatedRedirectsAsync(
                _httpClient,
                validatedUri,
                (currentUri, location) =>
                {
                    ToolSecurityValidationResult check = ExternalToolSecurityPolicy.ValidateSevenZipRedirect(currentUri, location);
                    return (check.IsValid, check.ValidatedUri, check.FailureReason);
                },
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken,
                requestTimeout: _readIdleTimeout).ConfigureAwait(false);

            response = sendResult.Response;
            Uri finalUri = sendResult.FinalUri;

            if (sendResult.SecurityFailureReason is not null)
            {
                _logger.LogError(LogCategory, $"[SECURITY] Blocked 7-Zip redirect: {sendResult.SecurityFailureReason}");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    Version = PinnedVersion,
                    DownloadUrl = validatedUri.AbsoluteUri,
                    ExpectedSha256 = _expectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                    ErrorMessage = sendResult.SecurityFailureReason
                };
            }

            if (sendResult.TooManyRedirects || response is null)
            {
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    Version = PinnedVersion,
                    DownloadUrl = validatedUri.AbsoluteUri,
                    ExpectedSha256 = _expectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                    ErrorMessage = "Too many HTTP redirects."
                };
            }

            if (response.RequestMessage?.RequestUri is Uri effectiveUri)
            {
                ToolSecurityValidationResult effectiveCheck =
                    ExternalToolSecurityPolicy.ValidateSevenZipUrl(effectiveUri.AbsoluteUri);
                if (!effectiveCheck.IsValid)
                {
                    _logger.LogError(
                        LogCategory,
                        $"[SECURITY] Aborted 7-Zip download because effective URI '{effectiveUri}' left the allowlist.");
                    return new ToolProvisioningResult
                    {
                        Succeeded = false,
                        BlockedBySecurity = true,
                        Version = PinnedVersion,
                        DownloadUrl = effectiveUri.AbsoluteUri,
                        ExpectedSha256 = _expectedSha256,
                        ErrorLocalizationKey = "ToolDl_ErrorSecurityBlocked",
                        ErrorMessage = effectiveCheck.FailureReason ?? "Effective URI left the 7-Zip allowlist."
                    };
                }
            }

            if (!response.IsSuccessStatusCode)
            {
                string msg = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})";
                _logger.LogError(LogCategory, $"7-Zip download failed: {msg}");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    Version = PinnedVersion,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ExpectedSha256 = _expectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                    ErrorMessage = msg
                };
            }

            long? totalBytes = response.Content.Headers.ContentLength;
            long bytesWritten = 0;
            var progressClock = Stopwatch.StartNew();
            TimeSpan lastReport = TimeSpan.FromMilliseconds(-100);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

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
                const string msg = "Downloaded 7-Zip MSI was empty or incomplete.";
                _logger.LogError(LogCategory, msg);
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    Version = PinnedVersion,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ExpectedSha256 = _expectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                    ErrorMessage = msg
                };
            }

            progress?.Report(new ToolDownloadProgress(bytesWritten, totalBytes ?? bytesWritten, 100.0, "verifying"));
            string computedSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();

            if (!string.Equals(computedSha256, _expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFileQuietly(partPath);
                _logger.LogError(
                    LogCategory,
                    $"[SECURITY] 7-Zip MSI SHA-256 mismatch! Expected '{_expectedSha256}', got '{computedSha256}'. Deleted downloaded file.");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    BlockedBySecurity = true,
                    Version = PinnedVersion,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ComputedSha256 = computedSha256,
                    ExpectedSha256 = _expectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorSha256Mismatch",
                    ErrorMessage = $"SHA-256 mismatch (expected {_expectedSha256}, got {computedSha256})."
                };
            }

            _logger.LogInfo(LogCategory, $"Verified 7-Zip v{PinnedVersion} MSI SHA-256: {computedSha256}");
            File.Move(partPath, msiPath, overwrite: true);

            progress?.Report(new ToolDownloadProgress(bytesWritten, totalBytes ?? bytesWritten, 100.0, "extracting"));
            Directory.CreateDirectory(extractDir);

            string rawMsiArgs = BuildMsiAdminExtractArguments(msiPath, extractDir);
            CommandExecutionResult msiResult = await _commandRunner.RunWithRawArgumentsAsync(
                WindowsSystemPaths.MsiExec,
                rawMsiArgs,
                timeout: TimeSpan.FromSeconds(120),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!msiResult.IsSuccess)
            {
                string detail = string.IsNullOrWhiteSpace(msiResult.StandardError)
                    ? $"msiexec exited with code {msiResult.ExitCode}."
                    : msiResult.StandardError.Trim();
                _logger.LogError(LogCategory, $"Failed to extract 7-Zip MSI: {detail}");
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    Version = PinnedVersion,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ComputedSha256 = computedSha256,
                    ExpectedSha256 = _expectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                    ErrorMessage = detail
                };
            }

            string? extractedExe = FindFileRecursive(extractDir, "7z.exe");
            string? extractedDll = FindFileRecursive(extractDir, "7z.dll");
            if (string.IsNullOrWhiteSpace(extractedExe) || string.IsNullOrWhiteSpace(extractedDll))
            {
                const string msg = "7z.exe or 7z.dll was not found inside the extracted MSI package.";
                _logger.LogError(LogCategory, msg);
                return new ToolProvisioningResult
                {
                    Succeeded = false,
                    Version = PinnedVersion,
                    DownloadUrl = finalUri.AbsoluteUri,
                    ComputedSha256 = computedSha256,
                    ExpectedSha256 = _expectedSha256,
                    ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                    ErrorMessage = msg
                };
            }

            // Stage both binaries into ToolsDirectory first, then swap 7z.dll and 7z.exe into place atomically.
            File.Copy(extractedDll, stagedDllPath, overwrite: true);
            File.Copy(extractedExe, stagedExePath, overwrite: true);

            string finalExePath = Path.Combine(ToolsDirectory, "7z.exe");
            string finalDllPath = Path.Combine(ToolsDirectory, "7z.dll");
            File.Move(stagedDllPath, finalDllPath, overwrite: true);
            File.Move(stagedExePath, finalExePath, overwrite: true);

            _logger.LogInfo(LogCategory, $"Extracted 7z.exe and 7z.dll (v{PinnedVersion}) to '{ToolsDirectory}'.");
            return new ToolProvisioningResult
            {
                Succeeded = true,
                ExecutablePath = finalExePath,
                Version = PinnedVersion,
                DownloadUrl = finalUri.AbsoluteUri,
                ComputedSha256 = computedSha256,
                ExpectedSha256 = _expectedSha256
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInfo(LogCategory, "7-Zip provisioning cancelled by user.");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                WasCancelled = true,
                Version = PinnedVersion,
                DownloadUrl = validatedUri.AbsoluteUri,
                ExpectedSha256 = _expectedSha256,
                ErrorLocalizationKey = "ToolDl_Cancelled",
                ErrorMessage = "Download cancelled."
            };
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _logger.LogWarning(LogCategory, $"7-Zip download timed out: {ex.Message}");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                WasCancelled = false,
                Version = PinnedVersion,
                DownloadUrl = validatedUri.AbsoluteUri,
                ExpectedSha256 = _expectedSha256,
                ErrorLocalizationKey = "ToolDl_ErrorOffline",
                ErrorMessage = $"Download timed out: {ex.Message}"
            };
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(LogCategory, $"7-Zip download failed (network): {ex.Message}");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                Version = PinnedVersion,
                DownloadUrl = validatedUri.AbsoluteUri,
                ExpectedSha256 = _expectedSha256,
                ErrorLocalizationKey = "ToolDl_ErrorOffline",
                ErrorMessage = ex.Message
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(LogCategory, $"7-Zip provisioning failed: {ex.Message}");
            return new ToolProvisioningResult
            {
                Succeeded = false,
                Version = PinnedVersion,
                DownloadUrl = validatedUri.AbsoluteUri,
                ExpectedSha256 = _expectedSha256,
                ErrorLocalizationKey = "ToolDl_ErrorGeneric",
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            response?.Dispose();
            TryDeleteFileQuietly(partPath);
            TryDeleteFileQuietly(msiPath);
            TryDeleteFileQuietly(stagedExePath);
            TryDeleteFileQuietly(stagedDllPath);
            TryDeleteDirectoryQuietly(extractDir);
        }
    }

    private static string ValidateMsiPathArgument(string path, string paramName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path cannot be empty.", paramName);
        }

        string trimmed = path.Trim();
        foreach (char c in trimmed)
        {
            if (c == '"' || char.IsControl(c))
            {
                throw new ArgumentException("Path contains forbidden quote or control characters.", paramName);
            }
        }

        if (trimmed.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Path cannot contain parent traversal segments.", paramName);
        }

        if (!Path.IsPathRooted(trimmed))
        {
            throw new ArgumentException("Path must be absolute.", paramName);
        }

        string fullPath = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(fullPath) || fullPath.EndsWith(':'))
        {
            throw new ArgumentException("Path cannot be a bare drive root.", paramName);
        }

        return fullPath;
    }

    private static string? FindFileRecursive(string rootDirectory, string fileName)
    {
        if (!Directory.Exists(rootDirectory))
        {
            return null;
        }

        return Directory.EnumerateFiles(rootDirectory, fileName, SearchOption.AllDirectories)
            .FirstOrDefault(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase));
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
            // Best-effort cleanup of temporary files.
        }
    }

    private static void TryDeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temporary extraction directory.
        }
    }
}
