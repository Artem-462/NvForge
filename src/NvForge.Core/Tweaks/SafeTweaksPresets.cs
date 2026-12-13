namespace NvForge.Core.Tweaks;

public static class SafeTweaksPresets
{
    public static SafeTweaksDesiredConfig WindowsAndNvidiaDefaults() => new()
    {
        EnableMsiMode = false,
        MsiPriority = MsiDevicePriority.Undefined,
        DisableMpo = false,
        EnableHags = true,
        DisableNvidiaTelemetry = false,
        LowLatencyMode = LowLatencyModeOption.Off,
        FrameRateLimitFps = 0,
        PowerManagementMode = PowerManagementOption.Normal,
        ShaderCacheSize = ShaderCacheSizeOption.DriverDefault
    };

    public static SafeTweaksDesiredConfig CompetitiveLowLatency() => new()
    {
        EnableMsiMode = true,
        MsiPriority = MsiDevicePriority.Undefined,
        DisableMpo = true,
        EnableHags = true,
        DisableNvidiaTelemetry = true,
        LowLatencyMode = LowLatencyModeOption.On,
        FrameRateLimitFps = 0,
        PowerManagementMode = PowerManagementOption.Normal,
        ShaderCacheSize = ShaderCacheSizeOption.DriverDefault
    };

    public static SafeTweaksDesiredConfig QuietAndStableLegacy() => new()
    {
        EnableMsiMode = true,
        MsiPriority = MsiDevicePriority.Undefined,
        DisableMpo = true,
        EnableHags = false,
        DisableNvidiaTelemetry = true,
        LowLatencyMode = LowLatencyModeOption.Off,
        FrameRateLimitFps = 0,
        PowerManagementMode = PowerManagementOption.Normal,
        ShaderCacheSize = ShaderCacheSizeOption.Size10Gb
    };
}
