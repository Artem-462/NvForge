using NvForge.Core.Abstractions;

namespace NvForge.Core.Experimental;

/// <summary>
/// Strictly read-only NVML GPU Health & Bottleneck Probe service.
/// </summary>
public sealed class NvmlTelemetryService : IDisposable
{
    private readonly INvmlClient _nvmlClient;
    private readonly bool _ownsClient;

    public NvmlTelemetryService(INvmlClient nvmlClient, bool ownsClient = false)
    {
        _nvmlClient = nvmlClient ?? throw new ArgumentNullException(nameof(nvmlClient));
        _ownsClient = ownsClient;
    }

    public NvmlAvailability ProbeAvailability() => _nvmlClient.ProbeAvailability();

    public NvmlTelemetrySnapshot Sample(uint deviceIndex = 0)
    {
        NvmlAvailability availability = _nvmlClient.ProbeAvailability();
        if (!availability.IsAvailable)
        {
            return new NvmlTelemetrySnapshot(
                IsNvmlAvailable: false,
                SampleSucceeded: false,
                StatusMessage: availability.ErrorMessage,
                SampledAtUtc: DateTime.UtcNow,
                TemperatureC: null,
                GpuUtilizationPercent: null,
                MemoryUtilizationPercent: null,
                GraphicsClockMHz: null,
                MemoryClockMHz: null,
                PowerUsageWatts: null,
                PowerLimitWatts: null,
                FanSpeedPercent: null,
                PcieLink: PcieLinkHealthEvaluator.Evaluate(null, null, null, null, null, null),
                RawThrottleBitmask: 0,
                ThrottlePills: NvmlThrottleReasonDecoder.Decode(null));
        }

        NvmlRawGpuSample raw = _nvmlClient.ReadPrimaryGpuSample(deviceIndex);
        if (!raw.Succeeded)
        {
            return new NvmlTelemetrySnapshot(
                IsNvmlAvailable: true,
                SampleSucceeded: false,
                StatusMessage: raw.ErrorMessage,
                SampledAtUtc: DateTime.UtcNow,
                TemperatureC: null,
                GpuUtilizationPercent: null,
                MemoryUtilizationPercent: null,
                GraphicsClockMHz: null,
                MemoryClockMHz: null,
                PowerUsageWatts: null,
                PowerLimitWatts: null,
                FanSpeedPercent: null,
                PcieLink: PcieLinkHealthEvaluator.Evaluate(null, null, null, null, null, null),
                RawThrottleBitmask: 0,
                ThrottlePills: NvmlThrottleReasonDecoder.Decode(null));
        }

        PcieLinkEvaluation pcie = PcieLinkHealthEvaluator.Evaluate(
            raw.CurrentPcieGen,
            raw.CurrentPcieWidth,
            raw.MaxPcieGen,
            raw.MaxPcieWidth,
            raw.GpuUtilizationPercent,
            raw.ThrottleReasonsBitmask);

        IReadOnlyList<ThrottleReasonPill> pills = NvmlThrottleReasonDecoder.Decode(raw.ThrottleReasonsBitmask);

        return new NvmlTelemetrySnapshot(
            IsNvmlAvailable: true,
            SampleSucceeded: true,
            StatusMessage: string.Empty,
            SampledAtUtc: DateTime.UtcNow,
            TemperatureC: raw.TemperatureC,
            GpuUtilizationPercent: raw.GpuUtilizationPercent,
            MemoryUtilizationPercent: raw.MemoryUtilizationPercent,
            GraphicsClockMHz: raw.GraphicsClockMHz,
            MemoryClockMHz: raw.MemoryClockMHz,
            PowerUsageWatts: raw.PowerUsageMilliwatts.HasValue ? raw.PowerUsageMilliwatts.Value / 1000.0 : null,
            PowerLimitWatts: raw.PowerLimitMilliwatts.HasValue ? raw.PowerLimitMilliwatts.Value / 1000.0 : null,
            FanSpeedPercent: raw.FanSpeedPercent,
            PcieLink: pcie,
            RawThrottleBitmask: raw.ThrottleReasonsBitmask ?? 0,
            ThrottlePills: pills);
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _nvmlClient.Dispose();
        }
    }
}
