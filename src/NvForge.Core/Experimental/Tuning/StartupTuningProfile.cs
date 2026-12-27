namespace NvForge.Core.Experimental.Tuning;

public static class StartupAutoResetReasons
{
    public const string PendingLockFound = "PendingLockFound";
    public const string BsodDetected = "BsodDetected";
    public const string DirtyShutdownDetected = "DirtyShutdownDetected";
    public const string GpuTdrDetected = "GpuTdrDetected";
    public const string GpuChanged = "GpuChanged";
    public const string PowerLimitOutOfBounds = "PowerLimitOutOfBounds";
}

public sealed record StartupTuningProfile
{
    public int SchemaVersion { get; init; } = 1;
    public bool IsEnabled { get; init; }
    public bool ApplyPowerLimit { get; init; }
    public int TargetPowerLimitWatts { get; init; }
    public bool ApplyFanCurve { get; init; }
    public IReadOnlyList<FanCurvePoint> FanCurvePoints { get; init; } = FanCurveSafetyPolicy.GetDefaultCurvePoints();
    public int HysteresisCelsius { get; init; } = FanCurveSafetyPolicy.DefaultHysteresisC;
    public string ExpectedGpuPciId { get; init; } = string.Empty;
    public DateTimeOffset? LastAppliedUtc { get; init; }
    public string? AutoResetReason { get; init; }
}
