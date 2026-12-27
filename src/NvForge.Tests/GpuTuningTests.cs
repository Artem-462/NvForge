using NvForge.Core.Abstractions;
using NvForge.Core.Experimental.Tuning;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Tests.TestDoubles;
using NvForge.UI.ViewModels;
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
    public async Task EnsureSafeShutdown_FastLoop_NeverWritesManualSpeedAfterDefaultRestore()
    {
        for (int iteration = 0; iteration < 15; iteration++)
        {
            var nvml = new MockTuningNvmlClient(fanCount: 2, tempC: 58)
            {
                SampleDelay = TimeSpan.FromMilliseconds(5)
            };
            using var service = new GpuTuningService(
                nvml,
                new FakePrivilegeChecker(true),
                new DiagnosticLogger(),
                pollInterval: TimeSpan.FromMilliseconds(10));

            TuningActionResult start = await service.StartFanCurveAsync(
                FanCurveSafetyPolicy.GetDefaultCurvePoints(),
                hysteresisC: 3,
                isDryRun: false);
            Assert.True(start.Succeeded);

            await Task.Delay(25);
            service.EnsureSafeShutdown();
            await Task.Delay(30);

            int firstDefaultIndex = nvml.OrderedFanEvents.FindIndex(e => e.StartsWith("default:", StringComparison.Ordinal));
            Assert.True(firstDefaultIndex >= 0, $"Iteration {iteration}: SetDefaultFanSpeed was never called.");
            Assert.DoesNotContain(
                nvml.OrderedFanEvents.Skip(firstDefaultIndex),
                e => e.StartsWith("set:", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task CrashRecoveryMarker_CreatedOnManualStartClearedOnShutdownAndRecoversOrphan()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_FanLockTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var env = new SandboxEnvironmentPathProvider(tempRoot);
            var nvml = new MockTuningNvmlClient(fanCount: 2, tempC: 55);
            var logger = new DiagnosticLogger();

            using (var service = new GpuTuningService(nvml, new FakePrivilegeChecker(true), logger, pollInterval: TimeSpan.FromSeconds(30), env: env))
            {
                Assert.NotNull(service.LockFilePath);
                TuningActionResult start = await service.StartFanCurveAsync(FanCurveSafetyPolicy.GetDefaultCurvePoints(), hysteresisC: 3, isDryRun: false);
                Assert.True(start.Succeeded);
                Assert.True(File.Exists(service.LockFilePath!));

                service.EnsureSafeShutdown();
                Assert.False(File.Exists(service.LockFilePath!));
            }

            // Simulate orphaned lock marker after process kill.
            string lockDir = Path.Combine(env.LocalAppData, "NvForge");
            Directory.CreateDirectory(lockDir);
            string lockPath = Path.Combine(lockDir, GpuTuningService.ManualFanLockFileName);
            await File.WriteAllTextAsync(lockPath, "{\"DeviceIndices\":[0,1]}");

            var recoveryNvml = new MockTuningNvmlClient(fanCount: 2, tempC: 50);
            var recoveryLogger = new DiagnosticLogger();
            using var recoveryService = new GpuTuningService(recoveryNvml, new FakePrivilegeChecker(true), recoveryLogger, env: env);
            Assert.True(recoveryService.RecoverFromUncleanShutdownIfNeeded());
            Assert.False(File.Exists(lockPath));
            Assert.Contains((0u, 0u), recoveryNvml.SetDefaultFanByDevice);
            Assert.Contains((0u, 1u), recoveryNvml.SetDefaultFanByDevice);
            Assert.Contains((1u, 0u), recoveryNvml.SetDefaultFanByDevice);
            Assert.Contains((1u, 1u), recoveryNvml.SetDefaultFanByDevice);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MultiGpu_TracksIndependentPowerBaselinesAndFanRestorePerDevice()
    {
        var nvml = new MockTuningNvmlClient(fanCount: 2, minPowerMw: 60_000, maxPowerMw: 200_000, defaultPowerMw: 120_000);
        nvml.SetCurrentPowerByDevice(0, 110_000);
        nvml.SetCurrentPowerByDevice(1, 150_000);

        using var service = new GpuTuningService(nvml, new FakePrivilegeChecker(true), new DiagnosticLogger(), pollInterval: TimeSpan.FromSeconds(30));

        Assert.True((await service.ApplyPowerLimitAsync(90.0, isDryRun: false, deviceIndex: 0)).Succeeded);
        Assert.True((await service.ApplyPowerLimitAsync(180.0, isDryRun: false, deviceIndex: 1)).Succeeded);

        // Switching fan curve from GPU 0 to GPU 1 must restore GPU 0 fans to Auto first.
        Assert.True((await service.StartFanCurveAsync(FanCurveSafetyPolicy.GetDefaultCurvePoints(), 3, isDryRun: false, deviceIndex: 0)).Succeeded);
        Assert.True((await service.StartFanCurveAsync(FanCurveSafetyPolicy.GetDefaultCurvePoints(), 3, isDryRun: false, deviceIndex: 1)).Succeeded);
        Assert.Contains((0u, 0u), nvml.SetDefaultFanByDevice);
        Assert.Contains((0u, 1u), nvml.SetDefaultFanByDevice);

        // Restore each device and verify independent power baseline values.
        Assert.True((await service.RestoreDefaultsAsync(isDryRun: false, deviceIndex: 0)).Succeeded);
        Assert.Equal(110_000u, nvml.SetPowerCallsByDevice.Last(c => c.DeviceIndex == 0).LimitMw);

        Assert.True((await service.RestoreDefaultsAsync(isDryRun: false, deviceIndex: 1)).Succeeded);
        Assert.Equal(150_000u, nvml.SetPowerCallsByDevice.Last(c => c.DeviceIndex == 1).LimitMw);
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

    [Fact]
    public async Task Dispose_FastLoopAndConcurrentShutdown_NeverWritesManualAfterDefaultRestore()
    {
        for (int iteration = 0; iteration < 10; iteration++)
        {
            var nvml = new MockTuningNvmlClient(fanCount: 3, tempC: 60)
            {
                SampleDelay = TimeSpan.FromMilliseconds(5)
            };
            var service = new GpuTuningService(
                nvml,
                new FakePrivilegeChecker(true),
                new DiagnosticLogger(),
                pollInterval: TimeSpan.FromMilliseconds(10));

            TuningActionResult start = await service.StartFanCurveAsync(
                FanCurveSafetyPolicy.GetDefaultCurvePoints(),
                hysteresisC: 3,
                isDryRun: false);
            Assert.True(start.Succeeded);

            await Task.Delay(25);
            Task t1 = Task.Run(() => service.EnsureSafeShutdown());
            Task t2 = Task.Run(() => service.Dispose());
            await Task.WhenAll(t1, t2);
            await Task.Delay(25);

            int firstDefaultIndex = nvml.OrderedFanEvents.FindIndex(e => e.StartsWith("default:", StringComparison.Ordinal));
            Assert.True(firstDefaultIndex >= 0, $"Iteration {iteration}: SetDefaultFanSpeed was never called.");
            Assert.DoesNotContain(
                nvml.OrderedFanEvents.Skip(firstDefaultIndex),
                e => e.StartsWith("set:", StringComparison.Ordinal));
            Assert.Equal([0u, 1u, 2u], nvml.SetDefaultFanCalls.Distinct().OrderBy(x => x).ToArray());
        }
    }

    [Fact]
    public void NvmlTelemetryService_Dispose_DoesNotDisposeSharedNvmlClientByDefault()
    {
        var nvml = new MockTuningNvmlClient();
        var telemetry = new NvForge.Core.Experimental.NvmlTelemetryService(nvml);
        telemetry.Dispose();

        Assert.Equal(0, nvml.DisposeCallCount);
    }

    [Fact]
    public void FanCurvePointViewModel_ChangingIsSafetyFloorRaised_NotifiesTooltipText()
    {
        var point = new FanCurvePointViewModel
        {
            TemperatureC = 75,
            FanSpeedPercent = 30,
            EffectiveFanSpeedPercent = 65,
            IsSafetyFloorRaised = false
        };

        var notified = new List<string?>();
        point.PropertyChanged += (_, args) => notified.Add(args.PropertyName);

        point.IsSafetyFloorRaised = true;

        Assert.Contains(nameof(FanCurvePointViewModel.IsSafetyFloorRaised), notified);
        Assert.Contains(nameof(FanCurvePointViewModel.TooltipText), notified);
        Assert.Contains("floor: 65%", point.TooltipText, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeNvmlClient_DoubleDisposeAndPostDisposeCallsReturnCleanly()
    {
        var nvml = new NativeNvmlClient();
        nvml.Dispose();
        nvml.Dispose();

        NvmlAvailability nvmlAvail = nvml.ProbeAvailability();
        Assert.False(nvmlAvail.IsAvailable);
        Assert.False(nvml.ReadPrimaryGpuSample().Succeeded);
        Assert.False(nvml.ReadTuningCapabilities().Succeeded);
        Assert.False(nvml.SetPowerManagementLimit(100_000).Succeeded);
        Assert.False(nvml.SetFanSpeedPercent(0, 50).Succeeded);
        Assert.False(nvml.SetDefaultFanSpeed(0).Succeeded);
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
        private readonly Dictionary<uint, uint> _currentPowerByDevice = new();

        public bool FailSamples { get; set; }
        public TimeSpan SampleDelay { get; set; }
        public Func<uint, uint, NvmlWriteResult>? SetFanResultFactory { get; set; }

        public List<uint> SetPowerCalls { get; } = [];
        public List<(uint DeviceIndex, uint LimitMw)> SetPowerCallsByDevice { get; } = [];
        public List<(uint FanIndex, uint SpeedPercent)> SetFanCalls { get; } = [];
        public List<uint> SetDefaultFanCalls { get; } = [];
        public List<(uint DeviceIndex, uint FanIndex)> SetDefaultFanByDevice { get; } = [];
        public List<string> OrderedFanEvents { get; } = [];
        public int DisposeCallCount { get; private set; }

        public void SetCurrentPowerByDevice(uint deviceIndex, uint powerMw)
        {
            lock (_sync)
            {
                _currentPowerByDevice[deviceIndex] = powerMw;
            }
        }

        public NvmlAvailability ProbeAvailability() =>
            new(true, @"mock:\nvml.dll", string.Empty);

        public NvmlRawGpuSample ReadPrimaryGpuSample(uint deviceIndex = 0)
        {
            if (SampleDelay > TimeSpan.Zero)
            {
                Thread.Sleep(SampleDelay);
            }

            if (FailSamples)
            {
                return new NvmlRawGpuSample(false, "Simulated read failure", null, null, null, null, null, null, null, null, null, null, null, null, null);
            }

            uint powerMw;
            lock (_sync)
            {
                powerMw = _currentPowerByDevice.TryGetValue(deviceIndex, out uint p) ? p : currentPowerMw;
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
                PowerLimitMilliwatts: powerMw,
                FanSpeedPercent: 40,
                CurrentPcieGen: 4,
                CurrentPcieWidth: 16,
                MaxPcieGen: 4,
                MaxPcieWidth: 16,
                ThrottleReasonsBitmask: 0);
        }

        public NvmlRawTuningCapabilities ReadTuningCapabilities(uint deviceIndex = 0)
        {
            uint powerMw;
            lock (_sync)
            {
                powerMw = _currentPowerByDevice.TryGetValue(deviceIndex, out uint p) ? p : currentPowerMw;
            }

            return new NvmlRawTuningCapabilities(
                Succeeded: true,
                ErrorMessage: string.Empty,
                CurrentPowerLimitMilliwatts: powerMw,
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
        }

        public NvmlWriteResult SetPowerManagementLimit(uint limitMilliwatts, uint deviceIndex = 0)
        {
            lock (_sync)
            {
                SetPowerCalls.Add(limitMilliwatts);
                SetPowerCallsByDevice.Add((deviceIndex, limitMilliwatts));
                _currentPowerByDevice[deviceIndex] = limitMilliwatts;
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
                OrderedFanEvents.Add($"set:{deviceIndex}:{fanIndex}:{speedPercent}");
            }

            return new NvmlWriteResult(true, 0, false, false, string.Empty);
        }

        public NvmlWriteResult SetDefaultFanSpeed(uint fanIndex, uint deviceIndex = 0)
        {
            lock (_sync)
            {
                SetDefaultFanCalls.Add(fanIndex);
                SetDefaultFanByDevice.Add((deviceIndex, fanIndex));
                OrderedFanEvents.Add($"default:{deviceIndex}:{fanIndex}");
            }

            return new NvmlWriteResult(true, 0, false, false, string.Empty);
        }

        public void Dispose()
        {
            DisposeCallCount++;
        }
    }
}
