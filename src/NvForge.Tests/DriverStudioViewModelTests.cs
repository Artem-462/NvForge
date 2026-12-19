using System.Net.Http;
using NvForge.Core.Abstractions;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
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

    private DriverStudioViewModel CreateViewModel(
        INvidiaDriverCatalogService catalogService,
        INvidiaDriverDownloadService downloadService,
        ILocalizationService localization)
    {
        var env = new SandboxEnvironmentPathProvider(_tempRoot);
        var fileSystem = new WindowsFileSystemOperator();
        var logger = new DiagnosticLogger();
        var privilege = new FakePrivilegeChecker(isAdmin: false);
        var bootMode = new FakeBootModeProvider(WindowsBootMode.Normal);
        var commandRunner = new FakeCommandRunner();

        var purgeService = new NvPurgeService(
            new FakePnpDriverEnumerator([]),
            new FakeServiceOperator(),
            new FakeScheduledTaskOperator([]),
            new FakeRegistryOperator(),
            fileSystem,
            commandRunner,
            bootMode,
            new FakeRestorePointProvider(),
            privilege,
            env,
            logger);

        var stripperService = new DriverStripperService(commandRunner, fileSystem, env, logger);
        var cacheService = new CacheCleanerService(fileSystem, privilege, env, logger);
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
}
