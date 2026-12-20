using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using NvForge.Core;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Experimental;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Experimental.Tuning;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Services;
using NvForge.Core.Tools;
using NvForge.Core.Tweaks;
using NvForge.Core.Tweaks.GameProfiles;
using NvForge.Core.Updates;
using NvForge.UI.Localization;
using NvForge.UI.Theming;
using NvForge.UI.ViewModels;
using Wpf.Ui.Appearance;

namespace NvForge.UI;

/// <summary>
/// Application entry point configuring services, localization, and Fluent theming.
/// </summary>
public partial class App : Application
{
    private DiagnosticLogger? _logger;
    private MainViewModel? _mainViewModel;
    private NativeNvApiDrsClient? _nvApiDrsClient;
    private HttpClient? _catalogHttpClient;
    private HttpClient? _downloadHttpClient;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ApplicationThemeManager.Apply(ApplicationTheme.Dark, Wpf.Ui.Controls.WindowBackdropType.Mica, updateAccent: true);
        ThemePaletteManager.Apply(isDark: true);

        string localesDir = Path.Combine(AppContext.BaseDirectory, "Locales");
        Assembly uiAssembly = typeof(App).Assembly;
        var localization = new LocalizationService(
            localesDir,
            lang => uiAssembly.GetManifestResourceStream($"NvForge.UI.Locales.{lang}.json"));
        LocalizationHolder.Initialize(localization);

        string appVersion = AppVersionInfo.GetVersion(uiAssembly);

        _logger = new DiagnosticLogger();
        _logger.LogInfo("App", $"NvForge v{appVersion} initialized in Dry-Run Mode (Safe Preview).");

        var envProvider = new WindowsEnvironmentPathProvider();
        var privilegeChecker = new WindowsPrivilegeChecker();
        var bootModeProvider = new WindowsBootModeProvider();
        var commandRunner = new WindowsSystemCommandRunner();
        var shellLauncher = new WindowsShellLauncher(_logger);
        var pnpEnumerator = new WmiPnpDriverEnumerator();
        var pciEnumerator = new WmiPciDeviceEnumerator();
        var serviceOperator = new WindowsServiceOperator(commandRunner);
        var taskOperator = new WindowsScheduledTaskOperator(commandRunner, envProvider);
        var registryOperator = new WindowsRegistryOperator();
        var fileSystem = new WindowsFileSystemOperator();
        var restorePointProvider = new WmiRestorePointProvider();
        _nvApiDrsClient = new NativeNvApiDrsClient();
        var nvmlClient = new NativeNvmlClient();

        var settingsService = new AppSettingsService(fileSystem, envProvider, _logger);
        var diagnosticService = new HardwareDiagnosticService(_logger, appVersion);
        var purgeService = new NvPurgeService(
            pnpEnumerator,
            serviceOperator,
            taskOperator,
            registryOperator,
            fileSystem,
            commandRunner,
            bootModeProvider,
            restorePointProvider,
            privilegeChecker,
            envProvider,
            _logger);

        var stripperService = new DriverStripperService(
            commandRunner,
            fileSystem,
            envProvider,
            _logger);

        var cacheService = new CacheCleanerService(
            fileSystem,
            privilegeChecker,
            envProvider,
            _logger);

        var safeTweaksService = new SafeTweaksService(
            pciEnumerator,
            registryOperator,
            serviceOperator,
            taskOperator,
            _nvApiDrsClient,
            fileSystem,
            envProvider,
            privilegeChecker,
            _logger);

        var tweakSnapshotService = new TweakSnapshotService(fileSystem, envProvider, _logger);
        var gameDiscoveryService = new GameDiscoveryService(registryOperator, fileSystem, envProvider, _logger);
        var gameProfileService = new GameProfileService(_nvApiDrsClient, tweakSnapshotService, _logger);

        var nvmlTelemetryService = new NvmlTelemetryService(nvmlClient);
        var gpuTuningService = new GpuTuningService(nvmlClient, privilegeChecker, _logger);
        var presentMonCsvParser = new PresentMonCsvParser(_logger);
        var presentMonCaptureService = new PresentMonCaptureService(
            commandRunner,
            fileSystem,
            privilegeChecker,
            envProvider,
            _logger);

        _catalogHttpClient = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _catalogHttpClient.DefaultRequestHeaders.UserAgent.ParseAdd($"NvForge/{appVersion}");

        _downloadHttpClient = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _downloadHttpClient.DefaultRequestHeaders.UserAgent.ParseAdd($"NvForge/{appVersion}");

        var catalogService = new NvidiaDriverCatalogService(_catalogHttpClient, _logger);
        var downloadService = new NvidiaDriverDownloadService(_downloadHttpClient, envProvider, _logger);
        var appUpdateService = new AppUpdateService(_catalogHttpClient, _logger, appVersion);
        var sevenZipProvisioningService = new SevenZipProvisioningService(_downloadHttpClient, commandRunner, envProvider, _logger);
        var presentMonProvisioningService = new PresentMonProvisioningService(_downloadHttpClient, envProvider, _logger);

        var driverStudioVm = new DriverStudioViewModel(
            purgeService,
            stripperService,
            cacheService,
            catalogService,
            downloadService,
            shellLauncher,
            bootModeProvider,
            privilegeChecker,
            localization,
            _logger,
            sevenZipProvisioningService,
            settingsService);

        var gameProfilesVm = new GameProfilesViewModel(
            gameDiscoveryService,
            gameProfileService,
            fileSystem,
            localization,
            _logger);

        var safeTweaksVm = new SafeTweaksViewModel(
            safeTweaksService,
            gameProfilesVm,
            localization,
            _logger);

        var benchmarkVerifierVm = new BenchmarkVerifierViewModel(
            presentMonCsvParser,
            presentMonCaptureService,
            settingsService,
            shellLauncher,
            privilegeChecker,
            localization,
            _logger,
            presentMonProvisioningService);

        var powerFanTuningVm = new PowerFanTuningViewModel(
            gpuTuningService,
            nvmlTelemetryService,
            privilegeChecker,
            localization,
            _logger,
            Dispatcher);

        var experimentalLabVm = new ExperimentalLabViewModel(
            nvmlTelemetryService,
            benchmarkVerifierVm,
            powerFanTuningVm,
            localization,
            _logger,
            Dispatcher);

        _mainViewModel = new MainViewModel(
            diagnosticService,
            driverStudioVm,
            safeTweaksVm,
            experimentalLabVm,
            settingsService,
            _logger,
            localization,
            Dispatcher,
            appUpdateService,
            shellLauncher);

        DispatcherUnhandledException += (_, args) =>
        {
            _logger.LogError("App", $"Unhandled UI exception: {args.Exception.Message}");
            args.Handled = true;
        };

        var mainWindow = new MainWindow(_mainViewModel);
        MainWindow = mainWindow;
        mainWindow.Show();

        _ = _mainViewModel.RefreshDiagnosticsCommand.ExecuteAsync(null);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mainViewModel?.Dispose();
        _nvApiDrsClient?.Dispose();
        _catalogHttpClient?.Dispose();
        _downloadHttpClient?.Dispose();
        base.OnExit(e);
    }
}
