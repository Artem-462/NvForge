using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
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
    private const string SingleInstanceMutexName = @"Local\NvForge_SingleInstance";

    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private DiagnosticLogger? _logger;
    private MainViewModel? _mainViewModel;
    private NativeNvApiDrsClient? _nvApiDrsClient;
    private NativeNvmlClient? _nvmlClient;
    private GpuTuningService? _gpuTuningService;
    private NvidiaDriverCatalogService? _catalogService;
    private HttpClient? _catalogHttpClient;
    private HttpClient? _downloadHttpClient;
    private string? _crashLogPath;
    private int _dispatcherErrorHandling;
    private bool _hooksSubscribed;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool isStartupMode = e.Args.Any(arg =>
            string.Equals(arg, WindowsStartupTaskManager.StartupArgument, StringComparison.OrdinalIgnoreCase));

        string localesDir = Path.Combine(AppContext.BaseDirectory, "Locales");
        Assembly uiAssembly = typeof(App).Assembly;
        var localization = new LocalizationService(
            localesDir,
            lang => uiAssembly.GetManifestResourceStream($"NvForge.UI.Locales.{lang}.json"));

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        _ownsSingleInstanceMutex = createdNew;
        if (!createdNew)
        {
            if (!isStartupMode)
            {
                string uiLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                if (uiLang is "ru" or "uk")
                {
                    localization.SetLanguage(uiLang);
                }

                MessageBox.Show(
                    localization.GetString("App_AlreadyRunningMessage"),
                    localization.GetString("App_AlreadyRunningTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown(0);
            return;
        }

        ApplicationThemeManager.Apply(ApplicationTheme.Dark, Wpf.Ui.Controls.WindowBackdropType.Mica, updateAccent: true);
        ThemePaletteManager.Apply(isDark: true);

        LocalizationHolder.Initialize(localization);

        string appVersion = AppVersionInfo.GetVersion(uiAssembly);

        _logger = new DiagnosticLogger();
        _logger.LogInfo(
            "App",
            isStartupMode
                ? $"NvForge v{appVersion} launched with --startup (minimized logon tuning flow)."
                : $"NvForge v{appVersion} initialized in Dry-Run Mode (Safe Preview).");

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
        _crashLogPath = CrashLogWriter.GetDefaultCrashLogPath(envProvider);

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

        var startupTuningStore = new StartupTuningStore(fileSystem, envProvider, _logger);
        var startupTaskManager = new WindowsStartupTaskManager(commandRunner, privilegeChecker, envProvider, _logger);
        var crashEventReader = new SystemCrashEventReader(commandRunner, _logger);
        var keyBypassChecker = new WindowsStartupKeyBypassChecker();
        var startupSafetyGuard = new StartupSafetyGuard(
            startupTuningStore,
            _gpuTuningService,
            startupTaskManager,
            crashEventReader,
            keyBypassChecker,
            privilegeChecker,
            _logger);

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

        _catalogService = new NvidiaDriverCatalogService(_catalogHttpClient, _logger);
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
            _catalogService,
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
            Dispatcher,
            startupTuningStore,
            startupTaskManager,
            () => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "NvForge.exe"));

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
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        _hooksSubscribed = true;

        var mainWindow = new MainWindow(_mainViewModel);
        MainWindow = mainWindow;
        if (isStartupMode)
        {
            mainWindow.WindowState = WindowState.Minimized;
            mainWindow.ShowActivated = false;
            mainWindow.Show();
            _ = ExecuteStartupProfileFlowAsync(startupSafetyGuard, powerFanTuningVm);
        }
        else
        {
            mainWindow.Show();
            _ = Task.Run(() => _gpuTuningService?.RecoverFromUncleanShutdownIfNeeded());
            _ = _mainViewModel.RefreshDiagnosticsCommand.ExecuteAsync(null);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        UnsubscribeSafetyHooks();
        _mainViewModel?.Dispose();
        _gpuTuningService?.EnsureSafeShutdown();
        _gpuTuningService?.Dispose();
        _nvApiDrsClient?.Dispose();
        _catalogService?.Dispose();
        _catalogHttpClient?.Dispose();
        _downloadHttpClient?.Dispose();
        // Dispose NVML strictly last so fan restoration always executes against a live handle.
        _nvmlClient?.Dispose();

        if (_singleInstanceMutex is not null)
        {
            if (_ownsSingleInstanceMutex)
            {
                try
                {
                    _singleInstanceMutex.ReleaseMutex();
                }
                catch
                {
                    // Ignore release failure if already abandoned during shutdown.
                }
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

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
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
    }

    private async Task ExecuteStartupProfileFlowAsync(
        StartupSafetyGuard startupSafetyGuard,
        PowerFanTuningViewModel powerFanTuningVm)
    {
        try
        {
            StartupGuardResult result = await Task.Run(() => startupSafetyGuard.ExecuteStartupAsync());
            if (result.Outcome != StartupGuardOutcome.AppliedAndRunningFanCurve)
            {
                await Task.Run(() => _gpuTuningService?.RecoverFromUncleanShutdownIfNeeded());
            }

            await powerFanTuningVm.RefreshStartupStateAsync();

            if (result.Outcome is StartupGuardOutcome.AppliedPowerLimitOnlyReadyToExit
                or StartupGuardOutcome.NotEnabled
                or StartupGuardOutcome.SkippedByKeyboardBypass
                or StartupGuardOutcome.TrippedSafetyFuse)
            {
                _logger?.LogInfo("App", $"Startup flow completed ({result.Outcome}); exiting cleanly.");
                _ = Dispatcher.InvokeAsync(() => Shutdown(0), DispatcherPriority.Background);
            }
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(_crashLogPath))
            {
                CrashLogWriter.WriteAtomicCrashReport(_crashLogPath, "StartupFlow", ex);
            }

            _logger?.LogError("App", $"Startup tuning flow failed: {ex.Message}");
            _ = Dispatcher.InvokeAsync(() => Shutdown(0), DispatcherPriority.Background);
        }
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
        Exception? ex = e.ExceptionObject as Exception;
        string detail = e.ExceptionObject?.ToString() ?? "Unknown unhandled exception.";
        if (!string.IsNullOrWhiteSpace(_crashLogPath))
        {
            CrashLogWriter.WriteAtomicCrashReport(
                _crashLogPath,
                $"AppDomain.UnhandledException (terminating={e.IsTerminating})",
                ex,
                detail);
        }

        if (!e.IsTerminating)
        {
            _logger?.LogError("App", $"Unhandled domain exception: {detail}");
        }

        _gpuTuningService?.EnsureSafeShutdown();
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_crashLogPath))
        {
            CrashLogWriter.WriteAtomicCrashReport(_crashLogPath, "TaskScheduler.UnobservedTaskException", e.Exception);
        }

        _logger?.LogError("App", $"Unobserved task exception: {e.Exception}");
        e.SetObserved();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(_crashLogPath))
        {
            CrashLogWriter.WriteAtomicCrashReport(_crashLogPath, "DispatcherUnhandledException", args.Exception);
        }

        // Never swallow fatal or corrupted-state exceptions; restore Auto fans and allow clean crash reporting.
        if (CrashLogWriter.IsFatalOrCorruptedStateException(args.Exception))
        {
            _gpuTuningService?.EnsureSafeShutdown();
            args.Handled = false;
            return;
        }

        if (Interlocked.CompareExchange(ref _dispatcherErrorHandling, 1, 0) != 0)
        {
            args.Handled = true;
            return;
        }

        try
        {
            _logger?.LogError("App", $"Unhandled UI exception: {args.Exception}");
            args.Handled = true;
        }
        finally
        {
            Volatile.Write(ref _dispatcherErrorHandling, 0);
        }
    }
}
