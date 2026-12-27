using System.Globalization;
using System.Net.Http;
using System.Windows;
using NvForge.Core.Abstractions;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using NvForge.Tests.TestDoubles;
using NvForge.UI.Converters;
using NvForge.UI.ViewModels;
using Xunit;

namespace NvForge.Tests;

public sealed class DriverStudioViewModelTests : IDisposable
{
    private readonly string _tempRoot;

    public DriverStudioViewModelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_DriverStudioVmTests_{Guid.NewGuid():N}");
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
    public async Task ToggleManualSelection_PreMatchesBothSeriesAndProductFromDetectedGpu()
    {
        var series = new List<NvidiaCatalogEntry>
        {
            new(100, "GeForce RTX 40 Series"),
            new(101, "GeForce 10 Series")
        };

        var products = new Dictionary<int, IReadOnlyList<NvidiaCatalogEntry>>
        {
            [101] =
            [
                new(800, "GeForce GTX 1080 Ti", 101),
                new(801, "GeForce GTX 1070", 101),
                new(802, "GeForce GTX 1060", 101)
            ]
        };

        var localization = CreateRepoLocalizationService();
        using DriverStudioViewModel vm = CreateViewModel(
            new FakeDriverCatalogService(series, products, lookupResult: null),
            new FakeDriverDownloadService(),
            localization);

        vm.UpdateSystemContext(
            new GpuInfo
            {
                IsDetected = true,
                IsNvidia = true,
                Name = "NVIDIA GeForce GTX 1060 6GB"
            },
            new WindowsSystemInfo());

        await vm.ToggleManualSelectionCommand.ExecuteAsync(null);

        Assert.True(vm.IsManualSelectionExpanded);
        Assert.NotNull(vm.SelectedManualSeries);
        Assert.Equal("GeForce 10 Series", vm.SelectedManualSeries!.Name);
        Assert.NotNull(vm.SelectedManualProduct);
        Assert.Equal("GeForce GTX 1060", vm.SelectedManualProduct!.Name);
    }

    [Fact]
    public async Task DownloadDryRunBanner_ReLocalizesDynamicallyOnLanguageChange()
    {
        var lookupResult = new DriverLookupResult
        {
            Succeeded = true,
            LatestVersion = "572.42",
            InstalledVersion = "566.36",
            DownloadUrl = "https://us.download.nvidia.com/Windows/572.42/572.42-desktop-win10-win11-64bit-international-dch-whql.exe",
            DownloadHost = "us.download.nvidia.com",
            SuggestedFileName = "572.42-desktop-win10-win11-64bit-international-dch-whql.exe",
            ComparisonStatus = DriverComparisonStatus.UpdateAvailable
        };

        var localization = CreateRepoLocalizationService();
        localization.SetLanguage("en");

        using DriverStudioViewModel vm = CreateViewModel(
            new FakeDriverCatalogService([], new Dictionary<int, IReadOnlyList<NvidiaCatalogEntry>>(), lookupResult),
            new FakeDriverDownloadService(),
            localization);

        vm.IsDryRunMode = true;
        await vm.CheckLatestDriverCommand.ExecuteAsync(null);
        await vm.DownloadLatestDriverCommand.ExecuteAsync(null);

        Assert.True(vm.HasDownloadStatusMessage);
        Assert.Contains("No files were downloaded", vm.DownloadStatusMessage, StringComparison.Ordinal);

        localization.SetLanguage("ru");
        Assert.Contains("Загрузка на диск не выполнялась", vm.DownloadStatusMessage, StringComparison.Ordinal);

        localization.SetLanguage("uk");
        Assert.Contains("Завантаження на диск не виконувалось", vm.DownloadStatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnableSafeModeBoot_DisplaysBitLockerAndPinWarningBeforeRunningBcdEdit()
    {
        var localization = CreateRepoLocalizationService();
        localization.SetLanguage("en");
        var runner = new FakeCommandRunner(resultFactory: (exe, args) =>
        {
            if (string.Equals(exe, WindowsSystemPaths.ManageBde, StringComparison.OrdinalIgnoreCase))
            {
                return new CommandExecutionResult(0, "Protection Status: Protection On", string.Empty);
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        using DriverStudioViewModel vm = CreateViewModel(
            new FakeDriverCatalogService([], new Dictionary<int, IReadOnlyList<NvidiaCatalogEntry>>(), null),
            new FakeDriverDownloadService(),
            localization,
            commandRunner: runner);

        await vm.EnableSafeModeBootCommand.ExecuteAsync(null);

        Assert.True(vm.IsSafeBootWarningVisible);
        Assert.True(vm.IsSafeBootBitLockerDetected);
        Assert.Contains("48-digit BitLocker recovery key", vm.SafeBootWarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Windows Hello PIN", vm.SafeBootWarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(runner.Invocations, inv => string.Equals(inv.FileName, WindowsSystemPaths.BcdEdit, StringComparison.OrdinalIgnoreCase));

        vm.CancelSafeModeBootPromptCommand.Execute(null);
        Assert.False(vm.IsSafeBootWarningVisible);
    }

    [Fact]
    public void InspectInstallerCommand_IsDisabledWhileStripperIsBusy()
    {
        var localization = CreateRepoLocalizationService();
        using DriverStudioViewModel vm = CreateViewModel(
            new FakeDriverCatalogService([], new Dictionary<int, IReadOnlyList<NvidiaCatalogEntry>>(), null),
            new FakeDriverDownloadService(),
            localization);

        Assert.False(vm.InspectInstallerCommand.CanExecute(null));

        vm.SelectedInstallerPath = @"C:\Temp\572.42-desktop.exe";
        Assert.True(vm.InspectInstallerCommand.CanExecute(null));

        vm.IsStripperBusy = true;
        Assert.False(vm.CanInspectInstaller);
        Assert.False(vm.InspectInstallerCommand.CanExecute(null));

        vm.IsStripperBusy = false;
        Assert.True(vm.InspectInstallerCommand.CanExecute(null));
    }

    [Fact]
    public async Task CacheCleanerStatusBanner_SetsErrorFlagWhenScanFails()
    {
        var localization = CreateRepoLocalizationService();
        using DriverStudioViewModel vm = CreateViewModel(
            new FakeDriverCatalogService([], new Dictionary<int, IReadOnlyList<NvidiaCatalogEntry>>(), null),
            new FakeDriverDownloadService(),
            localization,
            fileSystem: new ThrowingScanFileSystemOperator());

        await vm.ScanCachesCommand.ExecuteAsync(null);

        Assert.True(vm.HasCacheStatusMessage);
        Assert.True(vm.IsCacheStatusError);
    }

    [Fact]
    public void BoolToVisibilityConverter_ConvertBack_RespectsInvertParameter()
    {
        var converter = new BoolToVisibilityConverter();

        Assert.Equal(true, converter.ConvertBack(Visibility.Visible, typeof(bool), null, CultureInfo.InvariantCulture));
        Assert.Equal(false, converter.ConvertBack(Visibility.Collapsed, typeof(bool), null, CultureInfo.InvariantCulture));
        Assert.Equal(false, converter.ConvertBack(Visibility.Visible, typeof(bool), "Invert", CultureInfo.InvariantCulture));
        Assert.Equal(true, converter.ConvertBack(Visibility.Collapsed, typeof(bool), "Invert", CultureInfo.InvariantCulture));
    }

    private DriverStudioViewModel CreateViewModel(
        INvidiaDriverCatalogService catalogService,
        INvidiaDriverDownloadService downloadService,
        ILocalizationService localization,
        ISystemCommandRunner? commandRunner = null,
        IFileSystemOperator? fileSystem = null)
    {
        var env = new SandboxEnvironmentPathProvider(_tempRoot);
        IFileSystemOperator effectiveFileSystem = fileSystem ?? new WindowsFileSystemOperator();
        var logger = new DiagnosticLogger();
        var privilege = new FakePrivilegeChecker(isAdmin: false);
        var bootMode = new FakeBootModeProvider(WindowsBootMode.Normal);
        ISystemCommandRunner effectiveRunner = commandRunner ?? new FakeCommandRunner();

        var purgeService = new NvPurgeService(
            new FakePnpDriverEnumerator([]),
            new FakeServiceOperator(),
            new FakeScheduledTaskOperator([]),
            new FakeRegistryOperator(),
            effectiveFileSystem,
            effectiveRunner,
            bootMode,
            new FakeRestorePointProvider(),
            privilege,
            env,
            logger,
            bitLockerFallbackProbe: _ => BitLockerProtectionState.Unknown);

        var stripperService = new DriverStripperService(effectiveRunner, effectiveFileSystem, env, logger);
        var cacheService = new CacheCleanerService(effectiveFileSystem, privilege, env, logger);
        var shellLauncher = new FakeShellLauncher();

        return new DriverStudioViewModel(
            purgeService,
            stripperService,
            cacheService,
            catalogService,
            downloadService,
            shellLauncher,
            bootMode,
            privilege,
            localization,
            logger);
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

        throw new DirectoryNotFoundException("Unable to locate repository root containing NvForge.sln.");
    }

    private sealed class FakeDriverCatalogService(
        IReadOnlyList<NvidiaCatalogEntry> series,
        IReadOnlyDictionary<int, IReadOnlyList<NvidiaCatalogEntry>> productsBySeries,
        DriverLookupResult? lookupResult) : INvidiaDriverCatalogService
    {
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductSeriesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(series);

        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductsForSeriesAsync(int seriesId, CancellationToken cancellationToken = default) =>
            Task.FromResult(productsBySeries.TryGetValue(seriesId, out IReadOnlyList<NvidiaCatalogEntry>? list)
                ? list
                : Array.Empty<NvidiaCatalogEntry>());

        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetOperatingSystemsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);

        public Task<DriverLookupResult> LookupLatestDriverAsync(DriverLookupRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(lookupResult ?? new DriverLookupResult { Succeeded = false });
    }

    private sealed class FakeDriverDownloadService : INvidiaDriverDownloadService
    {
        public string GetDefaultDownloadsDirectory() => Path.Combine(Path.GetTempPath(), "NvForge_FakeDownloads");
        public string? FindExistingInstallerPath(string? fileName, string? targetDirectory = null) => null;

        public Task<DriverDownloadResult> DownloadDriverAsync(
            DriverLookupResult lookup,
            bool isDryRun,
            string? targetDirectory = null,
            IProgress<DriverDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverDownloadResult
            {
                Succeeded = true,
                WasDryRun = isDryRun,
                DownloadUrl = lookup.DownloadUrl,
                TargetFilePath = Path.Combine(GetDefaultDownloadsDirectory(), lookup.SuggestedFileName)
            });
    }

    private sealed class FakeShellLauncher : IShellLauncher
    {
        public bool LaunchProcess(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false) => true;
        public bool OpenFolder(string folderPath) => true;
        public bool OpenUrl(string url) => true;
    }

    private sealed class ThrowingScanFileSystemOperator : IFileSystemOperator
    {
        public bool DirectoryExists(string path) => false;
        public bool FileExists(string path) => false;
        public bool IsReparsePoint(string path) => false;
        public long? TryGetFileLength(string path) => null;
        public DirectoryScanStats ScanDirectory(string path) => throw new IOException("Simulated cache directory read failure.");
        public IReadOnlyList<string> EnumerateFiles(string path, string searchPattern = "*", bool recursive = false) => [];
        public IReadOnlyList<string> EnumerateDirectories(string path) => [];
        public void CreateDirectory(string path) { }
        public string ReadAllText(string path) => string.Empty;
        public void WriteAllText(string path, string contents) { }
        public void CopyFile(string sourcePath, string destinationPath, bool overwrite = true) { }
        public bool TryDeleteFile(string path, out string? errorReason, out bool isLocked) { errorReason = null; isLocked = false; return false; }
        public DirectoryCleanupResult CleanDirectoryContents(string path, bool removeRootDirectory, CancellationToken cancellationToken = default) =>
            new(0, 0, 0, 0, [], []);
    }

    [Fact]
    public async Task CleanInstallerBuildTransitions_AndPurgeStaleErrorClear()
    {
        var env = new SandboxEnvironmentPathProvider(_tempRoot);
        Directory.CreateDirectory(env.LocalAppData);
        Directory.CreateDirectory(env.ProgramData);
        Directory.CreateDirectory(env.TempDirectory);

        string fakeInstaller = Path.Combine(_tempRoot, "582.78-desktop.exe");
        string fakeSevenZip = Path.Combine(_tempRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub");
        File.WriteAllText(fakeSevenZip, "stub");

        var runner = new FakeCommandRunner(resultFactory: (_, args) =>
        {
            if (args[0] == "l")
            {
                return new CommandExecutionResult(
                    0,
                    "----------\nPath = setup.exe\nAttributes = A\n\nPath = setup.cfg\nAttributes = A\n\nPath = Display.Driver\\a.sys\nAttributes = A\n\nPath = MSVCRT\\vc.dll\nAttributes = A\n\nPath = PPC\\ppc.inf\nAttributes = A\n",
                    string.Empty);
            }

            string? outArg = args.FirstOrDefault(a => a.StartsWith("-o", StringComparison.Ordinal));
            if (outArg is not null)
            {
                string outDir = outArg[2..];
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "setup.cfg"), "<setup><manifest /><install /></setup>");
                File.WriteAllText(Path.Combine(outDir, "setup.exe"), "setup");
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");
        var fs = new WindowsFileSystemOperator();
        var logger = new DiagnosticLogger();
        var priv = new FakePrivilegeChecker(isAdmin: false);
        var boot = new FakeBootModeProvider(WindowsBootMode.Normal);
        var shell = new TrackingShellLauncher();

        var stripper = new DriverStripperService(
            runner, fs, env, logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation),
            availableFreeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        using var vm = new DriverStudioViewModel(
            new NvPurgeService(new FakePnpDriverEnumerator([]), new FakeServiceOperator(), new FakeScheduledTaskOperator([]), new FakeRegistryOperator(), fs, runner, boot, new FakeRestorePointProvider(), priv, env, logger),
            stripper,
            new CacheCleanerService(fs, priv, env, logger),
            new FakeDriverCatalogService([], new Dictionary<int, IReadOnlyList<NvidiaCatalogEntry>>(), null),
            new FakeDriverDownloadService(),
            shell,
            boot,
            priv,
            loc,
            logger);

        vm.IsDryRunMode = false;
        await vm.ExecutePurgeCommand.ExecuteAsync(null);
        Assert.True(vm.HasPurgeStatusMessage);
        Assert.True(vm.IsPurgeStatusError);

        // Starting a new Dry-Run clears the previous error flag immediately.
        vm.IsDryRunMode = true;
        await vm.ExecutePurgeCommand.ExecuteAsync(null);
        Assert.False(vm.IsPurgeStatusError);

        var changedProps = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        vm.UpdateSystemContext(new GpuInfo { IsDetected = true, IsNvidia = true, Name = "NVIDIA GeForce GTX 1060 6GB", Architecture = GpuArchitecture.Pascal }, new WindowsSystemInfo());
        vm.SelectedInstallerPath = fakeInstaller;
        vm.SevenZipPath = fakeSevenZip;
        vm.IsSevenZipDetected = true;
        vm.IsDryRunMode = false;

        await vm.InspectInstallerCommand.ExecuteAsync(null);
        Assert.True(vm.HasInspectedInstaller);

        SelectableStripperComponent msvcrt = vm.OptionalComponents.Single(c => c.Name == "MSVCRT");
        Assert.True(msvcrt.IsSelected);
        Assert.True(msvcrt.IsRecommendedBadge);

        SelectableStripperComponent ppc = vm.OptionalComponents.Single(c => c.Name == "PPC");
        Assert.False(ppc.IsSelected);
        Assert.True(ppc.IsNotNeededBadge);
        Assert.Contains("no VirtualLink USB-C port", ppc.HelpText, StringComparison.OrdinalIgnoreCase);

        vm.UpdateSystemContext(new GpuInfo { IsDetected = true, IsNvidia = true, Name = "NVIDIA GeForce RTX 2080", Architecture = GpuArchitecture.Turing }, new WindowsSystemInfo());
        Assert.False(ppc.IsNotNeededBadge);
        Assert.Contains("RTX 2000", ppc.HelpText, StringComparison.OrdinalIgnoreCase);

        changedProps.Clear();
        await vm.BuildCleanInstallerCommand.ExecuteAsync(null);

        Assert.True(vm.LastBuildWasLive);
        Assert.True(vm.CanLaunchSetupExe);
        Assert.True(vm.CanOpenBuiltOutputFolder);
        Assert.Contains(nameof(DriverStudioViewModel.CanLaunchSetupExe), changedProps);
        Assert.Contains(nameof(DriverStudioViewModel.CanOpenBuiltOutputFolder), changedProps);
        Assert.Contains("-clean", vm.LaunchSetupButtonText, StringComparison.Ordinal);

        bool exitedFired = false;
        vm.SetupInstallerExited += (_, _) => exitedFired = true;
        await vm.LaunchCleanSetupCommand.ExecuteAsync(null);
        Assert.True(exitedFired);
        Assert.Equal(1, shell.WaitLaunchCount);
    }

    [Fact]
    public async Task LaunchCleanSetup_BlocksUntrustedSetupExeBeforeShellLaunch()
    {
        var env = new SandboxEnvironmentPathProvider(_tempRoot);
        string fakeInstaller = Path.Combine(_tempRoot, "driver.exe");
        string fakeSevenZip = Path.Combine(_tempRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub");
        File.WriteAllText(fakeSevenZip, "stub");

        bool setupValid = true;
        var verifier = new CallbackAuthenticodeVerifier((_, _) =>
            setupValid
                ? new AuthenticodeVerificationResult(true, "CN=NVIDIA Corporation", 0, string.Empty)
                : new AuthenticodeVerificationResult(false, string.Empty, -2146762496, "Tampered setup.exe"));

        var cmdRunner = new FakeCommandRunner(resultFactory: (_, args) =>
        {
            if (args[0] == "l")
            {
                return new CommandExecutionResult(0, "----------\nPath = setup.exe\nAttributes = A\nPath = Display.Driver\\a.sys\nAttributes = A\n", string.Empty);
            }

            string? outArg = args.FirstOrDefault(a => a.StartsWith("-o", StringComparison.Ordinal));
            if (outArg is not null)
            {
                string outDir = outArg[2..];
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "setup.exe"), "setup");
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        var fs = new WindowsFileSystemOperator();
        var logger = new DiagnosticLogger();
        var privilege = new FakePrivilegeChecker(isAdmin: false);
        var bootMode = new FakeBootModeProvider(WindowsBootMode.Normal);
        var shellSpy = new SpyShellLauncher();
        var localization = CreateRepoLocalizationService();

        var purgeService = new NvPurgeService(
            new FakePnpDriverEnumerator([]),
            new FakeServiceOperator(),
            new FakeScheduledTaskOperator([]),
            new FakeRegistryOperator(),
            fs,
            cmdRunner,
            bootMode,
            new FakeRestorePointProvider(),
            privilege,
            env,
            logger);
        var stripper = new DriverStripperService(cmdRunner, fs, env, logger, verifier);
        var cache = new CacheCleanerService(fs, privilege, env, logger);

        using var vm = new DriverStudioViewModel(
            purgeService,
            stripper,
            cache,
            new FakeDriverCatalogService([], new Dictionary<int, IReadOnlyList<NvidiaCatalogEntry>>(), null),
            new FakeDriverDownloadService(),
            shellSpy,
            bootMode,
            privilege,
            localization,
            logger);

        vm.IsDryRunMode = false;
        vm.SelectedInstallerPath = fakeInstaller;
        vm.SevenZipPath = fakeSevenZip;
        vm.IsSevenZipDetected = true;

        await vm.InspectInstallerCommand.ExecuteAsync(null);
        await vm.BuildCleanInstallerCommand.ExecuteAsync(null);
        Assert.True(vm.CanLaunchSetupExe);

        setupValid = false;
        await vm.LaunchCleanSetupCommand.ExecuteAsync(null);

        Assert.Equal(0, shellSpy.LaunchCount);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    private sealed class TrackingShellLauncher : IShellLauncher
    {
        public int WaitLaunchCount { get; private set; }
        public bool LaunchProcess(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false) => true;
        public Task<bool> LaunchProcessAndWaitForExitAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false, CancellationToken cancellationToken = default)
        {
            WaitLaunchCount++;
            return Task.FromResult(true);
        }
        public bool OpenFolder(string folderPath) => true;
        public bool OpenUrl(string url) => true;
    }

    private sealed class SpyShellLauncher : IShellLauncher
    {
        public int LaunchCount { get; private set; }
        public bool LaunchProcess(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false)
        {
            LaunchCount++;
            return true;
        }
        public bool OpenFolder(string folderPath) => true;
        public bool OpenUrl(string url) => true;
    }
}
