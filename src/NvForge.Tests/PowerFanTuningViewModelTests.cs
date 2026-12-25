using NvForge.Core.Abstractions;
using NvForge.Core.Experimental;
using NvForge.Core.Experimental.Tuning;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Tests.TestDoubles;
using NvForge.UI.ViewModels;
using Xunit;

namespace NvForge.Tests;

public sealed class PowerFanTuningViewModelTests
{
    [Fact]
    public async Task RefreshCapabilitiesAndDryRunActions_PopulatesBoundsWithoutHardwareWrites()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");
        using var nvml = new StubTuningNvmlClient(fanCount: 2, tempC: 54);
        var logger = new DiagnosticLogger();
        using var tuningService = new GpuTuningService(nvml, new FakePrivilegeChecker(isAdmin: true), logger, pollInterval: TimeSpan.FromSeconds(30));
        using var telemetryService = new NvmlTelemetryService(nvml, ownsClient: false);
        using var vm = new PowerFanTuningViewModel(tuningService, telemetryService, new FakePrivilegeChecker(isAdmin: true), loc, logger);

        await vm.RefreshCapabilitiesCommand.ExecuteAsync(null);

        Assert.True(vm.IsNvmlAvailable);
        Assert.True(vm.IsPowerControlSupported);
        Assert.True(vm.IsFanControlSupported);
        Assert.Equal("54 °C", vm.GpuTempDisplay);
        Assert.Equal("2", vm.FanCountDisplay);

        vm.IsDryRunMode = true;
        vm.SetPowerPercentPresetCommand.Execute("80");
        await vm.ApplyPowerLimitCommand.ExecuteAsync(null);
        Assert.True(vm.HasStatusMessage);
        Assert.False(vm.IsStatusError);
        Assert.Equal(0, nvml.PowerWriteCount);

        await vm.ToggleFanCurveCommand.ExecuteAsync(null);
        Assert.False(vm.IsLiveFanCurveActive);
        Assert.Contains("°C", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(0, nvml.FanWriteCount);
    }

    [Fact]
    public void DragCurvePointAndPresets_RespectOrderingAndSafetyFloorsAndLocalizeDegreeSymbol()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("ru");
        using var nvml = new StubTuningNvmlClient(fanCount: 2, tempC: 60);
        var logger = new DiagnosticLogger();
        using var tuningService = new GpuTuningService(nvml, new FakePrivilegeChecker(isAdmin: true), logger, pollInterval: TimeSpan.FromSeconds(30));
        using var telemetryService = new NvmlTelemetryService(nvml, ownsClient: false);
        using var vm = new PowerFanTuningViewModel(tuningService, telemetryService, new FakePrivilegeChecker(isAdmin: true), loc, logger);

        vm.UpdateGraphCanvasSize(500, 200);
        Assert.Contains("°C", vm.SafetyNoteDisplay, StringComparison.Ordinal);

        vm.LoadPresetCommand.Execute(GpuTuningPresetId.QuietAndCool);
        Assert.True(vm.HasStatusMessage);
        Assert.True(vm.CurvePoints.Count >= 4);

        FanCurvePointViewModel second = vm.CurvePoints[1];
        int leftNeighborTemp = vm.CurvePoints[0].TemperatureC;
        int rightNeighborTemp = vm.CurvePoints[2].TemperatureC;

        // Dragging past left neighbor clamps to leftNeighbor + 1.
        vm.DragCurvePoint(second, canvasX: 0, canvasY: 100);
        Assert.True(second.TemperatureC >= leftNeighborTemp + 1);
        Assert.True(second.TemperatureC <= rightNeighborTemp - 1);

        vm.SelectHysteresisCommand.Execute(5);
        Assert.Equal(5, vm.SelectedHysteresisC);
        Assert.True(vm.IsHysteresis5);

        loc.SetLanguage("uk");
        vm.RefreshLocalizedTexts();
        Assert.Contains("°C", vm.SafetyNoteDisplay, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupAutoApplyCard_DryRunEnableDisableWarningAndRelocalization()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_PowerVmStartup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var env = new SandboxEnvironmentPathProvider(tempRoot);
            Directory.CreateDirectory(env.LocalAppData);
            string fakeExe = Path.Combine(tempRoot, "NvForge.exe");
            File.WriteAllText(fakeExe, "stub");

            LocalizationService loc = CreateRepoLocalizationService();
            loc.SetLanguage("en");
            var logger = new DiagnosticLogger();
            using var nvml = new StubTuningNvmlClient(fanCount: 2, tempC: 50);
            var priv = new FakePrivilegeChecker(isAdmin: true);
            using var tuningService = new GpuTuningService(nvml, priv, logger, pollInterval: TimeSpan.FromSeconds(30), env: env);
            using var telemetryService = new NvmlTelemetryService(nvml, ownsClient: false);
            var store = new StartupTuningStore(new NvForge.Core.Infrastructure.WindowsFileSystemOperator(), env, logger);
            var taskMgr = new StubStartupTaskManager();

            store.Save(new StartupTuningProfile
            {
                IsEnabled = false,
                ApplyPowerLimit = true,
                TargetPowerLimitWatts = 100,
                AutoResetReason = StartupAutoResetReasons.BsodDetected
            });

            using var vm = new PowerFanTuningViewModel(
                tuningService, telemetryService, priv, loc, logger,
                startupStore: store, startupTaskManager: taskMgr, executablePathProvider: () => fakeExe);

            Assert.True(vm.HasStartupAutoResetWarning);
            Assert.Contains("1001", vm.StartupAutoResetBannerText, StringComparison.Ordinal);

            loc.SetLanguage("ru");
            vm.RefreshLocalizedTexts();
            Assert.Contains("BSOD", vm.StartupAutoResetBannerText, StringComparison.Ordinal);

            loc.SetLanguage("uk");
            vm.RefreshLocalizedTexts();
            Assert.Contains("BSOD", vm.StartupAutoResetBannerText, StringComparison.Ordinal);

            await vm.DismissStartupWarningCommand.ExecuteAsync(null);
            Assert.False(vm.HasStartupAutoResetWarning);

            vm.IsDryRunMode = true;
            await vm.EnableStartupAutoApplyCommand.ExecuteAsync(null);
            Assert.Equal(1, taskMgr.DryRunRegisterCount);
            Assert.Equal(0, taskMgr.LiveRegisterCount);

            vm.IsDryRunMode = false;
            await vm.EnableStartupAutoApplyCommand.ExecuteAsync(null);
            Assert.Equal(1, taskMgr.LiveRegisterCount);
            Assert.True(vm.IsStartupEnabled);
            Assert.True(store.Load().IsEnabled);

            await vm.DisableStartupAutoApplyCommand.ExecuteAsync(null);
            Assert.Equal(1, taskMgr.LiveUnregisterCount);
            Assert.False(vm.IsStartupEnabled);
            Assert.False(store.Load().IsEnabled);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class StubStartupTaskManager : IStartupTaskManager
    {
        public int DryRunRegisterCount { get; private set; }
        public int LiveRegisterCount { get; private set; }
        public int LiveUnregisterCount { get; private set; }

        public Task<StartupTaskOperationResult> RegisterStartupTaskAsync(string executablePath, bool isDryRun, CancellationToken cancellationToken = default)
        {
            if (isDryRun) DryRunRegisterCount++; else LiveRegisterCount++;
            return Task.FromResult(new StartupTaskOperationResult(true, isDryRun, false, string.Empty));
        }

        public Task<StartupTaskOperationResult> UnregisterStartupTaskAsync(bool isDryRun, CancellationToken cancellationToken = default)
        {
            if (!isDryRun) LiveUnregisterCount++;
            return Task.FromResult(new StartupTaskOperationResult(true, isDryRun, false, string.Empty));
        }

        public Task<bool> IsTaskRegisteredAsync(CancellationToken cancellationToken = default) => Task.FromResult(LiveRegisterCount > LiveUnregisterCount);
    }

    private static LocalizationService CreateRepoLocalizationService()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NvForge.sln")))
            {
                return new LocalizationService(Path.Combine(dir.FullName, "src", "NvForge.UI", "Locales"));
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate NvForge.sln.");
    }

    private sealed class StubTuningNvmlClient(uint fanCount, uint tempC) : INvmlClient
    {
        public int PowerWriteCount { get; private set; }
        public int FanWriteCount { get; private set; }

        public NvmlAvailability ProbeAvailability() => new(true, "nvml.dll", string.Empty);

        public NvmlRawGpuSample ReadPrimaryGpuSample(uint deviceIndex = 0) =>
            new(true, string.Empty, tempC, 30, 20, 1500, 4000, 55_000, 120_000, 40, 3, 16, 3, 16, 0);

        public NvmlRawTuningCapabilities ReadTuningCapabilities(uint deviceIndex = 0) =>
            new(
                Succeeded: true,
                ErrorMessage: string.Empty,
                CurrentPowerLimitMilliwatts: 120_000,
                DefaultPowerLimitMilliwatts: 120_000,
                MinPowerLimitMilliwatts: 60_000,
                MaxPowerLimitMilliwatts: 140_000,
                FanCount: fanCount,
                CurrentTemperatureC: tempC,
                CurrentFanSpeedPercent: 40,
                FanControlPolicy: NvmlFanControlPolicy.Auto,
                SlowdownTemperatureThresholdC: 83,
                ShutdownTemperatureThresholdC: 94,
                HasSetPowerLimitExport: true,
                HasSetFanSpeedExport: true,
                HasSetDefaultFanSpeedExport: true);

        public NvmlWriteResult SetPowerManagementLimit(uint limitMilliwatts, uint deviceIndex = 0)
        {
            PowerWriteCount++;
            return new(true, 0, false, false, string.Empty);
        }

        public NvmlWriteResult SetFanSpeedPercent(uint fanIndex, uint speedPercent, uint deviceIndex = 0)
        {
            FanWriteCount++;
            return new(true, 0, false, false, string.Empty);
        }

        public NvmlWriteResult SetDefaultFanSpeed(uint fanIndex, uint deviceIndex = 0) =>
            new(true, 0, false, false, string.Empty);

        public void Dispose() { }
    }
}
