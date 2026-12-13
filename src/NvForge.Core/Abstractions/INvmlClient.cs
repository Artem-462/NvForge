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
/// Read-only abstraction over NVIDIA Management Library (nvml.dll).
/// </summary>
public interface INvmlClient : IDisposable
{
    NvmlAvailability ProbeAvailability();
    NvmlRawGpuSample ReadPrimaryGpuSample(uint deviceIndex = 0);
}
