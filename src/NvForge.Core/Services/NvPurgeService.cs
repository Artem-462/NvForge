using System.Globalization;
using System.Text.Json;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;

namespace NvForge.Core.Services;

/// <summary>
/// Open-source, strictly NVIDIA-only driver uninstaller with Dry-Run preview,
/// Safe Mode checks, restore point integration, and Windows Update policy backup/restore.
/// </summary>
public sealed class NvPurgeService
{
    public const string DriverSearchingRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\DriverSearching";
    public const string SearchOrderConfigValueName = "SearchOrderConfig";
    private const string WindowsUpdateBackupFileName = "wu_driver_policy_backup.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly IPnpDriverEnumerator _pnpDriverEnumerator;
    private readonly IServiceOperator _serviceOperator;
    private readonly IScheduledTaskOperator _scheduledTaskOperator;
    private readonly IRegistryOperator _registryOperator;
    private readonly IFileSystemOperator _fileSystem;
    private readonly ISystemCommandRunner _commandRunner;
    private readonly IBootModeProvider _bootModeProvider;
    private readonly IRestorePointProvider _restorePointProvider;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;

    public NvPurgeService(
        IPnpDriverEnumerator pnpDriverEnumerator,
        IServiceOperator serviceOperator,
        IScheduledTaskOperator scheduledTaskOperator,
        IRegistryOperator registryOperator,
        IFileSystemOperator fileSystem,
        ISystemCommandRunner commandRunner,
        IBootModeProvider bootModeProvider,
        IRestorePointProvider restorePointProvider,
        IPrivilegeChecker privilegeChecker,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger)
    {
        _pnpDriverEnumerator = pnpDriverEnumerator ?? throw new ArgumentNullException(nameof(pnpDriverEnumerator));
        _serviceOperator = serviceOperator ?? throw new ArgumentNullException(nameof(serviceOperator));
        _scheduledTaskOperator = scheduledTaskOperator ?? throw new ArgumentNullException(nameof(scheduledTaskOperator));
        _registryOperator = registryOperator ?? throw new ArgumentNullException(nameof(registryOperator));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _bootModeProvider = bootModeProvider ?? throw new ArgumentNullException(nameof(bootModeProvider));
        _restorePointProvider = restorePointProvider ?? throw new ArgumentNullException(nameof(restorePointProvider));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<NvPurgePlan> ScanPurgePlanAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInfo("NvPurge", "Scanning NVIDIA driver footprint in read-only mode...");

        WindowsBootMode bootMode = _bootModeProvider.GetBootMode();
        bool isAdmin = _privilegeChecker.IsAdministrator();

        IReadOnlyList<PnpDriverPackageInfo> rawDrivers =
            await _pnpDriverEnumerator.EnumerateSignedDriversAsync(cancellationToken).ConfigureAwait(false);

        var drivers = new List<PurgeDriverPackageItem>();
        var seenInfNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (PnpDriverPackageInfo pkg in rawDrivers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!NvPurgeSafetyPolicy.IsAllowedDriverPackage(pkg))
            {
                continue;
            }

            string inf = pkg.InfName.Trim();
            if (seenInfNames.Add(inf))
            {
                drivers.Add(new PurgeDriverPackageItem(
                    inf,
                    pkg.DeviceName,
                    pkg.DeviceClass,
                    pkg.DriverVersion,
                    pkg.Manufacturer,
                    pkg.DriverProviderName));
            }
        }

        var services = new List<PurgeServiceItem>();
        foreach (string serviceName in NvPurgeSafetyPolicy.AllowedServices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WindowsServiceInfo? svc = _serviceOperator.GetService(serviceName);
            if (svc is not null && NvPurgeSafetyPolicy.IsAllowedService(svc.ServiceName))
            {
                services.Add(new PurgeServiceItem(svc.ServiceName, svc.DisplayName, svc.State, svc.StartMode));
            }
        }

        IReadOnlyList<ScheduledTaskEntry> allTasks =
            await _scheduledTaskOperator.EnumerateTasksAsync(cancellationToken).ConfigureAwait(false);

        var tasks = new List<PurgeScheduledTaskItem>();
        var seenTasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ScheduledTaskEntry task in allTasks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!NvPurgeSafetyPolicy.IsAllowedScheduledTask(task.TaskPath, task.TaskName))
            {
                continue;
            }

            if (seenTasks.Add(task.TaskPath))
            {
                tasks.Add(new PurgeScheduledTaskItem(task.TaskPath, task.TaskName, task.State));
            }
        }

        var directories = new List<PurgeDirectoryItem>();
        foreach ((string dirPath, bool requiresAdmin) in NvPurgeSafetyPolicy.GetAllowedDirectories(_env))
        {
            cancellationToken.ThrowIfCancellationRequested();
            DirectoryScanStats stats = _fileSystem.ScanDirectory(dirPath);
            if (stats.Exists)
            {
                directories.Add(new PurgeDirectoryItem(
                    dirPath,
                    stats.FileCount,
                    stats.TotalBytes,
                    ByteSizeFormatter.FormatDetailed(stats.TotalBytes),
                    requiresAdmin));
            }
        }

        var registryRoots = new List<PurgeRegistryRootItem>();
        foreach ((RegistryHiveKind hive, string subKeyPath, bool requiresAdmin) in NvPurgeSafetyPolicy.AllowedRegistryRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_registryOperator.KeyExists(hive, subKeyPath))
            {
                string hivePrefix = hive == RegistryHiveKind.LocalMachine ? "HKLM" : "HKCU";
                registryRoots.Add(new PurgeRegistryRootItem(
                    hive,
                    subKeyPath,
                    $@"{hivePrefix}\{subKeyPath}",
                    requiresAdmin));
            }
        }

        WindowsUpdateDriverPolicyStatus wuStatus = GetWindowsUpdateDriverPolicyStatus();

        _logger.LogInfo(
            "NvPurge",
            $"Scan complete (Boot={bootMode}, Admin={isAdmin}): {drivers.Count} driver package(s), {services.Count} service(s), {tasks.Count} task(s), {directories.Count} directory(ies), {registryRoots.Count} registry root(s).");

        return new NvPurgePlan(
            DateTime.UtcNow,
            bootMode,
            isAdmin,
            wuStatus,
            drivers,
            services,
            tasks,
            directories,
            registryRoots);
    }

    public WindowsUpdateDriverPolicyStatus GetWindowsUpdateDriverPolicyStatus()
    {
        int? currentValue = ReadRegistryDword(
            RegistryHiveKind.LocalMachine,
            DriverSearchingRegistryPath,
            SearchOrderConfigValueName);

        string backupPath = Path.Combine(_env.NvForgeBackupsDirectory, WindowsUpdateBackupFileName);
        WindowsUpdateBackupRecord? backup = ReadWindowsUpdateBackup(backupPath);

        bool isPaused = currentValue == 0;
        return new WindowsUpdateDriverPolicyStatus(
            isPaused,
            currentValue,
            backup?.OriginalValue,
            backup is not null,
            backupPath);
    }

    public Task<bool> RestoreWindowsUpdateDriverPolicyAsync(
        bool isDryRun,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        WindowsUpdateDriverPolicyStatus status = GetWindowsUpdateDriverPolicyStatus();
        WindowsUpdateBackupRecord? backup = ReadWindowsUpdateBackup(status.BackupFilePath);

        if (isDryRun)
        {
            string targetDesc = backup is not null
                ? (backup.OriginalValuePresent && backup.OriginalValue.HasValue
                    ? $"restore SearchOrderConfig={backup.OriginalValue.Value}"
                    : "delete SearchOrderConfig (was not present originally)")
                : "set SearchOrderConfig=1 (Windows default)";

            _logger.LogInfo("NvPurge", $@"[DRY-RUN] Would {targetDesc} under HKLM\{DriverSearchingRegistryPath}.");
            return Task.FromResult(true);
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            _logger.LogError("NvPurge", "[ERROR] Administrator privileges are required to restore Windows Update driver policy.");
            return Task.FromResult(false);
        }

        try
        {
            if (backup is not null && !backup.OriginalValuePresent)
            {
                _registryOperator.DeleteValue(
                    RegistryHiveKind.LocalMachine,
                    DriverSearchingRegistryPath,
                    SearchOrderConfigValueName);
                _logger.LogInfo("NvPurge", $@"[OK] Removed temporary SearchOrderConfig override from HKLM\{DriverSearchingRegistryPath}.");
            }
            else
            {
                int restoreValue = backup?.OriginalValue ?? 1;
                _registryOperator.SetDwordValue(
                    RegistryHiveKind.LocalMachine,
                    DriverSearchingRegistryPath,
                    SearchOrderConfigValueName,
                    restoreValue);
                _logger.LogInfo("NvPurge", $@"[OK] Restored HKLM\{DriverSearchingRegistryPath}\{SearchOrderConfigValueName} = {restoreValue}.");
            }

            if (backup is not null)
            {
                WindowsUpdateBackupRecord updated = backup with
                {
                    IsPausedByNvForge = false,
                    RestoredAtUtc = DateTime.UtcNow
                };
                _fileSystem.WriteAllText(status.BackupFilePath, JsonSerializer.Serialize(updated, JsonOptions));
            }

            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            _logger.LogError("NvPurge", $"[ERROR] Failed to restore Windows Update driver policy: {ex.Message}");
            return Task.FromResult(false);
        }
    }

    public async Task<bool> ConfigureSafeModeBootAsync(
        bool enableSafeMode,
        bool isDryRun,
        CancellationToken cancellationToken = default)
    {
        string[] args = enableSafeMode
            ? ["/set", "{current}", "safeboot", "minimal"]
            : ["/deletevalue", "{current}", "safeboot"];

        if (isDryRun)
        {
            _logger.LogInfo("NvPurge", $"[DRY-RUN] Would run: bcdedit.exe {string.Join(' ', args)}");
            return true;
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            _logger.LogError("NvPurge", "[ERROR] Administrator privileges are required to modify Safe Mode boot configuration.");
            return false;
        }

        CommandExecutionResult result = await _commandRunner.RunAsync(
            WindowsSystemPaths.BcdEdit,
            args,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.IsSuccess)
        {
            _logger.LogInfo("NvPurge", $"[OK] Executed bcdedit.exe {string.Join(' ', args)}. Reboot manually when ready.");
            return true;
        }

        string errDetail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        _logger.LogError("NvPurge", $"[ERROR] bcdedit.exe exited with {result.ExitCode}: {errDetail.Trim()}");
        return false;
    }

    public async Task<NvPurgeExecutionResult> ExecutePurgeAsync(
        NvPurgePlan plan,
        NvPurgeExecutionOptions options,
        IProgress<PurgeStepProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(options);

        const int totalSteps = 7;

        if (!options.IsDryRun)
        {
            WindowsBootMode currentBootMode = _bootModeProvider.GetBootMode();
            if (currentBootMode == WindowsBootMode.Normal && !options.UnlockNormalModeOverride)
            {
                const string blockMsg = "Live NvPurge execution is blocked in Normal Windows Boot Mode. Boot into Safe Mode or enable the Normal Mode Override explicitly.";
                _logger.LogError("NvPurge", $"[ERROR] {blockMsg}");
                return new NvPurgeExecutionResult
                {
                    WasDryRun = false,
                    Blocked = true,
                    BlockReason = PurgeBlockReason.NormalBootModeBlocked,
                    BlockMessage = blockMsg
                };
            }

            if (!_privilegeChecker.IsAdministrator())
            {
                const string adminMsg = "Administrator privileges are required for Live NvPurge execution. Restart NvForge as Administrator or use Dry-Run Mode.";
                _logger.LogError("NvPurge", $"[ERROR] {adminMsg}");
                return new NvPurgeExecutionResult
                {
                    WasDryRun = false,
                    Blocked = true,
                    BlockReason = PurgeBlockReason.AdministratorRequired,
                    BlockMessage = adminMsg
                };
            }
        }

        bool isDryRun = options.IsDryRun;
        string modeTag = isDryRun ? "[DRY-RUN]" : "[LIVE]";
        _logger.LogInfo("NvPurge", $"{modeTag} Starting 7-step NvPurge workflow...");

        bool restorePointCreated = false;
        string? snapshotPath = null;
        bool wuPaused = false;
        int servicesDeleted = 0;
        int tasksDeleted = 0;
        int driversRemoved = 0;
        int directoriesProcessed = 0;
        int filesDeleted = 0;
        int filesSkipped = 0;
        long freedBytes = 0;
        int registryDeleted = 0;
        int rejectedUnsafe = 0;
        int errors = 0;

        // Step 1: Create Windows System Restore Point
        ReportStep(progress, 1, totalSteps, "System Restore Point", "Preparing restore point...");
        if (!options.CreateRestorePoint)
        {
            _logger.LogInfo("NvPurge", "[SKIP] Step 1/7: System Restore Point unchecked by user.");
        }
        else if (isDryRun)
        {
            _logger.LogInfo("NvPurge", "[DRY-RUN] Step 1/7: Would create Windows System Restore Point 'NvForge Pre-Purge'.");
        }
        else
        {
            RestorePointResult rp = await _restorePointProvider.CreateRestorePointAsync(
                "NvForge Pre-Purge Snapshot",
                cancellationToken).ConfigureAwait(false);

            if (rp.Succeeded)
            {
                restorePointCreated = true;
                _logger.LogInfo("NvPurge", $"[OK] Step 1/7: {rp.Message}");
            }
            else
            {
                _logger.LogWarning("NvPurge", $"[SKIP] Step 1/7: {rp.Message}");
            }
        }

        // Step 2: Export JSON backup snapshot of registry roots & WU policy
        ReportStep(progress, 2, totalSteps, "Registry JSON Snapshot", "Exporting backup snapshot...");
        string timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string candidateSnapshotPath = Path.Combine(_env.NvForgeBackupsDirectory, $"nvpurge_snapshot_{timestamp}.json");
        if (!options.ExportRegistrySnapshot)
        {
            _logger.LogInfo("NvPurge", "[SKIP] Step 2/7: Registry JSON snapshot unchecked by user.");
        }
        else if (isDryRun)
        {
            snapshotPath = candidateSnapshotPath;
            _logger.LogInfo("NvPurge", $"[DRY-RUN] Step 2/7: Would export JSON backup snapshot to '{candidateSnapshotPath}'.");
        }
        else
        {
            try
            {
                var exportedRoots = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
                foreach (PurgeRegistryRootItem regRoot in plan.RegistryRoots)
                {
                    if (!NvPurgeSafetyPolicy.IsAllowedRegistryRoot(regRoot.Hive, regRoot.SubKeyPath))
                    {
                        rejectedUnsafe++;
                        _logger.LogError("NvPurge", $"[ERROR] Rejected non-allowlisted registry root during snapshot: {regRoot.DisplayPath}");
                        continue;
                    }

                    exportedRoots[regRoot.DisplayPath] = _registryOperator.ExportKeyValues(regRoot.Hive, regRoot.SubKeyPath);
                }

                var snapshotPayload = new
                {
                    CreatedAtUtc = DateTime.UtcNow,
                    SearchOrderConfig = ReadRegistryDword(RegistryHiveKind.LocalMachine, DriverSearchingRegistryPath, SearchOrderConfigValueName),
                    RegistryRoots = exportedRoots
                };

                _fileSystem.CreateDirectory(_env.NvForgeBackupsDirectory);
                _fileSystem.WriteAllText(candidateSnapshotPath, JsonSerializer.Serialize(snapshotPayload, JsonOptions));
                snapshotPath = candidateSnapshotPath;
                _logger.LogInfo("NvPurge", $"[OK] Step 2/7: Exported pre-purge JSON snapshot to '{candidateSnapshotPath}'.");
            }
            catch (Exception ex)
            {
                errors++;
                _logger.LogError("NvPurge", $"[ERROR] Step 2/7: Failed to export JSON snapshot: {ex.Message}");
            }
        }

        // Step 3: Pause Windows Update automatic driver installation
        ReportStep(progress, 3, totalSteps, "Windows Update Driver Policy", "Pausing automatic driver updates...");
        if (!options.PauseWindowsUpdateDrivers)
        {
            _logger.LogInfo("NvPurge", "[SKIP] Step 3/7: Pause Windows Update driver auto-install unchecked by user.");
        }
        else if (isDryRun)
        {
            _logger.LogInfo("NvPurge", $@"[DRY-RUN] Step 3/7: Would save original SearchOrderConfig and set HKLM\{DriverSearchingRegistryPath}\{SearchOrderConfigValueName} = 0.");
        }
        else
        {
            try
            {
                int? currentVal = ReadRegistryDword(
                    RegistryHiveKind.LocalMachine,
                    DriverSearchingRegistryPath,
                    SearchOrderConfigValueName);

                string backupPath = Path.Combine(_env.NvForgeBackupsDirectory, WindowsUpdateBackupFileName);
                WindowsUpdateBackupRecord? existingBackup = ReadWindowsUpdateBackup(backupPath);

                if (existingBackup is null || !existingBackup.IsPausedByNvForge)
                {
                    var backupRecord = new WindowsUpdateBackupRecord(
                        OriginalValuePresent: currentVal.HasValue,
                        OriginalValue: currentVal,
                        IsPausedByNvForge: true,
                        PausedAtUtc: DateTime.UtcNow,
                        RestoredAtUtc: null);

                    _fileSystem.CreateDirectory(_env.NvForgeBackupsDirectory);
                    _fileSystem.WriteAllText(backupPath, JsonSerializer.Serialize(backupRecord, JsonOptions));
                }

                _registryOperator.SetDwordValue(
                    RegistryHiveKind.LocalMachine,
                    DriverSearchingRegistryPath,
                    SearchOrderConfigValueName,
                    0);

                wuPaused = true;
                _logger.LogInfo("NvPurge", $@"[OK] Step 3/7: Set HKLM\{DriverSearchingRegistryPath}\{SearchOrderConfigValueName} = 0 (original backed up).");
            }
            catch (Exception ex)
            {
                errors++;
                _logger.LogError("NvPurge", $"[ERROR] Step 3/7: Failed to pause Windows Update driver policy: {ex.Message}");
            }
        }

        // Step 4: Stop & Delete Verified Services and Scheduled Tasks
        ReportStep(progress, 4, totalSteps, "Services & Scheduled Tasks", "Processing NVIDIA services and tasks...");
        if (!options.RemoveServices)
        {
            _logger.LogInfo("NvPurge", "[SKIP] Step 4a/7: NVIDIA service removal unchecked by user.");
        }
        else
        {
            foreach (PurgeServiceItem svc in plan.Services.Where(s => s.IsSelected))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!NvPurgeSafetyPolicy.IsAllowedService(svc.ServiceName))
                {
                    rejectedUnsafe++;
                    _logger.LogError("NvPurge", $"[ERROR] Blocked non-allowlisted service '{svc.ServiceName}'.");
                    continue;
                }

                if (isDryRun)
                {
                    _logger.LogInfo("NvPurge", $"[DRY-RUN] Would stop and delete service '{svc.ServiceName}'.");
                    continue;
                }

                bool stopped = await _serviceOperator.StopServiceAsync(
                    svc.ServiceName,
                    TimeSpan.FromSeconds(10),
                    cancellationToken).ConfigureAwait(false);

                if (!stopped)
                {
                    _logger.LogWarning("NvPurge", $"[SKIP] Service '{svc.ServiceName}' did not stop cleanly within timeout; attempting delete.");
                }

                bool deleted = await _serviceOperator.DeleteServiceAsync(svc.ServiceName, cancellationToken).ConfigureAwait(false);
                if (deleted)
                {
                    servicesDeleted++;
                    _logger.LogInfo("NvPurge", $"[OK] Stopped and deleted service '{svc.ServiceName}'.");
                }
                else
                {
                    errors++;
                    _logger.LogError("NvPurge", $"[ERROR] Failed to delete service '{svc.ServiceName}'.");
                }
            }
        }

        if (!options.RemoveScheduledTasks)
        {
            _logger.LogInfo("NvPurge", "[SKIP] Step 4b/7: NVIDIA scheduled task removal unchecked by user.");
        }
        else
        {
            foreach (PurgeScheduledTaskItem task in plan.ScheduledTasks.Where(t => t.IsSelected))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!NvPurgeSafetyPolicy.IsAllowedScheduledTask(task.TaskPath, task.TaskName))
                {
                    rejectedUnsafe++;
                    _logger.LogError("NvPurge", $"[ERROR] Blocked non-allowlisted scheduled task '{task.TaskPath}'.");
                    continue;
                }

                if (isDryRun)
                {
                    _logger.LogInfo("NvPurge", $"[DRY-RUN] Would delete scheduled task '{task.TaskPath}'.");
                    continue;
                }

                bool deleted = await _scheduledTaskOperator.DeleteTaskAsync(task.TaskPath, cancellationToken).ConfigureAwait(false);
                if (deleted)
                {
                    tasksDeleted++;
                    _logger.LogInfo("NvPurge", $"[OK] Deleted scheduled task '{task.TaskPath}'.");
                }
                else
                {
                    errors++;
                    _logger.LogError("NvPurge", $"[ERROR] Failed to delete scheduled task '{task.TaskPath}'.");
                }
            }
        }

        // Step 5: Remove Verified NVIDIA Driver Packages via pnputil
        ReportStep(progress, 5, totalSteps, "Driver Store Packages", "Removing verified NVIDIA INF packages...");
        if (!options.RemoveDriverPackages)
        {
            _logger.LogInfo("NvPurge", "[SKIP] Step 5/7: Driver package removal unchecked by user.");
        }
        else
        {
            foreach (PurgeDriverPackageItem pkg in plan.DriverPackages.Where(d => d.IsSelected))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var probeRecord = new PnpDriverPackageInfo(
                    pkg.InfName,
                    pkg.Manufacturer,
                    pkg.DeviceName,
                    pkg.DeviceClass,
                    pkg.DriverVersion,
                    pkg.DriverProviderName,
                    string.Empty);

                if (!NvPurgeSafetyPolicy.IsAllowedDriverPackage(probeRecord))
                {
                    rejectedUnsafe++;
                    _logger.LogError("NvPurge", $"[ERROR] Blocked unsafe/non-NVIDIA driver package '{pkg.InfName}' ({pkg.Manufacturer} / {pkg.DeviceName}).");
                    continue;
                }

                string cleanInf = pkg.InfName.Trim();
                if (isDryRun)
                {
                    _logger.LogInfo("NvPurge", $"[DRY-RUN] Would run: pnputil.exe /delete-driver {cleanInf} /uninstall /force ({pkg.DeviceName})");
                    continue;
                }

                CommandExecutionResult cmdResult = await _commandRunner.RunAsync(
                    WindowsSystemPaths.PnpUtil,
                    ["/delete-driver", cleanInf, "/uninstall", "/force"],
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (cmdResult.IsSuccess)
                {
                    driversRemoved++;
                    _logger.LogInfo("NvPurge", $"[OK] Removed driver package '{cleanInf}' ({pkg.DeviceName}).");
                }
                else
                {
                    errors++;
                    _logger.LogError("NvPurge", $"[ERROR] pnputil.exe failed for '{cleanInf}' (exit {cmdResult.ExitCode}).");
                }
            }
        }

        // Step 6: Remove Verified NVIDIA Folders
        ReportStep(progress, 6, totalSteps, "NVIDIA Directories", "Cleaning verified NVIDIA directories...");
        if (!options.RemoveDirectories)
        {
            _logger.LogInfo("NvPurge", "[SKIP] Step 6/7: Directory cleanup unchecked by user.");
        }
        else
        {
            foreach (PurgeDirectoryItem dir in plan.Directories.Where(d => d.IsSelected))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!NvPurgeSafetyPolicy.IsAllowedDirectory(dir.DirectoryPath, _env))
                {
                    rejectedUnsafe++;
                    _logger.LogError("NvPurge", $"[ERROR] Blocked non-allowlisted directory '{dir.DirectoryPath}'.");
                    continue;
                }

                if (isDryRun)
                {
                    _logger.LogInfo("NvPurge", $"[DRY-RUN] Would clean and remove directory '{dir.DirectoryPath}' ({dir.FileCount} files, {dir.SizeFormatted}).");
                    continue;
                }

                DirectoryCleanupResult cleanup = _fileSystem.CleanDirectoryContents(
                    dir.DirectoryPath,
                    removeRootDirectory: true,
                    cancellationToken);

                directoriesProcessed++;
                filesDeleted += cleanup.DeletedFiles;
                filesSkipped += cleanup.SkippedFiles;
                freedBytes += cleanup.FreedBytes;
                errors += cleanup.FailedFiles;

                foreach (string skipped in cleanup.SkippedPaths)
                {
                    _logger.LogWarning("NvPurge", $"[SKIP] Locked or protected file skipped: '{skipped}'.");
                }

                foreach (string err in cleanup.ErrorMessages)
                {
                    _logger.LogError("NvPurge", $"[ERROR] Directory cleanup error: {err}");
                }

                _logger.LogInfo(
                    "NvPurge",
                    $"[OK] Processed '{dir.DirectoryPath}': deleted {cleanup.DeletedFiles} file(s) ({ByteSizeFormatter.FormatDetailed(cleanup.FreedBytes)}), skipped {cleanup.SkippedFiles}.");
            }
        }

        // Step 7: Remove Verified NVIDIA Registry Keys
        ReportStep(progress, 7, totalSteps, "NVIDIA Registry Roots", "Removing verified NVIDIA registry keys...");
        if (!options.RemoveRegistryKeys)
        {
            _logger.LogInfo("NvPurge", "[SKIP] Step 7/7: Registry key removal unchecked by user.");
        }
        else
        {
            foreach (PurgeRegistryRootItem reg in plan.RegistryRoots.Where(r => r.IsSelected))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!NvPurgeSafetyPolicy.IsAllowedRegistryRoot(reg.Hive, reg.SubKeyPath))
                {
                    rejectedUnsafe++;
                    _logger.LogError("NvPurge", $"[ERROR] Blocked non-allowlisted registry root '{reg.DisplayPath}'.");
                    continue;
                }

                if (isDryRun)
                {
                    _logger.LogInfo("NvPurge", $"[DRY-RUN] Would delete registry tree '{reg.DisplayPath}'.");
                    continue;
                }

                try
                {
                    bool deleted = _registryOperator.DeleteKeyTree(reg.Hive, reg.SubKeyPath);
                    if (deleted)
                    {
                        registryDeleted++;
                        _logger.LogInfo("NvPurge", $"[OK] Deleted registry key '{reg.DisplayPath}'.");
                    }
                    else
                    {
                        _logger.LogInfo("NvPurge", $"[SKIP] Registry key '{reg.DisplayPath}' was already absent.");
                    }
                }
                catch (Exception ex)
                {
                    errors++;
                    _logger.LogError("NvPurge", $"[ERROR] Failed to delete registry key '{reg.DisplayPath}': {ex.Message}");
                }
            }
        }

        _logger.LogInfo(
            "NvPurge",
            $"{modeTag} NvPurge finished. Drivers={driversRemoved}, Services={servicesDeleted}, Tasks={tasksDeleted}, FilesDeleted={filesDeleted}, FilesSkipped={filesSkipped}, RegistryDeleted={registryDeleted}, RejectedUnsafe={rejectedUnsafe}, Errors={errors}.");

        return new NvPurgeExecutionResult
        {
            WasDryRun = isDryRun,
            Blocked = false,
            BlockReason = PurgeBlockReason.None,
            RestorePointCreated = restorePointCreated,
            SnapshotFilePath = snapshotPath,
            WindowsUpdatePaused = wuPaused,
            ServicesDeleted = servicesDeleted,
            TasksDeleted = tasksDeleted,
            DriverPackagesRemoved = driversRemoved,
            DirectoriesProcessed = directoriesProcessed,
            FilesDeleted = filesDeleted,
            FilesSkipped = filesSkipped,
            FreedBytes = freedBytes,
            RegistryKeysDeleted = registryDeleted,
            RejectedUnsafeItems = rejectedUnsafe,
            ErrorsCount = errors,
            RebootRecommended = !isDryRun
        };
    }

    private int? ReadRegistryDword(RegistryHiveKind hive, string subKeyPath, string valueName)
    {
        try
        {
            object? raw = _registryOperator.GetValue(hive, subKeyPath, valueName);
            return raw is null ? null : Convert.ToInt32(raw, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    private WindowsUpdateBackupRecord? ReadWindowsUpdateBackup(string backupPath)
    {
        if (!_fileSystem.FileExists(backupPath))
        {
            return null;
        }

        try
        {
            string json = _fileSystem.ReadAllText(backupPath);
            return JsonSerializer.Deserialize<WindowsUpdateBackupRecord>(json);
        }
        catch
        {
            return null;
        }
    }

    private static void ReportStep(
        IProgress<PurgeStepProgress>? progress,
        int stepNumber,
        int totalSteps,
        string stepName,
        string detail)
    {
        progress?.Report(new PurgeStepProgress(stepNumber, totalSteps, stepName, detail));
    }

    private sealed record WindowsUpdateBackupRecord(
        bool OriginalValuePresent,
        int? OriginalValue,
        bool IsPausedByNvForge,
        DateTime PausedAtUtc,
        DateTime? RestoredAtUtc);
}
