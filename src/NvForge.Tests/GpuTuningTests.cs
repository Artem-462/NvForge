using NvForge.Core.Abstractions;
using NvForge.Core.Experimental.Tuning;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using Xunit;

namespace NvForge.Tests;

public sealed class GpuTuningTests
{
    [Fact]
    public async Task ApplyPowerLimitAsync_DryRunPerformsZeroNvmlWritesAndLogsDryRun()
    {
        var nvml = new MockTuningNvmlClient(fanCount: 2, minPowerMw: 60_000, maxPowerMw: 140_000, defaultPowerMw: 120_000);
        var logger = new DiagnosticLogger();
        using var service = new GpuTuningService(nvml, new FakePrivilegeChecker(true), logger);

        TuningActionResult result = await service.ApplyPowerLimitAsync(200.0, isDryRun: true);

        Assert.True(result.Succeeded);
        Assert.True(result.WasDryRun);
        Assert.Empty(nvml.SetPowerCalls);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[DRY-RUN]", StringComparison.Ordinal));
        Assert.Equal(["140"], result.MessageArgs.Select(a => a?.ToString() ?? string.Empty).ToArray());
    }

    [Fact]
    public async Task ApplyPowerLimitAsync_LiveBlocksUnprivilegedUser()
    {
        var nvml = new MockTuningNvmlClient(fanCount: 2, minPowerMw: 60_000, maxPowerMw: 140_000, defaultPowerMw: 120_000);
        var logger = new DiagnosticLogger();
        using var service = new GpuTuningService(nvml, new FakePrivilegeChecker(false), logger);

        TuningActionResult result = await service.ApplyPowerLimitAsync(100.0, isDryRun: false);

        Assert.False(result.Succeeded);
        Assert.True(result.RequiresAdmin);
        Assert.Empty(nvml.SetPowerCalls);
    }

    [Fact]
    public async Task ApplyPowerLimitAsync_LiveClampsToVbiosAndRestoreDefaultsRevertsToInitialLimit()
    {
        var nvml = new MockTuningNvmlClient(fanCount: 2, minPowerMw: 60_000, maxPowerMw: 140_000, defaultPowerMw: 120_000, currentPowerMw: 115_000);
        var logger = new DiagnosticLogger();
        using var service = new GpuTuningService(nvml, new FakePrivilegeChecker(true), logger);

        TuningActionResult lowApply = await service.ApplyPowerLimitAsync(20.0, isDryRun: false);
        Assert.True(lowApply.Succeeded);
        Assert.Equal(60_000u, nvml.SetPowerCalls.Last());

        TuningActionResult highApply = await service.ApplyPowerLimitAsync(999.0, isDryRun: false);
        Assert.True(highApply.Succeeded);
        Assert.Equal(140_000u, nvml.SetPowerCalls.Last());

        TuningActionResult restore = await service.RestoreDefaultsAsync(isDryRun: false);
        Assert.True(restore.Succeeded);
        Assert.Equal(115_000u, nvml.SetPowerCalls.Last());
    }

    [Fact]
    public async Task StartFanCurveAsync_DryRunSimulatesWithoutWritesAndWithoutLoop()
    {
        var nvml = new MockTuningNvmlClient(fanCount: 2, tempC: 70);
        var logger = new DiagnosticLogger();
        using var service = new GpuTuningService(nvml, new FakePrivilegeChecker(false), logger);

        TuningActionResult result = await service.StartFanCurveAsync([new(40, 0), new(90, 0)], hysteresisC: 3, isDryRun: true);

        Assert.True(result.Succeeded);
        Assert.True(result.WasDryRun);
        Assert.False(service.CurrentLoopState.IsRunning);
        Assert.Empty(nvml.SetFanCalls);
        Assert.Empty(nvml.SetDefaultFanCalls);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[DRY-RUN]", StringComparison.Ordinal));
        // Hard safety floor at 70 C enforces >= 40%.
        Assert.Equal(40, service.CurrentLoopState.LastTargetFanPercent);
    }

    [Fact]
    public async Task StartFanCurveAsync_LiveBlocksUnprivilegedUser()
    {
        var nvml = new MockTuningNvmlClient(fanCount: 2, tempC: 55);
        var logger = new DiagnosticLogger();
        using var service = new GpuTuningService(nvml, new FakePrivilegeChecker(false), logger);

        TuningActionResult result = await service.StartFanCurveAsync(FanCurveSafetyPolicy.GetDefaultCurvePoints(), hysteresisC: 3, isDryRun: false);

        Assert.False(result.Succeeded);
        Assert.True(result.RequiresAdmin);
        Assert.Empty(nvml.SetFanCalls);
        Assert.False(service.CurrentLoopState.IsRunning);
    }

    [Fact]
    public async Task StartFanCurveAsync_GracefullyHandlesNotSupportedDriverError()
    {
        var nvml = new MockTuningNvmlClient(fanCount: 2, tempC: 55)
        {
            SetFanResultFactory = (_, _) => new NvmlWriteResult(false, 3, IsNotSupported: true, IsNoPermission: false, "NotSupported")
        };
        var logger = new DiagnosticLogger();
        using var service = new GpuTuningService(nvml, new FakePrivilegeChecker(true), logger);

        TuningActionResult result = await service.StartFanCurveAsync(FanCurveSafetyPolicy.GetDefaultCurvePoints(), hysteresisC: 3, isDryRun: false);

        Assert.False(result.Succeeded);
        Assert.True(result.IsNotSupported);
        Assert.False(service.CurrentLoopState.IsRunning);
    }

    [Fact]
    public async Task Watchdog_RestoresHardwareAutoOnAllFansAfterThreeConsecutiveReadFailures()
    {
        var nvml = new MockTuningNvmlClient(fanCount: 3, tempC: 55);
        var logger = new DiagnosticLogger();
        var watchdogTriggered = new TaskCompletionSource<FanCurveLoopState>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var service = new GpuTuningService(
            nvml,
            new FakePrivilegeChecker(true),
            logger,
            pollInterval: TimeSpan.FromMilliseconds(15));

        service.LoopStateChanged += (_, state) =>
        {
            if (state.WatchdogTriggered)
            {
                watchdogTriggered.TrySetResult(state);
            }
        };

        TuningActionResult start = await service.StartFanCurveAsync(FanCurveSafetyPolicy.GetDefaultCurvePoints(), hysteresisC: 3, isDryRun: false);
        Assert.True(start.Succeeded);
        Assert.True(service.CurrentLoopState.IsRunning);

        nvml.FailSamples = true;

        FanCurveLoopState finalState = await watchdogTriggered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(finalState.IsRunning);
        Assert.True(finalState.WatchdogTriggered);
        Assert.Equal([0u, 1u, 2u], nvml.SetDefaultFanCalls.Distinct().OrderBy(x => x).ToArray());
        Assert.Contains(logger.Entries, e => e.Category == "Tuning.Watchdog" && e.Level == DiagnosticLogLevel.Warning);
    }

    [Fact]
    public async Task EmergencyThermalOverride_Forces100PercentAndLogsWarning()
    {
        var nvml = new MockTuningNvmlClient(fanCount: 2, tempC: 85);
        var logger = new DiagnosticLogger();
        using var service = new GpuTuningService(nvml, new FakePrivilegeChecker(true), logger);

        TuningActionResult start = await service.StartFanCurveAsync([new(30, 10), new(90, 20)], hysteresisC: 3, isDryRun: false);
        Assert.True(start.Succeeded);
        Assert.True(service.CurrentLoopState.EmergencyOverrideActive);
        Assert.Equal(100, service.CurrentLoopState.LastTargetFanPercent);
        Assert.All(nvml.SetFanCalls, c => Assert.Equal(100u, c.SpeedPercent));
        Assert.Contains(logger.Entries, e => e.Category == "Tuning.Watchdog" && e.Level == DiagnosticLogLevel.Warning);

        await service.StopFanCurveAsync();
        Assert.Equal([0u, 1u], nvml.SetDefaultFanCalls.Distinct().OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task Dispose_AlwaysRestoresHardwareAutoWhenManualFanWasEngaged()
    {
        var nvml = new MockTuningNvmlClient(fanCount: 2, tempC: 58);
        var logger = new DiagnosticLogger();
        var service = new GpuTuningService(nvml, new FakePrivilegeChecker(true), logger, pollInterval: TimeSpan.FromSeconds(30));

        TuningActionResult start = await service.StartFanCurveAsync(FanCurveSafetyPolicy.GetDefaultCurvePoints(), hysteresisC: 3, isDryRun: false);
        Assert.True(start.Succeeded);
        Assert.True(service.IsManualFanControlEngaged);

        service.Dispose();

        Assert.Equal([0u, 1u], nvml.SetDefaultFanCalls.Distinct().OrderBy(x => x).ToArray());
    }

    private sealed class FakePrivilegeChecker(bool isAdmin) : IPrivilegeChecker
    {
        public bool IsAdministrator() => isAdmin;
    }

    private sealed class MockTuningNvmlClient(
        uint fanCount = 2,
        uint tempC = 55,
        uint minPowerMw = 60_000,
        uint maxPowerMw = 140_000,
        uint defaultPowerMw = 120_000,
        uint currentPowerMw = 120_000) : INvmlClient
    {
        private readonly object _sync = new();

        public bool FailSamples { get; set; }
        public Func<uint, uint, NvmlWriteResult>? SetFanResultFactory { get; set; }

        public List<uint> SetPowerCalls { get; } = [];
        public List<(uint FanIndex, uint SpeedPercent)> SetFanCalls { get; } = [];
        public List<uint> SetDefaultFanCalls { get; } = [];

        public NvmlAvailability ProbeAvailability() =>
            new(true, @"mock:\nvml.dll", string.Empty);

        public NvmlRawGpuSample ReadPrimaryGpuSample(uint deviceIndex = 0)
        {
            if (FailSamples)
            {
                return new NvmlRawGpuSample(false, "Simulated read failure", null, null, null, null, null, null, null, null, null, null, null, null, null);
            }

            return new NvmlRawGpuSample(
                Succeeded: true,
                ErrorMessage: string.Empty,
                TemperatureC: tempC,
                GpuUtilizationPercent: 45,
                MemoryUtilizationPercent: 20,
                GraphicsClockMHz: 1850,
                MemoryClockMHz: 9500,
                PowerUsageMilliwatts: 85_000,
                PowerLimitMilliwatts: currentPowerMw,
                FanSpeedPercent: 40,
                CurrentPcieGen: 4,
                CurrentPcieWidth: 16,
                MaxPcieGen: 4,
                MaxPcieWidth: 16,
                ThrottleReasonsBitmask: 0);
        }

        public NvmlRawTuningCapabilities ReadTuningCapabilities(uint deviceIndex = 0) =>
            new(
                Succeeded: true,
                ErrorMessage: string.Empty,
                CurrentPowerLimitMilliwatts: currentPowerMw,
                DefaultPowerLimitMilliwatts: defaultPowerMw,
                MinPowerLimitMilliwatts: minPowerMw,
                MaxPowerLimitMilliwatts: maxPowerMw,
                FanCount: fanCount,
                CurrentTemperatureC: tempC,
                CurrentFanSpeedPercent: 40,
                FanControlPolicy: NvmlFanControlPolicy.Auto,
                SlowdownTemperatureThresholdC: 99,
                ShutdownTemperatureThresholdC: 102,
                HasSetPowerLimitExport: true,
                HasSetFanSpeedExport: true,
                HasSetDefaultFanSpeedExport: true);

        public NvmlWriteResult SetPowerManagementLimit(uint limitMilliwatts, uint deviceIndex = 0)
        {
            lock (_sync)
            {
                SetPowerCalls.Add(limitMilliwatts);
            }

            return new NvmlWriteResult(true, 0, false, false, string.Empty);
        }

        public NvmlWriteResult SetFanSpeedPercent(uint fanIndex, uint speedPercent, uint deviceIndex = 0)
        {
            if (SetFanResultFactory is not null)
            {
                return SetFanResultFactory(fanIndex, speedPercent);
            }

            lock (_sync)
            {
                SetFanCalls.Add((fanIndex, speedPercent));
            }

            return new NvmlWriteResult(true, 0, false, false, string.Empty);
        }

        public NvmlWriteResult SetDefaultFanSpeed(uint fanIndex, uint deviceIndex = 0)
        {
            lock (_sync)
            {
                SetDefaultFanCalls.Add(fanIndex);
            }

            return new NvmlWriteResult(true, 0, false, false, string.Empty);
        }

        public void Dispose()
        {
        }
    }
}
