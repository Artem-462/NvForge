namespace NvForge.Core.Tweaks;

public enum TweakRiskLevel
{
    Low = 0,
    Medium = 1
}

public enum MsiDevicePriority
{
    Undefined = 0,
    Normal = 2,
    High = 3
}

public enum LowLatencyModeOption
{
    Off = 0,
    On = 1,
    Ultra = 2
}

public enum PowerManagementOption
{
    Normal = 0,
    PreferMaximumPerformance = 1
}

public enum ShaderCacheSizeOption
{
    DriverDefault = 0,
    Disabled = 1,
    Size1Gb = 2,
    Size5Gb = 3,
    Size10Gb = 4,
    Unlimited = 5
}

public sealed record MsiModeDeviceState(
    string DeviceInstanceId,
    string DeviceName,
    string Manufacturer,
    bool IsMsiEnabled,
    int? RawMsiSupported,
    MsiDevicePriority Priority,
    int? RawDevicePriority);

public sealed record MsiModeTweakState(
    IReadOnlyList<MsiModeDeviceState> Devices,
    int RejectedUnsafeDeviceCount,
    bool AnyEnabled,
    MsiDevicePriority EffectivePriority);

public sealed record MpoTweakState(
    bool IsDisabled,
    int? RawOverlayTestMode);

public sealed record HagsTweakState(
    bool IsEnabled,
    int? RawHwSchMode);

public sealed record TelemetryTaskState(
    string TaskPath,
    string TaskName,
    string State,
    bool IsDisabled);

public sealed record TelemetryTweakState(
    bool IsOptedOut,
    int? RawOptInOrOutPreference,
    bool ServicePresent,
    string ServiceState,
    string ServiceStartMode,
    IReadOnlyList<TelemetryTaskState> Tasks);

public sealed record DriverProfileRawBaseline(
    bool HasUltraLowLatencyCpl,
    uint UltraLowLatencyCplValue,
    bool HasUltraLowLatencyEnabled,
    uint UltraLowLatencyEnabledValue,
    bool HasMaxPreRenderedFrames,
    uint MaxPreRenderedFramesValue,
    bool HasFrameRateLimiterV3,
    uint FrameRateLimiterV3Value,
    bool HasPowerManagement,
    uint PowerManagementValue,
    bool HasShaderCacheEnabled,
    uint ShaderCacheEnabledValue,
    bool HasShaderCacheMaxSize,
    uint ShaderCacheMaxSizeValue);

public sealed record DriverProfileState(
    bool IsNvApiAvailable,
    string AvailabilityMessage,
    LowLatencyModeOption LowLatencyMode,
    int FrameRateLimitFps,
    PowerManagementOption PowerManagementMode,
    ShaderCacheSizeOption ShaderCacheSize,
    DriverProfileRawBaseline RawBaseline);

public sealed record SafeTweaksSystemState(
    DateTime ScannedAtUtc,
    bool IsAdministrator,
    bool HasBaselineSnapshot,
    string BaselineFilePath,
    MsiModeTweakState MsiMode,
    MpoTweakState Mpo,
    HagsTweakState Hags,
    TelemetryTweakState Telemetry,
    DriverProfileState DriverProfile);

public sealed record SafeTweaksDesiredConfig
{
    public bool EnableMsiMode { get; init; }
    public MsiDevicePriority MsiPriority { get; init; } = MsiDevicePriority.Undefined;
    public bool DisableMpo { get; init; }
    public bool EnableHags { get; init; } = true;
    public bool DisableNvidiaTelemetry { get; init; }
    public LowLatencyModeOption LowLatencyMode { get; init; } = LowLatencyModeOption.Off;
    public int FrameRateLimitFps { get; init; }
    public PowerManagementOption PowerManagementMode { get; init; } = PowerManagementOption.Normal;
    public ShaderCacheSizeOption ShaderCacheSize { get; init; } = ShaderCacheSizeOption.DriverDefault;
}

public sealed record MsiDeviceBaselineEntry(
    string DeviceInstanceId,
    int? OriginalMsiSupported,
    int? OriginalDevicePriority);

public sealed record TelemetryTaskBaselineEntry(
    string TaskPath,
    bool WasDisabled);

public sealed record TweakBaselineSnapshot
{
    public int SchemaVersion { get; init; } = 1;
    public DateTime CapturedAtUtc { get; init; }
    public List<MsiDeviceBaselineEntry> MsiDevices { get; init; } = [];
    public int? OriginalOverlayTestMode { get; init; }
    public int? OriginalHwSchMode { get; init; }
    public int? OriginalTelemetryOptInOrOut { get; init; }
    public bool TelemetryServiceWasPresent { get; init; }
    public string TelemetryServiceOriginalStartMode { get; init; } = string.Empty;
    public string TelemetryServiceOriginalState { get; init; } = string.Empty;
    public List<TelemetryTaskBaselineEntry> TelemetryTasks { get; init; } = [];
    public bool HasDriverProfileBaseline { get; init; }
    public DriverProfileRawBaseline? DriverProfileRaw { get; init; }
}

public sealed record TweakFailureDetail(
    string TweakKey,
    string RawError,
    int? ErrorCode = null);

public sealed record SafeTweaksApplyResult
{
    public bool WasDryRun { get; init; }
    public bool BlockedAdminRequired { get; init; }
    public string? BaselineFilePath { get; init; }
    public string? SnapshotFilePath { get; init; }
    public string? DrsBackupDirectory { get; init; }
    public int AppliedCount { get; init; }
    public int RejectedUnsafeCount { get; init; }
    public int ErrorsCount { get; init; }
    public bool RebootRecommended { get; init; }
    public string SummaryMessage { get; init; } = string.Empty;
    public IReadOnlyList<TweakFailureDetail> Failures { get; init; } = Array.Empty<TweakFailureDetail>();
}

public sealed record SafeTweaksRestoreResult
{
    public bool WasDryRun { get; init; }
    public bool BlockedAdminRequired { get; init; }
    public bool UsedSavedBaseline { get; init; }
    public string? BaselineFilePath { get; init; }
    public string? DrsBackupDirectory { get; init; }
    public int RestoredCount { get; init; }
    public int ErrorsCount { get; init; }
    public bool RebootRecommended { get; init; }
    public string SummaryMessage { get; init; } = string.Empty;
    public IReadOnlyList<TweakFailureDetail> Failures { get; init; } = Array.Empty<TweakFailureDetail>();
}

public sealed record SafeTweaksProfileDocument
{
    public int SchemaVersion { get; init; } = 1;
    public string ProfileName { get; init; } = "Custom NvForge Profile";
    public string AppVersion { get; init; } = AppVersionInfo.Current;
    public DateTime ExportedAtUtc { get; init; } = DateTime.UtcNow;
    public bool EnableMsiMode { get; init; }
    public string MsiPriority { get; init; } = nameof(MsiDevicePriority.Undefined);
    public bool DisableMpo { get; init; }
    public bool EnableHags { get; init; } = true;
    public bool DisableNvidiaTelemetry { get; init; }
    public string LowLatencyMode { get; init; } = nameof(LowLatencyModeOption.Off);
    public int FrameRateLimitFps { get; init; }
    public string PowerManagementMode { get; init; } = nameof(PowerManagementOption.Normal);
    public string ShaderCacheSize { get; init; } = nameof(ShaderCacheSizeOption.DriverDefault);
}

public sealed record ProfileValidationResult(
    bool IsValid,
    SafeTweaksDesiredConfig? Config,
    string ProfileName,
    string ErrorMessage);
