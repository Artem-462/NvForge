using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NvForge.Core;
using NvForge.Core.Abstractions;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using NvForge.Core.Updates;
using NvForge.UI.Theming;
using Wpf.Ui.Appearance;

namespace NvForge.UI.ViewModels;

/// <summary>
/// Coordinates navigation, Dry-Run safety mode, theming, localization, and hardware views.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IHardwareDiagnosticService _diagnosticService;
    private readonly AppSettingsService _settingsService;
    private readonly IDiagnosticLogger _logger;
    private readonly ILocalizationService _localization;
    private readonly Dispatcher _dispatcher;
    private readonly IAppUpdateService? _appUpdateService;
    private readonly IShellLauncher? _shellLauncher;
    private CancellationTokenSource? _appUpdateCts;
    private string? _appUpdateStatusKey;
    private object[] _appUpdateStatusArgs = [];
    private DateTimeOffset? _appUpdatePublishedAtUtc;
    private string _appUpdateReleaseUrl = string.Empty;
    private string _appUpdateReleaseSummary = string.Empty;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDashboardActive))]
    [NotifyPropertyChangedFor(nameof(IsDriverStudioActive))]
    [NotifyPropertyChangedFor(nameof(IsSafeTweaksActive))]
    [NotifyPropertyChangedFor(nameof(IsLogsActive))]
    [NotifyPropertyChangedFor(nameof(IsAboutActive))]
    [NotifyPropertyChangedFor(nameof(IsExperimentalLabActive))]
    private NavSection _currentSection = NavSection.Dashboard;

    [ObservableProperty]
    private bool _isExperimentalLabEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveMode))]
    private bool _isDryRunMode = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeLabel))]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLanguageEn))]
    [NotifyPropertyChangedFor(nameof(IsLanguageRu))]
    [NotifyPropertyChangedFor(nameof(IsLanguageUk))]
    private string _currentLanguage = "en";

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _copiedFeedbackVisible;

    [ObservableProperty]
    private SystemDiagnosticReport? _diagnosticReport;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotCheckingAppUpdate))]
    private bool _isCheckingAppUpdate;

    [ObservableProperty]
    private bool _hasAppUpdateChecked;

    [ObservableProperty]
    private bool _isAppUpdateAvailable;

    [ObservableProperty]
    private bool _isAppUpToDate;

    [ObservableProperty]
    private bool _isAppUpdateError;

    [ObservableProperty]
    private string _appUpdateStatusText = string.Empty;

    [ObservableProperty]
    private bool _hasAppReleaseUrl;

    [ObservableProperty]
    private string _appUpdatePublishedDisplay = string.Empty;

    [ObservableProperty]
    private bool _hasAppUpdateSummary;

    [ObservableProperty]
    private string _appUpdateSummaryText = string.Empty;

    public MainViewModel(
        IHardwareDiagnosticService diagnosticService,
        DriverStudioViewModel driverStudio,
        SafeTweaksViewModel safeTweaks,
        ExperimentalLabViewModel experimentalLab,
        AppSettingsService settingsService,
        IDiagnosticLogger logger,
        ILocalizationService localization,
        Dispatcher? dispatcher = null,
        IAppUpdateService? appUpdateService = null,
        IShellLauncher? shellLauncher = null)
    {
        _diagnosticService = diagnosticService ?? throw new ArgumentNullException(nameof(diagnosticService));
        DriverStudio = driverStudio ?? throw new ArgumentNullException(nameof(driverStudio));
        SafeTweaks = safeTweaks ?? throw new ArgumentNullException(nameof(safeTweaks));
        ExperimentalLab = experimentalLab ?? throw new ArgumentNullException(nameof(experimentalLab));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _appUpdateService = appUpdateService;
        _shellLauncher = shellLauncher;

        _appUpdateStatusKey = "About_UpdateIdleHint";
        _appUpdateStatusText = _localization.GetString("About_UpdateIdleHint");

        _currentLanguage = _localization.CurrentLanguage;
        DriverStudio.IsDryRunMode = IsDryRunMode;
        SafeTweaks.IsDryRunMode = IsDryRunMode;
        ExperimentalLab.IsDryRunMode = IsDryRunMode;

        AppSettings loadedSettings = _settingsService.Load();
        _isExperimentalLabEnabled = loadedSettings.EnableExperimentalLab;

        foreach (DiagnosticLogEntry entry in _logger.Entries)
        {
            AppendLogEntryCore(entry);
        }

        _logger.EntryLogged += OnLoggerEntryLogged;
        _logger.LogsCleared += OnLoggerLogsCleared;
        _localization.LanguageChanged += OnLanguageChanged;
        DriverStudio.DriverLookupStateChanged += OnDriverLookupStateChanged;
        DriverStudio.SetupInstallerExited += OnSetupInstallerExited;
        ExperimentalLab.PropertyChanged += OnExperimentalLabPropertyChanged;
    }

    private const int MaxRecentLogEntries = 6;
    private const int LogDrainBatchSize = 200;

    private readonly ConcurrentQueue<DiagnosticLogEntry> _pendingLogEntries = new();
    private int _logDrainScheduled;
    private int _pendingLogClear;

    public DriverStudioViewModel DriverStudio { get; }
    public SafeTweaksViewModel SafeTweaks { get; }
    public ExperimentalLabViewModel ExperimentalLab { get; }

    public ObservableCollection<DiagnosticLogEntry> LogEntries { get; } = [];
    public ObservableCollection<DiagnosticLogEntry> RecentLogEntries { get; } = [];

    public int LogCount => LogEntries.Count;
    public bool HasLogs => LogEntries.Count > 0;

    public bool IsLiveMode => !IsDryRunMode;
    public bool IsCustomFanCurveActive => ExperimentalLab.IsCustomFanCurveActive;
    public bool IsNotCheckingAppUpdate => !IsCheckingAppUpdate;
    public bool HasAppUpdatePublished => !string.IsNullOrWhiteSpace(AppUpdatePublishedDisplay);

    public bool IsDashboardActive => CurrentSection == NavSection.Dashboard;
    public bool IsDriverStudioActive => CurrentSection == NavSection.DriverStudio;
    public bool IsSafeTweaksActive => CurrentSection == NavSection.SafeTweaks;
    public bool IsLogsActive => CurrentSection == NavSection.Logs;
    public bool IsAboutActive => CurrentSection == NavSection.About;
    public bool IsExperimentalLabActive => CurrentSection == NavSection.ExperimentalLab;

    public bool IsLanguageEn => string.Equals(CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
    public bool IsLanguageRu => string.Equals(CurrentLanguage, "ru", StringComparison.OrdinalIgnoreCase);
    public bool IsLanguageUk => string.Equals(CurrentLanguage, "uk", StringComparison.OrdinalIgnoreCase);

    public string AppVersionDisplay => $"v{DiagnosticReport?.AppVersion ?? AppVersionInfo.GetVersion(typeof(MainViewModel).Assembly)}";
    public string RuntimeDisplay => $".NET {Environment.Version.Major}.{Environment.Version.Minor} (win-x64)";
    public string ThemeLabel => IsDarkTheme
        ? _localization.GetString("Header_ThemeDark")
        : _localization.GetString("Header_ThemeLight");

    public string LastScanDisplay => DiagnosticReport is null
        ? "--"
        : DiagnosticReport.CollectedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public bool HasNvidiaGpu => DiagnosticReport?.PrimaryGpu.IsDetected == true && DiagnosticReport.PrimaryGpu.IsNvidia;
    public bool HasNoNvidiaGpu => DiagnosticReport is not null && !HasNvidiaGpu;
    public bool HasOtherAdapters => DiagnosticReport?.OtherAdapters.Count > 0;

    public string GpuModelDisplay => HasNvidiaGpu
        ? DiagnosticReport!.PrimaryGpu.Name
        : _localization.GetString("GpuCard_NoNvidiaDetected");

    public string CompactGpuNameDisplay
    {
        get
        {
            if (!HasNvidiaGpu)
            {
                return _localization.GetString("GpuCard_NoNvidiaDetected");
            }

            string name = DiagnosticReport!.PrimaryGpu.Name.Trim();
            if (name.StartsWith("NVIDIA GeForce ", StringComparison.OrdinalIgnoreCase))
            {
                return name["NVIDIA GeForce ".Length..].Trim();
            }

            if (name.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase))
            {
                return name["NVIDIA ".Length..].Trim();
            }

            return name;
        }
    }

    public string HardwareFooterDetailDisplay
    {
        get
        {
            if (!HasNvidiaGpu)
            {
                return "--";
            }

            string driver = DriverVersionDisplay;
            string vram = VramDisplay;
            return string.IsNullOrWhiteSpace(vram) || vram is "--" or "Unknown" or "N/A"
                ? driver
                : $"{driver} | {vram}";
        }
    }

    public string HardwareFooterTooltip => HasNvidiaGpu
        ? $"{GpuModelDisplay} | {DriverVersionDisplay} | {GpuArchitectureDisplay}"
        : GpuModelDisplay;

    public string GpuArchitectureDisplay => DiagnosticReport?.PrimaryGpu.Architecture is null or GpuArchitecture.Unknown
        ? _localization.GetString("Status_Unknown")
        : DiagnosticReport.PrimaryGpu.Architecture.ToDisplayName();

    public string DriverVersionDisplay
    {
        get
        {
            GpuInfo? gpu = DiagnosticReport?.PrimaryGpu;
            if (gpu is null)
            {
                return "--";
            }

            if (string.Equals(gpu.FormattedDriverVersion, "Unknown", StringComparison.OrdinalIgnoreCase) &&
                NvidiaDriverVersionFormatter.IsMicrosoftBasicDisplayVersion(gpu.RawDriverVersion))
            {
                return _localization.GetString("GpuCard_DriverBasicAdapter");
            }

            return gpu.FormattedDriverVersion;
        }
    }

    public string RawDriverVersionDisplay => DiagnosticReport?.PrimaryGpu.RawDriverVersion ?? "--";
    public string DriverDateDisplay => DiagnosticReport?.PrimaryGpu.DriverDate ?? "--";
    public string VramDisplay => DiagnosticReport?.PrimaryGpu.VramFormatted ?? "--";
    public string PciIdDisplay => DiagnosticReport?.PrimaryGpu.PciIdDisplay ?? "--";
    public string AdapterStatusDisplay => DiagnosticReport?.PrimaryGpu.AdapterStatus ?? "--";

    public IReadOnlyList<SecondaryAdapterInfo> OtherAdapters =>
        DiagnosticReport?.OtherAdapters ?? Array.Empty<SecondaryAdapterInfo>();

    public string WindowsOsDisplay => DiagnosticReport?.Windows.FullDisplayString ?? "--";
    public string WindowsArchDisplay => DiagnosticReport?.Windows.OsArchitecture ?? "--";

    public string HagsStatusDisplay => DiagnosticReport?.Features.HagsStatus switch
    {
        HagsStatus.Enabled => _localization.GetString("Status_Enabled"),
        HagsStatus.Disabled => _localization.GetString("Status_Disabled"),
        HagsStatus.Unsupported => _localization.GetString("Status_Unsupported"),
        _ => _localization.GetString("Status_Unknown")
    };

    public bool IsHagsEnabled => DiagnosticReport?.Features.HagsStatus == HagsStatus.Enabled;

    public string ReBarStatusDisplay => DiagnosticReport?.Features.ResizableBarStatus switch
    {
        ResizableBarStatus.Enabled => _localization.GetString("Status_Enabled"),
        ResizableBarStatus.Disabled => _localization.GetString("Status_Disabled"),
        ResizableBarStatus.Unsupported => _localization.GetString("Status_Unsupported"),
        _ => _localization.GetString("Status_Unknown")
    };

    public bool IsReBarEnabled => DiagnosticReport?.Features.ResizableBarStatus == ResizableBarStatus.Enabled;

    public string ReBarDetailsDisplay
    {
        get
        {
            FeatureReadinessInfo? features = DiagnosticReport?.Features;
            if (features is null)
            {
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(features.ResizableBarDetailsKey))
            {
                return features.ResizableBarDetails;
            }

            return string.IsNullOrWhiteSpace(features.ResizableBarDetailsArg)
                ? _localization.GetString(features.ResizableBarDetailsKey)
                : _localization.Format(features.ResizableBarDetailsKey, features.ResizableBarDetailsArg);
        }
    }

    public bool HasReBarDetails => !string.IsNullOrWhiteSpace(ReBarDetailsDisplay);

    public string AdvisorBranchBadge => DiagnosticReport?.DriverRecommendation.RecommendedBranch ?? "N/A";
    public string AdvisorTitle => DiagnosticReport is null
        ? string.Empty
        : _localization.GetString(DiagnosticReport.DriverRecommendation.TitleKey);
    public string AdvisorSummary => DiagnosticReport is null
        ? string.Empty
        : _localization.GetString(DiagnosticReport.DriverRecommendation.SummaryKey);
    public string AdvisorReason => DiagnosticReport is null
        ? string.Empty
        : _localization.GetString(DiagnosticReport.DriverRecommendation.ReasonKey);

    public bool IsAdvisorOptimal => DiagnosticReport?.DriverRecommendation.IsCurrentDriverOptimal == true;
    public bool IsAdvisorWarning => DiagnosticReport is not null && !IsAdvisorOptimal;
    public bool IsAdvisorLegacyOrWarning => IsAdvisorWarning;
    public bool IsAdvisorCurrent => IsAdvisorOptimal;

    public string AdvisorStatusBadgeText
    {
        get
        {
            if (DiagnosticReport is null)
            {
                return string.Empty;
            }

            if (IsAdvisorOptimal)
            {
                return _localization.GetString("Advisor_StatusOptimal");
            }

            return DiagnosticReport.DriverRecommendation.Tier == DriverBranchTier.NoNvidiaGpu
                ? _localization.GetString("Advisor_StatusNoGpu")
                : _localization.GetString("Advisor_StatusAttention");
        }
    }

    public bool IsCheckingUpdates => DriverStudio.IsCheckingDriverUpdates;
    public bool HasUpdateCheckResult => DriverStudio.LatestDriverLookup is not null || DriverStudio.HasDriverLookupError;
    public bool IsUpdateAvailable => DriverStudio.IsDriverUpdateAvailable;
    public bool IsDriverUpToDate => DriverStudio.IsDriverUpToDate;
    public bool IsUpdateCheckWarning =>
        DriverStudio.HasDriverLookupError ||
        (DriverStudio.LatestDriverLookup is not null && !IsDriverUpToDate && !IsUpdateAvailable);
    public bool ShowOpenInDriverStudioLink =>
        DriverStudio.HasDriverLookupResult || DriverStudio.IsManualSelectionExpanded;

    public string DashboardUpdateStatusText
    {
        get
        {
            if (IsCheckingUpdates)
            {
                return _localization.GetString("Dashboard_UpdateChecking");
            }

            if (DriverStudio.HasDriverLookupError)
            {
                return DriverStudio.DriverFinderStatusMessage;
            }

            if (DriverStudio.LatestDriverLookup is { Succeeded: true })
            {
                return DriverStudio.DriverLookupComparisonText;
            }

            return _localization.GetString("Dashboard_UpdateIdleHint");
        }
    }

    partial void OnIsDryRunModeChanged(bool value)
    {
        DriverStudio.IsDryRunMode = value;
        SafeTweaks.IsDryRunMode = value;
        ExperimentalLab.IsDryRunMode = value;
        if (value)
        {
            _logger.LogInfo("Safety", "Global safety toggle set to Dry-Run Mode (Safe Preview).");
        }
        else
        {
            _logger.LogWarning("Safety", "Global safety toggle switched to Active Mode (Live Changes enabled).");
        }
    }

    partial void OnIsExperimentalLabEnabledChanged(bool value)
    {
        _ = Task.Run(() =>
        {
            AppSettings current = _settingsService.Load();
            _settingsService.Save(current with
            {
                SchemaVersion = 1,
                EnableExperimentalLab = value
            });
        });

        _logger.LogInfo("Settings", $"Experimental Lab opt-in set to {(value ? "ON" : "OFF")}.");

        if (!value && CurrentSection == NavSection.ExperimentalLab)
        {
            _ = Task.Run(() => ExperimentalLab.EnsureSafeHardwareShutdown());
            Navigate(NavSection.About);
        }
        else if (!value)
        {
            _ = Task.Run(() => ExperimentalLab.EnsureSafeHardwareShutdown());
            ExperimentalLab.SetViewActive(false);
        }
        else
        {
            ExperimentalLab.SetViewActive(CurrentSection == NavSection.ExperimentalLab);
        }
    }

    [RelayCommand]
    private void Navigate(NavSection section)
    {
        if (section == NavSection.ExperimentalLab && !IsExperimentalLabEnabled)
        {
            section = NavSection.Dashboard;
        }

        CurrentSection = section;
        if (section == NavSection.DriverStudio)
        {
            _ = DriverStudio.InitializeReadOnlyIfNeededCommand.ExecuteAsync(null);
        }
        else if (section == NavSection.SafeTweaks)
        {
            _ = SafeTweaks.InitializeReadOnlyIfNeededCommand.ExecuteAsync(null);
        }

        ExperimentalLab.SetViewActive(section == NavSection.ExperimentalLab && IsExperimentalLabEnabled);
    }

    [RelayCommand]
    private void SetLanguage(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return;
        }

        _localization.SetLanguage(languageCode);
        CurrentLanguage = _localization.CurrentLanguage;
        _logger.LogInfo("UI", $"Switched display language to '{_localization.CurrentLanguage.ToUpperInvariant()}'.");
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        IsDarkTheme = !IsDarkTheme;
        ApplicationTheme targetTheme = IsDarkTheme ? ApplicationTheme.Dark : ApplicationTheme.Light;
        ApplicationThemeManager.Apply(targetTheme, Wpf.Ui.Controls.WindowBackdropType.Mica, updateAccent: true);
        ThemePaletteManager.Apply(IsDarkTheme);
        _logger.LogInfo("UI", $"Switched application theme to {targetTheme}.");
    }

    [RelayCommand]
    private async Task RefreshDiagnosticsAsync()
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        try
        {
            SystemDiagnosticReport report = await _diagnosticService.CollectDiagnosticsAsync();
            DiagnosticReport = report;
            DriverStudio.UpdateSystemContext(report.PrimaryGpu, report.Windows);
            SafeTweaks.UpdateGpuContext(report.PrimaryGpu);
            RaiseReportPropertiesChanged();
        }
        catch (Exception ex)
        {
            _logger.LogError("Diagnostics", $"Diagnostic scan failed unexpectedly: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private Task CheckNvidiaUpdatesAsync() => DriverStudio.CheckLatestDriverCommand.ExecuteAsync(null);

    [RelayCommand]
    private void OpenDriverFinderInStudio()
    {
        DriverStudio.ActiveTab = DriverStudioTab.CleanInstaller;
        Navigate(NavSection.DriverStudio);
    }

    [RelayCommand]
    private async Task CopyDiagnosticsAsync()
    {
        if (DiagnosticReport is null)
        {
            return;
        }

        try
        {
            string markdown = DiagnosticReportFormatter.ToMarkdown(DiagnosticReport);
            Clipboard.SetText(markdown);
            _logger.LogInfo("Diagnostics", "Copied Markdown diagnostic report to clipboard.");

            CopiedFeedbackVisible = true;
            await Task.Delay(2200);
            CopiedFeedbackVisible = false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Diagnostics", $"Failed to copy diagnostics to clipboard: {ex.Message}");
        }
    }

    [RelayCommand]
    private void CopyLogs()
    {
        try
        {
            string text = _logger.ExportPlainText();
            if (!string.IsNullOrEmpty(text))
            {
                Clipboard.SetText(text);
                _logger.LogInfo("Logs", "Copied logs to clipboard.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Logs", $"Unable to copy logs to clipboard: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task CheckForAppUpdatesAsync()
    {
        if (IsCheckingAppUpdate || _appUpdateService is null)
        {
            return;
        }

        _appUpdateCts?.Cancel();
        _appUpdateCts?.Dispose();
        _appUpdateCts = new CancellationTokenSource();
        CancellationToken ct = _appUpdateCts.Token;

        IsCheckingAppUpdate = true;
        IsAppUpdateAvailable = false;
        IsAppUpToDate = false;
        IsAppUpdateError = false;
        HasAppReleaseUrl = false;
        HasAppUpdateSummary = false;
        _appUpdateReleaseUrl = string.Empty;
        _appUpdateReleaseSummary = string.Empty;
        _appUpdatePublishedAtUtc = null;
        AppUpdatePublishedDisplay = string.Empty;
        OnPropertyChanged(nameof(HasAppUpdatePublished));
        SetAppUpdateStatus("About_UpdateChecking");

        try
        {
            AppUpdateCheckResult result = await _appUpdateService.CheckForUpdatesAsync(ct);
            HasAppUpdateChecked = true;

            if (!result.Succeeded)
            {
                IsAppUpdateError = true;
                if (!string.IsNullOrWhiteSpace(result.ErrorLocalizationKey))
                {
                    SetAppUpdateStatus(result.ErrorLocalizationKey);
                }
                else
                {
                    _appUpdateStatusKey = null;
                    _appUpdateStatusArgs = [];
                    AppUpdateStatusText = result.ErrorMessage;
                }

                return;
            }

            _appUpdateReleaseUrl = result.ReleaseUrl;
            HasAppReleaseUrl = !string.IsNullOrWhiteSpace(_appUpdateReleaseUrl);
            _appUpdatePublishedAtUtc = result.PublishedAtUtc;
            RefreshAppUpdatePublishedDisplay();

            _appUpdateReleaseSummary = result.ReleaseSummary;
            AppUpdateSummaryText = _appUpdateReleaseSummary;
            HasAppUpdateSummary = !string.IsNullOrWhiteSpace(_appUpdateReleaseSummary);

            if (result.IsUpdateAvailable)
            {
                IsAppUpdateAvailable = true;
                IsAppUpToDate = false;
                SetAppUpdateStatus("About_UpdateAvailable", result.LatestVersion, result.CurrentVersion);
            }
            else
            {
                IsAppUpdateAvailable = false;
                IsAppUpToDate = true;
                SetAppUpdateStatus("About_UpdateUpToDate", result.CurrentVersion);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by another check or shutdown.
        }
        catch (Exception ex)
        {
            HasAppUpdateChecked = true;
            IsAppUpdateError = true;
            _appUpdateStatusKey = "About_UpdateGenericError";
            _appUpdateStatusArgs = [];
            AppUpdateStatusText = _localization.GetString("About_UpdateGenericError");
            _logger.LogWarning("AppUpdates", $"Unexpected update check error: {ex.Message}");
        }
        finally
        {
            IsCheckingAppUpdate = false;
        }
    }

    [RelayCommand]
    private void OpenAppReleasePage()
    {
        if (string.IsNullOrWhiteSpace(_appUpdateReleaseUrl) || _shellLauncher is null)
        {
            return;
        }

        AppUpdateUrlValidationResult validation = AppUpdateService.ValidateReleasePageUrl(_appUpdateReleaseUrl);
        if (!validation.IsValid || validation.ValidatedUri is null)
        {
            _logger.LogError("AppUpdates", $"[SECURITY] Blocked opening untrusted release URL '{_appUpdateReleaseUrl}'.");
            return;
        }

        _shellLauncher.OpenUrl(validation.ValidatedUri.AbsoluteUri);
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _logger.Clear();
    }

    private void OnLoggerEntryLogged(object? sender, DiagnosticLogEntry entry)
    {
        if (_disposed)
        {
            return;
        }

        // Fast path for synchronous calls already on the UI thread with no queued background backlog.
        if (_dispatcher.CheckAccess() &&
            _pendingLogEntries.IsEmpty &&
            Volatile.Read(ref _pendingLogClear) == 0)
        {
            AppendLogEntry(entry);
            return;
        }

        _pendingLogEntries.Enqueue(entry);
        ScheduleLogDrain();
    }

    private void OnLoggerLogsCleared(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        while (_pendingLogEntries.TryDequeue(out _))
        {
        }

        if (_dispatcher.CheckAccess() &&
            Volatile.Read(ref _pendingLogClear) == 0)
        {
            ClearLogCollection();
            return;
        }

        Interlocked.Exchange(ref _pendingLogClear, 1);
        ScheduleLogDrain();
    }

    private void ScheduleLogDrain()
    {
        if (_disposed || Interlocked.CompareExchange(ref _logDrainScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = _dispatcher.InvokeAsync(DrainPendingLogs, DispatcherPriority.Background);
    }

    private void DrainPendingLogs()
    {
        try
        {
            if (_disposed)
            {
                return;
            }

            if (Interlocked.Exchange(ref _pendingLogClear, 0) == 1)
            {
                ClearLogCollection();
            }

            int processed = 0;
            while (processed < LogDrainBatchSize && _pendingLogEntries.TryDequeue(out DiagnosticLogEntry? entry))
            {
                AppendLogEntryCore(entry);
                processed++;
            }

            if (processed > 0)
            {
                OnPropertyChanged(nameof(LogCount));
                OnPropertyChanged(nameof(HasLogs));
            }
        }
        finally
        {
            Volatile.Write(ref _logDrainScheduled, 0);
            if (!_disposed && (!_pendingLogEntries.IsEmpty || Volatile.Read(ref _pendingLogClear) == 1))
            {
                ScheduleLogDrain();
            }
        }
    }

    private void AppendLogEntry(DiagnosticLogEntry entry)
    {
        AppendLogEntryCore(entry);
        OnPropertyChanged(nameof(LogCount));
        OnPropertyChanged(nameof(HasLogs));
    }

    private void AppendLogEntryCore(DiagnosticLogEntry entry)
    {
        while (LogEntries.Count >= DiagnosticLogger.MaxEntries)
        {
            LogEntries.RemoveAt(0);
        }

        LogEntries.Add(entry);
        RecentLogEntries.Insert(0, entry);
        while (RecentLogEntries.Count > MaxRecentLogEntries)
        {
            RecentLogEntries.RemoveAt(RecentLogEntries.Count - 1);
        }
    }

    private void ClearLogCollection()
    {
        LogEntries.Clear();
        RecentLogEntries.Clear();
        OnPropertyChanged(nameof(LogCount));
        OnPropertyChanged(nameof(HasLogs));
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        CurrentLanguage = _localization.CurrentLanguage;
        OnPropertyChanged(nameof(ThemeLabel));
        RaiseReportPropertiesChanged();
        DriverStudio.RefreshLocalizedTexts();
        SafeTweaks.RefreshLocalizedTexts();
        ExperimentalLab.RefreshLocalizedTexts();
        RaiseDriverUpdatePropertiesChanged();
        RefreshAppUpdateLocalizedTexts();
    }

    private void SetAppUpdateStatus(string key, params object[] args)
    {
        _appUpdateStatusKey = key;
        _appUpdateStatusArgs = args;
        AppUpdateStatusText = args.Length > 0
            ? _localization.Format(key, args)
            : _localization.GetString(key);
    }

    private void RefreshAppUpdateLocalizedTexts()
    {
        if (!string.IsNullOrWhiteSpace(_appUpdateStatusKey))
        {
            AppUpdateStatusText = _appUpdateStatusArgs.Length > 0
                ? _localization.Format(_appUpdateStatusKey, _appUpdateStatusArgs)
                : _localization.GetString(_appUpdateStatusKey);
        }

        RefreshAppUpdatePublishedDisplay();
    }

    private void RefreshAppUpdatePublishedDisplay()
    {
        AppUpdatePublishedDisplay = _appUpdatePublishedAtUtc.HasValue
            ? _localization.Format(
                "About_UpdatePublishedLabel",
                _appUpdatePublishedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            : string.Empty;
        OnPropertyChanged(nameof(HasAppUpdatePublished));
    }

    private void OnDriverLookupStateChanged(object? sender, EventArgs e)
    {
        RaiseDriverUpdatePropertiesChanged();
    }

    private void OnSetupInstallerExited(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            _ = RefreshDiagnosticsAsync();
        }
        else
        {
            _ = _dispatcher.InvokeAsync(() => _ = RefreshDiagnosticsAsync(), DispatcherPriority.Background);
        }
    }

    private void OnExperimentalLabPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExperimentalLabViewModel.IsCustomFanCurveActive))
        {
            OnPropertyChanged(nameof(IsCustomFanCurveActive));
        }
    }

    public void EnsureSafeHardwareShutdown() => ExperimentalLab.EnsureSafeHardwareShutdown();

    private void RaiseDriverUpdatePropertiesChanged()
    {
        OnPropertyChanged(nameof(IsCheckingUpdates));
        OnPropertyChanged(nameof(HasUpdateCheckResult));
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(IsDriverUpToDate));
        OnPropertyChanged(nameof(IsUpdateCheckWarning));
        OnPropertyChanged(nameof(ShowOpenInDriverStudioLink));
        OnPropertyChanged(nameof(DashboardUpdateStatusText));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _appUpdateCts?.Cancel();
        _appUpdateCts?.Dispose();
        _logger.EntryLogged -= OnLoggerEntryLogged;
        _logger.LogsCleared -= OnLoggerLogsCleared;
        _localization.LanguageChanged -= OnLanguageChanged;
        DriverStudio.DriverLookupStateChanged -= OnDriverLookupStateChanged;
        DriverStudio.SetupInstallerExited -= OnSetupInstallerExited;
        ExperimentalLab.PropertyChanged -= OnExperimentalLabPropertyChanged;
        DriverStudio.Dispose();
        SafeTweaks.GameProfiles.Dispose();
        ExperimentalLab.Dispose();
    }

    private void RaiseReportPropertiesChanged()
    {
        OnPropertyChanged(nameof(AppVersionDisplay));
        OnPropertyChanged(nameof(LastScanDisplay));
        OnPropertyChanged(nameof(HasNvidiaGpu));
        OnPropertyChanged(nameof(HasNoNvidiaGpu));
        OnPropertyChanged(nameof(HasOtherAdapters));
        OnPropertyChanged(nameof(GpuModelDisplay));
        OnPropertyChanged(nameof(CompactGpuNameDisplay));
        OnPropertyChanged(nameof(HardwareFooterDetailDisplay));
        OnPropertyChanged(nameof(HardwareFooterTooltip));
        OnPropertyChanged(nameof(GpuArchitectureDisplay));
        OnPropertyChanged(nameof(DriverVersionDisplay));
        OnPropertyChanged(nameof(RawDriverVersionDisplay));
        OnPropertyChanged(nameof(DriverDateDisplay));
        OnPropertyChanged(nameof(VramDisplay));
        OnPropertyChanged(nameof(PciIdDisplay));
        OnPropertyChanged(nameof(AdapterStatusDisplay));
        OnPropertyChanged(nameof(OtherAdapters));
        OnPropertyChanged(nameof(WindowsOsDisplay));
        OnPropertyChanged(nameof(WindowsArchDisplay));
        OnPropertyChanged(nameof(HagsStatusDisplay));
        OnPropertyChanged(nameof(IsHagsEnabled));
        OnPropertyChanged(nameof(ReBarStatusDisplay));
        OnPropertyChanged(nameof(IsReBarEnabled));
        OnPropertyChanged(nameof(ReBarDetailsDisplay));
        OnPropertyChanged(nameof(HasReBarDetails));
        OnPropertyChanged(nameof(AdvisorBranchBadge));
        OnPropertyChanged(nameof(AdvisorTitle));
        OnPropertyChanged(nameof(AdvisorSummary));
        OnPropertyChanged(nameof(AdvisorReason));
        OnPropertyChanged(nameof(IsAdvisorOptimal));
        OnPropertyChanged(nameof(IsAdvisorWarning));
        OnPropertyChanged(nameof(IsAdvisorLegacyOrWarning));
        OnPropertyChanged(nameof(IsAdvisorCurrent));
        OnPropertyChanged(nameof(AdvisorStatusBadgeText));
    }
}
