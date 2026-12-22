using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;

namespace NvForge.Core.Experimental.Benchmarking;

/// <summary>
/// Validates user-supplied Intel PresentMon CLI binaries and executes safe Dry-Run-aware ETW frame-time captures.
/// </summary>
public sealed partial class PresentMonCaptureService
{
    public const string OfficialReleasesUrl = "https://github.com/GameTechDev/PresentMon/releases";
    private const string LogCategory = "PresentMonCapture";

    private static readonly char[] ForbiddenShellChars =
    [
        '&', '|', ';', '<', '>', '`', '$', '(', ')', '"', '\'', '\r', '\n', '\0'
    ];

    private readonly ISystemCommandRunner _commandRunner;
    private readonly IFileSystemOperator _fileSystem;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;
    private readonly IAuthenticodeVerifier _authenticodeVerifier;

    public PresentMonCaptureService(
        ISystemCommandRunner commandRunner,
        IFileSystemOperator fileSystem,
        IPrivilegeChecker privilegeChecker,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger,
        IAuthenticodeVerifier? authenticodeVerifier = null)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _authenticodeVerifier = authenticodeVerifier ?? new WindowsAuthenticodeVerifier();
    }

    public string BenchmarksDirectory => Path.Combine(_env.LocalAppData, "NvForge", "Benchmarks");

    public static (bool IsValid, string? ErrorMessage) ValidateExecutablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (false, "PresentMon executable path is not configured.");
        }

        if (path.IndexOfAny(ForbiddenShellChars) >= 0)
        {
            return (false, "PresentMon executable path contains forbidden characters.");
        }

        string trimmed = path.Trim();
        if (!Path.IsPathRooted(trimmed))
        {
            return (false, "PresentMon executable path must be an absolute path.");
        }

        if (trimmed.Contains("..", StringComparison.Ordinal))
        {
            return (false, "PresentMon executable path cannot contain '..' segments.");
        }

        string fileName = Path.GetFileName(trimmed);
        if (!PresentMonExeNameRegex().IsMatch(fileName))
        {
            return (false, $"Executable must match PresentMon*.exe (got '{fileName}').");
        }

        return (true, null);
    }

    public static (bool IsValid, string? ErrorMessage) ValidateProcessNameFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return (true, null);
        }

        string trimmed = filter.Trim();
        if (trimmed.IndexOfAny(ForbiddenShellChars) >= 0)
        {
            return (false, "Process filter contains forbidden characters.");
        }

        if (trimmed.StartsWith('-'))
        {
            return (false, "Process filter cannot start with '-'.");
        }

        if (!ProcessFilterRegex().IsMatch(trimmed))
        {
            return (false, "Process filter contains unsupported characters.");
        }

        return (true, null);
    }

    public string? DetectPresentMonPath(string? savedPath = null)
    {
        if (!string.IsNullOrWhiteSpace(savedPath))
        {
            (bool isValid, _) = ValidateExecutablePath(savedPath);
            if (isValid && _fileSystem.FileExists(savedPath.Trim()))
            {
                return savedPath.Trim();
            }
        }

        var searchDirs = new List<string>
        {
            Path.Combine(_env.LocalAppData, "NvForge", "Tools", "PresentMon"),
            Path.Combine(_env.LocalAppData, "NvForge", "Tools"),
            Path.Combine(_env.ProgramFiles, "Intel", "PresentMon"),
            Path.Combine(_env.ProgramFiles, "PresentMon"),
            Path.Combine(_env.LocalAppData, "PresentMon")
        };

        if (!string.IsNullOrWhiteSpace(_env.PathEnvironmentVariable))
        {
            foreach (string entry in _env.PathEnvironmentVariable.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string cleaned = entry.Trim('"');
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    searchDirs.Add(cleaned);
                }
            }
        }

        foreach (string dir in searchDirs)
        {
            if (!_fileSystem.DirectoryExists(dir))
            {
                continue;
            }

            IReadOnlyList<string> matches = _fileSystem.EnumerateFiles(dir, "PresentMon*.exe", recursive: false);
            foreach (string match in matches.OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                (bool isValid, _) = ValidateExecutablePath(match);
                if (isValid && _fileSystem.FileExists(match))
                {
                    return match;
                }
            }
        }

        return null;
    }

    public static IReadOnlyList<string> BuildArguments(
        string outputCsvPath,
        int durationSeconds,
        string? processNameFilter)
    {
        var args = new List<string>
        {
            "--output_file",
            outputCsvPath,
            "--timed",
            durationSeconds.ToString(CultureInfo.InvariantCulture),
            "--terminate_after_timed",
            "--stop_existing_session",
            "--no_console_stats"
        };

        if (!string.IsNullOrWhiteSpace(processNameFilter))
        {
            args.Add("--process_name");
            args.Add(processNameFilter.Trim());
        }

        return args;
    }

    public async Task<PresentMonCaptureResult> StartCaptureAsync(
        PresentMonCaptureRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        (bool exeValid, string? exeError) = ValidateExecutablePath(request.PresentMonExePath);
        if (!exeValid)
        {
            return new PresentMonCaptureResult
            {
                Succeeded = false,
                BlockedByValidation = true,
                ErrorMessage = exeError ?? "Invalid PresentMon executable path.",
                ErrorLocalizationKey = "Bench_ErrorInvalidPresentMon"
            };
        }

        string exePath = request.PresentMonExePath.Trim();
        if (!_fileSystem.FileExists(exePath))
        {
            return new PresentMonCaptureResult
            {
                Succeeded = false,
                BlockedByValidation = true,
                ErrorMessage = $"PresentMon executable not found at '{exePath}'.",
                ErrorLocalizationKey = "Bench_ErrorPresentMonMissing"
            };
        }

        (bool filterValid, string? filterError) = ValidateProcessNameFilter(request.ProcessNameFilter);
        if (!filterValid)
        {
            return new PresentMonCaptureResult
            {
                Succeeded = false,
                BlockedByValidation = true,
                ErrorMessage = filterError ?? "Invalid process filter.",
                ErrorLocalizationKey = "Bench_ErrorInvalidProcessFilter"
            };
        }

        if (request.DurationSeconds is < 10 or > 600)
        {
            return new PresentMonCaptureResult
            {
                Succeeded = false,
                BlockedByValidation = true,
                ErrorMessage = "Capture duration must be between 10 and 600 seconds."
            };
        }

        string slotTag = request.Slot == BenchmarkRunSlot.RunA ? "A" : "B";
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string outputCsvPath = Path.Combine(BenchmarksDirectory, $"run_{slotTag}_{timestamp}.csv");

        IReadOnlyList<string> args = BuildArguments(outputCsvPath, request.DurationSeconds, request.ProcessNameFilter);
        string commandPreview = FormatCommandPreview(exePath, args);

        if (request.IsDryRun)
        {
            _logger.LogInfo(
                LogCategory,
                $"[DRY-RUN] Verified PresentMon command: {commandPreview} -> target '{outputCsvPath}'. No process launched.");

            return new PresentMonCaptureResult
            {
                Succeeded = true,
                WasDryRun = true,
                OutputCsvPath = outputCsvPath,
                CommandPreview = commandPreview
            };
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            _logger.LogWarning(
                LogCategory,
                "Live PresentMon ETW capture blocked: Windows Administrator privileges are required (or import a CSV file without Admin).");

            return new PresentMonCaptureResult
            {
                Succeeded = false,
                BlockedByPrivilege = true,
                OutputCsvPath = outputCsvPath,
                CommandPreview = commandPreview,
                ErrorMessage = "Live PresentMon ETW capture requires Administrator privileges. Run NvForge as Administrator or import an existing CSV file.",
                ErrorLocalizationKey = "Bench_ErrorAdminRequired"
            };
        }

        if (_fileSystem.IsReparsePoint(exePath))
        {
            _logger.LogError(LogCategory, $"[SECURITY] Blocked live PresentMon launch: '{exePath}' is a reparse point.");
            return new PresentMonCaptureResult
            {
                Succeeded = false,
                BlockedByValidation = true,
                OutputCsvPath = outputCsvPath,
                CommandPreview = commandPreview,
                ErrorMessage = "PresentMon executable cannot be a reparse point.",
                ErrorLocalizationKey = "Bench_ErrorInvalidPresentMon"
            };
        }

        AuthenticodeVerificationResult sigCheck = _authenticodeVerifier.VerifySignature(
            exePath,
            TrustedAuthenticodePublishers.IntelCorporation);
        if (!sigCheck.IsValid)
        {
            _logger.LogError(
                LogCategory,
                $"[SECURITY] Blocked live PresentMon launch for '{exePath}': Authenticode verification failed ({sigCheck.FailureReason}).");
            return new PresentMonCaptureResult
            {
                Succeeded = false,
                BlockedByValidation = true,
                OutputCsvPath = outputCsvPath,
                CommandPreview = commandPreview,
                ErrorMessage = $"PresentMon failed Intel Authenticode verification: {sigCheck.FailureReason}",
                ErrorLocalizationKey = "Bench_ErrorInvalidPresentMon"
            };
        }

        _fileSystem.CreateDirectory(BenchmarksDirectory);
        _logger.LogInfo(LogCategory, $"Starting live PresentMon capture ({request.DurationSeconds}s): {commandPreview}");

        try
        {
            TimeSpan timeout = TimeSpan.FromSeconds(request.DurationSeconds + 20);
            CommandExecutionResult cmdResult = await _commandRunner.RunAsync(
                exePath,
                args,
                workingDirectory: Path.GetDirectoryName(exePath),
                timeout: timeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (cmdResult.TimedOut)
            {
                _logger.LogWarning(LogCategory, "PresentMon capture timed out waiting for process exit.");
                return new PresentMonCaptureResult
                {
                    Succeeded = false,
                    OutputCsvPath = outputCsvPath,
                    CommandPreview = commandPreview,
                    ErrorMessage = "PresentMon capture timed out before completing."
                };
            }

            if (!cmdResult.IsSuccess)
            {
                string detail = string.IsNullOrWhiteSpace(cmdResult.StandardError)
                    ? $"PresentMon exited with code {cmdResult.ExitCode}."
                    : cmdResult.StandardError.Trim();
                _logger.LogError(LogCategory, $"[ERROR] PresentMon capture failed: {detail}");
                return new PresentMonCaptureResult
                {
                    Succeeded = false,
                    OutputCsvPath = outputCsvPath,
                    CommandPreview = commandPreview,
                    ErrorMessage = detail
                };
            }

            if (!_fileSystem.FileExists(outputCsvPath))
            {
                _logger.LogWarning(LogCategory, $"PresentMon exited with 0, but CSV output '{outputCsvPath}' was not created.");
                return new PresentMonCaptureResult
                {
                    Succeeded = false,
                    OutputCsvPath = outputCsvPath,
                    CommandPreview = commandPreview,
                    ErrorMessage = "PresentMon finished without writing the output CSV (no matching frames captured)."
                };
            }

            _logger.LogInfo(LogCategory, $"PresentMon capture complete: '{outputCsvPath}'.");
            return new PresentMonCaptureResult
            {
                Succeeded = true,
                OutputCsvPath = outputCsvPath,
                CommandPreview = commandPreview
            };
        }
        catch (OperationCanceledException)
        {
            _logger.LogInfo(LogCategory, "Live PresentMon capture cancelled by user.");
            return new PresentMonCaptureResult
            {
                Succeeded = false,
                WasCancelled = true,
                OutputCsvPath = outputCsvPath,
                CommandPreview = commandPreview,
                ErrorMessage = "Capture cancelled.",
                ErrorLocalizationKey = "Bench_StatusCaptureCancelled"
            };
        }
    }

    private static string FormatCommandPreview(string exePath, IReadOnlyList<string> args)
    {
        IEnumerable<string> formattedArgs = args.Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a);
        return $"\"{exePath}\" {string.Join(' ', formattedArgs)}";
    }

    [GeneratedRegex(@"^PresentMon[A-Za-z0-9._-]*\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PresentMonExeNameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._\- ]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessFilterRegex();
}
