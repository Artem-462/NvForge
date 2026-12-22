using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;

namespace NvForge.Core.Experimental.Benchmarking;

/// <summary>
/// Validates user-supplied Intel PresentMon CLI binaries and executes Dry-Run-aware ETW frame-time captures.
/// </summary>
public sealed partial class PresentMonCaptureService
{
    public const string OfficialReleasesUrl = "https://github.com/GameTechDev/PresentMon/releases";
    public const string DefaultEtwSessionName = "NvForgePresentMon";

    private const string LogCategory = "PresentMonCapture";
    private const uint EventTraceControlStop = 1;
    private const uint ErrorSuccess = 0;
    private const uint ErrorWmiInstanceNotFound = 4201;

    private static readonly TimeSpan DefaultGracefulStopTimeout = TimeSpan.FromSeconds(2.5);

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
    private readonly Action<string> _stopEtwSession;
    private readonly TimeSpan _gracefulStopTimeout;

    public PresentMonCaptureService(
        ISystemCommandRunner commandRunner,
        IFileSystemOperator fileSystem,
        IPrivilegeChecker privilegeChecker,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger,
        IAuthenticodeVerifier? authenticodeVerifier = null,
        Action<string>? stopEtwSession = null,
        TimeSpan? gracefulStopTimeout = null)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _authenticodeVerifier = authenticodeVerifier ?? new WindowsAuthenticodeVerifier();
        _stopEtwSession = stopEtwSession ?? StopNativeEtwSession;
        _gracefulStopTimeout = gracefulStopTimeout is { TotalMilliseconds: > 0 }
            ? gracefulStopTimeout.Value
            : DefaultGracefulStopTimeout;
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
            if (isValid)
            {
                try
                {
                    if (_fileSystem.FileExists(savedPath.Trim()))
                    {
                        return savedPath.Trim();
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
                {
                    _logger.LogWarning(LogCategory, $"Saved PresentMon path '{savedPath}' is unreadable: {ex.Message}");
                }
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
            IReadOnlyList<string> matches;
            try
            {
                if (!_fileSystem.DirectoryExists(dir))
                {
                    continue;
                }

                matches = _fileSystem.EnumerateFiles(dir, "PresentMon*.exe", recursive: false);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException or ArgumentException)
            {
                _logger.LogWarning(LogCategory, $"Skipping unreadable directory '{dir}' while searching for PresentMon: {ex.Message}");
                continue;
            }

            foreach (string match in matches.OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                (bool isValid, _) = ValidateExecutablePath(match);
                if (!isValid)
                {
                    continue;
                }

                try
                {
                    if (_fileSystem.FileExists(match))
                    {
                        return match;
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
                {
                    _logger.LogWarning(LogCategory, $"Skipping unreadable PresentMon candidate '{match}': {ex.Message}");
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
            "--session_name",
            DefaultEtwSessionName,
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
            using var processKillCts = new CancellationTokenSource();

            Task<CommandExecutionResult> runTask = _commandRunner.RunAsync(
                exePath,
                args,
                workingDirectory: Path.GetDirectoryName(exePath),
                timeout: timeout,
                cancellationToken: processKillCts.Token);

            if (cancellationToken.CanBeCanceled)
            {
                var cancelTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using CancellationTokenRegistration reg = cancellationToken.Register(() => cancelTcs.TrySetResult());

                Task completed = await Task.WhenAny(runTask, cancelTcs.Task).ConfigureAwait(false);
                if (completed != runTask)
                {
                    await StopCaptureGracefullyBeforeKillAsync(runTask, processKillCts).ConfigureAwait(false);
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

            CommandExecutionResult cmdResult = await runTask.ConfigureAwait(false);

            if (cmdResult.TimedOut)
            {
                TryStopEtwSessionSafe(DefaultEtwSessionName);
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
                _logger.LogError(LogCategory, $"PresentMon capture failed: {detail}");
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
            TryStopEtwSessionSafe(DefaultEtwSessionName);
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

    private async Task StopCaptureGracefullyBeforeKillAsync(
        Task<CommandExecutionResult> runTask,
        CancellationTokenSource processKillCts)
    {
        // Signal the named kernel ETW session to stop first so PresentMon flushes and exits cleanly without orphaning ETW.
        TryStopEtwSessionSafe(DefaultEtwSessionName);

        Task finished = await Task.WhenAny(runTask, Task.Delay(_gracefulStopTimeout)).ConfigureAwait(false);
        if (finished != runTask)
        {
            _logger.LogWarning(LogCategory, "PresentMon did not exit within graceful stop window; terminating process.");
            processKillCts.Cancel();
        }

        try
        {
            await runTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when hard termination fallback cancelled the command runner.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(LogCategory, $"PresentMon process teardown notice: {ex.Message}");
        }

        if (finished != runTask)
        {
            TryStopEtwSessionSafe(DefaultEtwSessionName);
        }
    }

    private void TryStopEtwSessionSafe(string sessionName)
    {
        try
        {
            _stopEtwSession(sessionName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(LogCategory, $"Unable to stop PresentMon ETW session '{sessionName}': {ex.Message}");
        }
    }

    private void StopNativeEtwSession(string sessionName)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(sessionName))
        {
            return;
        }

        int structSize = Marshal.SizeOf<EventTraceProperties>();
        int bufferSize = structSize + 2048;
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            byte[] zeros = new byte[bufferSize];
            Marshal.Copy(zeros, 0, buffer, bufferSize);

            var props = new EventTraceProperties
            {
                BufferSize = (uint)bufferSize,
                LoggerNameOffset = (uint)structSize
            };
            Marshal.StructureToPtr(props, buffer, fDeleteOld: false);

            uint status = ControlTraceW(0, sessionName, buffer, EventTraceControlStop);
            if (status != ErrorSuccess && status != ErrorWmiInstanceNotFound)
            {
                _logger.LogWarning(LogCategory, $"ControlTraceW stop for '{sessionName}' returned Win32 code {status}.");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string FormatCommandPreview(string exePath, IReadOnlyList<string> args)
    {
        IEnumerable<string> formattedArgs = args.Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a);
        return $"\"{exePath}\" {string.Join(' ', formattedArgs)}";
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ControlTraceW(
        ulong traceHandle,
        string instanceName,
        IntPtr properties,
        uint controlCode);

    [StructLayout(LayoutKind.Sequential)]
    private struct EventTraceProperties
    {
        // WNODE_HEADER (48 bytes)
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;

        // EVENT_TRACE_PROPERTIES body
        public uint EventBufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [GeneratedRegex(@"^PresentMon[A-Za-z0-9._-]*\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PresentMonExeNameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._\- ]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessFilterRegex();
}
