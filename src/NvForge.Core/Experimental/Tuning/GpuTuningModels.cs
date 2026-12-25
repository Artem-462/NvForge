using NvForge.Core.Abstractions;

namespace NvForge.Core.Experimental.Tuning;

/// <summary>
/// A single temperature-to-fan-speed control point for the software fan curve.
/// </summary>
public sealed record FanCurvePoint(int TemperatureC, int FanSpeedPercent);

/// <summary>
/// Built-in safe tuning presets that populate UI controls without auto-applying.
/// </summary>
public enum GpuTuningPresetId
{
    HardwareDefaultAuto = 0,
    QuietAndCool = 1,
    MaxCooling = 2
}

/// <summary>
/// Definition of a curated tuning preset.
/// </summary>
public sealed record GpuTuningPreset(
    GpuTuningPresetId Id,
    string NameKey,
    double PowerLimitPercentOfDefault,
    bool UseHardwareAutoFan,
    int HysteresisC,
    IReadOnlyList<FanCurvePoint> CurvePoints);

/// <summary>
/// Snapshot of GPU tuning capabilities derived from read-only NVML queries.
/// </summary>
public sealed record GpuTuningCapabilities(
    bool IsNvmlAvailable,
    bool CapabilitiesSucceeded,
    string StatusMessage,
    double? CurrentPowerLimitWatts,
    double? DefaultPowerLimitWatts,
    double? MinPowerLimitWatts,
    double? MaxPowerLimitWatts,
    uint? CurrentPowerLimitMilliwatts,
    uint? DefaultPowerLimitMilliwatts,
    uint? MinPowerLimitMilliwatts,
    uint? MaxPowerLimitMilliwatts,
    uint FanCount,
    uint? CurrentTemperatureC,
    uint? CurrentFanSpeedPercent,
    NvmlFanControlPolicy FanControlPolicy,
    uint? SlowdownTemperatureThresholdC,
    uint? ShutdownTemperatureThresholdC,
    int EffectiveEmergencyTemperatureC,
    bool IsPowerControlSupported,
    string PowerControlUnsupportedReasonKey,
    bool IsFanControlSupported,
    string FanControlUnsupportedReasonKey,
    string? PciDeviceId = null);

/// <summary>
/// Result of validating and normalizing a user-supplied fan curve.
/// </summary>
public sealed record FanCurveValidationResult(
    bool IsValid,
    string ErrorLocalizationKey,
    IReadOnlyList<FanCurvePoint> NormalizedPoints);

/// <summary>
/// Mutable-by-replacement state tracking hysteresis and ramp-down smoothing across ticks.
/// </summary>
public sealed record FanCurveHysteresisState(
    int? LastAppliedFanPercent,
    int? HoldAnchorTempC,
    bool IsRampingDown)
{
    public static readonly FanCurveHysteresisState Initial = new(null, null, false);
}

/// <summary>
/// Result of evaluating a fan curve against a single GPU temperature reading.
/// </summary>
public sealed record FanCurveEvaluationResult(
    int InputTemperatureC,
    int RawCurveFanPercent,
    int SafetyFloorFanPercent,
    int EffectiveFanPercent,
    bool SafetyFloorApplied,
    bool EmergencyOverrideTriggered,
    bool HysteresisHeld,
    int EffectiveEmergencyThresholdC);

/// <summary>
/// Outcome of a tuning command (apply power limit, start fan curve, restore defaults).
/// </summary>
public sealed record TuningActionResult(
    bool Succeeded,
    bool WasDryRun,
    bool RequiresAdmin,
    bool IsNotSupported,
    string MessageKey,
    object[] MessageArgs,
    string TechnicalDetail);

/// <summary>
/// Current state of the software fan curve watchdog loop.
/// </summary>
public sealed record FanCurveLoopState(
    bool IsRunning,
    bool IsDryRunSimulation,
    bool EmergencyOverrideActive,
    bool WatchdogTriggered,
    int ConsecutiveReadFailures,
    uint? LastTemperatureC,
    int? LastTargetFanPercent,
    uint? LastHardwareFanPercent,
    double? LastPowerUsageWatts,
    double? LastPowerLimitWatts,
    DateTime? LastTickUtc,
    string StatusKey,
    object[] StatusArgs)
{
    public static readonly FanCurveLoopState Idle = new(
        IsRunning: false,
        IsDryRunSimulation: false,
        EmergencyOverrideActive: false,
        WatchdogTriggered: false,
        ConsecutiveReadFailures: 0,
        LastTemperatureC: null,
        LastTargetFanPercent: null,
        LastHardwareFanPercent: null,
        LastPowerUsageWatts: null,
        LastPowerLimitWatts: null,
        LastTickUtc: null,
        StatusKey: "Tuning_Mode_HardwareAuto",
        StatusArgs: []);
}
