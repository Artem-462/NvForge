namespace NvForge.Core.Experimental;

public enum PcieLinkHealthStatus
{
    Unknown = 0,
    Healthy = 1,
    IdlePowerSaving = 2,
    DegradedLaneWidth = 3,
    DegradedGenerationUnderLoad = 4
}

public enum ThrottlePillSeverity
{
    Optimal = 0,
    Info = 1,
    Warning = 2,
    Critical = 3
}

public sealed record ThrottleReasonPill(
    string Code,
    string LocalizationKey,
    ThrottlePillSeverity Severity);

public sealed record PcieLinkEvaluation(
    PcieLinkHealthStatus Status,
    string CurrentLinkDisplay,
    string MaxLinkDisplay,
    string ExplanationKey);

public sealed record NvmlTelemetrySnapshot(
    bool IsNvmlAvailable,
    bool SampleSucceeded,
    string StatusMessage,
    DateTime SampledAtUtc,
    uint? TemperatureC,
    uint? GpuUtilizationPercent,
    uint? MemoryUtilizationPercent,
    uint? GraphicsClockMHz,
    uint? MemoryClockMHz,
    double? PowerUsageWatts,
    double? PowerLimitWatts,
    uint? FanSpeedPercent,
    PcieLinkEvaluation PcieLink,
    ulong RawThrottleBitmask,
    IReadOnlyList<ThrottleReasonPill> ThrottlePills);
