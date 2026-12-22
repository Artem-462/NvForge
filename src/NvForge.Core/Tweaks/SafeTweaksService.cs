using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Tweaks;

/// <summary>
/// Orchestrates Safe Tweaks inspection, baseline/DRS backup, Dry-Run-guarded application, and one-click rollback.
/// </summary>
public sealed class SafeTweaksService
{
    private readonly MsiModeTweak _msiTweak;
    private readonly MpoTweak _mpoTweak;
    private readonly HagsTweak _hagsTweak;
    private readonly TelemetryTweak _telemetryTweak;
    private readonly DriverProfileTweakService _driverProfileTweak;
    private readonly TweakSnapshotService _snapshotService;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly IDiagnosticLogger _logger;

    public SafeTweaksService(
        IPciDeviceEnumerator pciEnumerator,
        IRegistryOperator registry,
        IServiceOperator services,
        IScheduledTaskOperator tasks,
        INvApiDrsClient drsClient,
        IFileSystemOperator fileSystem,
        IEnvironmentPathProvider env,
        IPrivilegeChecker privilegeChecker,
        IDiagnosticLogger logger)
    {
        ArgumentNullException.ThrowIfNull(pciEnumerator);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(drsClient);
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(env);

        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _msiTweak = new MsiModeTweak(pciEnumerator, registry, _logger);
        _mpoTweak = new MpoTweak(registry, _logger);
        _hagsTweak = new HagsTweak(registry, _logger);
        _telemetryTweak = new TelemetryTweak(registry, services, tasks, _logger);
        _driverProfileTweak = new DriverProfileTweakService(drsClient, _logger);
        _snapshotService = new TweakSnapshotService(fileSystem, env, _logger);
    }

    public Task<SafeTweaksSystemState> ScanStateAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ScanInternalAsync(cancellationToken), cancellationToken);
    }

    public Task<SafeTweaksApplyResult> ApplyTweaksAsync(
        SafeTweaksDesiredConfig desired,
        bool isDryRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(desired);
        return Task.Run(() => ApplyInternalAsync(desired, isDryRun, cancellationToken), cancellationToken);
    }

    public Task<SafeTweaksRestoreResult> RestoreBaselineAsync(
        bool isDryRun,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => RestoreInternalAsync(isDryRun, cancellationToken), cancellationToken);
    }

    private async Task<SafeTweaksSystemState> ScanInternalAsync(CancellationToken cancellationToken)
    {
        _logger.LogInfo("SafeTweaks", "Scanning system tweaks and NVAPI global driver profile (read-only)...");

        MsiModeTweakState msi = await _msiTweak.InspectAsync(cancellationToken).ConfigureAwait(false);
        MpoTweakState mpo = _mpoTweak.Inspect();
        HagsTweakState hags = _hagsTweak.Inspect();
        TelemetryTweakState telemetry = await _telemetryTweak.InspectAsync(cancellationToken).ConfigureAwait(false);
        DriverProfileState driverProfile = _driverProfileTweak.Inspect();

        return new SafeTweaksSystemState(
            DateTime.UtcNow,
            _privilegeChecker.IsAdministrator(),
            _snapshotService.HasBaseline(),
            _snapshotService.BaselineFilePath,
            msi,
            mpo,
            hags,
            telemetry,
            driverProfile);
    }

    private async Task<SafeTweaksApplyResult> ApplyInternalAsync(
        SafeTweaksDesiredConfig desired,
        bool isDryRun,
        CancellationToken cancellationToken)
    {
        if (!DriverProfileTweakService.IsValidFpsLimit(desired.FrameRateLimitFps))
        {
            return new SafeTweaksApplyResult
            {
                WasDryRun = isDryRun,
                ErrorsCount = 1,
                SummaryMessage = $"Invalid Frame Rate Limit {desired.FrameRateLimitFps} FPS."
            };
        }

        SafeTweaksSystemState currentState = await ScanInternalAsync(cancellationToken).ConfigureAwait(false);

        bool requiresAdminMutation =
            HasMsiPendingChanges(currentState.MsiMode, desired.EnableMsiMode, desired.MsiPriority) ||
            HasMpoPendingChange(currentState.Mpo, desired.DisableMpo) ||
            HasHagsPendingChange(currentState.Hags, desired.EnableHags) ||
            HasTelemetryPendingChange(currentState.Telemetry, desired.DisableNvidiaTelemetry);

        if (!isDryRun && requiresAdminMutation && !currentState.IsAdministrator)
        {
            _logger.LogWarning("SafeTweaks", "[BLOCKED] Administrator privileges are required to modify HKLM registry, services, or tasks.");
            return new SafeTweaksApplyResult
            {
                WasDryRun = false,
                BlockedAdminRequired = true,
                SummaryMessage = "Administrator privileges are required for live Windows tweak changes."
            };
        }

        (string baselinePath, string snapshotPath) =
            _snapshotService.SaveBaselineAndTimestampedSnapshot(currentState, isDryRun);

        string? drsBackupDir = null;
        if (HasDriverProfilePendingChange(currentState.DriverProfile, desired))
        {
            drsBackupDir = _snapshotService.BackupNvidiaDrsBinaries(isDryRun);
        }

        int applied = 0;
        int rejected = 0;
        int errors = 0;
        bool rebootRecommended = false;

        try
        {
            (int msiApplied, int msiRejected, bool msiChanged) = _msiTweak.Apply(
                currentState.MsiMode.Devices,
                desired.EnableMsiMode,
                desired.MsiPriority,
                isDryRun);
            applied += msiApplied;
            rejected += msiRejected;
            if (msiChanged && !isDryRun)
            {
                rebootRecommended = true;
            }

            if (_mpoTweak.Apply(desired.DisableMpo, isDryRun))
            {
                applied++;
                if (!isDryRun)
                {
                    rebootRecommended = true;
                }
            }

            if (_hagsTweak.Apply(desired.EnableHags, isDryRun))
            {
                applied++;
                if (!isDryRun)
                {
                    rebootRecommended = true;
                }
            }

            if (await _telemetryTweak.ApplyAsync(desired.DisableNvidiaTelemetry, isDryRun, cancellationToken).ConfigureAwait(false))
            {
                applied++;
            }

            (bool drsChanged, bool drsOk, string drsError) = _driverProfileTweak.Apply(desired, isDryRun);
            if (drsChanged)
            {
                if (drsOk)
                {
                    applied++;
                }
                else
                {
                    errors++;
                    _logger.LogError("SafeTweaks", drsError);
                }
            }
        }
        catch (Exception ex)
        {
            errors++;
            _logger.LogError("SafeTweaks", $"Failed while applying tweaks: {ex.Message}");
        }

        return new SafeTweaksApplyResult
        {
            WasDryRun = isDryRun,
            BlockedAdminRequired = false,
            BaselineFilePath = baselinePath,
            SnapshotFilePath = snapshotPath,
            DrsBackupDirectory = drsBackupDir,
            AppliedCount = applied,
            RejectedUnsafeCount = rejected,
            ErrorsCount = errors,
            RebootRecommended = rebootRecommended,
            SummaryMessage = isDryRun
                ? $"[Dry-Run] Simulated {applied} tweak change(s)."
                : $"Applied {applied} tweak change(s) ({errors} error(s))."
        };
    }

    private async Task<SafeTweaksRestoreResult> RestoreInternalAsync(
        bool isDryRun,
        CancellationToken cancellationToken)
    {
        SafeTweaksSystemState currentState = await ScanInternalAsync(cancellationToken).ConfigureAwait(false);
        BaselineLoadResult baselineLoad = _snapshotService.LoadBaselineDetailed();
        TweakBaselineSnapshot? savedBaseline = baselineLoad.Snapshot;

        if (!isDryRun && !currentState.IsAdministrator)
        {
            _logger.LogWarning("SafeTweaks", "[BLOCKED] Administrator privileges are required to restore Windows baseline tweaks.");
            return new SafeTweaksRestoreResult
            {
                WasDryRun = false,
                BlockedAdminRequired = true,
                UsedSavedBaseline = savedBaseline is not null,
                BaselineFilePath = _snapshotService.BaselineFilePath,
                SummaryMessage = "Administrator privileges are required to restore baseline tweaks."
            };
        }

        string? drsBackupDir = null;
        if (currentState.DriverProfile.IsNvApiAvailable)
        {
            drsBackupDir = _snapshotService.BackupNvidiaDrsBinaries(isDryRun);
        }

        int restored = 0;
        int errors = 0;
        bool rebootRecommended = false;

        try
        {
            if (savedBaseline is not null)
            {
                if (savedBaseline.MsiDevices.Count == 0 && currentState.MsiMode.Devices.Count > 0)
                {
                    _logger.LogWarning(
                        "SafeTweaks",
                        "Saved baseline snapshot contains no MSI device entries; preserving current GPU MSI Mode state.");
                    (int msiPreservedRestored, _, bool msiPreservedChanged) =
                        _msiTweak.RestoreWithoutBaseline(currentState.MsiMode.Devices, isDryRun);
                    restored += msiPreservedRestored;
                    if (msiPreservedChanged && !isDryRun)
                    {
                        rebootRecommended = true;
                    }
                }
                else
                {
                    (int msiRestored, _, bool msiChanged) = _msiTweak.RestoreFromBaseline(savedBaseline.MsiDevices, isDryRun);
                    restored += msiRestored;
                    if (msiChanged && !isDryRun)
                    {
                        rebootRecommended = true;
                    }
                }

                if (_mpoTweak.RestoreFromBaseline(savedBaseline.OriginalOverlayTestMode, isDryRun))
                {
                    restored++;
                    if (!isDryRun)
                    {
                        rebootRecommended = true;
                    }
                }

                if (_hagsTweak.RestoreFromBaseline(savedBaseline.OriginalHwSchMode, isDryRun))
                {
                    restored++;
                    if (!isDryRun)
                    {
                        rebootRecommended = true;
                    }
                }

                if (await _telemetryTweak.RestoreFromBaselineAsync(savedBaseline, isDryRun, cancellationToken).ConfigureAwait(false))
                {
                    restored++;
                }

                (bool drsChanged, bool drsOk, _) = _driverProfileTweak.RestoreFromRawBaseline(
                    savedBaseline.HasDriverProfileBaseline ? savedBaseline.DriverProfileRaw : null,
                    isDryRun);
                if (drsChanged)
                {
                    if (drsOk)
                    {
                        restored++;
                    }
                    else
                    {
                        errors++;
                    }
                }
            }
            else
            {
                string baselineReason = baselineLoad.Status == BaselineLoadStatus.Corrupted
                    ? $"Baseline snapshot '{_snapshotService.BaselineFilePath}' is corrupted or unreadable ({baselineLoad.ErrorMessage})."
                    : $"Baseline snapshot '{_snapshotService.BaselineFilePath}' was not found.";

                _logger.LogWarning(
                    "SafeTweaks",
                    $"{baselineReason} Falling back to safe Windows/NVIDIA defaults while preserving current GPU MSI Mode state (MSISupported will not be forced to 0).");

                (int msiRestored, _, bool msiChanged) = _msiTweak.RestoreWithoutBaseline(currentState.MsiMode.Devices, isDryRun);
                restored += msiRestored;
                if (msiChanged && !isDryRun)
                {
                    rebootRecommended = true;
                }

                SafeTweaksDesiredConfig defaults = SafeTweaksPresets.WindowsAndNvidiaDefaultsForState(currentState.MsiMode);

                if (_mpoTweak.Apply(defaults.DisableMpo, isDryRun))
                {
                    restored++;
                    if (!isDryRun)
                    {
                        rebootRecommended = true;
                    }
                }

                if (_hagsTweak.Apply(defaults.EnableHags, isDryRun))
                {
                    restored++;
                    if (!isDryRun)
                    {
                        rebootRecommended = true;
                    }
                }

                if (await _telemetryTweak.ApplyAsync(defaults.DisableNvidiaTelemetry, isDryRun, cancellationToken).ConfigureAwait(false))
                {
                    restored++;
                }

                (bool drsChanged, bool drsOk, _) = _driverProfileTweak.Apply(defaults, isDryRun);
                if (drsChanged)
                {
                    if (drsOk)
                    {
                        restored++;
                    }
                    else
                    {
                        errors++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            errors++;
            _logger.LogError("SafeTweaks", $"Failed to restore baseline: {ex.Message}");
        }

        return new SafeTweaksRestoreResult
        {
            WasDryRun = isDryRun,
            BlockedAdminRequired = false,
            UsedSavedBaseline = savedBaseline is not null,
            BaselineFilePath = _snapshotService.BaselineFilePath,
            DrsBackupDirectory = drsBackupDir,
            RestoredCount = restored,
            ErrorsCount = errors,
            RebootRecommended = rebootRecommended,
            SummaryMessage = isDryRun
                ? $"[Dry-Run] Simulated restoring {restored} baseline item(s)."
                : $"Restored {restored} baseline item(s) ({errors} error(s))."
        };
    }

    private static bool HasMsiPendingChanges(MsiModeTweakState state, bool enableMsi, MsiDevicePriority priority)
    {
        int target = enableMsi ? 1 : 0;
        return state.Devices.Any(d => d.RawMsiSupported != target || d.Priority != priority);
    }

    private static bool HasMpoPendingChange(MpoTweakState state, bool disableMpo) =>
        state.IsDisabled != disableMpo || (!disableMpo && state.RawOverlayTestMode is not null);

    private static bool HasHagsPendingChange(HagsTweakState state, bool enableHags) =>
        state.RawHwSchMode != (enableHags ? HagsTweak.EnabledValue : HagsTweak.DisabledValue);

    private static bool HasTelemetryPendingChange(TelemetryTweakState state, bool disableTelemetry)
    {
        int targetReg = disableTelemetry ? 0 : 1;
        if (state.RawOptInOrOutPreference != targetReg)
        {
            return true;
        }

        if (state.Tasks.Any(t => t.IsDisabled != disableTelemetry))
        {
            return true;
        }

        if (state.ServicePresent)
        {
            if (disableTelemetry)
            {
                return !string.Equals(state.ServiceState, "Stopped", StringComparison.OrdinalIgnoreCase) ||
                       !string.Equals(state.ServiceStartMode, "Disabled", StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(state.ServiceStartMode, "Disabled", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool HasDriverProfilePendingChange(DriverProfileState state, SafeTweaksDesiredConfig desired) =>
        state.IsNvApiAvailable &&
        (state.LowLatencyMode != desired.LowLatencyMode ||
         state.FrameRateLimitFps != desired.FrameRateLimitFps ||
         state.PowerManagementMode != desired.PowerManagementMode ||
         state.ShaderCacheSize != desired.ShaderCacheSize);
}
