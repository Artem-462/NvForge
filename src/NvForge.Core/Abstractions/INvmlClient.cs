namespace NvForge.Core.Abstractions;

public sealed record NvmlAvailability(
    bool IsAvailable,
    string LibraryPath,
    string ErrorMessage);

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

public enum NvmlFanControlPolicy
{
    Unknown = -1,
    Auto = 0,
    Manual = 1
}

public sealed record NvmlWriteResult(
    bool Succeeded,
    int NativeStatusCode,
    bool IsNotSupported,
    bool IsNoPermission,
    string ErrorMessage);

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

public interface INvmlClient : IDisposable
{
    NvmlAvailability ProbeAvailability();
    NvmlRawGpuSample ReadPrimaryGpuSample(uint deviceIndex = 0);
    NvmlRawTuningCapabilities ReadTuningCapabilities(uint deviceIndex = 0);
    NvmlWriteResult SetPowerManagementLimit(uint limitMilliwatts, uint deviceIndex = 0);
    NvmlWriteResult SetFanSpeedPercent(uint fanIndex, uint speedPercent, uint deviceIndex = 0);
    NvmlWriteResult SetDefaultFanSpeed(uint fanIndex, uint deviceIndex = 0);
}
