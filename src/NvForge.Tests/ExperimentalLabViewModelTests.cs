using NvForge.Core.Abstractions;
using NvForge.Core.Experimental;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Experimental.Tuning;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Services;
using NvForge.Tests.TestDoubles;
using NvForge.UI.ViewModels;
using Xunit;

namespace NvForge.Tests;

public sealed class ExperimentalLabViewModelTests : IDisposable
{
    private readonly string _tempRoot;

    public ExperimentalLabViewModelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_ExpLabVmTests_{Guid.NewGuid():N}");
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
    public async Task SampleNowAsync_UpdatesTelemetryMetricsSparklinesAndLocalizedWindowFormat()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");

        var sample = new NvmlRawGpuSample(
            Succeeded: true,
            ErrorMessage: string.Empty,
            TemperatureC: 62,
            GpuUtilizationPercent: 74,
            MemoryUtilizationPercent: 48,
            GraphicsClockMHz: 1860,
            MemoryClockMHz: 4004,
            PowerUsageMilliwatts: 98500,
            PowerLimitMilliwatts: 120000,
            FanSpeedPercent: 45,
            CurrentPcieGen: 3,
            CurrentPcieWidth: 16,
            MaxPcieGen: 3,
            MaxPcieWidth: 16,
            ThrottleReasonsBitmask: 0);

        using var nvml = new FakeNvmlClient(new NvmlAvailability(true, "OK", string.Empty), sample);
        using ExperimentalLabViewModel vm = CreateViewModel(nvml, loc);

        Assert.Equal("0 / 60s", vm.HistoryWindowDisplay);

        await vm.SampleNowCommand.ExecuteAsync(null);

        Assert.True(vm.IsNvmlAvailable);
        Assert.Equal("62 °C", vm.GpuTempDisplay);
        Assert.Equal("74%", vm.GpuUtilDisplay);
        Assert.Equal("1860 MHz", vm.CoreClockDisplay);
        Assert.True(vm.HasTempHistory);
        Assert.True(vm.HasPowerHistory);
        Assert.Equal("1 / 60s", vm.HistoryWindowDisplay);
        Assert.True(vm.IsPcieHealthy);

        loc.SetLanguage("ru");
        vm.RefreshLocalizedTexts();
        Assert.Equal("1 / 60 с", vm.HistoryWindowDisplay);

        loc.SetLanguage("uk");
        vm.RefreshLocalizedTexts();
        Assert.Equal("1 / 60 с", vm.HistoryWindowDisplay);
    }

    [Fact]
    public void TabSelectionAndPauseToggle_UpdatesStateAndPropagatesDryRun()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");
        using var nvml = new FakeNvmlClient(new NvmlAvailability(false, "Missing", "nvml.dll missing"), null);
        using ExperimentalLabViewModel vm = CreateViewModel(nvml, loc);

        vm.SelectTabCommand.Execute(ExperimentalLabTab.PowerAndFan);
        Assert.True(vm.IsPowerAndFanTab);
        Assert.False(vm.IsGpuHealthTab);

        vm.TogglePauseCommand.Execute(null);
        Assert.True(vm.IsPaused);
        Assert.Equal(loc.GetString("Lab_ResumeButton"), vm.PauseResumeButtonText);

        vm.IsDryRunMode = false;
        Assert.False(vm.BenchmarkVerifier.IsDryRunMode);
        Assert.False(vm.PowerFanControl.IsDryRunMode);
    }

    private ExperimentalLabViewModel CreateViewModel(INvmlClient nvmlClient, ILocalizationService loc)
    {
        var env = new SandboxEnvironmentPathProvider(_tempRoot);
        var fs = new WindowsFileSystemOperator();
        var logger = new DiagnosticLogger();
        var priv = new FakePrivilegeChecker(isAdmin: false);
        var telemetry = new NvmlTelemetryService(nvmlClient, ownsClient: false);
        var tuning = new GpuTuningService(nvmlClient, priv, logger, pollInterval: TimeSpan.FromSeconds(30));
        var powerFan = new PowerFanTuningViewModel(tuning, telemetry, priv, loc, logger);
        var bench = new BenchmarkVerifierViewModel(
            new PresentMonCsvParser(logger),
            new PresentMonCaptureService(new FakeCommandRunner(), fs, priv, env, logger),
            new AppSettingsService(fs, env, logger),
            new StubShellLauncher(),
            priv,
            loc,
            logger);

        return new ExperimentalLabViewModel(telemetry, bench, powerFan, loc, logger);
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

    private sealed class StubShellLauncher : IShellLauncher
    {
        public bool LaunchProcess(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false) => true;
        public bool OpenFolder(string folderPath) => true;
        public bool OpenUrl(string url) => true;
    }
}
