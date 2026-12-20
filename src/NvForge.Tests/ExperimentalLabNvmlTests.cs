using NvForge.Core.Abstractions;
using NvForge.Core.Experimental;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using Xunit;

namespace NvForge.Tests;

public sealed class ExperimentalLabNvmlTests : IDisposable
{
    private readonly string _tempRoot;

    public ExperimentalLabNvmlTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_LabTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void NvmlThrottleReasonDecoder_DecodesSingleAndCombinedBitmasks()
    {
        IReadOnlyList<ThrottleReasonPill> none = NvmlThrottleReasonDecoder.Decode(NvmlThrottleReasonDecoder.NoneMask);
        Assert.Single(none);
        Assert.Equal("NoThrottling", none[0].Code);
        Assert.Equal(ThrottlePillSeverity.Optimal, none[0].Severity);

        ulong combined = NvmlThrottleReasonDecoder.GpuIdleMask |
                         NvmlThrottleReasonDecoder.SwPowerCapMask |
                         NvmlThrottleReasonDecoder.HwThermalSlowdownMask |
                         NvmlThrottleReasonDecoder.SyncBoostMask;

        IReadOnlyList<ThrottleReasonPill> pills = NvmlThrottleReasonDecoder.Decode(combined);
        Assert.Equal(["Idle", "PowerCap", "ThermalSlowdown", "SyncBoost"], pills.Select(p => p.Code).ToArray());
        Assert.Contains(pills, p => p.Severity == ThrottlePillSeverity.Critical);
    }

    [Fact]
    public void PcieLinkHealthEvaluator_DistinguishesIdleGenDropFromDegradedLaneWidth()
    {
        PcieLinkEvaluation healthy = PcieLinkHealthEvaluator.Evaluate(4, 16, 4, 16, 85, NvmlThrottleReasonDecoder.NoneMask);
        Assert.Equal(PcieLinkHealthStatus.Healthy, healthy.Status);

        PcieLinkEvaluation idleGenDrop = PcieLinkHealthEvaluator.Evaluate(1, 16, 4, 16, 5, NvmlThrottleReasonDecoder.GpuIdleMask);
        Assert.Equal(PcieLinkHealthStatus.IdlePowerSaving, idleGenDrop.Status);
        Assert.Equal("Lab_Pcie_IdlePowerSaving", idleGenDrop.ExplanationKey);

        PcieLinkEvaluation degradedWidth = PcieLinkHealthEvaluator.Evaluate(3, 8, 3, 16, 90, NvmlThrottleReasonDecoder.NoneMask);
        Assert.Equal(PcieLinkHealthStatus.DegradedLaneWidth, degradedWidth.Status);
        Assert.Equal("Lab_Pcie_DegradedWidth", degradedWidth.ExplanationKey);

        PcieLinkEvaluation degradedGenUnderLoad = PcieLinkHealthEvaluator.Evaluate(1, 16, 4, 16, 95, NvmlThrottleReasonDecoder.NoneMask);
        Assert.Equal(PcieLinkHealthStatus.DegradedGenerationUnderLoad, degradedGenUnderLoad.Status);
    }

    [Fact]
    public void NvmlTelemetryService_ConvertsMetricsAndDegradesGracefullyWhenUnavailable()
    {
        var unavailableClient = new FakeNvmlClient(
            new NvmlAvailability(false, string.Empty, "nvml.dll missing"),
            sample: null);
        using var unavailableService = new NvmlTelemetryService(unavailableClient);
        NvmlTelemetrySnapshot missingSnap = unavailableService.Sample();

        Assert.False(missingSnap.IsNvmlAvailable);
        Assert.False(missingSnap.SampleSucceeded);
        Assert.Equal(PcieLinkHealthStatus.Unknown, missingSnap.PcieLink.Status);

        var okClient = new FakeNvmlClient(
            new NvmlAvailability(true, @"C:\Windows\System32\nvml.dll", string.Empty),
            new NvmlRawGpuSample(
                Succeeded: true,
                ErrorMessage: string.Empty,
                TemperatureC: 64,
                GpuUtilizationPercent: 92,
                MemoryUtilizationPercent: 48,
                GraphicsClockMHz: 2520,
                MemoryClockMHz: 10501,
                PowerUsageMilliwatts: 185500,
                PowerLimitMilliwatts: 200000,
                FanSpeedPercent: 52,
                CurrentPcieGen: 4,
                CurrentPcieWidth: 8,
                MaxPcieGen: 4,
                MaxPcieWidth: 16,
                ThrottleReasonsBitmask: NvmlThrottleReasonDecoder.SwPowerCapMask));

        using var okService = new NvmlTelemetryService(okClient);
        NvmlTelemetrySnapshot snap = okService.Sample();

        Assert.True(snap.IsNvmlAvailable);
        Assert.True(snap.SampleSucceeded);
        Assert.Equal(64u, snap.TemperatureC);
        Assert.Equal(185.5, snap.PowerUsageWatts);
        Assert.Equal(200.0, snap.PowerLimitWatts);
        Assert.Equal("Gen4 x8", snap.PcieLink.CurrentLinkDisplay);
        Assert.Equal("Max Gen4 x16", snap.PcieLink.MaxLinkDisplay);
        Assert.Equal(PcieLinkHealthStatus.DegradedLaneWidth, snap.PcieLink.Status);
        Assert.Single(snap.ThrottlePills);
        Assert.Equal("PowerCap", snap.ThrottlePills[0].Code);
    }

    [Fact]
    public void AppSettingsService_DefaultsExperimentalLabOffAndPersistsToggle()
    {
        var env = new SandboxEnvironmentPathProvider(_tempRoot);
        var settingsService = new AppSettingsService(new WindowsFileSystemOperator(), env, new DiagnosticLogger());

        AppSettings initial = settingsService.Load();
        Assert.False(initial.EnableExperimentalLab);

        Assert.True(settingsService.Save(new AppSettings { SchemaVersion = 1, EnableExperimentalLab = true }));
        AppSettings reloaded = settingsService.Load();
        Assert.True(reloaded.EnableExperimentalLab);
    }

    [Fact]
    public void TelemetryHistoryBuffer_EnforcesRolling60SampleCapacityAndStats()
    {
        var buffer = new TelemetryHistoryBuffer(60);

        for (int i = 1; i <= 75; i++)
        {
            buffer.Add(i);
        }

        Assert.Equal(60, buffer.Count);
        Assert.Equal(16.0, buffer.Min);
        Assert.Equal(75.0, buffer.Max);
        Assert.Equal(75.0, buffer.Latest);
        Assert.Equal(16.0, buffer.Samples[0]);
        Assert.Equal(75.0, buffer.Samples[^1]);

        buffer.Add(double.NaN);
        buffer.Add(double.PositiveInfinity);
        Assert.Equal(60, buffer.Count);
        Assert.Equal(75.0, buffer.Latest);
    }

    [Fact]
    public void TelemetryHistoryBuffer_NormalizesSparklinePointsWithinBoundsAndHandlesFlatOrSingleSample()
    {
        var empty = new TelemetryHistoryBuffer(60);
        SparklineGeometry emptyGeo = empty.BuildSparkline(300, 100);
        Assert.Empty(emptyGeo.LinePoints);
        Assert.Empty(emptyGeo.AreaPoints);

        var single = new TelemetryHistoryBuffer(60);
        single.Add(45.0);
        SparklineGeometry singleGeo = single.BuildSparkline(300, 100, paddingTop: 6, paddingBottom: 6);
        Assert.Equal(2, singleGeo.LinePoints.Count);
        Assert.Equal(4, singleGeo.AreaPoints.Count);
        Assert.All(singleGeo.LinePoints, p =>
        {
            Assert.False(double.IsNaN(p.X) || double.IsNaN(p.Y));
            Assert.InRange(p.X, 0.0, 300.0);
            Assert.InRange(p.Y, 6.0, 94.0);
        });

        var flat = new TelemetryHistoryBuffer(60);
        for (int i = 0; i < 10; i++)
        {
            flat.Add(52.0);
        }

        SparklineGeometry flatGeo = flat.BuildSparkline(300, 100, paddingTop: 6, paddingBottom: 6, minSpan: 6.0);
        Assert.Equal(10, flatGeo.LinePoints.Count);
        Assert.All(flatGeo.LinePoints, p => Assert.False(double.IsNaN(p.Y) || double.IsInfinity(p.Y)));

        var varying = new TelemetryHistoryBuffer(60);
        varying.Add(40.0);
        varying.Add(60.0);
        varying.Add(80.0);
        SparklineGeometry varGeo = varying.BuildSparkline(300, 100, paddingTop: 6, paddingBottom: 6);
        Assert.Equal(3, varGeo.LinePoints.Count);
        Assert.Equal(5, varGeo.AreaPoints.Count);
        Assert.True(varGeo.LinePoints[0].X < varGeo.LinePoints[1].X && varGeo.LinePoints[1].X < varGeo.LinePoints[2].X);
        Assert.True(varGeo.LinePoints[2].Y < varGeo.LinePoints[0].Y);
        Assert.Equal(100.0, varGeo.AreaPoints[0].Y);
        Assert.Equal(100.0, varGeo.AreaPoints[^1].Y);
    }

    [Fact]
    public void NativeNvmlClient_ReadOnlySmokeProbeAndSampleAreSafe()
    {
        using var client = new NativeNvmlClient();
        NvmlAvailability availability = client.ProbeAvailability();
        Assert.NotNull(availability);

        if (availability.IsAvailable)
        {
            NvmlRawGpuSample sample = client.ReadPrimaryGpuSample(0);
            Assert.True(sample.Succeeded, $"NVML read-only sample failed: {sample.ErrorMessage}");

            NvmlRawTuningCapabilities caps = client.ReadTuningCapabilities(0);
            Assert.True(caps.Succeeded, $"NVML read-only tuning probe failed: {caps.ErrorMessage}");
        }
    }
}

internal sealed class FakeNvmlClient(NvmlAvailability availability, NvmlRawGpuSample? sample) : INvmlClient
{
    public NvmlAvailability ProbeAvailability() => availability;

    public NvmlRawGpuSample ReadPrimaryGpuSample(uint deviceIndex = 0) =>
        sample ?? new NvmlRawGpuSample(false, "Unavailable", null, null, null, null, null, null, null, null, null, null, null, null, null);

    public NvmlRawTuningCapabilities ReadTuningCapabilities(uint deviceIndex = 0) =>
        new(false, "Not configured in read-only test double.", null, null, null, null, null, null, null, null, null, null, false, false, false);

    public NvmlWriteResult SetPowerManagementLimit(uint limitMilliwatts, uint deviceIndex = 0) =>
        new(false, 3, true, false, "Read-only test double.");

    public NvmlWriteResult SetFanSpeedPercent(uint fanIndex, uint speedPercent, uint deviceIndex = 0) =>
        new(false, 3, true, false, "Read-only test double.");

    public NvmlWriteResult SetDefaultFanSpeed(uint fanIndex, uint deviceIndex = 0) =>
        new(false, 3, true, false, "Read-only test double.");

    public void Dispose()
    {
    }
}
