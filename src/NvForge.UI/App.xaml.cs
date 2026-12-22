using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;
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
    private NativeNvmlClient? _nvmlClient;
    private GpuTuningService? _gpuTuningService;
    private HttpClient? _catalogHttpClient;
    private HttpClient? _downloadHttpClient;
    private string? _crashLogPath;
    private bool _hooksSubscribed;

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
        var pnpEnumerator = new WmiPnpDriverEnumerator(_logger);
        var pciEnumerator = new WmiPciDeviceEnumerator();
        var serviceOperator = new WindowsServiceOperator(commandRunner);
        var taskOperator = new WindowsScheduledTaskOperator(commandRunner, envProvider);
        var registryOperator = new WindowsRegistryOperator();
        var fileSystem = new WindowsFileSystemOperator();
        var restorePointProvider = new WmiRestorePointProvider();
        _nvApiDrsClient = new NativeNvApiDrsClient();
        _nvmlClient = new NativeNvmlClient();
        var authenticodeVerifier = new WindowsAuthenticodeVerifier();
        _crashLogPath = Path.Combine(envProvider.LocalAppData, "NvForge", "Logs", "crash_diagnostics.log");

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
            _logger,
            authenticodeVerifier);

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

        var nvmlTelemetryService = new NvmlTelemetryService(_nvmlClient, ownsClient: false);
        _gpuTuningService = new GpuTuningService(
            _nvmlClient,
            privilegeChecker,
            _logger,
            env: envProvider);
        _gpuTuningService.RecoverFromUncleanShutdownIfNeeded();

        var presentMonCsvParser = new PresentMonCsvParser(_logger);
        var presentMonCaptureService = new PresentMonCaptureService(
            commandRunner,
            fileSystem,
            privilegeChecker,
            envProvider,
            _logger,
            authenticodeVerifier);

        _catalogHttpClient = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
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
        var downloadService = new NvidiaDriverDownloadService(
            _downloadHttpClient,
            envProvider,
            _logger,
            authenticodeVerifier);
        var appUpdateService = new AppUpdateService(_catalogHttpClient, _logger, appVersion);
        var sevenZipProvisioningService = new SevenZipProvisioningService(_downloadHttpClient, commandRunner, envProvider, _logger);
        var presentMonProvisioningService = new PresentMonProvisioningService(
            _downloadHttpClient,
            envProvider,
            _logger,
            authenticodeVerifier);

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
            _gpuTuningService,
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

        SessionEnding += OnSessionEnding;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        _hooksSubscribed = true;

        DispatcherUnhandledException += (_, args) =>
        {
            string detail = args.Exception.ToString();
            _logger.LogError("App", $"Unhandled UI exception: {detail}");
            AppendCrashLog("DispatcherUnhandledException", detail);
            args.Handled = true;
        };

        var mainWindow = new MainWindow(_mainViewModel);
        MainWindow = mainWindow;
        mainWindow.Show();

        _ = _mainViewModel.RefreshDiagnosticsCommand.ExecuteAsync(null);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        UnsubscribeSafetyHooks();
        _mainViewModel?.Dispose();
        _gpuTuningService?.EnsureSafeShutdown();
        _gpuTuningService?.Dispose();
        _nvApiDrsClient?.Dispose();
        _catalogHttpClient?.Dispose();
        _downloadHttpClient?.Dispose();
        // Dispose NVML strictly last so fan restoration always executes against a live handle.
        _nvmlClient?.Dispose();
        base.OnExit(e);
    }

    private void UnsubscribeSafetyHooks()
    {
        if (!_hooksSubscribed)
        {
            return;
        }

        _hooksSubscribed = false;
        SessionEnding -= OnSessionEnding;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        _logger?.LogWarning("App", $"Windows session ending ({e.ReasonSessionEnding}); restoring hardware Auto fan control.");
        _gpuTuningService?.EnsureSafeShutdown();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _logger?.LogWarning("App", "System entering suspend; stopping manual fan curve and restoring hardware Auto.");
            _gpuTuningService?.EnsureSafeShutdown();
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        _gpuTuningService?.EnsureSafeShutdown();
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        string detail = e.ExceptionObject?.ToString() ?? "Unknown unhandled exception.";
        _logger?.LogError("App", $"Unhandled domain exception (terminating={e.IsTerminating}): {detail}");
        AppendCrashLog($"AppDomain.UnhandledException (terminating={e.IsTerminating})", detail);
        _gpuTuningService?.EnsureSafeShutdown();
    }

    private void AppendCrashLog(string source, string detail)
    {
        if (string.IsNullOrWhiteSpace(_crashLogPath))
        {
            return;
        }

        try
        {
            string? dir = Path.GetDirectoryName(_crashLogPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.AppendAllText(
                _crashLogPath,
                $"[{DateTime.UtcNow:O}] {source}{Environment.NewLine}{detail}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Best-effort crash diagnostics write.
        }
    }
}
