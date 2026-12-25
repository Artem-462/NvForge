using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NvForge.Core.Abstractions;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using NvForge.Core.Tools;

namespace NvForge.UI.ViewModels;

public enum DriverStudioTab
{
    NvPurge = 0,
    CleanInstaller = 1,
    CacheCleaner = 2
}

/// <summary>
/// ViewModel for Driver Studio: NvPurge uninstaller, clean driver installer builder, and cache cleaner.
/// </summary>
public sealed partial class DriverStudioViewModel : ObservableObject, IDisposable
{
    private readonly NvPurgeService _purgeService;
    private readonly DriverStripperService _stripperService;
    private readonly CacheCleanerService _cacheService;
    private readonly INvidiaDriverCatalogService _catalogService;
    private readonly INvidiaDriverDownloadService _downloadService;
    private readonly ISevenZipProvisioningService? _sevenZipProvisioningService;
    private readonly AppSettingsService? _settingsService;
    private readonly IShellLauncher _shellLauncher;
    private readonly IBootModeProvider _bootModeProvider;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly ILocalizationService _localization;
    private readonly IDiagnosticLogger _logger;

    private NvPurgePlan? _lastPurgePlan;
    private DriverInstallerInspectionResult? _lastInspection;
    private int _initStarted;
    private GpuInfo? _detectedGpu;
    private WindowsSystemInfo? _detectedWindows;
    private CancellationTokenSource? _lookupCts;
    private CancellationTokenSource? _manualProductsCts;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _sevenZipCts;
    private bool _suppressSeriesChangedProductLoad;
    private string? _downloadStatusKey;
    private object[] _downloadStatusArgs = [];
    private string? _driverFinderStatusKey;
    private object[] _driverFinderStatusArgs = [];
    private string? _stripperStatusKey;
    private object[] _stripperStatusArgs = [];
    private string? _stripperBusyKey;
    private string? _driverFinderBusyKey;
    private string? _safeBootWarningKey;
    private bool _disposed;

    public event EventHandler? DriverLookupStateChanged;
    public event EventHandler? SetupInstallerExited;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNvPurgeTab))]
    [NotifyPropertyChangedFor(nameof(IsCleanInstallerTab))]
    [NotifyPropertyChangedFor(nameof(IsCacheCleanerTab))]
    private DriverStudioTab _activeTab = DriverStudioTab.NvPurge;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveMode))]
    [NotifyPropertyChangedFor(nameof(ShowNormalBootOverrideGate))]
    [NotifyPropertyChangedFor(nameof(ExecutePurgeButtonText))]
    [NotifyPropertyChangedFor(nameof(BuildCleanInstallerButtonText))]
    [NotifyPropertyChangedFor(nameof(CleanCachesButtonText))]
    [NotifyPropertyChangedFor(nameof(DownloadDriverButtonText))]
    [NotifyPropertyChangedFor(nameof(DownloadSevenZipButtonText))]
    private bool _isDryRunMode = true;

    // --- Tab A: NvPurge State ---
    [ObservableProperty]
    private bool _isPurgeBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BootModeBadgeText))]
    [NotifyPropertyChangedFor(nameof(IsSafeModeActive))]
    [NotifyPropertyChangedFor(nameof(IsNormalBootMode))]
    [NotifyPropertyChangedFor(nameof(ShowNormalBootOverrideGate))]
    private WindowsBootMode _currentBootMode = WindowsBootMode.Normal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AdminStatusText))]
    [NotifyPropertyChangedFor(nameof(IsNonAdmin))]
    private bool _isAdministrator;

    [ObservableProperty]
    private bool _unlockNormalModeOverride;

    [ObservableProperty]
    private bool _stepCreateRestorePoint = true;

    [ObservableProperty]
    private bool _stepExportRegistrySnapshot = true;

    [ObservableProperty]
    private bool _stepPauseWindowsUpdate = true;

    [ObservableProperty]
    private bool _stepRemoveServices = true;

    [ObservableProperty]
    private bool _stepRemoveScheduledTasks = true;

    [ObservableProperty]
    private bool _stepRemoveDriverPackages = true;

    [ObservableProperty]
    private bool _stepRemoveDirectories = true;

    [ObservableProperty]
    private bool _stepRemoveRegistryKeys = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WuPolicyStatusText))]
    private bool _isWuDriverPolicyPaused;

    [ObservableProperty]
    private string _purgeStatusMessage = string.Empty;

    [ObservableProperty]
    private bool _hasPurgeStatusMessage;

    [ObservableProperty]
    private bool _isPurgeStatusError;

    [ObservableProperty]
    private bool _showRebootRecommendation;

    [ObservableProperty]
    private string _purgeStepProgressText = string.Empty;

    [ObservableProperty]
    private bool _isSafeBootWarningVisible;

    [ObservableProperty]
    private bool _isSafeBootBitLockerDetected;

    [ObservableProperty]
    private string _safeBootWarningMessage = string.Empty;

    // --- Tab B: Clean Driver Installer State ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstallerSelected))]
    [NotifyPropertyChangedFor(nameof(CanInspectInstaller))]
    [NotifyCanExecuteChangedFor(nameof(InspectInstallerCommand))]
    private string _selectedInstallerPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSevenZipMissing))]
    [NotifyPropertyChangedFor(nameof(SevenZipStatusText))]
    private string _sevenZipPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSevenZipMissing))]
    [NotifyPropertyChangedFor(nameof(SevenZipStatusText))]
    private bool _isSevenZipDetected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotDownloadingSevenZip))]
    private bool _isDownloadingSevenZip;

    [ObservableProperty]
    private double _sevenZipDownloadProgressPercent;

    [ObservableProperty]
    private string _sevenZipDownloadProgressText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInspectInstaller))]
    [NotifyPropertyChangedFor(nameof(BuildCleanInstallerButtonText))]
    [NotifyCanExecuteChangedFor(nameof(InspectInstallerCommand))]
    private bool _isStripperBusy;

    [ObservableProperty]
    private string _stripperBusyText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLaunchSetupExe))]
    private bool _isLaunchingSetup;

    [ObservableProperty]
    private bool _hasInspectedInstaller;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LaunchSetupButtonText))]
    private bool _useCleanInstallFlag = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSanitizedCfgPreview))]
    private string _sanitizedSetupCfgPreview = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBuiltOutput))]
    [NotifyPropertyChangedFor(nameof(CanOpenBuiltOutputFolder))]
    private string _builtOutputDirectory = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLaunchSetupExe))]
    private string _builtSetupExePath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLaunchSetupExe))]
    [NotifyPropertyChangedFor(nameof(CanOpenBuiltOutputFolder))]
    private bool _lastBuildWasLive;

    [ObservableProperty]
    private string _stripperStatusMessage = string.Empty;

    [ObservableProperty]
    private bool _hasStripperStatusMessage;

    [ObservableProperty]
    private bool _isStripperStatusError;

    // --- Tab B: Official NVIDIA Driver Finder & Downloader State ---
    [ObservableProperty]
    private NvidiaDriverChannel _selectedDriverChannel = NvidiaDriverChannel.GameReady;

    [ObservableProperty]
    private bool _isCheckingDriverUpdates;

    [ObservableProperty]
    private string _driverFinderBusyText = string.Empty;

    [ObservableProperty]
    private bool _isManualSelectionExpanded;

    [ObservableProperty]
    private bool _isLoadingManualCatalog;

    [ObservableProperty]
    private NvidiaCatalogEntry? _selectedManualSeries;

    [ObservableProperty]
    private NvidiaCatalogEntry? _selectedManualProduct;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDriverLookupResult))]
    [NotifyPropertyChangedFor(nameof(IsDriverUpdateAvailable))]
    [NotifyPropertyChangedFor(nameof(IsDriverUpToDate))]
    [NotifyPropertyChangedFor(nameof(HasReleaseNotesUrl))]
    [NotifyPropertyChangedFor(nameof(DriverLookupComparisonText))]
    [NotifyPropertyChangedFor(nameof(DriverLookupVersionDisplay))]
    [NotifyPropertyChangedFor(nameof(DriverLookupDateDisplay))]
    [NotifyPropertyChangedFor(nameof(DriverLookupSizeDisplay))]
    [NotifyPropertyChangedFor(nameof(DriverLookupHostDisplay))]
    [NotifyPropertyChangedFor(nameof(DriverLookupBadgesDisplay))]
    [NotifyPropertyChangedFor(nameof(ShowAnalyzeDownloadedInstallerButton))]
    private DriverLookupResult? _latestDriverLookup;

    [ObservableProperty]
    private bool _hasDriverLookupError;

    [ObservableProperty]
    private string _driverFinderStatusMessage = string.Empty;

    [ObservableProperty]
    private bool _isDownloadingDriver;

    [ObservableProperty]
    private double _downloadProgressPercent;

    [ObservableProperty]
    private string _downloadProgressText = string.Empty;

    [ObservableProperty]
    private bool _hasDownloadStatusMessage;

    [ObservableProperty]
    private string _downloadStatusMessage = string.Empty;

    [ObservableProperty]
    private bool _isDownloadStatusError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAnalyzeDownloadedInstallerButton))]
    private bool _hasDownloadedInstallerReady;

    [ObservableProperty]
    private string _downloadedInstallerPath = string.Empty;

    // --- Tab C: Cache Cleaner State ---
    [ObservableProperty]
    private bool _isCacheBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TotalCacheFileCountDisplay))]
    private int _totalCacheFileCount;

    [ObservableProperty]
    private string _totalCacheSizeDisplay = "0 B";

    [ObservableProperty]
    private string _cacheStatusMessage = string.Empty;

    [ObservableProperty]
    private bool _hasCacheStatusMessage;

    [ObservableProperty]
    private bool _isCacheStatusError;

    public DriverStudioViewModel(
        NvPurgeService purgeService,
        DriverStripperService stripperService,
        CacheCleanerService cacheService,
        INvidiaDriverCatalogService catalogService,
        INvidiaDriverDownloadService downloadService,
        IShellLauncher shellLauncher,
        IBootModeProvider bootModeProvider,
        IPrivilegeChecker privilegeChecker,
        ILocalizationService localization,
        IDiagnosticLogger logger,
        ISevenZipProvisioningService? sevenZipProvisioningService = null,
        AppSettingsService? settingsService = null)
    {
        _purgeService = purgeService ?? throw new ArgumentNullException(nameof(purgeService));
        _stripperService = stripperService ?? throw new ArgumentNullException(nameof(stripperService));
        _cacheService = cacheService ?? throw new ArgumentNullException(nameof(cacheService));
        _catalogService = catalogService ?? throw new ArgumentNullException(nameof(catalogService));
        _downloadService = downloadService ?? throw new ArgumentNullException(nameof(downloadService));
        _shellLauncher = shellLauncher ?? throw new ArgumentNullException(nameof(shellLauncher));
        _bootModeProvider = bootModeProvider ?? throw new ArgumentNullException(nameof(bootModeProvider));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sevenZipProvisioningService = sevenZipProvisioningService;
        _settingsService = settingsService;

        DriverChannelOptions =
        [
            new SelectableDriverChannelOption(NvidiaDriverChannel.GameReady, _localization, "DriverFinder_ChannelGameReady"),
            new SelectableDriverChannelOption(NvidiaDriverChannel.Studio, _localization, "DriverFinder_ChannelStudio")
        ];

        CurrentBootMode = _bootModeProvider.GetBootMode();
        IsAdministrator = _privilegeChecker.IsAdministrator();
        _localization.LanguageChanged += OnLocalizationLanguageChanged;
    }

    public ObservableCollection<SelectablePurgeDriverPackage> PurgeDriverPackages { get; } = [];
    public ObservableCollection<SelectablePurgeService> PurgeServices { get; } = [];
    public ObservableCollection<SelectablePurgeTask> PurgeScheduledTasks { get; } = [];
    public ObservableCollection<SelectablePurgeDirectory> PurgeDirectories { get; } = [];
    public ObservableCollection<SelectablePurgeRegistryRoot> PurgeRegistryRoots { get; } = [];

    public ObservableCollection<SelectableStripperComponent> MandatoryComponents { get; } = [];
    public ObservableCollection<SelectableStripperComponent> OptionalComponents { get; } = [];
    public ObservableCollection<SelectableStripperComponent> AutoStrippedComponents { get; } = [];

    public ObservableCollection<SelectableCacheTarget> CacheTargets { get; } = [];
    public ObservableCollection<NvidiaCatalogEntry> ManualSeriesOptions { get; } = [];
    public ObservableCollection<NvidiaCatalogEntry> ManualProductOptions { get; } = [];
    public IReadOnlyList<SelectableDriverChannelOption> DriverChannelOptions { get; }

    public bool IsNvPurgeTab => ActiveTab == DriverStudioTab.NvPurge;
    public bool IsCleanInstallerTab => ActiveTab == DriverStudioTab.CleanInstaller;
    public bool IsCacheCleanerTab => ActiveTab == DriverStudioTab.CacheCleaner;

    public bool IsLiveMode => !IsDryRunMode;
    public bool IsSafeModeActive => CurrentBootMode != WindowsBootMode.Normal;
    public bool IsNormalBootMode => CurrentBootMode == WindowsBootMode.Normal;
    public bool ShowNormalBootOverrideGate => IsNormalBootMode && IsLiveMode;
    public bool IsNonAdmin => !IsAdministrator;
    public bool IsSevenZipMissing => !IsSevenZipDetected;
    public bool IsNotDownloadingSevenZip => !IsDownloadingSevenZip;
    public bool CanDownloadSevenZip => _sevenZipProvisioningService is not null;
    public bool HasInstallerSelected => !string.IsNullOrWhiteSpace(SelectedInstallerPath);
    public bool CanInspectInstaller => HasInstallerSelected && !IsStripperBusy;
    public bool HasSanitizedCfgPreview => !string.IsNullOrWhiteSpace(SanitizedSetupCfgPreview);
    public bool HasBuiltOutput => !string.IsNullOrWhiteSpace(BuiltOutputDirectory);
    public bool CanLaunchSetupExe => LastBuildWasLive && !string.IsNullOrWhiteSpace(BuiltSetupExePath) && !IsLaunchingSetup;
    public bool CanOpenBuiltOutputFolder => LastBuildWasLive && HasBuiltOutput;
    public bool HasDriverFinderBusyText => !string.IsNullOrWhiteSpace(DriverFinderBusyText);

    public string LaunchSetupButtonText => UseCleanInstallFlag
        ? _localization.Format("Stripper_LaunchSetupWithFlagFormat", "-clean")
        : _localization.GetString("Stripper_LaunchSetupButton");

    public bool HasPurgeDrivers => PurgeDriverPackages.Count > 0;
    public bool HasPurgeServices => PurgeServices.Count > 0;
    public bool HasPurgeTasks => PurgeScheduledTasks.Count > 0;
    public bool HasPurgeDirectories => PurgeDirectories.Count > 0;
    public bool HasPurgeRegistry => PurgeRegistryRoots.Count > 0;
    public bool HasPurgePlan => _lastPurgePlan is not null;

    public string BootModeBadgeText => CurrentBootMode switch
    {
        WindowsBootMode.SafeMode => _localization.GetString("NvPurge_BootSafe"),
        WindowsBootMode.SafeModeWithNetwork => _localization.GetString("NvPurge_BootSafeNetwork"),
        _ => _localization.GetString("NvPurge_BootNormal")
    };

    public string AdminStatusText => IsAdministrator
        ? _localization.GetString("NvPurge_AdminYes")
        : _localization.GetString("NvPurge_AdminNo");

    public string WuPolicyStatusText => IsWuDriverPolicyPaused
        ? _localization.GetString("NvPurge_WuPaused")
        : _localization.GetString("NvPurge_WuDefault");

    public string ExecutePurgeButtonText => IsDryRunMode
        ? _localization.GetString("NvPurge_ExecuteDryRunButton")
        : _localization.GetString("NvPurge_ExecuteLiveButton");

    public string BuildCleanInstallerButtonText => IsStripperBusy
        ? _localization.GetString("Stripper_BuildingButton")
        : (IsDryRunMode
            ? _localization.GetString("Stripper_BuildDryRunButton")
            : _localization.GetString("Stripper_BuildLiveButton"));

    public string CleanCachesButtonText => IsDryRunMode
        ? _localization.GetString("Cache_CleanDryRunButton")
        : _localization.GetString("Cache_CleanLiveButton");

    public string SevenZipStatusText => IsSevenZipDetected
        ? _localization.Format("Stripper_SevenZipFound", SevenZipPath)
        : _localization.GetString("Stripper_SevenZipMissing");

    public string DownloadSevenZipButtonText => IsDryRunMode
        ? _localization.GetString("Stripper_DownloadSevenZipDryRunButton")
        : _localization.GetString("Stripper_DownloadSevenZipButton");

    public string TotalCacheFileCountDisplay =>
        _localization.Format("Cache_TotalFilesFormat", TotalCacheFileCount);

    public bool HasDriverLookupResult => LatestDriverLookup is { Succeeded: true };
    public bool IsDriverUpdateAvailable => LatestDriverLookup is { Succeeded: true, IsUpdateAvailable: true };
    public bool IsDriverUpToDate => LatestDriverLookup is { Succeeded: true, IsUpToDate: true };
    public bool HasReleaseNotesUrl => LatestDriverLookup is { Succeeded: true } &&
                                      !string.IsNullOrWhiteSpace(LatestDriverLookup.ReleaseNotesUrl);

    public bool ShowAnalyzeDownloadedInstallerButton =>
        HasDownloadedInstallerReady &&
        !string.IsNullOrWhiteSpace(DownloadedInstallerPath) &&
        !IsDownloadingDriver;

    public string DownloadDriverButtonText => IsDryRunMode
        ? _localization.GetString("DriverFinder_DownloadDryRunButton")
        : _localization.GetString("DriverFinder_DownloadLiveButton");

    public string DriverLookupVersionDisplay => LatestDriverLookup is { Succeeded: true }
        ? LatestDriverLookup.LatestVersion
        : "--";

    public string DriverLookupDateDisplay => LatestDriverLookup is { Succeeded: true } &&
                                             !string.IsNullOrWhiteSpace(LatestDriverLookup.ReleaseDate)
        ? LatestDriverLookup.ReleaseDate
        : "--";

    public string DriverLookupSizeDisplay => LatestDriverLookup is { Succeeded: true } &&
                                             !string.IsNullOrWhiteSpace(LatestDriverLookup.FileSizeDisplay)
        ? LatestDriverLookup.FileSizeDisplay
        : "--";

    public string DriverLookupHostDisplay => LatestDriverLookup is { Succeeded: true }
        ? LatestDriverLookup.DownloadHost
        : "--";

    public string DriverLookupBadgesDisplay
    {
        get
        {
            if (LatestDriverLookup is not { Succeeded: true } lookup)
            {
                return string.Empty;
            }

            var tags = new List<string>
            {
                lookup.Channel == NvidiaDriverChannel.Studio
                    ? _localization.GetString("DriverFinder_ChannelStudio")
                    : _localization.GetString("DriverFinder_ChannelGameReady")
            };

            if (lookup.IsWhql)
            {
                tags.Add("WHQL");
            }

            if (lookup.IsDch)
            {
                tags.Add("DCH");
            }

            return string.Join(" | ", tags);
        }
    }

    public string DriverLookupComparisonText
    {
        get
        {
            if (LatestDriverLookup is not { Succeeded: true } lookup)
            {
                return string.Empty;
            }

            return lookup.ComparisonStatus switch
            {
                DriverComparisonStatus.UpdateAvailable =>
                    _localization.Format("DriverFinder_StatusUpdateAvailable", lookup.InstalledVersion, lookup.LatestVersion),
                DriverComparisonStatus.UpToDate =>
                    _localization.Format("DriverFinder_StatusUpToDate", lookup.LatestVersion),
                _ =>
                    _localization.Format("DriverFinder_StatusLatestUnknownInstalled", lookup.LatestVersion)
            };
        }
    }

    /// <summary>
    /// Stores detected local GPU and OS metadata without performing any network calls
    /// and updates or clears any stale driver comparison badge immediately.
    /// </summary>
    public void UpdateSystemContext(GpuInfo? gpu, WindowsSystemInfo? windows)
    {
        string? previousGpuName = _detectedGpu?.Name;
        _detectedGpu = gpu;
        _detectedWindows = windows;

        GpuArchitecture detectedArch = gpu is { IsDetected: true, IsNvidia: true }
            ? gpu.Architecture
            : GpuArchitecture.Unknown;

        foreach (SelectableStripperComponent opt in OptionalComponents)
        {
            opt.UpdateArchitecture(detectedArch);
        }

        if (LatestDriverLookup is { Succeeded: true } existing)
        {
            bool gpuMissingOrChanged =
                gpu is null ||
                !gpu.IsDetected ||
                !gpu.IsNvidia ||
                (!string.IsNullOrWhiteSpace(previousGpuName) &&
                 !string.Equals(previousGpuName, gpu.Name, StringComparison.OrdinalIgnoreCase));

            if (gpuMissingOrChanged)
            {
                LatestDriverLookup = null;
                HasDriverLookupError = false;
                ClearDriverFinderStatus();
                RaiseDriverLookupStateChanged();
            }
            else
            {
                string rawInstalled = !string.IsNullOrWhiteSpace(gpu!.FormattedDriverVersion) &&
                                      !string.Equals(gpu.FormattedDriverVersion, "Unknown", StringComparison.OrdinalIgnoreCase) &&
                                      !string.Equals(gpu.FormattedDriverVersion, "N/A", StringComparison.OrdinalIgnoreCase)
                    ? gpu.FormattedDriverVersion
                    : gpu.RawDriverVersion;

                string resolvedInstalled = NvidiaCatalogMatcher.ResolveInstalledVersionString(rawInstalled);
                if (!string.Equals(resolvedInstalled, existing.InstalledVersion, StringComparison.OrdinalIgnoreCase))
                {
                    (DriverComparisonStatus cmpStatus, string cmpSummary) =
                        NvidiaCatalogMatcher.EvaluateComparison(resolvedInstalled, existing.LatestVersion);
                    LatestDriverLookup = existing with
                    {
                        InstalledVersion = resolvedInstalled,
                        ComparisonStatus = cmpStatus,
                        ComparisonSummary = cmpSummary
                    };
                    RaiseDriverLookupStateChanged();
                }
            }
        }
    }

    [RelayCommand]
    private void SelectTab(DriverStudioTab tab)
    {
        ActiveTab = tab;
    }

    [RelayCommand]
    private async Task InitializeReadOnlyIfNeededAsync()
    {
        if (Interlocked.CompareExchange(ref _initStarted, 1, 0) != 0)
        {
            return;
        }

        Task sevenZipTask = RefreshSevenZipDetectionAsync();
        Task wuTask = RefreshWuPolicyStatusAsync();
        Task purgeTask = ScanPurgePlanAsync();
        Task cacheTask = ScanCachesAsync();
        await Task.WhenAll(sevenZipTask, wuTask, purgeTask, cacheTask);
    }

    [RelayCommand]
    private async Task ScanPurgePlanAsync()
    {
        if (IsPurgeBusy)
        {
            return;
        }

        IsPurgeBusy = true;
        HasPurgeStatusMessage = false;
        IsPurgeStatusError = false;
        PurgeStatusMessage = string.Empty;
        ShowRebootRecommendation = false;
        PurgeStepProgressText = string.Empty;

        try
        {
            NvPurgePlan plan = await _purgeService.ScanPurgePlanAsync();
            _lastPurgePlan = plan;

            CurrentBootMode = plan.BootMode;
            IsAdministrator = plan.IsAdministrator;
            IsWuDriverPolicyPaused = plan.WindowsUpdatePolicy.IsPaused;

            PurgeDriverPackages.Clear();
            foreach (PurgeDriverPackageItem item in plan.DriverPackages)
            {
                PurgeDriverPackages.Add(new SelectablePurgeDriverPackage(item));
            }

            PurgeServices.Clear();
            foreach (PurgeServiceItem item in plan.Services)
            {
                PurgeServices.Add(new SelectablePurgeService(item, _localization));
            }

            PurgeScheduledTasks.Clear();
            foreach (PurgeScheduledTaskItem item in plan.ScheduledTasks)
            {
                PurgeScheduledTasks.Add(new SelectablePurgeTask(item));
            }

            PurgeDirectories.Clear();
            foreach (PurgeDirectoryItem item in plan.Directories)
            {
                PurgeDirectories.Add(new SelectablePurgeDirectory(item));
            }

            PurgeRegistryRoots.Clear();
            foreach (PurgeRegistryRootItem item in plan.RegistryRoots)
            {
                PurgeRegistryRoots.Add(new SelectablePurgeRegistryRoot(item));
            }

            NotifyPurgeCollectionFlags();
            PurgeStatusMessage = _localization.Format(
                "NvPurge_ScanSummary",
                plan.DriverPackages.Count,
                plan.Services.Count,
                plan.ScheduledTasks.Count,
                plan.Directories.Count,
                plan.RegistryRoots.Count);
            HasPurgeStatusMessage = true;
            IsPurgeStatusError = false;
        }
        catch (Exception ex)
        {
            PurgeStatusMessage = ex.Message;
            HasPurgeStatusMessage = true;
            IsPurgeStatusError = true;
            _logger.LogError("NvPurge", $"Scan failed: {ex.Message}");
        }
        finally
        {
            IsPurgeBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExecutePurgeAsync()
    {
        if (IsPurgeBusy)
        {
            return;
        }

        if (_lastPurgePlan is null)
        {
            await ScanPurgePlanAsync();
        }

        if (_lastPurgePlan is null)
        {
            return;
        }

        IsPurgeBusy = true;
        HasPurgeStatusMessage = false;
        IsPurgeStatusError = false;
        PurgeStatusMessage = string.Empty;
        ShowRebootRecommendation = false;
        PurgeStepProgressText = string.Empty;

        try
        {
            var effectivePlan = new NvPurgePlan(
                _lastPurgePlan.ScannedAtUtc,
                _lastPurgePlan.BootMode,
                _lastPurgePlan.IsAdministrator,
                _lastPurgePlan.WindowsUpdatePolicy,
                PurgeDriverPackages.Select(x => x.Model with { IsSelected = x.IsSelected }).ToList(),
                PurgeServices.Select(x => x.Model with { IsSelected = x.IsSelected }).ToList(),
                PurgeScheduledTasks.Select(x => x.Model with { IsSelected = x.IsSelected }).ToList(),
                PurgeDirectories.Select(x => x.Model with { IsSelected = x.IsSelected }).ToList(),
                PurgeRegistryRoots.Select(x => x.Model with { IsSelected = x.IsSelected }).ToList());

            var options = new NvPurgeExecutionOptions
            {
                IsDryRun = IsDryRunMode,
                UnlockNormalModeOverride = UnlockNormalModeOverride,
                CreateRestorePoint = StepCreateRestorePoint,
                ExportRegistrySnapshot = StepExportRegistrySnapshot,
                PauseWindowsUpdateDrivers = StepPauseWindowsUpdate,
                RemoveServices = StepRemoveServices,
                RemoveScheduledTasks = StepRemoveScheduledTasks,
                RemoveDriverPackages = StepRemoveDriverPackages,
                RemoveDirectories = StepRemoveDirectories,
                RemoveRegistryKeys = StepRemoveRegistryKeys
            };

            var progress = new Progress<PurgeStepProgress>(step =>
            {
                PurgeStepProgressText = $"[{step.StepNumber}/{step.TotalSteps}] {step.StepName}: {step.Detail}";
            });

            NvPurgeExecutionResult result = await _purgeService.ExecutePurgeAsync(effectivePlan, options, progress);
            await RefreshWuPolicyStatusAsync();

            if (result.Blocked)
            {
                PurgeStatusMessage = result.BlockReason switch
                {
                    PurgeBlockReason.NormalBootModeBlocked => _localization.GetString("NvPurge_BlockedNormalBoot"),
                    PurgeBlockReason.AdministratorRequired => _localization.GetString("NvPurge_BlockedAdmin"),
                    _ => result.BlockMessage
                };
                HasPurgeStatusMessage = true;
                IsPurgeStatusError = true;
                return;
            }

            if (result.WasDryRun)
            {
                PurgeStatusMessage = _localization.GetString("NvPurge_DryRunComplete");
                HasPurgeStatusMessage = true;
                IsPurgeStatusError = false;
            }
            else
            {
                PurgeStatusMessage = _localization.Format(
                    "NvPurge_LiveComplete",
                    result.DriverPackagesRemoved,
                    result.ServicesDeleted,
                    result.FilesDeleted,
                    result.FilesSkipped,
                    result.RegistryKeysDeleted);
                HasPurgeStatusMessage = true;
                IsPurgeStatusError = result.ErrorsCount > 0;
                ShowRebootRecommendation = result.RebootRecommended;
            }
        }
        catch (Exception ex)
        {
            PurgeStatusMessage = ex.Message;
            HasPurgeStatusMessage = true;
            IsPurgeStatusError = true;
            _logger.LogError("NvPurge", $"Execution failed: {ex.Message}");
        }
        finally
        {
            IsPurgeBusy = false;
            PurgeStepProgressText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task RestoreWindowsUpdatePolicyAsync()
    {
        bool ok = await _purgeService.RestoreWindowsUpdateDriverPolicyAsync(IsDryRunMode);
        await RefreshWuPolicyStatusAsync();

        PurgeStatusMessage = ok
            ? (IsDryRunMode
                ? _localization.GetString("NvPurge_WuRestoreDryRun")
                : _localization.GetString("NvPurge_WuRestoreSuccess"))
            : _localization.GetString("NvPurge_BlockedAdmin");
        HasPurgeStatusMessage = true;
        IsPurgeStatusError = !ok;
    }

    [RelayCommand]
    private void OpenMsconfig()
    {
        bool launched = _shellLauncher.LaunchProcess(
            WindowsSystemPaths.MsConfig,
            Array.Empty<string>(),
            runAsAdmin: true);
        if (launched)
        {
            _logger.LogInfo("NvPurge", "Opened System Configuration (msconfig.exe) for Safe Boot setup.");
        }
        else
        {
            _logger.LogWarning("NvPurge", "Unable to launch msconfig.exe.");
        }
    }

    [RelayCommand]
    private async Task EnableSafeModeBootAsync()
    {
        BitLockerStatusInfo bitLocker = await _purgeService.CheckSystemDriveBitLockerStatusAsync();
        IsSafeBootBitLockerDetected = bitLocker.ProtectionState == BitLockerProtectionState.On;
        _safeBootWarningKey = bitLocker.ProtectionState switch
        {
            BitLockerProtectionState.On => "NvPurge_SafeBootWarnBody_BitLockerOn",
            BitLockerProtectionState.Off => "NvPurge_SafeBootWarnBody_BitLockerOff",
            _ => "NvPurge_SafeBootWarnBody_BitLockerUnknown"
        };
        SafeBootWarningMessage = _localization.GetString(_safeBootWarningKey);
        IsSafeBootWarningVisible = true;
    }

    [RelayCommand]
    private async Task ConfirmEnableSafeModeBootAsync()
    {
        IsSafeBootWarningVisible = false;
        _safeBootWarningKey = null;

        bool ok = await _purgeService.ConfigureSafeModeBootAsync(enableSafeMode: true, IsDryRunMode);
        PurgeStatusMessage = ok
            ? (IsDryRunMode
                ? _localization.GetString("NvPurge_SafeBootDryRun")
                : _localization.GetString("NvPurge_SafeBootEnabled"))
            : _localization.GetString("NvPurge_BlockedAdmin");
        HasPurgeStatusMessage = true;
        IsPurgeStatusError = !ok;
    }

    [RelayCommand]
    private void CancelSafeModeBootPrompt()
    {
        IsSafeBootWarningVisible = false;
        IsSafeBootBitLockerDetected = false;
        _safeBootWarningKey = null;
        SafeBootWarningMessage = string.Empty;
    }

    [RelayCommand]
    private async Task DisableSafeModeBootAsync()
    {
        bool ok = await _purgeService.ConfigureSafeModeBootAsync(enableSafeMode: false, IsDryRunMode);
        PurgeStatusMessage = ok
            ? (IsDryRunMode
                ? _localization.GetString("NvPurge_SafeBootDryRun")
                : _localization.GetString("NvPurge_SafeBootDisabled"))
            : _localization.GetString("NvPurge_BlockedAdmin");
        HasPurgeStatusMessage = true;
        IsPurgeStatusError = !ok;
    }

    [RelayCommand]
    private async Task BrowseInstallerAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "NVIDIA Driver Installer (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() == true)
        {
            SelectedInstallerPath = dialog.FileName;
            await InspectInstallerAsync();
        }
    }

    [RelayCommand]
    private void BrowseSevenZip()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "7-Zip CLI (7z.exe;7za.exe)|7z.exe;7za.exe|Executable (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() == true)
        {
            (bool valid, string? error) = DriverStripperService.ValidateSevenZipPath(dialog.FileName);
            if (!valid)
            {
                IsSevenZipDetected = false;
                SetStripperRawStatus(error ?? "Invalid 7-Zip executable path.", isError: true);
                _logger.LogError("DriverStripper", $"[SECURITY] Rejected 7-Zip selection '{dialog.FileName}': {error}");
                return;
            }

            SevenZipPath = dialog.FileName.Trim();
            IsSevenZipDetected = true;
            SaveSevenZipPathSetting(SevenZipPath);
            _logger.LogInfo("DriverStripper", $"Selected 7-Zip executable: '{SevenZipPath}'.");
        }
    }

    [RelayCommand]
    private async Task DownloadSevenZipAsync()
    {
        if (IsDownloadingSevenZip || _sevenZipProvisioningService is null)
        {
            return;
        }

        _sevenZipCts?.Cancel();
        _sevenZipCts?.Dispose();
        _sevenZipCts = new CancellationTokenSource();
        CancellationToken ct = _sevenZipCts.Token;

        IsDownloadingSevenZip = true;
        SevenZipDownloadProgressPercent = 0;
        SevenZipDownloadProgressText = _localization.GetString("ToolDl_StageDownloading");

        try
        {
            var progress = new Progress<ToolDownloadProgress>(p =>
            {
                SevenZipDownloadProgressPercent = p.Percentage;
                string stageText = p.Stage switch
                {
                    "verifying" => _localization.GetString("ToolDl_StageVerifying"),
                    "extracting" => _localization.GetString("ToolDl_StageExtracting"),
                    _ => _localization.GetString("ToolDl_StageDownloading")
                };
                SevenZipDownloadProgressText = p.TotalBytes is > 0
                    ? $"{stageText} ({p.Percentage:F0}%)"
                    : stageText;
            });

            ToolProvisioningResult result = await _sevenZipProvisioningService
                .ProvisionAsync(IsDryRunMode, progress, ct);

            if (result.WasDryRun)
            {
                SetStripperStatus("ToolDl_SevenZipDryRunSuccess", isError: false, result.Version, result.ExecutablePath);
                return;
            }

            if (result.WasCancelled)
            {
                SetStripperStatus("ToolDl_Cancelled", isError: false);
                return;
            }

            if (!result.Succeeded)
            {
                if (!string.IsNullOrWhiteSpace(result.ErrorLocalizationKey))
                {
                    SetStripperStatus(result.ErrorLocalizationKey, isError: true);
                }
                else
                {
                    SetStripperRawStatus(result.ErrorMessage, isError: true);
                }

                return;
            }

            SevenZipPath = result.ExecutablePath;
            IsSevenZipDetected = true;
            SaveSevenZipPathSetting(SevenZipPath);
            SetStripperStatus("ToolDl_SevenZipLiveSuccess", isError: false, result.Version, result.ExecutablePath);
        }
        catch (OperationCanceledException)
        {
            SetStripperStatus("ToolDl_Cancelled", isError: false);
        }
        catch (Exception ex)
        {
            SetStripperRawStatus(ex.Message, isError: true);
            _logger.LogError("ToolProvisioning.7Zip", $"Unexpected error: {ex.Message}");
        }
        finally
        {
            IsDownloadingSevenZip = false;
            SevenZipDownloadProgressPercent = 0;
            SevenZipDownloadProgressText = string.Empty;
        }
    }

    [RelayCommand]
    private void CancelSevenZipDownload()
    {
        _sevenZipCts?.Cancel();
    }

    [RelayCommand]
    private void OpenSevenZipWebsite()
    {
        _shellLauncher.OpenUrl("https://www.7-zip.org/");
    }

    [RelayCommand(CanExecute = nameof(CanInspectInstaller))]
    private async Task InspectInstallerAsync()
    {
        if (IsStripperBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(SelectedInstallerPath))
        {
            return;
        }

        if (!IsSevenZipDetected || string.IsNullOrWhiteSpace(SevenZipPath))
        {
            await RefreshSevenZipDetectionAsync();
        }

        IsStripperBusy = true;
        SetStripperBusyText("Stripper_BusyInspecting");
        HasStripperStatusMessage = false;
        IsStripperStatusError = false;
        BuiltOutputDirectory = string.Empty;
        BuiltSetupExePath = string.Empty;
        LastBuildWasLive = false;

        try
        {
            string installerPath = SelectedInstallerPath;
            string sevenZipExe = SevenZipPath;
            DriverInstallerInspectionResult result = await Task.Run(() =>
                _stripperService.InspectInstallerAsync(installerPath, sevenZipExe));

            _lastInspection = result;
            MandatoryComponents.Clear();
            OptionalComponents.Clear();
            AutoStrippedComponents.Clear();

            if (!result.Succeeded)
            {
                HasInspectedInstaller = false;
                SanitizedSetupCfgPreview = string.Empty;
                SetStripperRawStatus(ErrorGuidanceResolver.ResolveFormatted(_localization, result.ErrorMessage), isError: true);
                return;
            }

            GpuArchitecture currentArch = _detectedGpu is { IsDetected: true, IsNvidia: true }
                ? _detectedGpu.Architecture
                : GpuArchitecture.Unknown;

            foreach (DriverStripperComponent comp in result.Components)
            {
                var wrapper = new SelectableStripperComponent(comp, _localization, currentArch, OnOptionalComponentSelectionChanged);
                switch (comp.Category)
                {
                    case StripperComponentCategory.Mandatory:
                        MandatoryComponents.Add(wrapper);
                        break;
                    case StripperComponentCategory.Optional:
                        OptionalComponents.Add(wrapper);
                        break;
                    case StripperComponentCategory.AutoStripped:
                        AutoStrippedComponents.Add(wrapper);
                        break;
                }
            }

            HasInspectedInstaller = true;
            UpdateSanitizedSetupCfgPreview();

            SetStripperStatus(
                "Stripper_InspectionSuccess",
                isError: false,
                MandatoryComponents.Count,
                OptionalComponents.Count,
                AutoStrippedComponents.Count);
        }
        catch (Exception ex)
        {
            SetStripperRawStatus(ErrorGuidanceResolver.ResolveFormatted(_localization, ex.Message, exception: ex), isError: true);
            _logger.LogError("DriverStripper", $"Installer inspection failed: {ex.Message}");
        }
        finally
        {
            ClearStripperBusyText();
            IsStripperBusy = false;
        }
    }

    [RelayCommand]
    private async Task BuildCleanInstallerAsync()
    {
        if (IsStripperBusy || _lastInspection is null || !_lastInspection.Succeeded)
        {
            return;
        }

        IsStripperBusy = true;
        SetStripperBusyText("Stripper_BusyBuilding");
        HasStripperStatusMessage = false;
        IsStripperStatusError = false;
        BuiltOutputDirectory = string.Empty;
        BuiltSetupExePath = string.Empty;
        LastBuildWasLive = false;

        try
        {
            List<DriverStripperComponent> allComponents = MandatoryComponents
                .Concat(OptionalComponents)
                .Concat(AutoStrippedComponents)
                .Select(x =>
                {
                    x.Model.IsSelected = x.IsSelected;
                    return x.Model;
                })
                .ToList();

            var request = new DriverStripperBuildRequest
            {
                InstallerExePath = _lastInspection.InstallerExePath,
                SevenZipPath = SevenZipPath,
                Components = allComponents,
                RootFiles = _lastInspection.RootFiles,
                RawSetupCfgXml = _lastInspection.RawSetupCfgXml,
                IsDryRun = IsDryRunMode
            };

            DriverStripperBuildResult buildResult = await Task.Run(() =>
                _stripperService.BuildCleanInstallerAsync(request));
            if (!buildResult.Succeeded)
            {
                SetStripperRawStatus(ErrorGuidanceResolver.ResolveFormatted(_localization, buildResult.ErrorMessage), isError: true);
                return;
            }

            BuiltOutputDirectory = buildResult.OutputDirectory;
            BuiltSetupExePath = buildResult.SetupExePath;
            LastBuildWasLive = !buildResult.WasDryRun;

            if (!string.IsNullOrWhiteSpace(buildResult.SanitizedSetupCfgXml))
            {
                SanitizedSetupCfgPreview = buildResult.SanitizedSetupCfgXml;
            }

            SetStripperStatus(
                buildResult.WasDryRun ? "Stripper_BuildDryRunComplete" : "Stripper_BuildLiveComplete",
                isError: false,
                buildResult.OutputDirectory);
        }
        catch (Exception ex)
        {
            SetStripperRawStatus(ErrorGuidanceResolver.ResolveFormatted(_localization, ex.Message, exception: ex), isError: true);
            _logger.LogError("DriverStripper", $"Build failed: {ex.Message}");
        }
        finally
        {
            ClearStripperBusyText();
            IsStripperBusy = false;
        }
    }

    [RelayCommand]
    private async Task LaunchCleanSetupAsync()
    {
        if (!CanLaunchSetupExe)
        {
            return;
        }

        string setupExePath = BuiltSetupExePath;
        string outputDirectory = BuiltOutputDirectory;
        bool useCleanFlag = UseCleanInstallFlag;

        IsLaunchingSetup = true;
        SetStripperBusyText("Stripper_BusyVerifyingSetup");

        try
        {
            AuthenticodeVerificationResult sigCheck = await Task.Run(() =>
                _stripperService.VerifySetupExecutableSignature(setupExePath));
            if (!sigCheck.IsValid)
            {
                string msg = $"Blocked launching untrusted setup.exe: {sigCheck.FailureReason}";
                _logger.LogError("DriverStripper", $"[SECURITY] {msg}");
                SetStripperRawStatus(ErrorGuidanceResolver.ResolveFormatted(_localization, msg), isError: true);
                return;
            }

            ClearStripperBusyText();
            string[] args = useCleanFlag ? ["-clean"] : Array.Empty<string>();
            _logger.LogInfo("DriverStripper", $"Launching official NVIDIA setup.exe {(useCleanFlag ? "with -clean" : string.Empty)} from '{outputDirectory}'.");

            bool launched = await _shellLauncher.LaunchProcessAndWaitForExitAsync(
                setupExePath,
                args,
                workingDirectory: outputDirectory,
                runAsAdmin: true);

            if (launched)
            {
                _logger.LogInfo("DriverStripper", "NVIDIA setup.exe finished; triggering automatic diagnostics refresh.");
                SetupInstallerExited?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                _logger.LogWarning("DriverStripper", "User cancelled or failed to launch setup.exe.");
            }
        }
        catch (Exception ex)
        {
            SetStripperRawStatus(ErrorGuidanceResolver.ResolveFormatted(_localization, ex.Message, exception: ex), isError: true);
            _logger.LogError("DriverStripper", $"Failed to launch setup.exe: {ex.Message}");
        }
        finally
        {
            ClearStripperBusyText();
            IsLaunchingSetup = false;
        }
    }

    [RelayCommand]
    private void OpenOutputFolder()
    {
        if (!string.IsNullOrWhiteSpace(BuiltOutputDirectory))
        {
            _shellLauncher.OpenFolder(BuiltOutputDirectory);
        }
    }

    [RelayCommand]
    private async Task CheckLatestDriverAsync()
    {
        if (IsCheckingDriverUpdates)
        {
            return;
        }

        _lookupCts?.Cancel();
        _lookupCts?.Dispose();
        _lookupCts = new CancellationTokenSource();
        CancellationToken ct = _lookupCts.Token;

        IsCheckingDriverUpdates = true;
        HasDriverLookupError = false;
        ClearDriverFinderStatus();
        ClearDownloadStatus();
        HasDownloadedInstallerReady = false;
        DownloadedInstallerPath = string.Empty;
        RaiseDriverLookupStateChanged();

        try
        {
            bool useManual = IsManualSelectionExpanded &&
                             SelectedManualSeries is not null &&
                             SelectedManualProduct is not null;

            var request = new DriverLookupRequest
            {
                Gpu = _detectedGpu,
                Windows = _detectedWindows,
                Channel = SelectedDriverChannel,
                ManualSeriesId = useManual ? SelectedManualSeries!.Id : null,
                ManualSeriesName = useManual ? SelectedManualSeries!.Name : null,
                ManualProductId = useManual ? SelectedManualProduct!.Id : null,
                ManualProductName = useManual ? SelectedManualProduct!.Name : null
            };

            DriverLookupResult result = await _catalogService.LookupLatestDriverAsync(request, ct);
            LatestDriverLookup = result;

            if (!result.Succeeded)
            {
                HasDriverLookupError = true;
                if (result.RequiresManualSelection)
                {
                    SetDriverFinderStatus("DriverFinder_ErrorAutoMatchFailed");
                    IsManualSelectionExpanded = true;
                    await EnsureManualSeriesLoadedAsync(result.MatchedSeriesId, result.MatchedProductId, ct);
                }
                else if (result.NoDriverFoundForChannel)
                {
                    SetDriverFinderStatus(SelectedDriverChannel == NvidiaDriverChannel.Studio
                        ? "DriverFinder_ErrorNoStudioForGpu"
                        : "DriverFinder_ErrorNoDriverFound");
                }
                else
                {
                    switch (result.ErrorCode)
                    {
                        case "Timeout":
                            SetDriverFinderStatus("DriverFinder_ErrorTimeout");
                            break;
                        case "Offline":
                            SetDriverFinderStatus("DriverFinder_ErrorOffline");
                            break;
                        case "SecurityRejected":
                            SetDriverFinderStatus("DriverFinder_ErrorSecurityRejected");
                            break;
                        default:
                            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                            {
                                SetDriverFinderRawStatus(result.ErrorMessage);
                            }
                            else
                            {
                                SetDriverFinderStatus("DriverFinder_ErrorLookupFailed");
                            }

                            break;
                    }
                }

                return;
            }

            HasDriverLookupError = false;
            SetDriverFinderBusyText("DriverFinder_VerifyingCachedInstaller");
            string? existingInstaller = await _downloadService.FindExistingInstallerPathAsync(
                result.SuggestedFileName,
                cancellationToken: ct);
            if (!string.IsNullOrWhiteSpace(existingInstaller))
            {
                SelectedInstallerPath = existingInstaller;
                DownloadedInstallerPath = existingInstaller;
                HasDownloadedInstallerReady = true;
                SetDownloadStatus("DriverFinder_AlreadyDownloaded", isError: false, existingInstaller);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInfo("DriverCatalog", "Driver update check cancelled.");
        }
        catch (Exception ex)
        {
            HasDriverLookupError = true;
            SetDriverFinderRawStatus(ErrorGuidanceResolver.ResolveFormatted(_localization, ex.Message, exception: ex));
            _logger.LogError("DriverCatalog", $"Driver lookup failed: {ex.Message}");
        }
        finally
        {
            ClearDriverFinderBusyText();
            IsCheckingDriverUpdates = false;
            RaiseDriverLookupStateChanged();
        }
    }

    [RelayCommand]
    private async Task ToggleManualSelectionAsync()
    {
        IsManualSelectionExpanded = !IsManualSelectionExpanded;
        if (IsManualSelectionExpanded && (ManualSeriesOptions.Count == 0 || SelectedManualSeries is null))
        {
            await EnsureManualSeriesLoadedAsync(
                LatestDriverLookup?.MatchedSeriesId,
                LatestDriverLookup?.MatchedProductId,
                CancellationToken.None);
        }

        RaiseDriverLookupStateChanged();
    }

    partial void OnSelectedManualSeriesChanged(NvidiaCatalogEntry? value)
    {
        if (_suppressSeriesChangedProductLoad)
        {
            return;
        }

        _manualProductsCts?.Cancel();
        _manualProductsCts?.Dispose();
        _manualProductsCts = null;

        ManualProductOptions.Clear();
        SelectedManualProduct = null;

        if (value is null)
        {
            return;
        }

        _manualProductsCts = new CancellationTokenSource();
        _ = LoadManualProductsAsync(value.Id, preferredProductId: null, _manualProductsCts.Token);
    }

    [RelayCommand]
    private void OpenDriverReleaseNotes()
    {
        if (LatestDriverLookup is null || string.IsNullOrWhiteSpace(LatestDriverLookup.ReleaseNotesUrl))
        {
            return;
        }

        SecurityValidationResult check =
            NvidiaDownloadSecurityPolicy.ValidateReleaseNotesUrl(LatestDriverLookup.ReleaseNotesUrl);
        if (!check.IsValid || check.ValidatedUri is null)
        {
            _logger.LogWarning("DriverCatalog", $"[SECURITY] Blocked opening release notes URL '{LatestDriverLookup.ReleaseNotesUrl}'.");
            return;
        }

        _shellLauncher.OpenUrl(check.ValidatedUri.AbsoluteUri);
    }

    [RelayCommand]
    private async Task DownloadLatestDriverAsync()
    {
        if (IsDownloadingDriver || LatestDriverLookup is not { Succeeded: true } lookup)
        {
            return;
        }

        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        CancellationToken ct = _downloadCts.Token;

        IsDownloadingDriver = true;
        DownloadProgressPercent = 0;
        DownloadProgressText = string.Empty;
        ClearDownloadStatus();
        OnPropertyChanged(nameof(ShowAnalyzeDownloadedInstallerButton));

        try
        {
            var progress = new Progress<DriverDownloadProgress>(p =>
            {
                DownloadProgressPercent = p.Percentage;
                string downloadedText = ByteSizeFormatter.FormatDecimal(p.BytesDownloaded);
                string totalText = p.TotalBytes.HasValue
                    ? ByteSizeFormatter.FormatDecimal(p.TotalBytes.Value)
                    : "?";
                string etaText = p.EstimatedRemaining.HasValue
                    ? p.EstimatedRemaining.Value.ToString(@"mm\:ss", CultureInfo.InvariantCulture)
                    : "--:--";

                DownloadProgressText = _localization.Format(
                    "DriverFinder_DownloadProgressFormat",
                    p.Percentage.ToString("F1", CultureInfo.InvariantCulture),
                    downloadedText,
                    totalText,
                    p.SpeedMegabytesPerSecond.ToString("F1", CultureInfo.InvariantCulture),
                    etaText);
            });

            DriverDownloadResult result = await _downloadService.DownloadDriverAsync(
                lookup,
                IsDryRunMode,
                progress: progress,
                cancellationToken: ct);

            if (result.BlockedBySecurity)
            {
                SetDownloadStatus("DriverFinder_DownloadSecurityBlocked", isError: true, result.ErrorMessage ?? string.Empty);
                return;
            }

            if (result.WasCancelled)
            {
                SetDownloadStatus("DriverFinder_DownloadCancelled", isError: false);
                return;
            }

            if (!result.Succeeded)
            {
                SetDownloadStatus(
                    "DriverFinder_DownloadFailed",
                    isError: true,
                    ErrorGuidanceResolver.ResolveFormatted(_localization, result.ErrorMessage));
                return;
            }

            if (result.WasDryRun)
            {
                SetDownloadStatus(
                    "DriverFinder_DownloadDryRunComplete",
                    isError: false,
                    result.DownloadUrl,
                    result.TargetFilePath);
                return;
            }

            SelectedInstallerPath = result.TargetFilePath;
            DownloadedInstallerPath = result.TargetFilePath;
            HasDownloadedInstallerReady = true;
            SetDownloadStatus(
                result.AlreadyExisted ? "DriverFinder_AlreadyDownloaded" : "DriverFinder_DownloadComplete",
                isError: false,
                result.TargetFilePath);
        }
        catch (Exception ex)
        {
            SetDownloadStatus("DriverFinder_DownloadFailed", isError: true, ex.Message);
            _logger.LogError("DriverDownload", $"Unexpected download failure: {ex.Message}");
        }
        finally
        {
            IsDownloadingDriver = false;
            OnPropertyChanged(nameof(ShowAnalyzeDownloadedInstallerButton));
        }
    }

    [RelayCommand]
    private void CancelDriverDownload()
    {
        _downloadCts?.Cancel();
    }

    [RelayCommand]
    private void OpenDownloadsFolder()
    {
        string dir = _downloadService.GetDefaultDownloadsDirectory();
        if (!Directory.Exists(dir))
        {
            SetDownloadStatus("DriverFinder_DownloadsFolderMissing", isError: false, dir);
            return;
        }

        _shellLauncher.OpenFolder(dir);
    }

    [RelayCommand]
    private async Task ScanCachesAsync()
    {
        if (IsCacheBusy)
        {
            return;
        }

        IsCacheBusy = true;
        HasCacheStatusMessage = false;
        IsCacheStatusError = false;

        try
        {
            IReadOnlyList<CacheTargetInfo> scanned = await _cacheService.ScanCachesAsync();
            CacheTargets.Clear();
            foreach (CacheTargetInfo item in scanned)
            {
                CacheTargets.Add(new SelectableCacheTarget(item, _localization));
            }

            TotalCacheFileCount = scanned.Sum(c => c.FileCount);
            TotalCacheSizeDisplay = ByteSizeFormatter.FormatDetailed(scanned.Sum(c => c.TotalBytes));
        }
        catch (Exception ex)
        {
            CacheStatusMessage = ex.Message;
            HasCacheStatusMessage = true;
            IsCacheStatusError = true;
            _logger.LogError("CacheCleaner", $"Cache scan failed: {ex.Message}");
        }
        finally
        {
            IsCacheBusy = false;
        }
    }

    [RelayCommand]
    private async Task CleanCachesAsync()
    {
        if (IsCacheBusy)
        {
            return;
        }

        if (CacheTargets.Count == 0)
        {
            await ScanCachesAsync();
        }

        IsCacheBusy = true;

        try
        {
            List<CacheTargetInfo> models = CacheTargets.Select(c =>
            {
                c.Model.IsSelected = c.IsSelected;
                return c.Model;
            }).ToList();

            CacheCleanupSummary summary = await _cacheService.CleanSelectedCachesAsync(models, IsDryRunMode);

            if (summary.WasDryRun)
            {
                CacheStatusMessage = _localization.GetString("Cache_DryRunComplete");
                IsCacheStatusError = false;
            }
            else
            {
                CacheStatusMessage = _localization.Format(
                    "Cache_LiveComplete",
                    summary.TotalDeletedFiles,
                    summary.TotalFreedFormatted,
                    summary.TotalSkippedFiles,
                    summary.AdminSkippedTargets);
                IsCacheStatusError = summary.TotalFailedFiles > 0 || summary.RejectedTargets > 0;

                IReadOnlyList<CacheTargetInfo> refreshed = await _cacheService.ScanCachesAsync();
                Dictionary<CacheTargetKind, bool> selectionMap = CacheTargets.ToDictionary(c => c.Model.Kind, c => c.IsSelected);
                CacheTargets.Clear();
                foreach (CacheTargetInfo item in refreshed)
                {
                    if (selectionMap.TryGetValue(item.Kind, out bool wasSelected))
                    {
                        item.IsSelected = wasSelected;
                    }

                    CacheTargets.Add(new SelectableCacheTarget(item, _localization));
                }

                TotalCacheFileCount = refreshed.Sum(c => c.FileCount);
                TotalCacheSizeDisplay = ByteSizeFormatter.FormatDetailed(refreshed.Sum(c => c.TotalBytes));
            }

            HasCacheStatusMessage = true;
        }
        catch (Exception ex)
        {
            CacheStatusMessage = ex.Message;
            HasCacheStatusMessage = true;
            IsCacheStatusError = true;
            _logger.LogError("CacheCleaner", $"Cache cleanup failed: {ex.Message}");
        }
        finally
        {
            IsCacheBusy = false;
        }
    }

    public void RefreshLocalizedTexts()
    {
        OnPropertyChanged(nameof(BootModeBadgeText));
        OnPropertyChanged(nameof(AdminStatusText));
        OnPropertyChanged(nameof(WuPolicyStatusText));
        OnPropertyChanged(nameof(ExecutePurgeButtonText));
        OnPropertyChanged(nameof(BuildCleanInstallerButtonText));
        OnPropertyChanged(nameof(LaunchSetupButtonText));
        OnPropertyChanged(nameof(CleanCachesButtonText));
        OnPropertyChanged(nameof(SevenZipStatusText));
        OnPropertyChanged(nameof(DownloadSevenZipButtonText));
        OnPropertyChanged(nameof(TotalCacheFileCountDisplay));
        OnPropertyChanged(nameof(DownloadDriverButtonText));
        OnPropertyChanged(nameof(DriverLookupBadgesDisplay));
        OnPropertyChanged(nameof(DriverLookupComparisonText));

        foreach (SelectableDriverChannelOption option in DriverChannelOptions)
        {
            option.RefreshLocalizedName();
        }

        foreach (SelectablePurgeService service in PurgeServices)
        {
            service.RefreshLocalizedTexts();
        }

        foreach (SelectableStripperComponent opt in OptionalComponents)
        {
            opt.RefreshLocalizedTexts();
        }

        foreach (SelectableCacheTarget target in CacheTargets)
        {
            target.RefreshLocalizedName();
        }

        RefreshStatusBanners();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _localization.LanguageChanged -= OnLocalizationLanguageChanged;
        _lookupCts?.Cancel();
        _lookupCts?.Dispose();
        _manualProductsCts?.Cancel();
        _manualProductsCts?.Dispose();
        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _sevenZipCts?.Cancel();
        _sevenZipCts?.Dispose();
    }

    private void OnLocalizationLanguageChanged(object? sender, EventArgs e)
    {
        RefreshLocalizedTexts();
    }

    private void SetDownloadStatus(string key, bool isError, params object[] args)
    {
        _downloadStatusKey = key;
        _downloadStatusArgs = args;
        DownloadStatusMessage = args.Length > 0
            ? _localization.Format(key, args)
            : _localization.GetString(key);
        HasDownloadStatusMessage = true;
        IsDownloadStatusError = isError;
    }

    private void ClearDownloadStatus()
    {
        _downloadStatusKey = null;
        _downloadStatusArgs = [];
        DownloadStatusMessage = string.Empty;
        HasDownloadStatusMessage = false;
        IsDownloadStatusError = false;
    }

    private void SetDriverFinderStatus(string key, params object[] args)
    {
        _driverFinderStatusKey = key;
        _driverFinderStatusArgs = args;
        DriverFinderStatusMessage = args.Length > 0
            ? _localization.Format(key, args)
            : _localization.GetString(key);
    }

    private void SetDriverFinderRawStatus(string message)
    {
        _driverFinderStatusKey = null;
        _driverFinderStatusArgs = [];
        DriverFinderStatusMessage = message;
    }

    private void ClearDriverFinderStatus()
    {
        _driverFinderStatusKey = null;
        _driverFinderStatusArgs = [];
        DriverFinderStatusMessage = string.Empty;
    }

    private void RefreshStatusBanners()
    {
        if (HasDownloadStatusMessage && !string.IsNullOrWhiteSpace(_downloadStatusKey))
        {
            DownloadStatusMessage = _downloadStatusArgs.Length > 0
                ? _localization.Format(_downloadStatusKey, _downloadStatusArgs)
                : _localization.GetString(_downloadStatusKey);
        }

        if (!string.IsNullOrWhiteSpace(_driverFinderStatusKey))
        {
            DriverFinderStatusMessage = _driverFinderStatusArgs.Length > 0
                ? _localization.Format(_driverFinderStatusKey, _driverFinderStatusArgs)
                : _localization.GetString(_driverFinderStatusKey);
        }

        if (HasStripperStatusMessage && !string.IsNullOrWhiteSpace(_stripperStatusKey))
        {
            StripperStatusMessage = _stripperStatusArgs.Length > 0
                ? _localization.Format(_stripperStatusKey, _stripperStatusArgs)
                : _localization.GetString(_stripperStatusKey);
        }

        if (IsSafeBootWarningVisible && !string.IsNullOrWhiteSpace(_safeBootWarningKey))
        {
            SafeBootWarningMessage = _localization.GetString(_safeBootWarningKey);
        }

        if (!string.IsNullOrWhiteSpace(_stripperBusyKey))
        {
            StripperBusyText = _localization.GetString(_stripperBusyKey);
        }

        if (!string.IsNullOrWhiteSpace(_driverFinderBusyKey))
        {
            DriverFinderBusyText = _localization.GetString(_driverFinderBusyKey);
            OnPropertyChanged(nameof(HasDriverFinderBusyText));
        }
    }

    private void SetStripperBusyText(string key)
    {
        _stripperBusyKey = key;
        StripperBusyText = _localization.GetString(key);
    }

    private void ClearStripperBusyText()
    {
        _stripperBusyKey = null;
        StripperBusyText = string.Empty;
    }

    private void SetDriverFinderBusyText(string key)
    {
        _driverFinderBusyKey = key;
        DriverFinderBusyText = _localization.GetString(key);
        OnPropertyChanged(nameof(HasDriverFinderBusyText));
    }

    private void ClearDriverFinderBusyText()
    {
        _driverFinderBusyKey = null;
        DriverFinderBusyText = string.Empty;
        OnPropertyChanged(nameof(HasDriverFinderBusyText));
    }

    private void SetStripperStatus(string key, bool isError, params object[] args)
    {
        _stripperStatusKey = key;
        _stripperStatusArgs = args;
        StripperStatusMessage = args.Length > 0
            ? _localization.Format(key, args)
            : _localization.GetString(key);
        HasStripperStatusMessage = true;
        IsStripperStatusError = isError;
    }

    private void SetStripperRawStatus(string message, bool isError)
    {
        _stripperStatusKey = null;
        _stripperStatusArgs = [];
        StripperStatusMessage = message;
        HasStripperStatusMessage = !string.IsNullOrWhiteSpace(message);
        IsStripperStatusError = isError;
    }

    private void SaveSevenZipPathSetting(string path)
    {
        if (_settingsService is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            AppSettings current = _settingsService.Load();
            _settingsService.Save(current with { SchemaVersion = 1, SevenZipPath = path });
        });
    }

    private async Task EnsureManualSeriesLoadedAsync(
        int? preferredSeriesId,
        int? preferredProductId,
        CancellationToken cancellationToken)
    {
        if (ManualSeriesOptions.Count == 0)
        {
            IsLoadingManualCatalog = true;
            try
            {
                IReadOnlyList<NvidiaCatalogEntry> series =
                    await _catalogService.GetProductSeriesAsync(cancellationToken);

                ManualSeriesOptions.Clear();
                foreach (NvidiaCatalogEntry entry in series)
                {
                    ManualSeriesOptions.Add(entry);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("DriverCatalog", $"Unable to load NVIDIA GPU series list: {ex.Message}");
                return;
            }
            finally
            {
                IsLoadingManualCatalog = false;
            }
        }

        if (SelectedManualSeries is null && ManualSeriesOptions.Count > 0)
        {
            NvidiaCatalogEntry? match = preferredSeriesId is > 0
                ? ManualSeriesOptions.FirstOrDefault(s => s.Id == preferredSeriesId.Value)
                : null;

            if (match is null && _detectedGpu is { IsDetected: true, IsNvidia: true })
            {
                match = NvidiaCatalogMatcher.MatchSeries(_detectedGpu.Name, ManualSeriesOptions);
            }

            if (match is not null)
            {
                _manualProductsCts?.Cancel();
                _manualProductsCts?.Dispose();
                _manualProductsCts = null;

                _suppressSeriesChangedProductLoad = true;
                try
                {
                    SelectedManualSeries = match;
                }
                finally
                {
                    _suppressSeriesChangedProductLoad = false;
                }

                await LoadManualProductsAsync(match.Id, preferredProductId, cancellationToken);
            }
        }
    }

    private async Task LoadManualProductsAsync(
        int seriesId,
        int? preferredProductId,
        CancellationToken cancellationToken)
    {
        IsLoadingManualCatalog = true;
        try
        {
            IReadOnlyList<NvidiaCatalogEntry> products =
                await _catalogService.GetProductsForSeriesAsync(seriesId, cancellationToken);

            if (cancellationToken.IsCancellationRequested || SelectedManualSeries?.Id != seriesId)
            {
                return;
            }

            ManualProductOptions.Clear();
            foreach (NvidiaCatalogEntry entry in products)
            {
                ManualProductOptions.Add(entry);
            }

            if (ManualProductOptions.Count > 0)
            {
                NvidiaCatalogEntry? matchedProduct = null;

                if (preferredProductId is > 0)
                {
                    matchedProduct = ManualProductOptions.FirstOrDefault(p => p.Id == preferredProductId.Value);
                }

                if (matchedProduct is null &&
                    LatestDriverLookup?.MatchedSeriesId == seriesId &&
                    LatestDriverLookup.MatchedProductId is > 0)
                {
                    matchedProduct = ManualProductOptions.FirstOrDefault(p => p.Id == LatestDriverLookup.MatchedProductId.Value);
                }

                if (matchedProduct is null && _detectedGpu is { IsDetected: true, IsNvidia: true })
                {
                    matchedProduct = NvidiaCatalogMatcher.MatchProduct(_detectedGpu.Name, ManualProductOptions);
                }

                SelectedManualProduct = matchedProduct ?? ManualProductOptions[0];
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer series selection.
        }
        catch (Exception ex)
        {
            _logger.LogWarning("DriverCatalog", $"Unable to load NVIDIA GPU models for series {seriesId}: {ex.Message}");
        }
        finally
        {
            IsLoadingManualCatalog = false;
        }
    }

    private void RaiseDriverLookupStateChanged()
    {
        DriverLookupStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task RefreshSevenZipDetectionAsync()
    {
        string? detected = await Task.Run(() =>
        {
            string? savedPath = _settingsService?.Load().SevenZipPath;
            return _stripperService.DetectSevenZipPath(savedPath);
        });

        if (_disposed)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(detected))
        {
            SevenZipPath = detected;
            IsSevenZipDetected = true;
        }
        else
        {
            SevenZipPath = string.Empty;
            IsSevenZipDetected = false;
        }
    }

    private async Task RefreshWuPolicyStatusAsync()
    {
        WindowsUpdateDriverPolicyStatus status = await Task.Run(() => _purgeService.GetWindowsUpdateDriverPolicyStatus());
        if (_disposed)
        {
            return;
        }

        IsWuDriverPolicyPaused = status.IsPaused;
    }

    private void OnOptionalComponentSelectionChanged()
    {
        UpdateSanitizedSetupCfgPreview();
    }

    private void UpdateSanitizedSetupCfgPreview()
    {
        if (_lastInspection is null || string.IsNullOrWhiteSpace(_lastInspection.RawSetupCfgXml))
        {
            SanitizedSetupCfgPreview = string.Empty;
            return;
        }

        var kept = new HashSet<string>(DriverStripperService.MandatoryDirectories, StringComparer.OrdinalIgnoreCase);
        foreach (SelectableStripperComponent opt in OptionalComponents.Where(o => o.IsSelected))
        {
            kept.Add(opt.Name);
        }

        SetupCfgSanitizationResult sanitized = DriverStripperService.SanitizeSetupCfgXml(_lastInspection.RawSetupCfgXml, kept);
        SanitizedSetupCfgPreview = sanitized.SanitizedXml;
    }

    private void NotifyPurgeCollectionFlags()
    {
        OnPropertyChanged(nameof(HasPurgeDrivers));
        OnPropertyChanged(nameof(HasPurgeServices));
        OnPropertyChanged(nameof(HasPurgeTasks));
        OnPropertyChanged(nameof(HasPurgeDirectories));
        OnPropertyChanged(nameof(HasPurgeRegistry));
        OnPropertyChanged(nameof(HasPurgePlan));
    }
}

public sealed partial class SelectablePurgeDriverPackage : ObservableObject
{
    public SelectablePurgeDriverPackage(PurgeDriverPackageItem model)
    {
        Model = model;
        _isSelected = model.IsSelected;
    }

    public PurgeDriverPackageItem Model { get; }
    public string InfName => Model.InfName;
    public string DeviceName => Model.DeviceName;
    public string DeviceClass => Model.DeviceClass;
    public string DriverVersion => Model.DriverVersion;
    public string Manufacturer => Model.Manufacturer;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class SelectablePurgeService : ObservableObject
{
    private readonly ILocalizationService _localization;

    public SelectablePurgeService(PurgeServiceItem model, ILocalizationService localization)
    {
        Model = model;
        _localization = localization;
        _isSelected = model.IsSelected;
    }

    public PurgeServiceItem Model { get; }
    public string ServiceName => Model.ServiceName;
    public string DisplayName => Model.DisplayName;
    public string State => Model.State;

    public string StateDisplay => Model.State.Trim().ToUpperInvariant() switch
    {
        "RUNNING" => _localization.GetString("ServiceState_Running"),
        "STOPPED" => _localization.GetString("ServiceState_Stopped"),
        "START PENDING" => _localization.GetString("ServiceState_StartPending"),
        "STOP PENDING" => _localization.GetString("ServiceState_StopPending"),
        "PAUSED" => _localization.GetString("ServiceState_Paused"),
        "UNKNOWN" => _localization.GetString("Status_Unknown"),
        _ => Model.State
    };

    [ObservableProperty]
    private bool _isSelected;

    public void RefreshLocalizedTexts()
    {
        OnPropertyChanged(nameof(StateDisplay));
    }
}

public sealed partial class SelectablePurgeTask : ObservableObject
{
    public SelectablePurgeTask(PurgeScheduledTaskItem model)
    {
        Model = model;
        _isSelected = model.IsSelected;
    }

    public PurgeScheduledTaskItem Model { get; }
    public string TaskPath => Model.TaskPath;
    public string TaskName => Model.TaskName;
    public string State => Model.State;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class SelectablePurgeDirectory : ObservableObject
{
    public SelectablePurgeDirectory(PurgeDirectoryItem model)
    {
        Model = model;
        _isSelected = model.IsSelected;
    }

    public PurgeDirectoryItem Model { get; }
    public string DirectoryPath => Model.DirectoryPath;
    public int FileCount => Model.FileCount;
    public string SizeFormatted => Model.SizeFormatted;
    public bool RequiresAdmin => Model.RequiresAdmin;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class SelectablePurgeRegistryRoot : ObservableObject
{
    public SelectablePurgeRegistryRoot(PurgeRegistryRootItem model)
    {
        Model = model;
        _isSelected = model.IsSelected;
    }

    public PurgeRegistryRootItem Model { get; }
    public string DisplayPath => Model.DisplayPath;
    public bool RequiresAdmin => Model.RequiresAdmin;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class SelectableStripperComponent : ObservableObject
{
    private readonly ILocalizationService? _localization;
    private readonly Action? _onChanged;
    private GpuArchitecture _gpuArchitecture;

    public SelectableStripperComponent(
        DriverStripperComponent model,
        ILocalizationService? localization = null,
        GpuArchitecture gpuArchitecture = GpuArchitecture.Unknown,
        Action? onChanged = null)
    {
        Model = model;
        _localization = localization;
        _gpuArchitecture = gpuArchitecture;
        _onChanged = onChanged;
        _isSelected = model.IsSelected;
    }

    public DriverStripperComponent Model { get; }
    public string Name => Model.Name;
    public bool IsMandatory => Model.IsMandatory;
    public bool CanToggle => Model.CanToggle;
    public bool IsDirectory => Model.IsDirectory;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isHelpExpanded;

    public bool IsRecommendedBadge =>
        Name.Equals("PhysX", StringComparison.OrdinalIgnoreCase) ||
        Name.Equals("MSVCRT", StringComparison.OrdinalIgnoreCase);

    public bool IsNotNeededBadge =>
        Name.Equals("PPC", StringComparison.OrdinalIgnoreCase) &&
        IsNonVirtualLinkArchitecture(_gpuArchitecture);

    public string RecommendationBadgeText
    {
        get
        {
            if (_localization is null)
            {
                return string.Empty;
            }

            if (IsRecommendedBadge)
            {
                return _localization.GetString("Stripper_ModBadge_Recommended");
            }

            if (IsNotNeededBadge)
            {
                return _localization.GetString("Stripper_ModBadge_NotNeeded");
            }

            return _localization.GetString("Stripper_ModBadge_Optional");
        }
    }

    public string HelpText
    {
        get
        {
            if (_localization is null)
            {
                return string.Empty;
            }

            if (Name.Equals("PhysX", StringComparison.OrdinalIgnoreCase))
            {
                return _localization.GetString("Stripper_ModHelp_PhysX");
            }

            if (Name.Equals("HDAudio", StringComparison.OrdinalIgnoreCase))
            {
                return _localization.GetString("Stripper_ModHelp_HDAudio");
            }

            if (Name.Equals("MSVCRT", StringComparison.OrdinalIgnoreCase))
            {
                return _localization.GetString("Stripper_ModHelp_MSVCRT");
            }

            if (Name.Equals("NvApp", StringComparison.OrdinalIgnoreCase))
            {
                return _localization.GetString("Stripper_ModHelp_NvApp");
            }

            if (Name.Equals("FrameViewSDK", StringComparison.OrdinalIgnoreCase))
            {
                return _localization.GetString("Stripper_ModHelp_FrameViewSDK");
            }

            if (Name.Equals("PPC", StringComparison.OrdinalIgnoreCase))
            {
                if (_gpuArchitecture == GpuArchitecture.Turing)
                {
                    return _localization.GetString("Stripper_ModHelp_PPC_Turing");
                }

                if (IsNonVirtualLinkArchitecture(_gpuArchitecture))
                {
                    return _localization.GetString("Stripper_ModHelp_PPC_NotNeeded");
                }

                return _localization.GetString("Stripper_ModHelp_PPC_Unknown");
            }

            return _localization.GetString("Stripper_ModHelp_Generic");
        }
    }

    public void UpdateArchitecture(GpuArchitecture architecture)
    {
        if (_gpuArchitecture == architecture)
        {
            return;
        }

        _gpuArchitecture = architecture;
        RefreshLocalizedTexts();
    }

    public void RefreshLocalizedTexts()
    {
        OnPropertyChanged(nameof(IsRecommendedBadge));
        OnPropertyChanged(nameof(IsNotNeededBadge));
        OnPropertyChanged(nameof(RecommendationBadgeText));
        OnPropertyChanged(nameof(HelpText));
    }

    partial void OnIsSelectedChanged(bool value)
    {
        Model.IsSelected = value;
        _onChanged?.Invoke();
    }

    private static bool IsNonVirtualLinkArchitecture(GpuArchitecture arch) =>
        arch is GpuArchitecture.Kepler or
                GpuArchitecture.Maxwell or
                GpuArchitecture.Pascal or
                GpuArchitecture.Volta or
                GpuArchitecture.Ampere or
                GpuArchitecture.AdaLovelace or
                GpuArchitecture.Blackwell or
                GpuArchitecture.Hopper;
}

public sealed partial class SelectableCacheTarget : ObservableObject
{
    private readonly ILocalizationService _localization;

    public SelectableCacheTarget(CacheTargetInfo model, ILocalizationService localization)
    {
        Model = model;
        _localization = localization;
        _isSelected = model.IsSelected;
    }

    public CacheTargetInfo Model { get; }
    public string DisplayName => _localization.GetString(Model.NameKey);
    public string Path => Model.Path;
    public bool RequiresAdmin => Model.RequiresAdmin;
    public bool Exists => Model.Exists;
    public int FileCount => Model.FileCount;
    public string FileCountDisplay => _localization.Format("Cache_FilesCountFormat", Model.FileCount);
    public string SizeFormatted => Model.SizeFormatted;

    [ObservableProperty]
    private bool _isSelected;

    public void RefreshLocalizedName()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(FileCountDisplay));
    }
}

public sealed partial class SelectableDriverChannelOption : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly string _localizationKey;

    public SelectableDriverChannelOption(
        NvidiaDriverChannel channel,
        ILocalizationService localization,
        string localizationKey)
    {
        Value = channel;
        _localization = localization;
        _localizationKey = localizationKey;
    }

    public NvidiaDriverChannel Value { get; }
    public string Label => _localization.GetString(_localizationKey);

    public void RefreshLocalizedName()
    {
        OnPropertyChanged(nameof(Label));
    }
}
