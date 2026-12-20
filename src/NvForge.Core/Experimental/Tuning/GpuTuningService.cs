using System.Globalization;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Experimental.Tuning;

/// <summary>
/// Manages session-only NVML power limit changes, safe software fan curve execution,
/// fail-safe telemetry watchdog rollback, and guaranteed hardware Auto restore on exit.
/// </summary>
public sealed class GpuTuningService : IDisposable
{
    public const int MaxConsecutiveReadFailures = 3;
    public const uint MinValidTemperatureC = 5;
    public const uint MaxValidTemperatureC = 125;
    private const uint DefaultDeviceIndex = 0;

    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(1500);

    private readonly INvmlClient _nvmlClient;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly IDiagnosticLogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _pollInterval;
    private readonly object _stateSync = new();

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private IReadOnlyList<FanCurvePoint> _activeCurve = FanCurveSafetyPolicy.GetDefaultCurvePoints();
    private int _activeHysteresisC = FanCurveSafetyPolicy.DefaultHysteresisC;
    private uint _activeFanCount;
    private uint? _activeShutdownThresholdC;
    private uint _activeDeviceIndex = DefaultDeviceIndex;
    private FanCurveHysteresisState _hysteresisState = FanCurveHysteresisState.Initial;
    private int _consecutiveReadFailures;
    private int _consecutiveWriteFailures;
    private uint? _initialSessionPowerLimitMw;
    private bool _manualFanEverEngaged;
    private FanCurveLoopState _currentLoopState = FanCurveLoopState.Idle;
    private bool _disposed;

    public GpuTuningService(
        INvmlClient nvmlClient,
        IPrivilegeChecker privilegeChecker,
        IDiagnosticLogger logger,
        TimeProvider? timeProvider = null,
        TimeSpan? pollInterval = null)
    {
        _nvmlClient = nvmlClient ?? throw new ArgumentNullException(nameof(nvmlClient));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pollInterval = pollInterval is { TotalMilliseconds: > 0 } ? pollInterval.Value : DefaultPollInterval;
    }

    public event EventHandler<FanCurveLoopState>? LoopStateChanged;

    public FanCurveLoopState CurrentLoopState
    {
        get
        {
            lock (_stateSync)
            {
                return _currentLoopState;
            }
        }
    }

    public bool IsManualFanControlEngaged
    {
        get
        {
            lock (_stateSync)
            {
                return _manualFanEverEngaged;
            }
        }
    }

    public GpuTuningCapabilities ReadCapabilities(uint deviceIndex = DefaultDeviceIndex)
    {
        NvmlAvailability availability = _nvmlClient.ProbeAvailability();
        if (!availability.IsAvailable)
        {
            return new GpuTuningCapabilities(
                IsNvmlAvailable: false,
                CapabilitiesSucceeded: false,
                StatusMessage: availability.ErrorMessage,
                CurrentPowerLimitWatts: null,
                DefaultPowerLimitWatts: null,
                MinPowerLimitWatts: null,
                MaxPowerLimitWatts: null,
                CurrentPowerLimitMilliwatts: null,
                DefaultPowerLimitMilliwatts: null,
                MinPowerLimitMilliwatts: null,
                MaxPowerLimitMilliwatts: null,
                FanCount: 0,
                CurrentTemperatureC: null,
                CurrentFanSpeedPercent: null,
                FanControlPolicy: NvmlFanControlPolicy.Unknown,
                SlowdownTemperatureThresholdC: null,
                ShutdownTemperatureThresholdC: null,
                EffectiveEmergencyTemperatureC: FanCurveSafetyPolicy.DefaultEmergencyTempC,
                IsPowerControlSupported: false,
                PowerControlUnsupportedReasonKey: "Tuning_PowerUnsupported_NoNvml",
                IsFanControlSupported: false,
                FanControlUnsupportedReasonKey: "Tuning_FanUnsupported_NoNvml");
        }

        NvmlRawTuningCapabilities raw = _nvmlClient.ReadTuningCapabilities(deviceIndex);
        if (!raw.Succeeded)
        {
            return new GpuTuningCapabilities(
                IsNvmlAvailable: true,
                CapabilitiesSucceeded: false,
                StatusMessage: raw.ErrorMessage,
                CurrentPowerLimitWatts: null,
                DefaultPowerLimitWatts: null,
                MinPowerLimitWatts: null,
                MaxPowerLimitWatts: null,
                CurrentPowerLimitMilliwatts: null,
                DefaultPowerLimitMilliwatts: null,
                MinPowerLimitMilliwatts: null,
                MaxPowerLimitMilliwatts: null,
                FanCount: 0,
                CurrentTemperatureC: null,
                CurrentFanSpeedPercent: null,
                FanControlPolicy: NvmlFanControlPolicy.Unknown,
                SlowdownTemperatureThresholdC: null,
                ShutdownTemperatureThresholdC: null,
                EffectiveEmergencyTemperatureC: FanCurveSafetyPolicy.DefaultEmergencyTempC,
                IsPowerControlSupported: false,
                PowerControlUnsupportedReasonKey: "Tuning_PowerUnsupported_Driver",
                IsFanControlSupported: false,
                FanControlUnsupportedReasonKey: "Tuning_FanUnsupported_Driver");
        }

        bool hasValidPowerRange = raw.MinPowerLimitMilliwatts.HasValue &&
                                  raw.MaxPowerLimitMilliwatts.HasValue &&
                                  raw.MinPowerLimitMilliwatts.Value > 0 &&
                                  raw.MaxPowerLimitMilliwatts.Value >= raw.MinPowerLimitMilliwatts.Value;

        bool powerSupported = raw.HasSetPowerLimitExport && hasValidPowerRange;
        string powerReasonKey = powerSupported
            ? string.Empty
            : (!raw.HasSetPowerLimitExport ? "Tuning_PowerUnsupported_Driver" : "Tuning_PowerUnsupported_NoRange");

        uint fanCount = raw.FanCount ?? 0;
        bool fanSupported = raw.HasSetFanSpeedExport && raw.HasSetDefaultFanSpeedExport && fanCount > 0;
        string fanReasonKey = fanSupported
            ? string.Empty
            : (fanCount == 0 ? "Tuning_FanUnsupported_NoFans" : "Tuning_FanUnsupported_Driver");

        int emergencyTempC = FanCurveSafetyPolicy.ComputeEmergencyTemperatureC(raw.ShutdownTemperatureThresholdC);

        return new GpuTuningCapabilities(
            IsNvmlAvailable: true,
            CapabilitiesSucceeded: true,
            StatusMessage: string.Empty,
            CurrentPowerLimitWatts: ToWatts(raw.CurrentPowerLimitMilliwatts),
            DefaultPowerLimitWatts: ToWatts(raw.DefaultPowerLimitMilliwatts),
            MinPowerLimitWatts: ToWatts(raw.MinPowerLimitMilliwatts),
            MaxPowerLimitWatts: ToWatts(raw.MaxPowerLimitMilliwatts),
            CurrentPowerLimitMilliwatts: raw.CurrentPowerLimitMilliwatts,
            DefaultPowerLimitMilliwatts: raw.DefaultPowerLimitMilliwatts,
            MinPowerLimitMilliwatts: raw.MinPowerLimitMilliwatts,
            MaxPowerLimitMilliwatts: raw.MaxPowerLimitMilliwatts,
            FanCount: fanCount,
            CurrentTemperatureC: raw.CurrentTemperatureC,
            CurrentFanSpeedPercent: raw.CurrentFanSpeedPercent,
            FanControlPolicy: raw.FanControlPolicy ?? NvmlFanControlPolicy.Unknown,
            SlowdownTemperatureThresholdC: raw.SlowdownTemperatureThresholdC,
            ShutdownTemperatureThresholdC: raw.ShutdownTemperatureThresholdC,
            EffectiveEmergencyTemperatureC: emergencyTempC,
            IsPowerControlSupported: powerSupported,
            PowerControlUnsupportedReasonKey: powerReasonKey,
            IsFanControlSupported: fanSupported,
            FanControlUnsupportedReasonKey: fanReasonKey);
    }

    public Task<TuningActionResult> ApplyPowerLimitAsync(
        double targetWatts,
        bool isDryRun,
        uint deviceIndex = DefaultDeviceIndex,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (_disposed)
        {
            return Task.FromResult(new TuningActionResult(
                false, isDryRun, false, false, "Tuning_ErrorDisposed", [], "Service disposed."));
        }

        GpuTuningCapabilities caps = ReadCapabilities(deviceIndex);
        if (!caps.IsNvmlAvailable || !caps.CapabilitiesSucceeded)
        {
            return Task.FromResult(new TuningActionResult(
                false, isDryRun, false, true, "Tuning_ErrorNvmlUnavailable", [], caps.StatusMessage));
        }

        if (!caps.IsPowerControlSupported)
        {
            return Task.FromResult(new TuningActionResult(
                false, isDryRun, false, true, caps.PowerControlUnsupportedReasonKey, [], "Power limit control unsupported."));
        }

        if (!FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(
                targetWatts,
                caps.MinPowerLimitMilliwatts,
                caps.MaxPowerLimitMilliwatts,
                out uint clampedMw))
        {
            return Task.FromResult(new TuningActionResult(
                false, isDryRun, false, true, "Tuning_PowerUnsupported_NoRange", [], "Invalid VBIOS power range."));
        }

        double clampedWatts = clampedMw / 1000.0;
        string clampedDisplay = clampedWatts.ToString("F0", CultureInfo.InvariantCulture);

        if (isDryRun)
        {
            string minDisp = (caps.MinPowerLimitWatts ?? 0).ToString("F0", CultureInfo.InvariantCulture);
            string maxDisp = (caps.MaxPowerLimitWatts ?? 0).ToString("F0", CultureInfo.InvariantCulture);
            _logger.LogInfo(
                "Tuning.Power",
                $"[DRY-RUN] Verified power limit {clampedDisplay} W ({clampedMw} mW) within VBIOS range [{minDisp} W, {maxDisp} W]. No NVML write performed.");

            return Task.FromResult(new TuningActionResult(
                true, true, false, false, "Tuning_Status_PowerDryRun", [clampedDisplay], $"{clampedMw} mW"));
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            _logger.LogWarning("Tuning.Power", "Blocked Live power limit change because NvForge is not running as Administrator.");
            return Task.FromResult(new TuningActionResult(
                false, false, true, false, "Tuning_ErrorAdminRequired", [], "Administrator privileges required."));
        }

        lock (_stateSync)
        {
            _initialSessionPowerLimitMw ??= caps.CurrentPowerLimitMilliwatts ?? caps.DefaultPowerLimitMilliwatts;
        }

        NvmlWriteResult write = _nvmlClient.SetPowerManagementLimit(clampedMw, deviceIndex);
        if (!write.Succeeded)
        {
            if (write.IsNoPermission)
            {
                _logger.LogWarning("Tuning.Power", $"Power limit change denied by driver: {write.ErrorMessage}");
                return Task.FromResult(new TuningActionResult(
                    false, false, true, false, "Tuning_ErrorAdminRequired", [], write.ErrorMessage));
            }

            if (write.IsNotSupported)
            {
                _logger.LogWarning("Tuning.Power", $"Power limit control not supported by GPU/driver: {write.ErrorMessage}");
                return Task.FromResult(new TuningActionResult(
                    false, false, false, true, "Tuning_PowerUnsupported_Driver", [], write.ErrorMessage));
            }

            _logger.LogError("Tuning.Power", $"Failed to set power limit to {clampedDisplay} W: {write.ErrorMessage}");
            return Task.FromResult(new TuningActionResult(
                false, false, false, false, "Tuning_Status_PowerFailed", [write.ErrorMessage], write.ErrorMessage));
        }

        _logger.LogInfo("Tuning.Power", $"Applied session power limit {clampedDisplay} W ({clampedMw} mW).");
        return Task.FromResult(new TuningActionResult(
            true, false, false, false, "Tuning_Status_PowerApplied", [clampedDisplay], $"{clampedMw} mW"));
    }

    public async Task<TuningActionResult> StartFanCurveAsync(
        IReadOnlyList<FanCurvePoint> points,
        int hysteresisC,
        bool isDryRun,
        uint deviceIndex = DefaultDeviceIndex,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (_disposed)
        {
            return new TuningActionResult(
                false, isDryRun, false, false, "Tuning_ErrorDisposed", [], "Service disposed.");
        }

        FanCurveValidationResult validation = FanCurveSafetyPolicy.ValidateAndNormalizeCurve(points);
        if (!validation.IsValid)
        {
            return new TuningActionResult(
                false, isDryRun, false, false, validation.ErrorLocalizationKey, [], "Curve validation failed.");
        }

        int clampedHysteresis = Math.Clamp(hysteresisC, FanCurveSafetyPolicy.MinHysteresisC, FanCurveSafetyPolicy.MaxHysteresisC);
        GpuTuningCapabilities caps = ReadCapabilities(deviceIndex);

        if (isDryRun)
        {
            NvmlRawGpuSample sample = caps.IsNvmlAvailable
                ? _nvmlClient.ReadPrimaryGpuSample(deviceIndex)
                : new NvmlRawGpuSample(false, "Unavailable", null, null, null, null, null, null, null, null, null, null, null, null, null);

            int simTemp = sample.Succeeded && sample.TemperatureC.HasValue
                ? (int)sample.TemperatureC.Value
                : (int)(caps.CurrentTemperatureC ?? 55);

            FanCurveHysteresisState tempState = FanCurveHysteresisState.Initial;
            FanCurveEvaluationResult eval = FanCurveSafetyPolicy.Evaluate(
                validation.NormalizedPoints,
                simTemp,
                clampedHysteresis,
                caps.ShutdownTemperatureThresholdC,
                ref tempState);

            _logger.LogInfo(
                "Tuning.Fan",
                $"[DRY-RUN] Simulated fan curve at {simTemp} C -> target {eval.EffectiveFanPercent}% (raw {eval.RawCurveFanPercent}%, floor {eval.SafetyFloorFanPercent}%, emergency {eval.EffectiveEmergencyThresholdC} C). No NVML write performed.");

            UpdateLoopState(new FanCurveLoopState(
                IsRunning: false,
                IsDryRunSimulation: true,
                EmergencyOverrideActive: eval.EmergencyOverrideTriggered,
                WatchdogTriggered: false,
                ConsecutiveReadFailures: 0,
                LastTemperatureC: (uint)Math.Max(0, simTemp),
                LastTargetFanPercent: eval.EffectiveFanPercent,
                LastHardwareFanPercent: sample.FanSpeedPercent ?? caps.CurrentFanSpeedPercent,
                LastPowerUsageWatts: ToWatts(sample.PowerUsageMilliwatts),
                LastPowerLimitWatts: ToWatts(sample.PowerLimitMilliwatts) ?? caps.CurrentPowerLimitWatts,
                LastTickUtc: _timeProvider.GetUtcNow().UtcDateTime,
                StatusKey: "Tuning_Mode_DryRunPreview",
                StatusArgs: []));

            return new TuningActionResult(
                true,
                true,
                false,
                false,
                "Tuning_Status_FanDryRun",
                [simTemp, eval.EffectiveFanPercent],
                $"raw={eval.RawCurveFanPercent}%, floor={eval.SafetyFloorFanPercent}%");
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            _logger.LogWarning("Tuning.Fan", "Blocked Live fan curve activation because NvForge is not running as Administrator.");
            return new TuningActionResult(
                false, false, true, false, "Tuning_ErrorAdminRequired", [], "Administrator privileges required.");
        }

        if (!caps.IsNvmlAvailable || !caps.CapabilitiesSucceeded)
        {
            return new TuningActionResult(
                false, false, false, true, "Tuning_ErrorNvmlUnavailable", [], caps.StatusMessage);
        }

        if (!caps.IsFanControlSupported)
        {
            return new TuningActionResult(
                false, false, false, true, caps.FanControlUnsupportedReasonKey, [], "Manual fan control unsupported.");
        }

        await StopFanCurveLoopOnlyAsync(restoreAuto: false, deviceIndex).ConfigureAwait(false);

        CancellationTokenSource cts;
        lock (_stateSync)
        {
            _activeCurve = validation.NormalizedPoints;
            _activeHysteresisC = clampedHysteresis;
            _activeFanCount = caps.FanCount;
            _activeShutdownThresholdC = caps.ShutdownTemperatureThresholdC;
            _activeDeviceIndex = deviceIndex;
            _hysteresisState = FanCurveHysteresisState.Initial;
            _consecutiveReadFailures = 0;
            _consecutiveWriteFailures = 0;
            cts = new CancellationTokenSource();
            _loopCts = cts;
        }

        // Execute the first tick immediately so driver errors (NotSupported / NoPermission) surface right away.
        TickOutcome initialOutcome = ExecuteFanCurveTickCore();
        if (!initialOutcome.ShouldContinue)
        {
            CancelAndClearLoopCts(cts);
            return initialOutcome.StopResult ?? new TuningActionResult(
                false, false, false, false, "Tuning_Status_FanStartFailed", [], "Initial fan curve tick failed.");
        }

        _logger.LogInfo(
            "Tuning.Fan",
            $"Started safe software fan curve loop ({_pollInterval.TotalMilliseconds:F0}ms, hysteresis {clampedHysteresis} C, fans={caps.FanCount}).");

        Task loopTask = Task.Run(() => RunLoopAsync(cts));
        lock (_stateSync)
        {
            if (ReferenceEquals(_loopCts, cts))
            {
                _loopTask = loopTask;
            }
        }

        return new TuningActionResult(
            true,
            false,
            false,
            false,
            "Tuning_Status_FanStarted",
            [clampedHysteresis],
            $"fans={caps.FanCount}");
    }

    public bool UpdateActiveCurve(IReadOnlyList<FanCurvePoint> points, int hysteresisC)
    {
        FanCurveValidationResult validation = FanCurveSafetyPolicy.ValidateAndNormalizeCurve(points);
        if (!validation.IsValid)
        {
            return false;
        }

        lock (_stateSync)
        {
            _activeCurve = validation.NormalizedPoints;
            _activeHysteresisC = Math.Clamp(hysteresisC, FanCurveSafetyPolicy.MinHysteresisC, FanCurveSafetyPolicy.MaxHysteresisC);
            return true;
        }
    }

    public async Task<TuningActionResult> StopFanCurveAsync(
        uint deviceIndex = DefaultDeviceIndex,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        bool hadManualFan;
        bool restoreSucceeded;
        lock (_stateSync)
        {
            hadManualFan = _manualFanEverEngaged;
        }

        restoreSucceeded = await StopFanCurveLoopOnlyAsync(restoreAuto: true, deviceIndex).ConfigureAwait(false);

        if (hadManualFan && !restoreSucceeded)
        {
            return new TuningActionResult(
                false, false, false, false, "Tuning_Status_AutoRestoreWarning", [], "One or more fans failed to restore Auto mode.");
        }

        UpdateLoopState(new FanCurveLoopState(
            IsRunning: false,
            IsDryRunSimulation: false,
            EmergencyOverrideActive: false,
            WatchdogTriggered: false,
            ConsecutiveReadFailures: 0,
            LastTemperatureC: CurrentLoopState.LastTemperatureC,
            LastTargetFanPercent: null,
            LastHardwareFanPercent: CurrentLoopState.LastHardwareFanPercent,
            LastPowerUsageWatts: CurrentLoopState.LastPowerUsageWatts,
            LastPowerLimitWatts: CurrentLoopState.LastPowerLimitWatts,
            LastTickUtc: _timeProvider.GetUtcNow().UtcDateTime,
            StatusKey: "Tuning_Mode_HardwareAuto",
            StatusArgs: []));

        return new TuningActionResult(
            true, false, false, false, "Tuning_Status_FanStoppedAuto", [], string.Empty);
    }

    public async Task<TuningActionResult> RestoreDefaultsAsync(
        bool isDryRun,
        uint deviceIndex = DefaultDeviceIndex,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (isDryRun)
        {
            // Safety guarantee: never leave a Live fan curve running when restoring defaults in Dry-Run.
            if (CurrentLoopState.IsRunning || IsManualFanControlEngaged)
            {
                await StopFanCurveLoopOnlyAsync(restoreAuto: true, deviceIndex).ConfigureAwait(false);
            }

            _logger.LogInfo(
                "Tuning",
                "[DRY-RUN] Verified restore to hardware Auto fan control and default power limit. No additional NVML writes performed.");

            UpdateLoopState(FanCurveLoopState.Idle with { LastTickUtc = _timeProvider.GetUtcNow().UtcDateTime });
            return new TuningActionResult(
                true, true, false, false, "Tuning_Status_RestoreDryRun", [], string.Empty);
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            _logger.LogWarning("Tuning", "Blocked Live restore defaults because NvForge is not running as Administrator.");
            return new TuningActionResult(
                false, false, true, false, "Tuning_ErrorAdminRequired", [], "Administrator privileges required.");
        }

        GpuTuningCapabilities caps = ReadCapabilities(deviceIndex);
        bool fanOk = await StopFanCurveLoopOnlyAsync(
            restoreAuto: IsManualFanControlEngaged || caps.FanControlPolicy == NvmlFanControlPolicy.Manual,
            deviceIndex,
            forceRestoreIfManual: caps.FanControlPolicy == NvmlFanControlPolicy.Manual,
            knownFanCount: caps.FanCount).ConfigureAwait(false);

        bool powerOk = true;
        string powerDetail = string.Empty;
        uint? restorePowerMw;
        lock (_stateSync)
        {
            restorePowerMw = _initialSessionPowerLimitMw ?? caps.DefaultPowerLimitMilliwatts;
        }

        if (caps.IsPowerControlSupported && restorePowerMw.HasValue)
        {
            NvmlWriteResult powerWrite = _nvmlClient.SetPowerManagementLimit(restorePowerMw.Value, deviceIndex);
            powerOk = powerWrite.Succeeded;
            if (!powerOk)
            {
                powerDetail = powerWrite.ErrorMessage;
                _logger.LogWarning("Tuning.Power", $"Failed to restore power limit to {restorePowerMw.Value / 1000.0:F0} W: {powerWrite.ErrorMessage}");
            }
            else
            {
                _logger.LogInfo("Tuning.Power", $"Restored session power limit to {restorePowerMw.Value / 1000.0:F0} W.");
            }
        }

        UpdateLoopState(new FanCurveLoopState(
            IsRunning: false,
            IsDryRunSimulation: false,
            EmergencyOverrideActive: false,
            WatchdogTriggered: false,
            ConsecutiveReadFailures: 0,
            LastTemperatureC: caps.CurrentTemperatureC,
            LastTargetFanPercent: null,
            LastHardwareFanPercent: caps.CurrentFanSpeedPercent,
            LastPowerUsageWatts: null,
            LastPowerLimitWatts: restorePowerMw.HasValue ? restorePowerMw.Value / 1000.0 : caps.CurrentPowerLimitWatts,
            LastTickUtc: _timeProvider.GetUtcNow().UtcDateTime,
            StatusKey: "Tuning_Mode_HardwareAuto",
            StatusArgs: []));

        if (!fanOk || !powerOk)
        {
            return new TuningActionResult(
                false, false, false, false, "Tuning_Status_RestorePartial", [], powerDetail);
        }

        return new TuningActionResult(
            true, false, false, false, "Tuning_Status_RestoreSuccess", [], string.Empty);
    }

    /// <summary>
    /// Synchronously cancels any active curve loop and restores hardware Auto fan control
    /// without blocking on UI thread synchronization contexts. Safe to call multiple times.
    /// </summary>
    public void EnsureSafeShutdown()
    {
        CancellationTokenSource? cts;
        uint fanCount;
        uint deviceIndex;
        bool shouldRestore;

        lock (_stateSync)
        {
            cts = _loopCts;
            _loopCts = null;
            fanCount = _activeFanCount;
            deviceIndex = _activeDeviceIndex;
            shouldRestore = _manualFanEverEngaged;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancellation errors during shutdown.
            }

            cts.Dispose();
        }

        if (shouldRestore)
        {
            bool restored = RestoreAllFansToAutoInternal(fanCount, deviceIndex, "shutdown failsafe");
            lock (_stateSync)
            {
                if (restored)
                {
                    _manualFanEverEngaged = false;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        EnsureSafeShutdown();
    }

    internal void ExecuteSingleTickForTest() => ExecuteFanCurveTickCore();

    private async Task RunLoopAsync(CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(_pollInterval, _timeProvider, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _disposed)
                {
                    break;
                }

                TickOutcome outcome = ExecuteFanCurveTickCore();
                if (!outcome.ShouldContinue)
                {
                    CancelAndClearLoopCts(cts);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop or shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tuning.Watchdog", $"Fan curve loop terminated unexpectedly: {ex.Message}. Restoring hardware Auto fan control.");
            RestoreAllFansToAutoWithLockReset("loop exception watchdog");
            CancelAndClearLoopCts(cts);
        }
    }

    private TickOutcome ExecuteFanCurveTickCore()
    {
        IReadOnlyList<FanCurvePoint> curve;
        int hysteresisC;
        uint fanCount;
        uint? shutdownThresholdC;
        uint deviceIndex;
        FanCurveHysteresisState state;

        lock (_stateSync)
        {
            if (_disposed)
            {
                return TickOutcome.Stop(null);
            }

            curve = _activeCurve;
            hysteresisC = _activeHysteresisC;
            fanCount = _activeFanCount;
            shutdownThresholdC = _activeShutdownThresholdC;
            deviceIndex = _activeDeviceIndex;
            state = _hysteresisState;
        }

        if (fanCount == 0)
        {
            _logger.LogWarning("Tuning.Watchdog", "Fan count is zero; stopping software fan curve.");
            return TickOutcome.Stop(new TuningActionResult(
                false, false, false, true, "Tuning_FanUnsupported_NoFans", [], "No fans reported."));
        }

        NvmlRawGpuSample sample = _nvmlClient.ReadPrimaryGpuSample(deviceIndex);
        bool validTemp = sample.Succeeded &&
                         sample.TemperatureC.HasValue &&
                         sample.TemperatureC.Value is >= MinValidTemperatureC and <= MaxValidTemperatureC;

        if (!validTemp)
        {
            int failures;
            lock (_stateSync)
            {
                _consecutiveReadFailures++;
                failures = _consecutiveReadFailures;
            }

            if (failures >= MaxConsecutiveReadFailures)
            {
                _logger.LogWarning(
                    "Tuning.Watchdog",
                    $"NVML telemetry polling failed for {failures} consecutive ticks ({sample.ErrorMessage}). Restoring hardware Auto fan control immediately.");

                RestoreAllFansToAutoWithLockReset("telemetry failure watchdog");

                UpdateLoopState(new FanCurveLoopState(
                    IsRunning: false,
                    IsDryRunSimulation: false,
                    EmergencyOverrideActive: false,
                    WatchdogTriggered: true,
                    ConsecutiveReadFailures: failures,
                    LastTemperatureC: null,
                    LastTargetFanPercent: null,
                    LastHardwareFanPercent: null,
                    LastPowerUsageWatts: null,
                    LastPowerLimitWatts: null,
                    LastTickUtc: _timeProvider.GetUtcNow().UtcDateTime,
                    StatusKey: "Tuning_Mode_WatchdogRestored",
                    StatusArgs: []));

                return TickOutcome.Stop(new TuningActionResult(
                    false, false, false, false, "Tuning_Status_WatchdogRestored", [failures], sample.ErrorMessage));
            }

            _logger.LogWarning(
                "Tuning.Watchdog",
                $"NVML telemetry read failed ({failures}/{MaxConsecutiveReadFailures}): {sample.ErrorMessage}");

            return TickOutcome.Continue();
        }

        uint currentTempU = sample.TemperatureC!.Value;
        int currentTempC = (int)currentTempU;

        FanCurveEvaluationResult eval = FanCurveSafetyPolicy.Evaluate(
            curve,
            currentTempC,
            hysteresisC,
            shutdownThresholdC,
            ref state);

        if (eval.EmergencyOverrideTriggered)
        {
            _logger.LogWarning(
                "Tuning.Watchdog",
                $"Emergency thermal override triggered at {currentTempC} C (threshold {eval.EffectiveEmergencyThresholdC} C). Forcing 100% fan speed.");
        }

        bool allWritesOk = true;
        NvmlWriteResult? firstError = null;
        for (uint fanIndex = 0; fanIndex < fanCount; fanIndex++)
        {
            NvmlWriteResult write = _nvmlClient.SetFanSpeedPercent(fanIndex, (uint)eval.EffectiveFanPercent, deviceIndex);
            if (write.Succeeded)
            {
                lock (_stateSync)
                {
                    _manualFanEverEngaged = true;
                }
            }
            else
            {
                allWritesOk = false;
                firstError ??= write;
            }
        }

        if (!allWritesOk && firstError is not null)
        {
            if (eval.EmergencyOverrideTriggered)
            {
                _logger.LogWarning(
                    "Tuning.Watchdog",
                    $"Emergency 100% fan write failed ({firstError.ErrorMessage}). Falling back to hardware Auto fan control immediately.");
                RestoreAllFansToAutoWithLockReset("emergency fallback");

                UpdateLoopState(new FanCurveLoopState(
                    IsRunning: false,
                    IsDryRunSimulation: false,
                    EmergencyOverrideActive: true,
                    WatchdogTriggered: true,
                    ConsecutiveReadFailures: 0,
                    LastTemperatureC: currentTempU,
                    LastTargetFanPercent: null,
                    LastHardwareFanPercent: sample.FanSpeedPercent,
                    LastPowerUsageWatts: ToWatts(sample.PowerUsageMilliwatts),
                    LastPowerLimitWatts: ToWatts(sample.PowerLimitMilliwatts),
                    LastTickUtc: _timeProvider.GetUtcNow().UtcDateTime,
                    StatusKey: "Tuning_Mode_WatchdogRestored",
                    StatusArgs: []));

                return TickOutcome.Stop(new TuningActionResult(
                    false, false, false, firstError.IsNotSupported, "Tuning_Status_EmergencyFallbackAuto", [], firstError.ErrorMessage));
            }

            if (firstError.IsNotSupported)
            {
                _logger.LogWarning("Tuning.Fan", $"Manual fan control not supported by GPU/driver: {firstError.ErrorMessage}");
                RestoreAllFansToAutoWithLockReset("unsupported fan control");

                UpdateLoopState(FanCurveLoopState.Idle with { LastTickUtc = _timeProvider.GetUtcNow().UtcDateTime });
                return TickOutcome.Stop(new TuningActionResult(
                    false, false, false, true, "Tuning_FanUnsupported_Driver", [], firstError.ErrorMessage));
            }

            if (firstError.IsNoPermission)
            {
                _logger.LogWarning("Tuning.Fan", $"Manual fan control denied by driver: {firstError.ErrorMessage}");
                RestoreAllFansToAutoWithLockReset("permission denied");

                UpdateLoopState(FanCurveLoopState.Idle with { LastTickUtc = _timeProvider.GetUtcNow().UtcDateTime });
                return TickOutcome.Stop(new TuningActionResult(
                    false, false, true, false, "Tuning_ErrorAdminRequired", [], firstError.ErrorMessage));
            }

            int writeFailures;
            lock (_stateSync)
            {
                _consecutiveWriteFailures++;
                writeFailures = _consecutiveWriteFailures;
            }

            if (writeFailures >= MaxConsecutiveReadFailures)
            {
                _logger.LogWarning(
                    "Tuning.Watchdog",
                    $"Fan speed write failed {writeFailures} consecutive times ({firstError.ErrorMessage}). Restoring hardware Auto fan control.");
                RestoreAllFansToAutoWithLockReset("write failure watchdog");

                UpdateLoopState(new FanCurveLoopState(
                    IsRunning: false,
                    IsDryRunSimulation: false,
                    EmergencyOverrideActive: false,
                    WatchdogTriggered: true,
                    ConsecutiveReadFailures: writeFailures,
                    LastTemperatureC: currentTempU,
                    LastTargetFanPercent: null,
                    LastHardwareFanPercent: sample.FanSpeedPercent,
                    LastPowerUsageWatts: ToWatts(sample.PowerUsageMilliwatts),
                    LastPowerLimitWatts: ToWatts(sample.PowerLimitMilliwatts),
                    LastTickUtc: _timeProvider.GetUtcNow().UtcDateTime,
                    StatusKey: "Tuning_Mode_WatchdogRestored",
                    StatusArgs: []));

                return TickOutcome.Stop(new TuningActionResult(
                    false, false, false, false, "Tuning_Status_WatchdogRestored", [writeFailures], firstError.ErrorMessage));
            }

            return TickOutcome.Continue();
        }

        lock (_stateSync)
        {
            _consecutiveReadFailures = 0;
            _consecutiveWriteFailures = 0;
            _hysteresisState = state;
        }

        UpdateLoopState(new FanCurveLoopState(
            IsRunning: true,
            IsDryRunSimulation: false,
            EmergencyOverrideActive: eval.EmergencyOverrideTriggered,
            WatchdogTriggered: false,
            ConsecutiveReadFailures: 0,
            LastTemperatureC: currentTempU,
            LastTargetFanPercent: eval.EffectiveFanPercent,
            LastHardwareFanPercent: sample.FanSpeedPercent,
            LastPowerUsageWatts: ToWatts(sample.PowerUsageMilliwatts),
            LastPowerLimitWatts: ToWatts(sample.PowerLimitMilliwatts),
            LastTickUtc: _timeProvider.GetUtcNow().UtcDateTime,
            StatusKey: eval.EmergencyOverrideTriggered ? "Tuning_Mode_EmergencyOverride" : "Tuning_Mode_CustomActive",
            StatusArgs: []));

        return TickOutcome.Continue();
    }

    private async Task<bool> StopFanCurveLoopOnlyAsync(
        bool restoreAuto,
        uint deviceIndex,
        bool forceRestoreIfManual = false,
        uint knownFanCount = 0)
    {
        CancellationTokenSource? cts;
        Task? loopTask;
        uint fanCount;
        bool shouldRestore;

        lock (_stateSync)
        {
            cts = _loopCts;
            _loopCts = null;
            loopTask = _loopTask;
            _loopTask = null;
            fanCount = _activeFanCount > 0 ? _activeFanCount : knownFanCount;
            shouldRestore = restoreAuto && (_manualFanEverEngaged || forceRestoreIfManual);
        }

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation errors.
            }

            if (loopTask is not null)
            {
                try
                {
                    await loopTask.ConfigureAwait(false);
                }
                catch
                {
                    // Loop already logged any unexpected fault.
                }
            }

            cts.Dispose();
        }

        if (restoreAuto && fanCount == 0)
        {
            NvmlRawTuningCapabilities raw = _nvmlClient.ReadTuningCapabilities(deviceIndex);
            fanCount = raw.FanCount ?? 0;
            if (fanCount > 0)
            {
                shouldRestore = shouldRestore || raw.FanControlPolicy == NvmlFanControlPolicy.Manual;
            }
        }

        if (!shouldRestore)
        {
            return true;
        }

        bool restored = RestoreAllFansToAutoInternal(fanCount, deviceIndex, "stop/restore");
        lock (_stateSync)
        {
            if (restored)
            {
                _manualFanEverEngaged = false;
            }
        }

        return restored;
    }

    private void RestoreAllFansToAutoWithLockReset(string reason)
    {
        uint fanCount;
        uint deviceIndex;
        lock (_stateSync)
        {
            fanCount = _activeFanCount;
            deviceIndex = _activeDeviceIndex;
        }

        bool restored = RestoreAllFansToAutoInternal(fanCount, deviceIndex, reason);
        lock (_stateSync)
        {
            if (restored)
            {
                _manualFanEverEngaged = false;
            }
        }
    }

    private bool RestoreAllFansToAutoInternal(uint fanCount, uint deviceIndex, string reason)
    {
        uint count = fanCount > 0 ? fanCount : 1;
        bool allOk = true;
        for (uint fanIndex = 0; fanIndex < count; fanIndex++)
        {
            NvmlWriteResult result = _nvmlClient.SetDefaultFanSpeed(fanIndex, deviceIndex);
            if (!result.Succeeded)
            {
                allOk = false;
                _logger.LogWarning(
                    "Tuning.Watchdog",
                    $"Failed to restore hardware Auto on fan {fanIndex} ({reason}): {result.ErrorMessage}");
            }
        }

        if (allOk)
        {
            _logger.LogInfo("Tuning.Watchdog", $"Restored hardware Auto fan control on {count} fan(s) ({reason}).");
        }

        return allOk;
    }

    private void CancelAndClearLoopCts(CancellationTokenSource cts)
    {
        bool owned;
        lock (_stateSync)
        {
            owned = ReferenceEquals(_loopCts, cts);
            if (owned)
            {
                _loopCts = null;
                _loopTask = null;
            }
        }

        if (owned)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore.
            }

            cts.Dispose();
        }
    }

    private void UpdateLoopState(FanCurveLoopState next)
    {
        lock (_stateSync)
        {
            _currentLoopState = next;
        }

        LoopStateChanged?.Invoke(this, next);
    }

    private static double? ToWatts(uint? milliwatts) =>
        milliwatts.HasValue ? milliwatts.Value / 1000.0 : null;

    private readonly record struct TickOutcome(bool ShouldContinue, TuningActionResult? StopResult)
    {
        public static TickOutcome Continue() => new(true, null);
        public static TickOutcome Stop(TuningActionResult? result) => new(false, result);
    }
}
