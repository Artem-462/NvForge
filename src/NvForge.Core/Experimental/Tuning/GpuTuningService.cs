using System.Globalization;
using System.Text.Json;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;

namespace NvForge.Core.Experimental.Tuning;

/// <summary>
/// Manages session-only NVML power limit changes, software fan curve execution,
/// telemetry failure watchdogs, crash recovery marker, and Auto fan restoration on exit.
/// </summary>
public sealed class GpuTuningService : IDisposable
{
    public const int MaxConsecutiveReadFailures = 3;
    public const uint MinValidTemperatureC = 5;
    public const uint MaxValidTemperatureC = 125;
    public const string ManualFanLockFileName = "manual_fan_active.lock";

    private const uint DefaultDeviceIndex = 0;
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan ShutdownLoopWaitTimeout = TimeSpan.FromMilliseconds(2500);

    private readonly INvmlClient _nvmlClient;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly IDiagnosticLogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _pollInterval;
    private readonly string? _lockFilePath;
    // Lock acquisition order: _shutdownSync -> _fanWriteGate -> _stateSync.
    private readonly object _shutdownSync = new();
    private readonly object _stateSync = new();
    private readonly object _fanWriteGate = new();
    private readonly Dictionary<uint, DeviceTuningState> _deviceStates = new();

    private CancellationTokenSource? _loopCts;
    private CancellationToken _loopToken;
    private Task? _loopTask;
    private IReadOnlyList<FanCurvePoint> _activeCurve = FanCurveSafetyPolicy.GetDefaultCurvePoints();
    private int _activeHysteresisC = FanCurveSafetyPolicy.DefaultHysteresisC;
    private uint? _activeShutdownThresholdC;
    private uint _activeDeviceIndex = DefaultDeviceIndex;
    private int _consecutiveReadFailures;
    private int _consecutiveWriteFailures;
    private FanCurveLoopState _currentLoopState = FanCurveLoopState.Idle;
    private bool _shutdownActive;
    private bool _initialTickInFlight;
    private bool _disposed;

    public GpuTuningService(
        INvmlClient nvmlClient,
        IPrivilegeChecker privilegeChecker,
        IDiagnosticLogger logger,
        TimeProvider? timeProvider = null,
        TimeSpan? pollInterval = null,
        IEnvironmentPathProvider? env = null)
    {
        _nvmlClient = nvmlClient ?? throw new ArgumentNullException(nameof(nvmlClient));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pollInterval = pollInterval is { TotalMilliseconds: > 0 } ? pollInterval.Value : DefaultPollInterval;

        if (env is not null && !string.IsNullOrWhiteSpace(env.LocalAppData) && Path.IsPathRooted(env.LocalAppData))
        {
            _lockFilePath = Path.Combine(env.LocalAppData, "NvForge", ManualFanLockFileName);
        }
    }

    public event EventHandler<FanCurveLoopState>? LoopStateChanged;

    public string? LockFilePath => _lockFilePath;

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
                return _deviceStates.Values.Any(s => s.ManualFanEngaged);
            }
        }
    }

    /// <summary>
    /// Checks for a leftover manual fan lock marker from an unclean exit and restores hardware Auto when possible.
    /// </summary>
    public bool RecoverFromUncleanShutdownIfNeeded()
    {
        if (string.IsNullOrWhiteSpace(_lockFilePath) || !File.Exists(_lockFilePath))
        {
            return false;
        }

        if (WindowsFileSystemOperator.IsPathReparsePoint(_lockFilePath))
        {
            _logger.LogWarning("Tuning.Recovery", "Ignored manual fan lock marker because path is a reparse point.");
            return false;
        }

        IReadOnlyList<uint> deviceIndices = ReadLockFileDeviceIndices(_lockFilePath);
        NvmlAvailability availability = _nvmlClient.ProbeAvailability();
        if (!availability.IsAvailable)
        {
            _logger.LogInfo(
                "Tuning.Recovery",
                "Found stale manual fan marker from a previous session, but NVML is unavailable. Clearing marker.");
            TryDeleteLockFile();
            return true;
        }

        bool anyManualDetected = false;
        var capsByDevice = new Dictionary<uint, NvmlRawTuningCapabilities>();
        foreach (uint devIdx in deviceIndices)
        {
            NvmlRawTuningCapabilities raw = _nvmlClient.ReadTuningCapabilities(devIdx);
            capsByDevice[devIdx] = raw;
            if (raw.Succeeded && raw.FanControlPolicy == NvmlFanControlPolicy.Manual)
            {
                anyManualDetected = true;
            }
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            if (anyManualDetected)
            {
                _logger.LogWarning(
                    "Tuning.Recovery",
                    "Detected manual fan mode left over from a previous session; restart NvForge as Administrator to restore hardware Auto.");
                return false;
            }

            _logger.LogInfo(
                "Tuning.Recovery",
                "Cleared stale manual fan marker (fans already in Auto or policy unknown).");
            TryDeleteLockFile();
            return true;
        }

        bool allRestored = true;
        foreach (uint devIdx in deviceIndices)
        {
            uint fanCount = capsByDevice.TryGetValue(devIdx, out NvmlRawTuningCapabilities? raw) && raw.FanCount is > 0
                ? raw.FanCount.Value
                : 0;

            bool restored;
            lock (_fanWriteGate)
            {
                restored = RestoreAllFansToAutoInternal(fanCount, devIdx, "crash recovery");
            }

            if (!restored)
            {
                allRestored = false;
            }
        }

        if (allRestored)
        {
            _logger.LogWarning(
                "Tuning.Recovery",
                $"Previous session exited while manual fan control was active. Restored hardware Auto on device(s) [{string.Join(", ", deviceIndices)}].");
        }
        else
        {
            _logger.LogWarning(
                "Tuning.Recovery",
                $"Previous session exited while manual fan control was active; Auto restore was partial on device(s) [{string.Join(", ", deviceIndices)}]. Clearing stale marker.");
        }

        TryDeleteLockFile();
        return allRestored;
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
            FanControlUnsupportedReasonKey: fanReasonKey,
            PciDeviceId: raw.PciDeviceId);
    }

    public Task<GpuTuningCapabilities> RefreshCapabilitiesAsync(
        uint deviceIndex = DefaultDeviceIndex,
        CancellationToken ct = default) =>
        Task.Run(() => ReadCapabilities(deviceIndex), ct);

    /// <summary>
    /// Stops any active curve loop and restores hardware Auto fan control if privileged and engaged.
    /// Performs zero power limit writes and zero manual fan speed writes.
    /// </summary>
    public Task<bool> RestoreHardwareAutoFansSafeAsync(
        uint deviceIndex = DefaultDeviceIndex,
        CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            if (_disposed)
            {
                return false;
            }

            if (!_privilegeChecker.IsAdministrator())
            {
                return false;
            }

            GpuTuningCapabilities caps = ReadCapabilities(deviceIndex);
            bool devManualEngaged;
            lock (_stateSync)
            {
                devManualEngaged = _deviceStates.TryGetValue(deviceIndex, out DeviceTuningState? s) && s.ManualFanEngaged;
            }

            bool isManualInHardware = caps.CapabilitiesSucceeded && caps.FanControlPolicy == NvmlFanControlPolicy.Manual;
            if (!devManualEngaged && !isManualInHardware && CurrentLoopState.IsRunning == false)
            {
                return true;
            }

            return await StopFanCurveLoopOnlyAsync(
                restoreAuto: devManualEngaged || isManualInHardware,
                deviceIndex,
                forceRestoreIfManual: isManualInHardware,
                knownFanCount: caps.FanCount).ConfigureAwait(false);
        }, ct);
    }

    public Task<TuningActionResult> ApplyPowerLimitAsync(
        double targetWatts,
        bool isDryRun,
        uint deviceIndex = DefaultDeviceIndex,
        CancellationToken ct = default)
    {
        return Task.Run(() => ApplyPowerLimitCore(targetWatts, isDryRun, deviceIndex, ct), ct);
    }

    private TuningActionResult ApplyPowerLimitCore(
        double targetWatts,
        bool isDryRun,
        uint deviceIndex,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (_disposed)
        {
            return new TuningActionResult(
                false, isDryRun, false, false, "Tuning_ErrorDisposed", [], "Service disposed.");
        }

        GpuTuningCapabilities caps = ReadCapabilities(deviceIndex);
        if (!caps.IsNvmlAvailable || !caps.CapabilitiesSucceeded)
        {
            return new TuningActionResult(
                false, isDryRun, false, true, "Tuning_ErrorNvmlUnavailable", [], caps.StatusMessage);
        }

        if (!caps.IsPowerControlSupported)
        {
            return new TuningActionResult(
                false, isDryRun, false, true, caps.PowerControlUnsupportedReasonKey, [], "Power limit control unsupported.");
        }

        if (!FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(
                targetWatts,
                caps.MinPowerLimitMilliwatts,
                caps.MaxPowerLimitMilliwatts,
                out uint clampedMw))
        {
            return new TuningActionResult(
                false, isDryRun, false, true, "Tuning_PowerUnsupported_NoRange", [], "Invalid VBIOS power range.");
        }

        double clampedWatts = clampedMw / 1000.0;
        string clampedDisplay = clampedWatts.ToString("F0", CultureInfo.InvariantCulture);

        if (isDryRun)
        {
            string minDisp = (caps.MinPowerLimitWatts ?? 0).ToString("F0", CultureInfo.InvariantCulture);
            string maxDisp = (caps.MaxPowerLimitWatts ?? 0).ToString("F0", CultureInfo.InvariantCulture);
            _logger.LogInfo(
                "Tuning.Power",
                $"[DRY-RUN] Verified power limit {clampedDisplay} W ({clampedMw} mW) on GPU {deviceIndex} within VBIOS range [{minDisp} W, {maxDisp} W]. No NVML write performed.");

            return new TuningActionResult(
                true, true, false, false, "Tuning_Status_PowerDryRun", [clampedDisplay], $"{clampedMw} mW");
        }

        if (!_privilegeChecker.IsAdministrator())
        {
            _logger.LogWarning("Tuning.Power", "Blocked Live power limit change because NvForge is not running as Administrator.");
            return new TuningActionResult(
                false, false, true, false, "Tuning_ErrorAdminRequired", [], "Administrator privileges required.");
        }

        lock (_stateSync)
        {
            DeviceTuningState devState = GetOrCreateDeviceStateLocked(deviceIndex);
            devState.InitialSessionPowerLimitMw ??= caps.CurrentPowerLimitMilliwatts ?? caps.DefaultPowerLimitMilliwatts;
        }

        NvmlWriteResult write = _nvmlClient.SetPowerManagementLimit(clampedMw, deviceIndex);
        if (!write.Succeeded)
        {
            if (write.IsNoPermission)
            {
                _logger.LogWarning("Tuning.Power", $"Power limit change denied by driver on GPU {deviceIndex}: {write.ErrorMessage}");
                return new TuningActionResult(
                    false, false, true, false, "Tuning_ErrorAdminRequired", [], write.ErrorMessage);
            }

            if (write.IsNotSupported)
            {
                _logger.LogWarning("Tuning.Power", $"Power limit control not supported by GPU {deviceIndex}/driver: {write.ErrorMessage}");
                return new TuningActionResult(
                    false, false, false, true, "Tuning_PowerUnsupported_Driver", [], write.ErrorMessage);
            }

            _logger.LogError("Tuning.Power", $"Failed to set power limit on GPU {deviceIndex} to {clampedDisplay} W: {write.ErrorMessage}");
            return new TuningActionResult(
                false, false, false, false, "Tuning_Status_PowerFailed", [write.ErrorMessage], write.ErrorMessage);
        }

        _logger.LogInfo("Tuning.Power", $"Applied session power limit {clampedDisplay} W ({clampedMw} mW) on GPU {deviceIndex}.");
        return new TuningActionResult(
            true, false, false, false, "Tuning_Status_PowerApplied", [clampedDisplay], $"{clampedMw} mW");
    }

    public Task<TuningActionResult> StartFanCurveAsync(
        IReadOnlyList<FanCurvePoint> points,
        int hysteresisC,
        bool isDryRun,
        uint deviceIndex = DefaultDeviceIndex,
        CancellationToken ct = default)
    {
        return Task.Run(() => StartFanCurveCoreAsync(points, hysteresisC, isDryRun, deviceIndex, ct), ct);
    }

    private async Task<TuningActionResult> StartFanCurveCoreAsync(
        IReadOnlyList<FanCurvePoint> points,
        int hysteresisC,
        bool isDryRun,
        uint deviceIndex,
        CancellationToken ct)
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
                $"[DRY-RUN] Simulated fan curve on GPU {deviceIndex} at {simTemp} C -> target {eval.EffectiveFanPercent}% (raw {eval.RawCurveFanPercent}%, floor {eval.SafetyFloorFanPercent}%, emergency {eval.EffectiveEmergencyThresholdC} C). No NVML write performed.");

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

        uint previousDeviceIndex;
        lock (_stateSync)
        {
            previousDeviceIndex = _activeDeviceIndex;
        }

        bool switchingDevice = previousDeviceIndex != deviceIndex;
        await StopFanCurveLoopOnlyAsync(restoreAuto: switchingDevice, previousDeviceIndex).ConfigureAwait(false);

        CancellationTokenSource cts;
        CancellationToken token;
        lock (_stateSync)
        {
            if (_disposed || _shutdownActive)
            {
                return new TuningActionResult(
                    false, false, false, false, "Tuning_ErrorDisposed", [], "Service shutting down or disposed.");
            }

            DeviceTuningState devState = GetOrCreateDeviceStateLocked(deviceIndex);
            devState.KnownFanCount = caps.FanCount;
            devState.HysteresisState = FanCurveHysteresisState.Initial;

            _activeCurve = validation.NormalizedPoints;
            _activeHysteresisC = clampedHysteresis;
            _activeShutdownThresholdC = caps.ShutdownTemperatureThresholdC;
            _activeDeviceIndex = deviceIndex;
            _consecutiveReadFailures = 0;
            _consecutiveWriteFailures = 0;
            cts = new CancellationTokenSource();
            token = cts.Token;
            _loopCts = cts;
            _loopToken = token;
            _initialTickInFlight = true;
        }

        TickOutcome initialOutcome;
        try
        {
            initialOutcome = ExecuteFanCurveTickCore(cts, token);
        }
        finally
        {
            lock (_stateSync)
            {
                _initialTickInFlight = false;
            }
        }

        bool launchedLoop = false;
        lock (_stateSync)
        {
            if (initialOutcome.ShouldContinue &&
                !_disposed &&
                !_shutdownActive &&
                !token.IsCancellationRequested &&
                ReferenceEquals(_loopCts, cts))
            {
                _loopTask = Task.Run(() => RunLoopAsync(cts, token), token);
                launchedLoop = true;
            }
        }

        if (!launchedLoop)
        {
            CancelAndClearLoopCts(cts);
            return initialOutcome.StopResult ?? new TuningActionResult(
                false, false, false, false, "Tuning_Status_FanStartFailed", [], "Initial fan curve tick stopped or cancelled.");
        }

        _logger.LogInfo(
            "Tuning.Fan",
            $"Started software fan curve loop on GPU {deviceIndex} ({_pollInterval.TotalMilliseconds:F0}ms, hysteresis {clampedHysteresis} C, fans={caps.FanCount}).");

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

    public Task<TuningActionResult> StopFanCurveAsync(
        uint deviceIndex = DefaultDeviceIndex,
        CancellationToken ct = default)
    {
        return Task.Run(() => StopFanCurveCoreAsync(deviceIndex, ct), ct);
    }

    private async Task<TuningActionResult> StopFanCurveCoreAsync(
        uint deviceIndex,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        bool hadManualFan;
        lock (_stateSync)
        {
            hadManualFan = _deviceStates.TryGetValue(deviceIndex, out DeviceTuningState? s) && s.ManualFanEngaged;
        }

        bool restoreSucceeded = await StopFanCurveLoopOnlyAsync(restoreAuto: true, deviceIndex).ConfigureAwait(false);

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

    public Task<TuningActionResult> RestoreDefaultsAsync(
        bool isDryRun,
        uint deviceIndex = DefaultDeviceIndex,
        CancellationToken ct = default)
    {
        return Task.Run(() => RestoreDefaultsCoreAsync(isDryRun, deviceIndex, ct), ct);
    }

    private async Task<TuningActionResult> RestoreDefaultsCoreAsync(
        bool isDryRun,
        uint deviceIndex,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (isDryRun)
        {
            if (CurrentLoopState.IsRunning || IsManualFanControlEngaged)
            {
                await StopFanCurveLoopOnlyAsync(restoreAuto: true, deviceIndex).ConfigureAwait(false);
            }

            _logger.LogInfo(
                "Tuning",
                $"[DRY-RUN] Verified restore to hardware Auto fan control and default power limit on GPU {deviceIndex}. No additional NVML writes performed.");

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
        bool devManualEngaged;
        lock (_stateSync)
        {
            devManualEngaged = _deviceStates.TryGetValue(deviceIndex, out DeviceTuningState? s) && s.ManualFanEngaged;
        }

        bool fanOk = await StopFanCurveLoopOnlyAsync(
            restoreAuto: devManualEngaged || caps.FanControlPolicy == NvmlFanControlPolicy.Manual,
            deviceIndex,
            forceRestoreIfManual: caps.FanControlPolicy == NvmlFanControlPolicy.Manual,
            knownFanCount: caps.FanCount).ConfigureAwait(false);

        bool powerOk = true;
        string powerDetail = string.Empty;
        uint? restorePowerMw;
        lock (_stateSync)
        {
            restorePowerMw = _deviceStates.TryGetValue(deviceIndex, out DeviceTuningState? devState)
                ? devState.InitialSessionPowerLimitMw
                : null;
            restorePowerMw ??= caps.DefaultPowerLimitMilliwatts;
        }

        uint? clampedRestoreMw = null;
        if (caps.IsPowerControlSupported && restorePowerMw.HasValue)
        {
            if (FanCurveSafetyPolicy.TryClampPowerLimitMilliwatts(
                    restorePowerMw.Value / 1000.0,
                    caps.MinPowerLimitMilliwatts,
                    caps.MaxPowerLimitMilliwatts,
                    out uint clamped))
            {
                clampedRestoreMw = clamped;
                NvmlWriteResult powerWrite = _nvmlClient.SetPowerManagementLimit(clamped, deviceIndex);
                powerOk = powerWrite.Succeeded;
                if (!powerOk)
                {
                    powerDetail = powerWrite.ErrorMessage;
                    _logger.LogWarning("Tuning.Power", $"Failed to restore power limit on GPU {deviceIndex} to {clamped / 1000.0:F0} W: {powerWrite.ErrorMessage}");
                }
                else
                {
                    _logger.LogInfo("Tuning.Power", $"Restored session power limit on GPU {deviceIndex} to {clamped / 1000.0:F0} W.");
                }
            }
            else
            {
                powerOk = false;
                powerDetail = "Unable to clamp baseline power limit to current VBIOS bounds.";
                _logger.LogWarning("Tuning.Power", $"Skipped power restore on GPU {deviceIndex}: {powerDetail}");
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
            LastPowerLimitWatts: clampedRestoreMw.HasValue ? clampedRestoreMw.Value / 1000.0 : caps.CurrentPowerLimitWatts,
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
    /// Marks shutdown active, cancels the active curve loop, waits up to 2.5s for any in-flight tick to exit,
    /// then restores hardware Auto fan control on all devices that entered manual mode.
    /// Safe to call concurrently or re-entrantly from shutdown hooks.
    /// </summary>
    public void EnsureSafeShutdown()
    {
        bool notifyUi = false;

        lock (_shutdownSync)
        {
            CancellationTokenSource? cts;
            Task? loopTask;
            bool initialTickInFlight;

            lock (_stateSync)
            {
                if (_shutdownActive)
                {
                    return;
                }

                _shutdownActive = true;
                cts = _loopCts;
                _loopCts = null;
                _loopToken = CancellationToken.None;
                loopTask = _loopTask;
                _loopTask = null;
                initialTickInFlight = _initialTickInFlight;
            }

            try
            {
                bool loopCompleted = true;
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

                    if (loopTask is not null)
                    {
                        try
                        {
                            loopCompleted = loopTask.Wait(ShutdownLoopWaitTimeout);
                        }
                        catch
                        {
                            loopCompleted = true;
                        }
                    }
                }

                List<(uint DeviceIndex, uint FanCount)> devicesToRestore;
                lock (_fanWriteGate)
                {
                    lock (_stateSync)
                    {
                        devicesToRestore = _deviceStates
                            .Where(kv => kv.Value.ManualFanEngaged)
                            .Select(kv => (kv.Key, kv.Value.KnownFanCount))
                            .ToList();
                    }

                    foreach ((uint devIdx, uint knownFanCount) in devicesToRestore)
                    {
                        uint fanCount = knownFanCount;
                        if (fanCount == 0)
                        {
                            NvmlRawTuningCapabilities raw = _nvmlClient.ReadTuningCapabilities(devIdx);
                            fanCount = raw.FanCount ?? 0;
                        }

                        bool restored = RestoreAllFansToAutoInternal(fanCount, devIdx, "shutdown failsafe");
                        lock (_stateSync)
                        {
                            if (restored && _deviceStates.TryGetValue(devIdx, out DeviceTuningState? state))
                            {
                                state.ManualFanEngaged = false;
                            }
                        }
                    }

                    SyncLockFileWithStateLocked();
                }

                if (cts is not null && !initialTickInFlight && (loopCompleted || loopTask is null))
                {
                    try
                    {
                        cts.Dispose();
                    }
                    catch
                    {
                        // Ignore already-disposed CTS during teardown.
                    }
                }

                lock (_stateSync)
                {
                    notifyUi = !_disposed && (cts is not null || devicesToRestore.Count > 0);
                }
            }
            finally
            {
                lock (_stateSync)
                {
                    _shutdownActive = false;
                }
            }
        }

        if (notifyUi)
        {
            try
            {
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
            }
            catch
            {
                // Ignore UI callback exceptions during teardown.
            }
        }
    }

    public void Dispose()
    {
        lock (_stateSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        EnsureSafeShutdown();
    }

    internal void ExecuteSingleTickForTest()
    {
        CancellationTokenSource? cts;
        CancellationToken token;
        lock (_stateSync)
        {
            cts = _loopCts;
            token = _loopToken;
        }

        if (cts is not null)
        {
            _ = ExecuteFanCurveTickCore(cts, token);
        }
    }

    private async Task RunLoopAsync(CancellationTokenSource cts, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(_pollInterval, _timeProvider, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || IsDisposedOrShuttingDown())
                {
                    break;
                }

                TickOutcome outcome = ExecuteFanCurveTickCore(cts, token);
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
            uint devIdx;
            lock (_stateSync)
            {
                devIdx = _activeDeviceIndex;
            }

            RestoreAllFansToAutoWithLockReset(devIdx, "loop exception watchdog");
            CancelAndClearLoopCts(cts);
        }
    }

    private TickOutcome ExecuteFanCurveTickCore(CancellationTokenSource activeCts, CancellationToken activeToken)
    {
        IReadOnlyList<FanCurvePoint> curve;
        int hysteresisC;
        uint fanCount;
        uint? shutdownThresholdC;
        uint deviceIndex;
        FanCurveHysteresisState state;

        lock (_stateSync)
        {
            if (_disposed || _shutdownActive || activeToken.IsCancellationRequested || !ReferenceEquals(_loopCts, activeCts))
            {
                return TickOutcome.Stop(null);
            }

            curve = _activeCurve;
            hysteresisC = _activeHysteresisC;
            shutdownThresholdC = _activeShutdownThresholdC;
            deviceIndex = _activeDeviceIndex;
            DeviceTuningState devState = GetOrCreateDeviceStateLocked(deviceIndex);
            fanCount = devState.KnownFanCount;
            state = devState.HysteresisState;
        }

        if (fanCount == 0)
        {
            _logger.LogWarning("Tuning.Watchdog", $"Fan count is zero on GPU {deviceIndex}; stopping software fan curve.");
            return TickOutcome.Stop(new TuningActionResult(
                false, false, false, true, "Tuning_FanUnsupported_NoFans", [], "No fans reported."));
        }

        NvmlRawGpuSample sample = _nvmlClient.ReadPrimaryGpuSample(deviceIndex);
        bool validTemp = sample.Succeeded &&
                         sample.TemperatureC.HasValue &&
                         sample.TemperatureC.Value is >= MinValidTemperatureC and <= MaxValidTemperatureC;

        if (!validTemp)
        {
            if (IsTickCancelled(activeCts, activeToken))
            {
                return TickOutcome.Stop(null);
            }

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
                    $"NVML telemetry polling failed for {failures} consecutive ticks on GPU {deviceIndex} ({sample.ErrorMessage}). Restoring hardware Auto fan control immediately.");

                RestoreAllFansToAutoWithLockReset(deviceIndex, "telemetry failure watchdog");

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
                $"NVML telemetry read failed on GPU {deviceIndex} ({failures}/{MaxConsecutiveReadFailures}): {sample.ErrorMessage}");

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
                $"Emergency thermal override triggered on GPU {deviceIndex} at {currentTempC} C (threshold {eval.EffectiveEmergencyThresholdC} C). Forcing 100% fan speed.");
        }

        bool allWritesOk = true;
        NvmlWriteResult? firstError = null;
        for (uint fanIndex = 0; fanIndex < fanCount; fanIndex++)
        {
            lock (_fanWriteGate)
            {
                if (IsTickCancelled(activeCts, activeToken))
                {
                    return TickOutcome.Stop(null);
                }

                NvmlWriteResult write = _nvmlClient.SetFanSpeedPercent(fanIndex, (uint)eval.EffectiveFanPercent, deviceIndex);
                if (write.Succeeded)
                {
                    bool newlyEngaged;
                    lock (_stateSync)
                    {
                        DeviceTuningState devState = GetOrCreateDeviceStateLocked(deviceIndex);
                        newlyEngaged = !devState.ManualFanEngaged;
                        devState.ManualFanEngaged = true;
                    }

                    if (newlyEngaged)
                    {
                        SyncLockFileWithStateLocked();
                    }
                }
                else
                {
                    allWritesOk = false;
                    firstError ??= write;
                }
            }
        }

        if (!allWritesOk && firstError is not null)
        {
            if (IsTickCancelled(activeCts, activeToken))
            {
                return TickOutcome.Stop(null);
            }

            if (eval.EmergencyOverrideTriggered)
            {
                _logger.LogWarning(
                    "Tuning.Watchdog",
                    $"Emergency 100% fan write failed on GPU {deviceIndex} ({firstError.ErrorMessage}). Falling back to hardware Auto fan control immediately.");
                RestoreAllFansToAutoWithLockReset(deviceIndex, "emergency fallback");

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
                _logger.LogWarning("Tuning.Fan", $"Manual fan control not supported by GPU {deviceIndex}/driver: {firstError.ErrorMessage}");
                RestoreAllFansToAutoWithLockReset(deviceIndex, "unsupported fan control");

                UpdateLoopState(FanCurveLoopState.Idle with { LastTickUtc = _timeProvider.GetUtcNow().UtcDateTime });
                return TickOutcome.Stop(new TuningActionResult(
                    false, false, false, true, "Tuning_FanUnsupported_Driver", [], firstError.ErrorMessage));
            }

            if (firstError.IsNoPermission)
            {
                _logger.LogWarning("Tuning.Fan", $"Manual fan control denied by driver on GPU {deviceIndex}: {firstError.ErrorMessage}");
                RestoreAllFansToAutoWithLockReset(deviceIndex, "permission denied");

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
                    $"Fan speed write failed {writeFailures} consecutive times on GPU {deviceIndex} ({firstError.ErrorMessage}). Restoring hardware Auto fan control.");
                RestoreAllFansToAutoWithLockReset(deviceIndex, "write failure watchdog");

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
            if (_disposed || _shutdownActive || activeToken.IsCancellationRequested || !ReferenceEquals(_loopCts, activeCts))
            {
                return TickOutcome.Stop(null);
            }

            _consecutiveReadFailures = 0;
            _consecutiveWriteFailures = 0;
            DeviceTuningState devState = GetOrCreateDeviceStateLocked(deviceIndex);
            devState.HysteresisState = state;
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
        bool initialTickInFlight;
        uint fanCount;
        bool shouldRestore;

        lock (_stateSync)
        {
            cts = _loopCts;
            _loopCts = null;
            _loopToken = CancellationToken.None;
            loopTask = _loopTask;
            _loopTask = null;
            initialTickInFlight = _initialTickInFlight;

            DeviceTuningState? devState = _deviceStates.TryGetValue(deviceIndex, out DeviceTuningState? s) ? s : null;
            fanCount = devState is { KnownFanCount: > 0 } ? devState.KnownFanCount : knownFanCount;
            shouldRestore = restoreAuto && ((devState?.ManualFanEngaged ?? false) || forceRestoreIfManual);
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
                    await loopTask.WaitAsync(ShutdownLoopWaitTimeout).ConfigureAwait(false);
                }
                catch
                {
                    // Loop already logged faults or exceeded wait budget.
                }
            }

            if (!initialTickInFlight && (loopTask is null || loopTask.IsCompleted))
            {
                try
                {
                    cts.Dispose();
                }
                catch
                {
                    // Ignore already-disposed CTS.
                }
            }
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

        bool restored;
        lock (_fanWriteGate)
        {
            restored = RestoreAllFansToAutoInternal(fanCount, deviceIndex, "stop/restore");
            lock (_stateSync)
            {
                if (restored && _deviceStates.TryGetValue(deviceIndex, out DeviceTuningState? devState))
                {
                    devState.ManualFanEngaged = false;
                }
            }

            SyncLockFileWithStateLocked();
        }

        return restored;
    }

    private void RestoreAllFansToAutoWithLockReset(uint deviceIndex, string reason)
    {
        lock (_fanWriteGate)
        {
            uint fanCount;
            lock (_stateSync)
            {
                fanCount = _deviceStates.TryGetValue(deviceIndex, out DeviceTuningState? s) ? s.KnownFanCount : 0;
            }

            bool restored = RestoreAllFansToAutoInternal(fanCount, deviceIndex, reason);
            lock (_stateSync)
            {
                if (restored && _deviceStates.TryGetValue(deviceIndex, out DeviceTuningState? s))
                {
                    s.ManualFanEngaged = false;
                }
            }

            SyncLockFileWithStateLocked();
        }
    }

    private bool RestoreAllFansToAutoInternal(uint fanCount, uint deviceIndex, string reason)
    {
        uint count = fanCount;
        if (count == 0)
        {
            try
            {
                NvmlRawTuningCapabilities raw = _nvmlClient.ReadTuningCapabilities(deviceIndex);
                count = raw.FanCount ?? 0;
            }
            catch
            {
                count = 0;
            }
        }

        if (count == 0)
        {
            count = 1;
        }

        bool allOk = true;
        for (uint fanIndex = 0; fanIndex < count; fanIndex++)
        {
            NvmlWriteResult result = _nvmlClient.SetDefaultFanSpeed(fanIndex, deviceIndex);
            if (!result.Succeeded)
            {
                allOk = false;
                _logger.LogWarning(
                    "Tuning.Watchdog",
                    $"Failed to restore hardware Auto on GPU {deviceIndex} fan {fanIndex} ({reason}): {result.ErrorMessage}");
            }
        }

        if (allOk)
        {
            _logger.LogInfo("Tuning.Watchdog", $"Restored hardware Auto fan control on GPU {deviceIndex} ({count} fan(s), {reason}).");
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
                _loopToken = CancellationToken.None;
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

            try
            {
                cts.Dispose();
            }
            catch
            {
                // Ignore.
            }
        }
    }

    private bool IsTickCancelled(CancellationTokenSource activeCts, CancellationToken activeToken)
    {
        lock (_stateSync)
        {
            return _disposed || _shutdownActive || activeToken.IsCancellationRequested || !ReferenceEquals(_loopCts, activeCts);
        }
    }

    private bool IsDisposedOrShuttingDown()
    {
        lock (_stateSync)
        {
            return _disposed || _shutdownActive;
        }
    }

    private DeviceTuningState GetOrCreateDeviceStateLocked(uint deviceIndex)
    {
        if (!_deviceStates.TryGetValue(deviceIndex, out DeviceTuningState? state))
        {
            state = new DeviceTuningState();
            _deviceStates[deviceIndex] = state;
        }

        return state;
    }

    // Must be called while holding _fanWriteGate to serialize marker updates with fan writes.
    private void SyncLockFileWithStateLocked()
    {
        if (string.IsNullOrWhiteSpace(_lockFilePath))
        {
            return;
        }

        uint[] activeDevices;
        lock (_stateSync)
        {
            activeDevices = _deviceStates
                .Where(kv => kv.Value.ManualFanEngaged)
                .Select(kv => kv.Key)
                .OrderBy(i => i)
                .ToArray();
        }

        if (activeDevices.Length == 0)
        {
            TryDeleteLockFile();
            return;
        }

        try
        {
            string? dir = Path.GetDirectoryName(_lockFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(_lockFilePath) && WindowsFileSystemOperator.IsPathReparsePoint(_lockFilePath))
            {
                _logger.LogWarning("Tuning.Recovery", "Refused to overwrite manual fan lock marker because path is a reparse point.");
                return;
            }

            var payload = new ManualFanLockPayload(activeDevices, _timeProvider.GetUtcNow().UtcDateTime, Environment.ProcessId);
            WindowsFileSystemOperator.WriteTextAtomically(_lockFilePath, JsonSerializer.Serialize(payload));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tuning.Recovery", $"Unable to write manual fan lock marker: {ex.Message}");
        }
    }

    private void TryDeleteLockFile()
    {
        if (string.IsNullOrWhiteSpace(_lockFilePath))
        {
            return;
        }

        try
        {
            if (File.Exists(_lockFilePath))
            {
                File.Delete(_lockFilePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tuning.Recovery", $"Unable to delete manual fan lock marker: {ex.Message}");
        }
    }

    private static IReadOnlyList<uint> ReadLockFileDeviceIndices(string lockFilePath)
    {
        try
        {
            string json = File.ReadAllText(lockFilePath);
            ManualFanLockPayload? payload = JsonSerializer.Deserialize<ManualFanLockPayload>(json);
            if (payload?.DeviceIndices is { Length: > 0 })
            {
                return payload.DeviceIndices.Distinct().OrderBy(i => i).ToArray();
            }
        }
        catch
        {
            // Fall back to primary GPU index if marker contents are corrupt.
        }

        return [DefaultDeviceIndex];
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

    private sealed class DeviceTuningState
    {
        public uint? InitialSessionPowerLimitMw { get; set; }
        public uint KnownFanCount { get; set; }
        public bool ManualFanEngaged { get; set; }
        public FanCurveHysteresisState HysteresisState { get; set; } = FanCurveHysteresisState.Initial;
    }

    private sealed record ManualFanLockPayload(uint[] DeviceIndices, DateTime UpdatedAtUtc, int ProcessId);

    private readonly record struct TickOutcome(bool ShouldContinue, TuningActionResult? StopResult)
    {
        public static TickOutcome Continue() => new(true, null);
        public static TickOutcome Stop(TuningActionResult? result) => new(false, result);
    }
}
