using NvForge.Core.Abstractions;

namespace NvForge.Core.Experimental.Tuning;

public sealed record FanCurvePoint(int TemperatureC, int FanSpeedPercent);

public enum GpuTuningPresetId
{
    HardwareDefaultAuto = 0,
    QuietAndCool = 1,
    MaxCooling = 2
}

public sealed record GpuTuningPreset(
    GpuTuningPresetId Id,
    string NameKey,
    double PowerLimitPercentOfDefault,
    bool UseHardwareAutoFan,
    int HysteresisC,
    IReadOnlyList<FanCurvePoint> CurvePoints);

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

public sealed record FanCurveValidationResult(
    bool IsValid,
    string ErrorLocalizationKey,
    IReadOnlyList<FanCurvePoint> NormalizedPoints);

public sealed record FanCurveHysteresisState(
    int? LastAppliedFanPercent,
    int? HoldAnchorTempC,
    bool IsRampingDown)
{
    public static readonly FanCurveHysteresisState Initial = new(null, null, false);
}

public sealed record FanCurveEvaluationResult(
    int InputTemperatureC,
    int RawCurveFanPercent,
    int SafetyFloorFanPercent,
    int EffectiveFanPercent,
    bool SafetyFloorApplied,
    bool EmergencyOverrideTriggered,
    bool HysteresisHeld,
    int EffectiveEmergencyThresholdC);

public sealed record TuningActionResult(
    bool Succeeded,
    bool WasDryRun,
    bool RequiresAdmin,
    bool IsNotSupported,
    string MessageKey,
    object[] MessageArgs,
    string TechnicalDetail);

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
