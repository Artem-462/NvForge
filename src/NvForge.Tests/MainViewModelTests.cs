using System.Windows.Threading;
using NvForge.Core.Abstractions;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Experimental;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Experimental.Tuning;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using NvForge.Core.Tweaks;
using NvForge.Core.Tweaks.GameProfiles;
using NvForge.Tests.TestDoubles;
using NvForge.UI.ViewModels;
using Xunit;

namespace NvForge.Tests;

public sealed class MainViewModelTests : IDisposable
{
    private readonly string _tempRoot;

    public MainViewModelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_MainVmTests_{Guid.NewGuid():N}");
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
    public async Task RefreshDiagnostics_ClearsStaleDriverUpdateBadgeWhenNewDriverIsInstalled()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");

        SystemDiagnosticReport initialReport = CreateReport("NVIDIA GeForce GTX 1060 6GB", GpuArchitecture.Pascal, "10.0.19041.3636", "Unknown");
        SystemDiagnosticReport updatedReport = CreateReport("NVIDIA GeForce GTX 1060 6GB", GpuArchitecture.Pascal, "32.0.15.8278", "582.78");
        var diag = new QueuedDiagnosticService(initialReport, updatedReport);

        var lookup = new DriverLookupResult
        {
            Succeeded = true,
            LatestVersion = "582.78",
            InstalledVersion = "582.66",
            ComparisonStatus = DriverComparisonStatus.UpdateAvailable,
            ComparisonSummary = "Update available: 582.66 -> 582.78",
            DownloadUrl = "https://us.download.nvidia.com/Windows/582.78/582.78-desktop.exe",
            DownloadHost = "us.download.nvidia.com",
            SuggestedFileName = "582.78-desktop.exe"
        };

        using MainViewModel mainVm = CreateMainViewModel(diag, lookup, loc);

        // Initial scan sees Basic Display Adapter (10.0.19041.3636 -> clean localized label, never 136.36).
        await mainVm.RefreshDiagnosticsCommand.ExecuteAsync(null);
        Assert.Equal("Not installed (Basic Adapter)", mainVm.DriverVersionDisplay);

        // Simulate user checking updates earlier and getting an UpdateAvailable badge.
        await mainVm.CheckNvidiaUpdatesCommand.ExecuteAsync(null);
        Assert.True(mainVm.IsUpdateAvailable);
        Assert.Contains("582.78", mainVm.DashboardUpdateStatusText, StringComparison.Ordinal);

        // After installing 582.78 and refreshing Diagnostics, stale UpdateAvailable badge MUST immediately become UpToDate!
        await mainVm.RefreshDiagnosticsCommand.ExecuteAsync(null);
        Assert.Equal("582.78", mainVm.DriverVersionDisplay);
        Assert.False(mainVm.IsUpdateAvailable);
        Assert.True(mainVm.IsDriverUpToDate);
        Assert.Equal("Up to date (582.78)", mainVm.DashboardUpdateStatusText);
    }

    [Fact]
    public void IncrementalRecentLogEntries_MaintainsSixNewestEntriesInReverseOrder()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        var logger = new DiagnosticLogger();
        var diag = new QueuedDiagnosticService(CreateReport("NVIDIA GeForce RTX 4070", GpuArchitecture.AdaLovelace, "32.0.15.9010", "590.10"));

        using MainViewModel mainVm = CreateMainViewModel(diag, lookup: null, loc, logger);

        for (int i = 1; i <= 10; i++)
        {
            logger.LogInfo("Test", $"Message {i}");
        }

        Assert.Equal(10, mainVm.LogEntries.Count);
        Assert.Equal(6, mainVm.RecentLogEntries.Count);
        Assert.Equal("Message 10", mainVm.RecentLogEntries[0].Message);
        Assert.Equal("Message 5", mainVm.RecentLogEntries[^1].Message);

        mainVm.ClearLogsCommand.Execute(null);
        Assert.Empty(mainVm.LogEntries);
        Assert.Empty(mainVm.RecentLogEntries);
    }

    [Fact]
    public async Task ConcurrentBackgroundLogging_CoalescesWithoutBlocking()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        var logger = new DiagnosticLogger();
        var env = new SandboxEnvironmentPathProvider(_tempRoot);
        var fs = new WindowsFileSystemOperator();
        var priv = new FakePrivilegeChecker(isAdmin: false);
        var boot = new FakeBootModeProvider(WindowsBootMode.Normal);
        var runner = new FakeCommandRunner();
        var shell = new NoOpShellLauncher();
        var reg = new FakeRegistryOperator();
        var svc = new FakeServiceOperator();
        var tasks = new FakeScheduledTaskOperator([]);
        var drs = new FakeNvApiDrsClient();
        var nvml = new FakeNvmlClient(new NvmlAvailability(false, "Unavailable", "Offline"), null);
        var settings = new AppSettingsService(fs, env, logger);

        var readyTcs = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        MainViewModel? mainVm = null;
        Dispatcher? staDispatcher = null;
        Exception? threadError = null;

        var uiThread = new Thread(() =>
        {
            try
            {
                staDispatcher = Dispatcher.CurrentDispatcher;
                mainVm = new MainViewModel(
                    new QueuedDiagnosticService(new SystemDiagnosticReport()),
                    new DriverStudioViewModel(
                        new NvPurgeService(new FakePnpDriverEnumerator([]), svc, tasks, reg, fs, runner, boot, new FakeRestorePointProvider(), priv, env, logger),
                        new DriverStripperService(runner, fs, env, logger),
                        new CacheCleanerService(fs, priv, env, logger),
                        new StaticCatalogService(null),
                        new StaticDownloadService(),
                        shell,
                        boot,
                        priv,
                        loc,
                        logger,
                        settingsService: settings),
                    new SafeTweaksViewModel(
                        new SafeTweaksService(new FakePciDeviceEnumerator([]), reg, svc, tasks, drs, fs, env, priv, logger),
                        new GameProfilesViewModel(
                            new GameDiscoveryService(reg, fs, env, logger),
                            new GameProfileService(drs, new TweakSnapshotService(fs, env, logger), logger),
                            fs,
                            loc,
                            logger),
                        loc,
                        logger),
                    new ExperimentalLabViewModel(
                        new NvmlTelemetryService(nvml, ownsClient: false),
                        new BenchmarkVerifierViewModel(
                            new PresentMonCsvParser(logger),
                            new PresentMonCaptureService(runner, fs, priv, env, logger),
                            settings,
                            shell,
                            priv,
                            loc,
                            logger),
                        new PowerFanTuningViewModel(new GpuTuningService(nvml, priv, logger), new NvmlTelemetryService(nvml, ownsClient: false), priv, loc, logger, staDispatcher),
                        loc,
                        logger,
                        staDispatcher),
                    settings,
                    logger,
                    loc,
                    staDispatcher);

                readyTcs.SetResult(staDispatcher);
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                threadError = ex;
                readyTcs.TrySetException(ex);
            }
            finally
            {
                mainVm?.Dispose();
            }
        })
        {
            IsBackground = true
        };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();

        Dispatcher dispatcher = await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            // Block background producers while the UI thread is busy; synchronous Dispatcher.Invoke would deadlock.
            var releaseUiGate = new ManualResetEventSlim(false);
            var uiBlockedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = dispatcher.InvokeAsync(() =>
            {
                uiBlockedTcs.SetResult(true);
                releaseUiGate.Wait(TimeSpan.FromSeconds(5));
            }, DispatcherPriority.Send);

            await uiBlockedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task producers = Task.WhenAll(Enumerable.Range(0, 6).Select(t => Task.Run(() =>
            {
                for (int i = 0; i < 50; i++)
                {
                    logger.LogInfo($"BG{t}", $"Burst {i}");
                }
            })));

            Task finished = await Task.WhenAny(producers, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(producers, finished);
            await producers;

            releaseUiGate.Set();

            var drainedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = dispatcher.InvokeAsync(() => drainedTcs.SetResult(mainVm!.LogCount), DispatcherPriority.ApplicationIdle);
            int drainedCount = await drainedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(300, drainedCount);
            Assert.Equal(6, mainVm!.RecentLogEntries.Count);
            Assert.Null(threadError);
        }
        finally
        {
            dispatcher.InvokeShutdown();
            uiThread.Join(TimeSpan.FromSeconds(5));
        }
    }

    private MainViewModel CreateMainViewModel(
        IHardwareDiagnosticService diagnosticService,
        DriverLookupResult? lookup,
        ILocalizationService loc,
        DiagnosticLogger? existingLogger = null)
    {
        var env = new SandboxEnvironmentPathProvider(_tempRoot);
        var fs = new WindowsFileSystemOperator();
        DiagnosticLogger logger = existingLogger ?? new DiagnosticLogger();
        var priv = new FakePrivilegeChecker(isAdmin: false);
        var boot = new FakeBootModeProvider(WindowsBootMode.Normal);
        var runner = new FakeCommandRunner();
        var shell = new NoOpShellLauncher();
        var reg = new FakeRegistryOperator();
        var svc = new FakeServiceOperator();
        var tasks = new FakeScheduledTaskOperator([]);
        var drs = new FakeNvApiDrsClient();
        var nvml = new FakeNvmlClient(new NvmlAvailability(false, "Unavailable", "Offline test"), null);
        var settings = new AppSettingsService(fs, env, logger);

        var driverStudio = new DriverStudioViewModel(
            new NvPurgeService(new FakePnpDriverEnumerator([]), svc, tasks, reg, fs, runner, boot, new FakeRestorePointProvider(), priv, env, logger),
            new DriverStripperService(runner, fs, env, logger),
            new CacheCleanerService(fs, priv, env, logger),
            new StaticCatalogService(lookup),
            new StaticDownloadService(),
            shell,
            boot,
            priv,
            loc,
            logger,
            settingsService: settings);

        var safeTweaks = new SafeTweaksViewModel(
            new SafeTweaksService(new FakePciDeviceEnumerator([]), reg, svc, tasks, drs, fs, env, priv, logger),
            new GameProfilesViewModel(
                new GameDiscoveryService(reg, fs, env, logger),
                new GameProfileService(drs, new TweakSnapshotService(fs, env, logger), logger),
                fs,
                loc,
                logger),
            loc,
            logger);

        var telemetry = new NvmlTelemetryService(nvml, ownsClient: false);
        var expLab = new ExperimentalLabViewModel(
            telemetry,
            new BenchmarkVerifierViewModel(
                new PresentMonCsvParser(logger),
                new PresentMonCaptureService(runner, fs, priv, env, logger),
                settings,
                shell,
                priv,
                loc,
                logger),
            new PowerFanTuningViewModel(new GpuTuningService(nvml, priv, logger), telemetry, priv, loc, logger),
            loc,
            logger);

        return new MainViewModel(diagnosticService, driverStudio, safeTweaks, expLab, settings, logger, loc);
    }

    private static SystemDiagnosticReport CreateReport(
        string gpuName,
        GpuArchitecture arch,
        string rawDriverVersion,
        string formattedDriverVersion)
    {
        var gpu = new GpuInfo
        {
            IsDetected = true,
            IsNvidia = true,
            Name = gpuName,
            Architecture = arch,
            RawDriverVersion = rawDriverVersion,
            FormattedDriverVersion = formattedDriverVersion,
            VramFormatted = "6 GB"
        };
        var windows = new WindowsSystemInfo
        {
            ProductName = "Windows 10 Pro",
            DisplayVersion = "22H2",
            BuildNumber = 19045,
            IsWindows11 = false,
            OsArchitecture = "X64",
            FullDisplayString = "Windows 10 Pro 22H2 (Build 19045)"
        };
        return new SystemDiagnosticReport
        {
            CollectedAtUtc = DateTime.UtcNow,
            PrimaryGpu = gpu,
            Windows = windows,
            Features = new FeatureReadinessInfo(),
            DriverRecommendation = DriverBranchAdvisor.Advise(gpu, windows)
        };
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

    private sealed class QueuedDiagnosticService(params SystemDiagnosticReport[] reports) : IHardwareDiagnosticService
    {
        private int _index;
        public Task<SystemDiagnosticReport> CollectDiagnosticsAsync(CancellationToken cancellationToken = default)
        {
            SystemDiagnosticReport next = reports[Math.Min(_index, reports.Length - 1)];
            _index++;
            return Task.FromResult(next);
        }
    }

    private sealed class StaticCatalogService(DriverLookupResult? lookup) : INvidiaDriverCatalogService
    {
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductSeriesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductsForSeriesAsync(int seriesId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetOperatingSystemsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);
        public Task<DriverLookupResult> LookupLatestDriverAsync(DriverLookupRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(lookup ?? new DriverLookupResult { Succeeded = false });
    }

    private sealed class StaticDownloadService : INvidiaDriverDownloadService
    {
        public string GetDefaultDownloadsDirectory() => Path.Combine(Path.GetTempPath(), "NvForge_MainVmDl");
        public string? FindExistingInstallerPath(string? fileName, string? targetDirectory = null) => null;
        public Task<DriverDownloadResult> DownloadDriverAsync(DriverLookupResult lookup, bool isDryRun, string? targetDirectory = null, IProgress<DriverDownloadProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverDownloadResult { Succeeded = true, WasDryRun = isDryRun });
    }

    private sealed class NoOpShellLauncher : IShellLauncher
    {
        public bool LaunchProcess(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false) => true;
        public bool OpenFolder(string folderPath) => true;
        public bool OpenUrl(string url) => true;
    }
}
