using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Creates, queries, and removes the strictly fixed <c>\NvForge\StartupTuning</c> logon task via schtasks.exe.
/// </summary>
public sealed class WindowsStartupTaskManager : IStartupTaskManager
{
    public const string StartupTaskName = @"\NvForge\StartupTuning";
    public const string StartupArgument = "--startup";

    private static readonly XNamespace TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static readonly Encoding Utf16Unicode = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);

    private readonly ISystemCommandRunner _commandRunner;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;
    private readonly Func<string?> _userSidProvider;

    public WindowsStartupTaskManager(
        ISystemCommandRunner commandRunner,
        IPrivilegeChecker privilegeChecker,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger,
        Func<string?>? userSidProvider = null)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _userSidProvider = userSidProvider ?? TryGetCurrentUserSid;
    }

    public static (bool IsValid, string NormalizedPath, string ErrorMessage) ValidateExecutablePath(
        string? executablePath,
        bool requireFileExists = true)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return (false, string.Empty, "Executable path cannot be empty.");
        }

        string trimmed = executablePath.Trim();
        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
            {
                return (false, string.Empty, "Executable path cannot contain control characters.");
            }
        }

        if (trimmed.Contains('"', StringComparison.Ordinal))
        {
            return (false, string.Empty, "Executable path cannot contain quote characters.");
        }

        if (trimmed.Contains("..", StringComparison.Ordinal))
        {
            return (false, string.Empty, "Executable path cannot contain traversal segments.");
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return (false, string.Empty, "UNC or network executable paths are not allowed.");
        }

        if (trimmed.Length < 4 ||
            !char.IsAsciiLetter(trimmed[0]) ||
            trimmed[1] != ':' ||
            (trimmed[2] != '\\' && trimmed[2] != '/'))
        {
            return (false, string.Empty, "Executable path must be a local drive-rooted path.");
        }

        if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (false, string.Empty, "Target executable must end with .exe.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"Invalid executable path: {ex.Message}");
        }

        if (requireFileExists)
        {
            if (!File.Exists(fullPath))
            {
                return (false, string.Empty, $"Executable file not found: '{fullPath}'.");
            }

            if (WindowsFileSystemOperator.HasReparsePointInPathOrAncestors(fullPath))
            {
                return (false, string.Empty, "Executable path or an ancestor directory is a reparse point.");
            }
        }

        return (true, fullPath, string.Empty);
    }

    public static string BuildTaskXml(string normalizedExecutablePath, string? userSid)
    {
        var logonTrigger = new XElement(TaskNs + "LogonTrigger",
            new XElement(TaskNs + "Enabled", "true"));

        if (!string.IsNullOrWhiteSpace(userSid))
        {
            logonTrigger.Add(new XElement(TaskNs + "UserId", userSid));
        }

        var principal = new XElement(TaskNs + "Principal",
            new XAttribute("id", "Author"),
            new XElement(TaskNs + "RunLevel", "HighestAvailable"));

        if (!string.IsNullOrWhiteSpace(userSid))
        {
            principal.Add(new XElement(TaskNs + "UserId", userSid));
            principal.Add(new XElement(TaskNs + "LogonType", "InteractiveToken"));
        }
        else
        {
            principal.Add(new XElement(TaskNs + "LogonType", "InteractiveToken"));
        }

        string? workingDir = Path.GetDirectoryName(normalizedExecutablePath);
        var execElement = new XElement(TaskNs + "Exec",
            new XElement(TaskNs + "Command", normalizedExecutablePath),
            new XElement(TaskNs + "Arguments", StartupArgument));

        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            execElement.Add(new XElement(TaskNs + "WorkingDirectory", workingDir));
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(TaskNs + "Task",
                new XAttribute("version", "1.2"),
                new XElement(TaskNs + "RegistrationInfo",
                    new XElement(TaskNs + "Description", "Opt-in NvForge logon startup tuning with BSOD/crash auto-reset.")),
                new XElement(TaskNs + "Triggers", logonTrigger),
                new XElement(TaskNs + "Principals", principal),
                new XElement(TaskNs + "Settings",
                    new XElement(TaskNs + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(TaskNs + "DisallowStartIfOnBatteries", "false"),
                    new XElement(TaskNs + "StopIfGoingOnBatteries", "false"),
                    new XElement(TaskNs + "AllowHardTerminate", "true"),
                    new XElement(TaskNs + "StartWhenAvailable", "false"),
                    new XElement(TaskNs + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(TaskNs + "AllowStartOnDemand", "true"),
                    new XElement(TaskNs + "Enabled", "true"),
                    new XElement(TaskNs + "Hidden", "false"),
                    new XElement(TaskNs + "RunOnlyIfIdle", "false"),
                    new XElement(TaskNs + "WakeToRun", "false"),
                    new XElement(TaskNs + "ExecutionTimeLimit", "PT0S"),
                    new XElement(TaskNs + "Priority", "7")),
                new XElement(TaskNs + "Actions",
                    new XAttribute("Context", "Author"),
                    execElement)));

        using var writer = new Utf16StringWriter();
        doc.Save(writer);
        return writer.ToString();
    }

    public async Task<StartupTaskOperationResult> RegisterStartupTaskAsync(
        string executablePath,
        bool isDryRun,
        CancellationToken cancellationToken = default)
    {
        (bool isValid, string normalizedExe, string validationError) =
            ValidateExecutablePath(executablePath, requireFileExists: true);
        if (!isValid)
        {
            _logger.LogWarning("Tuning.StartupGuard", $"Rejected startup task executable '{executablePath}': {validationError}");
            return new StartupTaskOperationResult(false, isDryRun, false, validationError);
        }

        if (isDryRun)
        {
            _logger.LogInfo(
                "Tuning.StartupGuard",
                $"[DRY-RUN] Would create scheduled task '{StartupTaskName}' (AtLogon, HighestAvailable) running '{normalizedExe}' {StartupArgument}. No schtasks call or disk write performed.");
            return new StartupTaskOperationResult(true, WasDryRun: true, BlockedAdminRequired: false, string.Empty);
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            _logger.LogWarning("Tuning.StartupGuard", "Blocked startup task creation because Administrator privileges are required.");
            return new StartupTaskOperationResult(false, WasDryRun: false, BlockedAdminRequired: true, "Administrator privileges are required.");
        }

        string tempXmlPath = Path.Combine(_env.TempDirectory, $"nvforge_startup_task_{Guid.NewGuid():N}.xml");
        try
        {
            string xml = BuildTaskXml(normalizedExe, _userSidProvider());
            WindowsFileSystemOperator.WriteTextAtomically(tempXmlPath, xml);

            // Rewrite explicitly as UTF-16 with BOM because Task Scheduler XML imports expect UTF-16 matching declaration.
            await File.WriteAllTextAsync(tempXmlPath, xml, Utf16Unicode, cancellationToken).ConfigureAwait(false);

            CommandExecutionResult result = await _commandRunner.RunAsync(
                WindowsSystemPaths.SchtasksExe,
                ["/Create", "/TN", StartupTaskName, "/XML", tempXmlPath, "/F"],
                timeout: TimeSpan.FromSeconds(15),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!result.IsSuccess)
            {
                string detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
                string err = $"schtasks.exe /Create failed (exit {result.ExitCode}): {detail.Trim()}";
                _logger.LogError("Tuning.StartupGuard", err);
                return new StartupTaskOperationResult(false, false, false, err);
            }

            _logger.LogInfo("Tuning.StartupGuard", $"Registered Windows Scheduled Task '{StartupTaskName}' for '{normalizedExe}' {StartupArgument}.");
            return new StartupTaskOperationResult(true, false, false, string.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError("Tuning.StartupGuard", $"Failed to register scheduled task '{StartupTaskName}': {ex.Message}");
            return new StartupTaskOperationResult(false, false, false, ex.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(tempXmlPath))
                {
                    File.Delete(tempXmlPath);
                }
            }
            catch
            {
                // Best-effort temp XML cleanup.
            }
        }
    }

    public async Task<StartupTaskOperationResult> UnregisterStartupTaskAsync(
        bool isDryRun,
        CancellationToken cancellationToken = default)
    {
        if (isDryRun)
        {
            _logger.LogInfo(
                "Tuning.StartupGuard",
                $"[DRY-RUN] Would delete scheduled task '{StartupTaskName}'. No schtasks call performed.");
            return new StartupTaskOperationResult(true, WasDryRun: true, BlockedAdminRequired: false, string.Empty);
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            _logger.LogWarning("Tuning.StartupGuard", "Blocked startup task removal because Administrator privileges are required.");
            return new StartupTaskOperationResult(false, WasDryRun: false, BlockedAdminRequired: true, "Administrator privileges are required.");
        }

        try
        {
            CommandExecutionResult result = await _commandRunner.RunAsync(
                WindowsSystemPaths.SchtasksExe,
                ["/Delete", "/TN", StartupTaskName, "/F"],
                timeout: TimeSpan.FromSeconds(15),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!result.IsSuccess)
            {
                string combined = $"{result.StandardOutput} {result.StandardError}";
                // Missing task is already unregistered.
                if (result.ExitCode == 1 &&
                    (combined.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ||
                     combined.Contains("не удается найти", StringComparison.OrdinalIgnoreCase) ||
                     combined.Contains("не вдається знайти", StringComparison.OrdinalIgnoreCase)))
                {
                    return new StartupTaskOperationResult(true, false, false, string.Empty);
                }

                string err = $"schtasks.exe /Delete failed (exit {result.ExitCode}): {combined.Trim()}";
                _logger.LogWarning("Tuning.StartupGuard", err);
                return new StartupTaskOperationResult(false, false, false, err);
            }

            _logger.LogInfo("Tuning.StartupGuard", $"Deleted Windows Scheduled Task '{StartupTaskName}'.");
            return new StartupTaskOperationResult(true, false, false, string.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tuning.StartupGuard", $"Failed to delete scheduled task '{StartupTaskName}': {ex.Message}");
            return new StartupTaskOperationResult(false, false, false, ex.Message);
        }
    }

    public async Task<bool> IsTaskRegisteredAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            CommandExecutionResult result = await _commandRunner.RunAsync(
                WindowsSystemPaths.SchtasksExe,
                ["/Query", "/TN", StartupTaskName],
                timeout: TimeSpan.FromSeconds(5),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return result.IsSuccess;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetCurrentUserSid()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value;
        }
        catch
        {
            return null;
        }
    }

    private sealed class Utf16StringWriter : StringWriter
    {
        public override Encoding Encoding => Encoding.Unicode;
    }
}
