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

public sealed class CrashAndConcurrencyTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public CrashAndConcurrencyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_CrashConcTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _env = new SandboxEnvironmentPathProvider(_tempRoot);
        Directory.CreateDirectory(_env.LocalAppData);
        Directory.CreateDirectory(_env.TempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CrashLogWriter_WritesAtomicLastCrashLogAndHandlesInvalidPathsSafely()
    {
        string path = CrashLogWriter.GetDefaultCrashLogPath(_env);
        Assert.EndsWith(Path.Combine("NvForge", CrashLogWriter.CrashLogFileName), path, StringComparison.OrdinalIgnoreCase);

        InvalidOperationException sampleEx;
        try
        {
            throw new InvalidOperationException("Simulated boom");
        }
        catch (InvalidOperationException ex)
        {
            sampleEx = ex;
        }

        bool ok = CrashLogWriter.WriteAtomicCrashReport(path, "DispatcherUnhandledException", sampleEx);
        Assert.True(ok);
        Assert.True(File.Exists(path));

        string content = File.ReadAllText(path);
        Assert.Contains("TimestampUtc:", content, StringComparison.Ordinal);
        Assert.Contains("Source: DispatcherUnhandledException", content, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException: Simulated boom", content, StringComparison.Ordinal);
        Assert.Contains(nameof(CrashLogWriter_WritesAtomicLastCrashLogAndHandlesInvalidPathsSafely), content, StringComparison.Ordinal);

        Assert.False(CrashLogWriter.WriteAtomicCrashReport(string.Empty, "Test", sampleEx));
        Assert.True(CrashLogWriter.IsFatalOrCorruptedStateException(new AccessViolationException()));
        Assert.True(CrashLogWriter.IsFatalOrCorruptedStateException(new OutOfMemoryException()));
        Assert.False(CrashLogWriter.IsFatalOrCorruptedStateException(new InvalidOperationException()));
    }

    [Fact]
    public void NativeClients_DoubleDisposeAndPostDisposeCallsReturnCleanlyWithoutThrowing()
    {
        var drs = new NativeNvApiDrsClient();
        drs.Dispose();
        drs.Dispose();

        NvApiDrsAvailability drsAvail = drs.ProbeAvailability();
        Assert.False(drsAvail.IsAvailable);
        Assert.Equal("Disposed", drsAvail.StatusCode);
        Assert.False(drs.IsSettingIdSupported(0x1057EB71u));
        Assert.False(drs.WriteBaseProfileDwordSettings(new Dictionary<uint, uint>(), []).Succeeded);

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

    [Fact]
    public async Task GameProfilesViewModel_RapidSelectionChangesDoNotThrowObjectDisposedException()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        var logger = new DiagnosticLogger();
        var fs = new WindowsFileSystemOperator();
        var reg = new FakeRegistryOperator();
        var drs = new SlowDrsClient(delayMs: 30);
        var discovery = new GameDiscoveryService(reg, fs, _env, logger);
        var profiles = new GameProfileService(drs, new TweakSnapshotService(fs, _env, logger), logger);

        for (int i = 0; i < 6; i++)
        {
            discovery.AddCustomGame(Path.Combine(_tempRoot, $"game{i}.exe"), $"Game {i}");
        }

        using var vm = new GameProfilesViewModel(discovery, profiles, fs, loc, logger);
        await vm.ScanGamesCommand.ExecuteAsync(null);
        Assert.Equal(6, vm.FilteredGames.Count);

        for (int i = 0; i < 20; i++)
        {
            vm.SelectedGame = vm.FilteredGames[i % vm.FilteredGames.Count];
        }

        await Task.Delay(120);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("ObjectDisposedException", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagnosticLogger_MultiThreadedStressWithReentrantSubscriberDoesNotDeadlock()
    {
        var logger = new DiagnosticLogger();
        int observed = 0;
        int reentrantErrors = 0;

        logger.EntryLogged += (_, _) =>
        {
            int count = Interlocked.Increment(ref observed);
            if (count % 10 == 0)
            {
                try
                {
                    // Re-entering Entries inside EntryLogged would deadlock if the lock were still held.
                    _ = logger.Entries.Count;
                }
                catch
                {
                    Interlocked.Increment(ref reentrantErrors);
                }
            }
        };

        const int threadCount = 16;
        const int perThread = 400;
        var tasks = new List<Task>(threadCount);

        for (int t = 0; t < threadCount; t++)
        {
            int threadId = t;
            tasks.Add(Task.Run(() =>
            {
                for (int i = 0; i < perThread; i++)
                {
                    logger.LogInfo($"T{threadId}", $"Msg {i}");
                    if (i % 100 == 0)
                    {
                        _ = logger.ExportPlainText();
                    }
                }
            }));
        }

        Task all = Task.WhenAll(tasks);
        Task completed = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(all, completed);
        await all;

        Assert.Equal(0, reentrantErrors);
        Assert.Equal(threadCount * perThread, observed);
        Assert.Equal(DiagnosticLogger.MaxEntries, logger.Entries.Count);
    }

    [Fact]
    public async Task MainViewModel_ConcurrentBackgroundLoggingCoalescesWithoutBlocking()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        var logger = new DiagnosticLogger();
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
        var settings = new AppSettingsService(fs, _env, logger);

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
                    new NoOpDiagnosticService(),
                    new DriverStudioViewModel(
                        new NvPurgeService(new FakePnpDriverEnumerator([]), svc, tasks, reg, fs, runner, boot, new FakeRestorePointProvider(), priv, _env, logger),
                        new DriverStripperService(runner, fs, _env, logger),
                        new CacheCleanerService(fs, priv, _env, logger),
                        new EmptyCatalog(),
                        new EmptyDownloader(),
                        shell,
                        boot,
                        priv,
                        loc,
                        logger,
                        settingsService: settings),
                    new SafeTweaksViewModel(
                        new SafeTweaksService(new FakePciDeviceEnumerator([]), reg, svc, tasks, drs, fs, _env, priv, logger),
                        new GameProfilesViewModel(
                            new GameDiscoveryService(reg, fs, _env, logger),
                            new GameProfileService(drs, new TweakSnapshotService(fs, _env, logger), logger),
                            fs,
                            loc,
                            logger),
                        loc,
                        logger),
                    new ExperimentalLabViewModel(
                        new NvmlTelemetryService(nvml, ownsClient: false),
                        new BenchmarkVerifierViewModel(
                            new PresentMonCsvParser(logger),
                            new PresentMonCaptureService(runner, fs, priv, _env, logger),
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

            // Wait for background-priority coalesced drain on the STA dispatcher.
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

    private sealed class SlowDrsClient(int delayMs) : INvApiDrsClient
    {
        public NvApiDrsAvailability ProbeAvailability() => new(true, "OK", "Mock");
        public IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> ReadBaseProfileDwordSettings(IReadOnlyCollection<uint> settingIds) =>
            new Dictionary<uint, NvApiDrsSettingReadResult>();
        public NvApiDrsOperationResult WriteBaseProfileDwordSettings(IReadOnlyDictionary<uint, uint> settingsToSet, IReadOnlyCollection<uint> settingsToRestoreDefault) =>
            new(true, 0, "OK");
        public NvApiDrsProfileSnapshot ReadProfileByApplication(string executableName, IReadOnlyCollection<uint> settingIdsToQuery)
        {
            Thread.Sleep(delayMs);
            return new(false, string.Empty, false, [], new Dictionary<uint, NvApiDrsProfileSettingValue>(), -166, string.Empty);
        }
        public NvApiDrsProfileSnapshot ReadProfileByName(string profileName, IReadOnlyCollection<uint> settingIdsToQuery) =>
            new(false, string.Empty, false, [], new Dictionary<uint, NvApiDrsProfileSettingValue>(), -163, string.Empty);
        public IReadOnlyDictionary<string, NvApiDrsAppProfileSummary> QueryApplicationProfileSummaries(IReadOnlyCollection<string> executableNames, IReadOnlyCollection<uint> trackedSettingIds) =>
            new Dictionary<string, NvApiDrsAppProfileSummary>();
        public IReadOnlyList<string> EnumerateProfileNames(int maxCount = 5000) => [];
        public NvApiDrsOperationResult WriteProfileSettings(NvApiDrsProfileWriteRequest request) => new(true, 0, "OK");
        public NvApiDrsOperationResult ResetProfileToGlobal(string executableName, string? profileName, IReadOnlyCollection<uint> settingIdsToDelete) => new(true, 0, "OK");
    }

    private sealed class NoOpDiagnosticService : IHardwareDiagnosticService
    {
        public Task<SystemDiagnosticReport> CollectDiagnosticsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemDiagnosticReport());
    }

    private sealed class NoOpShellLauncher : IShellLauncher
    {
        public bool LaunchProcess(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false) => true;
        public bool OpenFolder(string folderPath) => true;
        public bool OpenUrl(string url) => true;
    }

    private sealed class EmptyCatalog : INvidiaDriverCatalogService
    {
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductSeriesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductsForSeriesAsync(int seriesId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetOperatingSystemsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);
        public Task<DriverLookupResult> LookupLatestDriverAsync(DriverLookupRequest request, CancellationToken cancellationToken = default) => Task.FromResult(new DriverLookupResult());
    }

    private sealed class EmptyDownloader : INvidiaDriverDownloadService
    {
        public string GetDefaultDownloadsDirectory() => Path.GetTempPath();
        public string? FindExistingInstallerPath(string? fileName, string? targetDirectory = null) => null;
        public Task<DriverDownloadResult> DownloadDriverAsync(DriverLookupResult lookup, bool isDryRun, string? targetDirectory = null, IProgress<DriverDownloadProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverDownloadResult { Succeeded = true, WasDryRun = isDryRun });
    }
}
