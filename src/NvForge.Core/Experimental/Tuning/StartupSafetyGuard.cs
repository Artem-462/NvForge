using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Experimental.Tuning;

public enum StartupGuardOutcome
{
    NotEnabled = 0,
    SkippedByKeyboardBypass = 1,
    TrippedSafetyFuse = 2,
    FailedWithoutHardwareMutation = 3,
    AppliedPowerLimitOnlyReadyToExit = 4,
    AppliedAndRunningFanCurve = 5
}

public sealed record StartupGuardResult(
    StartupGuardOutcome Outcome,
    string? ResetReason,
    string Message);

/// <summary>
/// 4-layer safety guard executed on <c>--startup</c> before applying any saved Power Limit or Fan Curve.
/// </summary>
public sealed class StartupSafetyGuard
{
    public static readonly TimeSpan FanCurveStabilityWindow = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan PowerLimitOnlyStabilityWindow = TimeSpan.FromSeconds(15);

    private readonly StartupTuningStore _store;
    private readonly GpuTuningService _tuningService;
    private readonly IStartupTaskManager _taskManager;
    private readonly ISystemCrashEventReader _crashEventReader;
    private readonly IStartupKeyBypassChecker _keyBypassChecker;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly IDiagnosticLogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _powerOnlyStabilityWindow;
    private readonly TimeSpan _fanCurveStabilityWindow;

    public StartupSafetyGuard(
        StartupTuningStore store,
        GpuTuningService tuningService,
        IStartupTaskManager taskManager,
        ISystemCrashEventReader crashEventReader,
        IStartupKeyBypassChecker keyBypassChecker,
        IPrivilegeChecker privilegeChecker,
        IDiagnosticLogger logger,
        TimeProvider? timeProvider = null,
        TimeSpan? powerOnlyStabilityWindow = null,
        TimeSpan? fanCurveStabilityWindow = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _tuningService = tuningService ?? throw new ArgumentNullException(nameof(tuningService));
        _taskManager = taskManager ?? throw new ArgumentNullException(nameof(taskManager));
        _crashEventReader = crashEventReader ?? throw new ArgumentNullException(nameof(crashEventReader));
        _keyBypassChecker = keyBypassChecker ?? throw new ArgumentNullException(nameof(keyBypassChecker));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _powerOnlyStabilityWindow = powerOnlyStabilityWindow ?? PowerLimitOnlyStabilityWindow;
        _fanCurveStabilityWindow = fanCurveStabilityWindow ?? FanCurveStabilityWindow;
    }

    public async Task<StartupGuardResult> ExecuteStartupAsync(CancellationToken cancellationToken = default)
    {
        StartupTuningProfile profile = _store.Load();
        if (!profile.IsEnabled || (!profile.ApplyPowerLimit && !profile.ApplyFanCurve))
        {
            return new StartupGuardResult(StartupGuardOutcome.NotEnabled, null, "Startup tuning is disabled.");
        }

        // Layer 4: Emergency keyboard bypass (Left Ctrl / Left Shift held at logon).
        if (_keyBypassChecker.IsBypassKeyPressed())
        {
            _logger.LogInfo(
                "Tuning.StartupGuard",
                "Emergency bypass key (Left Ctrl/Shift) detected at logon. Skipping startup tuning without changing profile.");
            return new StartupGuardResult(
                StartupGuardOutcome.SkippedByKeyboardBypass,
                null,
                "Skipped startup tuning due to emergency bypass key.");
        }

        // Layer 1: Leftover canary lock indicates a previous startup apply crashed/BSODed/froze.
        if (_store.HasCanaryLock())
        {
            return await TripSafetyFuseAsync(
                profile,
                StartupAutoResetReasons.PendingLockFound,
                "Found leftover startup_apply_pending.lock from an interrupted logon apply.",
                cancellationToken).ConfigureAwait(false);
        }

        // Layer 2: Windows System Event Log check strictly newer than LastAppliedUtc.
        if (profile.LastAppliedUtc.HasValue)
        {
            IReadOnlyList<SystemCrashEventRecord> crashEvents =
                await _crashEventReader.ReadCrashEventsSinceAsync(profile.LastAppliedUtc.Value, cancellationToken)
                    .ConfigureAwait(false);

            SystemCrashEventRecord? relevant = crashEvents
                .Where(e => e.TimeCreatedUtc > profile.LastAppliedUtc.Value)
                .OrderByDescending(e => e.TimeCreatedUtc)
                .FirstOrDefault();

            if (relevant is not null)
            {
                string reason = relevant.Kind switch
                {
                    SystemCrashEventKind.BsodBugCheck => StartupAutoResetReasons.BsodDetected,
                    SystemCrashEventKind.UnexpectedShutdownKernelPower => StartupAutoResetReasons.DirtyShutdownDetected,
                    SystemCrashEventKind.GpuDriverTdr => StartupAutoResetReasons.GpuTdrDetected,
                    _ => StartupAutoResetReasons.DirtyShutdownDetected
                };

                return await TripSafetyFuseAsync(
                    profile,
                    reason,
                    $"Detected Windows Event ID {relevant.EventId} ({relevant.ProviderName}) at {relevant.TimeCreatedUtc:O} after last apply.",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // Layer 3: GPU identity and VBIOS bounds verification.
        GpuTuningCapabilities caps = await _tuningService.RefreshCapabilitiesAsync(ct: cancellationToken)
            .ConfigureAwait(false);
        if (!caps.IsNvmlAvailable || !caps.CapabilitiesSucceeded)
        {
            _logger.LogWarning("Tuning.StartupGuard", $"Startup tuning skipped because NVML is unavailable: {caps.StatusMessage}");
            return new StartupGuardResult(
                StartupGuardOutcome.FailedWithoutHardwareMutation,
                null,
                "NVML unavailable during startup.");
        }

        if (!string.IsNullOrWhiteSpace(profile.ExpectedGpuPciId) &&
            !string.Equals(caps.PciDeviceId, profile.ExpectedGpuPciId, StringComparison.OrdinalIgnoreCase))
        {
            return await TripSafetyFuseAsync(
                profile,
                StartupAutoResetReasons.GpuChanged,
                $"Primary GPU PCI ID '{caps.PciDeviceId ?? "unknown"}' does not match saved '{profile.ExpectedGpuPciId}'.",
                cancellationToken).ConfigureAwait(false);
        }

        if (profile.ApplyPowerLimit)
        {
            bool rangeValid = caps.IsPowerControlSupported &&
                              caps.MinPowerLimitWatts.HasValue &&
                              caps.MaxPowerLimitWatts.HasValue &&
                              profile.TargetPowerLimitWatts >= Math.Floor(caps.MinPowerLimitWatts.Value) &&
                              profile.TargetPowerLimitWatts <= Math.Ceiling(caps.MaxPowerLimitWatts.Value);

            if (!rangeValid)
            {
                return await TripSafetyFuseAsync(
                    profile,
                    StartupAutoResetReasons.PowerLimitOutOfBounds,
                    $"Saved power limit {profile.TargetPowerLimitWatts} W is outside current VBIOS range [{caps.MinPowerLimitWatts?.ToString("F0") ?? "?"}..{caps.MaxPowerLimitWatts?.ToString("F0") ?? "?"}] W.",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            _logger.LogWarning("Tuning.StartupGuard", "Startup tuning skipped because process is not elevated.");
            return new StartupGuardResult(
                StartupGuardOutcome.FailedWithoutHardwareMutation,
                null,
                "Administrator privileges required.");
        }

        DateTimeOffset appliedAtUtc = _timeProvider.GetUtcNow();
        if (!_store.WriteCanaryLock(appliedAtUtc, caps.PciDeviceId ?? string.Empty))
        {
            return new StartupGuardResult(
                StartupGuardOutcome.FailedWithoutHardwareMutation,
                null,
                "Unable to write startup canary lock.");
        }

        StartupTuningProfile activeProfile = profile with
        {
            LastAppliedUtc = appliedAtUtc,
            AutoResetReason = null
        };
        _store.Save(activeProfile);

        if (profile.ApplyPowerLimit)
        {
            TuningActionResult powerRes = await _tuningService.ApplyPowerLimitAsync(
                profile.TargetPowerLimitWatts,
                isDryRun: false,
                ct: cancellationToken).ConfigureAwait(false);

            if (!powerRes.Succeeded)
            {
                _logger.LogWarning("Tuning.StartupGuard", $"Startup power limit apply failed: {powerRes.TechnicalDetail}");
                _store.ClearCanaryLock();
                return new StartupGuardResult(
                    StartupGuardOutcome.FailedWithoutHardwareMutation,
                    null,
                    powerRes.TechnicalDetail);
            }
        }

        if (profile.ApplyFanCurve)
        {
            TuningActionResult fanRes = await _tuningService.StartFanCurveAsync(
                profile.FanCurvePoints,
                profile.HysteresisCelsius,
                isDryRun: false,
                ct: cancellationToken).ConfigureAwait(false);

            if (!fanRes.Succeeded)
            {
                _logger.LogWarning("Tuning.StartupGuard", $"Startup fan curve start failed: {fanRes.TechnicalDetail}");
                await _tuningService.RestoreHardwareAutoFansSafeAsync(ct: cancellationToken).ConfigureAwait(false);
                _store.ClearCanaryLock();
                return new StartupGuardResult(
                    StartupGuardOutcome.FailedWithoutHardwareMutation,
                    null,
                    fanRes.TechnicalDetail);
            }
        }

        TimeSpan stabilityWindow = profile.ApplyFanCurve ? _fanCurveStabilityWindow : _powerOnlyStabilityWindow;
        if (stabilityWindow > TimeSpan.Zero)
        {
            await Task.Delay(stabilityWindow, _timeProvider, cancellationToken).ConfigureAwait(false);
        }

        GpuTuningCapabilities postCaps = await _tuningService.RefreshCapabilitiesAsync(ct: cancellationToken)
            .ConfigureAwait(false);
        bool tempHealthy = postCaps.IsNvmlAvailable &&
                           postCaps.CapabilitiesSucceeded &&
                           postCaps.CurrentTemperatureC.HasValue &&
                           postCaps.CurrentTemperatureC.Value is >= GpuTuningService.MinValidTemperatureC and <= GpuTuningService.MaxValidTemperatureC;
        bool fanLoopHealthy = !profile.ApplyFanCurve ||
                              (_tuningService.CurrentLoopState.IsRunning && !_tuningService.CurrentLoopState.WatchdogTriggered);

        if (!tempHealthy || !fanLoopHealthy)
        {
            return await TripSafetyFuseAsync(
                activeProfile,
                StartupAutoResetReasons.PendingLockFound,
                $"Post-apply stability check failed (tempHealthy={tempHealthy}, fanLoopHealthy={fanLoopHealthy}).",
                cancellationToken).ConfigureAwait(false);
        }

        _store.ClearCanaryLock();
        _logger.LogInfo(
            "Tuning.StartupGuard",
            $"Startup tuning verified healthy after {stabilityWindow.TotalSeconds:F0}s. Cleared canary lock.");

        return profile.ApplyFanCurve
            ? new StartupGuardResult(StartupGuardOutcome.AppliedAndRunningFanCurve, null, "Fan curve active.")
            : new StartupGuardResult(StartupGuardOutcome.AppliedPowerLimitOnlyReadyToExit, null, "Power limit applied; ready to exit.");
    }

    private async Task<StartupGuardResult> TripSafetyFuseAsync(
        StartupTuningProfile profile,
        string reason,
        string detail,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "Tuning.StartupGuard",
            $"SAFETY FUSE TRIPPED ({reason}): {detail} Disabling startup auto-apply and restoring hardware defaults.");

        if (_privilegeChecker.IsAdministrator())
        {
            await _tuningService.RestoreHardwareAutoFansSafeAsync(ct: cancellationToken).ConfigureAwait(false);
        }

        StartupTuningProfile resetProfile = profile with
        {
            IsEnabled = false,
            AutoResetReason = reason
        };
        _store.Save(resetProfile);
        _store.ClearCanaryLock();
        await _taskManager.UnregisterStartupTaskAsync(isDryRun: false, cancellationToken).ConfigureAwait(false);

        return new StartupGuardResult(StartupGuardOutcome.TrippedSafetyFuse, reason, detail);
    }
}
