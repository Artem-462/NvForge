namespace NvForge.Core.Abstractions;

/// <summary>
/// Availability status for dynamic native NVML loading.
/// </summary>
public sealed record NvmlAvailability(
    bool IsAvailable,
    string LibraryPath,
    string ErrorMessage);

/// <summary>
/// Strictly read-only hardware telemetry snapshot returned by NVML for a GPU index.
/// </summary>
public sealed record NvmlRawGpuSample(
    bool Succeeded,
    string ErrorMessage,
    uint? TemperatureC,
    uint? GpuUtilizationPercent,
    uint? MemoryUtilizationPercent,
    uint? GraphicsClockMHz,
    uint? MemoryClockMHz,
    uint? PowerUsageMilliwatts,
    uint? PowerLimitMilliwatts,
    uint? FanSpeedPercent,
    uint? CurrentPcieGen,
    uint? CurrentPcieWidth,
    uint? MaxPcieGen,
    uint? MaxPcieWidth,
    ulong? ThrottleReasonsBitmask);

/// <summary>
/// Fan control policy reported by NVML.
/// </summary>
public enum NvmlFanControlPolicy
{
    Unknown = -1,
    Auto = 0,
    Manual = 1
}

/// <summary>
/// Result of a mutating NVML hardware control call.
/// </summary>
public sealed record NvmlWriteResult(
    bool Succeeded,
    int NativeStatusCode,
    bool IsNotSupported,
    bool IsNoPermission,
    string ErrorMessage);

/// <summary>
/// Read-only snapshot of NVML power and fan control capabilities for a GPU index.
/// </summary>
public sealed record NvmlRawTuningCapabilities(
    bool Succeeded,
    string ErrorMessage,
    uint? CurrentPowerLimitMilliwatts,
    uint? DefaultPowerLimitMilliwatts,
    uint? MinPowerLimitMilliwatts,
    uint? MaxPowerLimitMilliwatts,
    uint? FanCount,
    uint? CurrentTemperatureC,
    uint? CurrentFanSpeedPercent,
    NvmlFanControlPolicy? FanControlPolicy,
    uint? SlowdownTemperatureThresholdC,
    uint? ShutdownTemperatureThresholdC,
    bool HasSetPowerLimitExport,
    bool HasSetFanSpeedExport,
    bool HasSetDefaultFanSpeedExport,
    string? PciDeviceId = null);

/// <summary>
/// Abstraction over NVIDIA Management Library (nvml.dll) telemetry and safe power/fan controls.
/// </summary>
public interface INvmlClient : IDisposable
{
    NvmlAvailability ProbeAvailability();
    NvmlRawGpuSample ReadPrimaryGpuSample(uint deviceIndex = 0);
    NvmlRawTuningCapabilities ReadTuningCapabilities(uint deviceIndex = 0);
    NvmlWriteResult SetPowerManagementLimit(uint limitMilliwatts, uint deviceIndex = 0);
    NvmlWriteResult SetFanSpeedPercent(uint fanIndex, uint speedPercent, uint deviceIndex = 0);
    NvmlWriteResult SetDefaultFanSpeed(uint fanIndex, uint deviceIndex = 0);
}
