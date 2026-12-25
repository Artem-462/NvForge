using NvForge.Core.Models;
using NvForge.Core.Services;

namespace NvForge.Core.Tweaks;

public static class SafeTweaksPresets
{
    /// <summary>
    /// Returns true for NVIDIA architectures whose official driver INF enables PCIe MSI Mode by default.
    /// </summary>
    public static bool IsDriverDefaultMsiEnabled(GpuArchitecture architecture) =>
        architecture is GpuArchitecture.Turing or
                        GpuArchitecture.Ampere or
                        GpuArchitecture.AdaLovelace or
                        GpuArchitecture.Blackwell or
                        GpuArchitecture.Hopper;

    public static bool IsDriverDefaultMsiEnabledForDeviceName(string? deviceName) =>
        !string.IsNullOrWhiteSpace(deviceName) &&
        IsDriverDefaultMsiEnabled(GpuArchitectureClassifier.Classify((string?)null, deviceName));

    public static SafeTweaksDesiredConfig WindowsAndNvidiaDefaults(bool enableMsiMode = true) => new()
    {
        EnableMsiMode = enableMsiMode,
        MsiPriority = MsiDevicePriority.Undefined,
        DisableMpo = false,
        EnableHags = true,
        DisableNvidiaTelemetry = false,
        LowLatencyMode = LowLatencyModeOption.Off,
        FrameRateLimitFps = 0,
        PowerManagementMode = PowerManagementOption.Normal,
        ShaderCacheSize = ShaderCacheSizeOption.DriverDefault
    };

    public static SafeTweaksDesiredConfig WindowsAndNvidiaDefaultsForState(
        MsiModeTweakState? currentMsiState,
        GpuArchitecture primaryArchitecture = GpuArchitecture.Unknown)
    {
        bool keepMsiEnabled =
            currentMsiState?.AnyEnabled == true ||
            IsDriverDefaultMsiEnabled(primaryArchitecture) ||
            (currentMsiState?.Devices.Any(d => IsDriverDefaultMsiEnabledForDeviceName(d.DeviceName)) == true);

        return WindowsAndNvidiaDefaults(enableMsiMode: keepMsiEnabled);
    }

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
