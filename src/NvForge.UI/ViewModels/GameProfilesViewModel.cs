using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using NvForge.Core.Tweaks.GameProfiles;

namespace NvForge.UI.ViewModels;

public sealed partial class GameListItemViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDrsProfile))]
    [NotifyPropertyChangedFor(nameof(HasActiveDrsOverrides))]
    [NotifyPropertyChangedFor(nameof(OverrideTooltip))]
    private DiscoveredGame _model;

    public GameListItemViewModel(DiscoveredGame model, ILocalizationService localization)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
    }

    public string Name => Model.Name;
    public string ExecutableName => Model.ExecutableName;
    public GameSource Source => Model.Source;
    public bool IsCustom => Model.Source == GameSource.Custom;
    public bool HasDrsProfile => Model.HasDrsProfile;
    public bool HasActiveDrsOverrides => Model.HasActiveDrsOverrides;

    public string SourceBadgeText => Model.Source switch
    {
        GameSource.Steam => _localization.GetString("GameProf_Source_Steam"),
        GameSource.Epic => _localization.GetString("GameProf_Source_Epic"),
        _ => _localization.GetString("GameProf_Source_Custom")
    };

    public string OverrideTooltip => Model.HasActiveDrsOverrides
        ? _localization.Format("GameProf_OverrideTooltip", Model.ActiveOverrideCount)
        : (Model.HasDrsProfile
            ? _localization.GetString("GameProf_PredefinedProfileTooltip")
            : _localization.GetString("GameProf_NoProfileTooltip"));

    public void RefreshLocalizedTexts()
    {
        OnPropertyChanged(nameof(SourceBadgeText));
        OnPropertyChanged(nameof(OverrideTooltip));
    }
}

/// <summary>
/// ViewModel for per-game NVAPI DRS profiles and NVIDIA Profile Inspector .nip import/export.
/// </summary>
public sealed partial class GameProfilesViewModel : ObservableObject, IDisposable
{
    private readonly GameDiscoveryService _discoveryService;
    private readonly GameProfileService _profileService;
    private readonly IFileSystemOperator _fileSystem;
    private readonly ILocalizationService _localization;
    private readonly IDiagnosticLogger _logger;

    private readonly List<GameListItemViewModel> _allGames = [];
    private GameProfileInspectionState? _currentInspection;
    private CancellationTokenSource? _selectionInspectCts;
    private IReadOnlyList<NipProfileDocument>? _pendingNipProfiles;
    private string _pendingNipFileName = string.Empty;
    private int _pendingNipProfileCount;
    private int _pendingNipSettingCount;
    private string? _statusKey;
    private object[] _statusArgs = [];
    private string? _rawStatusMessage;
    private int _initStarted;
    private bool _isSyncingControls;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveMode))]
    [NotifyPropertyChangedFor(nameof(ApplyButtonText))]
    [NotifyPropertyChangedFor(nameof(ResetButtonText))]
    [NotifyPropertyChangedFor(nameof(ConfirmNipImportButtonText))]
    private bool _isDryRunMode = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNvApiUnavailable))]
    private bool _isNvApiAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReBarLegacyNotice))]
    [NotifyPropertyChangedFor(nameof(ReBarLegacyNoticeText))]
    private bool _isPreAmpereGpu;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReBarLegacyNoticeText))]
    private string _detectedGpuArchitectureName = string.Empty;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedGame))]
    [NotifyPropertyChangedFor(nameof(NoGameSelected))]
    [NotifyPropertyChangedFor(nameof(SelectedGameTitle))]
    [NotifyPropertyChangedFor(nameof(SelectedGameExe))]
    [NotifyPropertyChangedFor(nameof(SelectedDrsProfileDisplay))]
    [NotifyPropertyChangedFor(nameof(HasLinkedProfileBadge))]
    private GameListItemViewModel? _selectedGame;

    [ObservableProperty]
    private bool _hasStatusMessage;

    [ObservableProperty]
    private bool _isStatusError;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingNipImport))]
    private bool _isNipImportPreviewVisible;

    [ObservableProperty]
    private string _pendingNipPreviewTitle = string.Empty;

    [ObservableProperty]
    private string _pendingNipPreviewSummary = string.Empty;

    [ObservableProperty]
    private GamePowerManagementOption _selectedPowerManagement = GamePowerManagementOption.InheritGlobal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFpsCustomCapSelected))]
    private GameFrameRateLimitMode _selectedFrameRateMode = GameFrameRateLimitMode.InheritGlobal;

    [ObservableProperty]
    private string _targetFpsLimitText = "144";

    [ObservableProperty]
    private GameLowLatencyOption _selectedLowLatency = GameLowLatencyOption.InheritGlobal;

    [ObservableProperty]
    private GameAnisotropicFilteringOption _selectedAnisotropicFiltering = GameAnisotropicFilteringOption.InheritGlobal;

    [ObservableProperty]
    private GameVSyncOption _selectedVSync = GameVSyncOption.InheritGlobal;

    [ObservableProperty]
    private GameResizableBarOption _selectedResizableBar = GameResizableBarOption.InheritGlobal;

    public GameProfilesViewModel(
        GameDiscoveryService discoveryService,
        GameProfileService profileService,
        IFileSystemOperator fileSystem,
        ILocalizationService localization,
        IDiagnosticLogger logger)
    {
        _discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        _profileService = profileService ?? throw new ArgumentNullException(nameof(profileService));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        PowerOptions =
        [
            new(GamePowerManagementOption.InheritGlobal, "GameProf_Opt_InheritGlobal", _localization),
            new(GamePowerManagementOption.Normal, "Tweaks_Power_Normal", _localization),
            new(GamePowerManagementOption.PreferMaximumPerformance, "Tweaks_Power_PreferMax", _localization)
        ];

        FrameRateModeOptions =
        [
            new(GameFrameRateLimitMode.InheritGlobal, "GameProf_Opt_InheritGlobal", _localization),
            new(GameFrameRateLimitMode.Off, "Tweaks_Opt_Off", _localization),
            new(GameFrameRateLimitMode.CustomCap, "GameProf_FpsMode_Custom", _localization)
        ];

        LowLatencyOptions =
        [
            new(GameLowLatencyOption.InheritGlobal, "GameProf_Opt_InheritGlobal", _localization),
            new(GameLowLatencyOption.Off, "Tweaks_Opt_Off", _localization),
            new(GameLowLatencyOption.On, "Tweaks_Opt_On", _localization),
            new(GameLowLatencyOption.Ultra, "Tweaks_Opt_Ultra", _localization)
        ];

        AnisoOptions =
        [
            new(GameAnisotropicFilteringOption.InheritGlobal, "GameProf_Opt_InheritGlobal", _localization),
            new(GameAnisotropicFilteringOption.ApplicationControlled, "GameProf_Opt_AppControlled", _localization),
            new(GameAnisotropicFilteringOption.X2, "GameProf_Aniso_2x", _localization),
            new(GameAnisotropicFilteringOption.X4, "GameProf_Aniso_4x", _localization),
            new(GameAnisotropicFilteringOption.X8, "GameProf_Aniso_8x", _localization),
            new(GameAnisotropicFilteringOption.X16, "GameProf_Aniso_16x", _localization)
        ];

        VSyncOptions =
        [
            new(GameVSyncOption.InheritGlobal, "GameProf_Opt_InheritGlobal", _localization),
            new(GameVSyncOption.ApplicationControlled, "GameProf_Opt_AppControlled", _localization),
            new(GameVSyncOption.ForceOff, "GameProf_VSync_ForceOff", _localization),
            new(GameVSyncOption.ForceOn, "GameProf_VSync_ForceOn", _localization),
            new(GameVSyncOption.FastSync, "GameProf_VSync_FastSync", _localization)
        ];

        ReBarOptions =
        [
            new(GameResizableBarOption.InheritGlobal, "GameProf_Opt_InheritGlobal", _localization),
            new(GameResizableBarOption.Disabled, "Status_Disabled", _localization),
            new(GameResizableBarOption.Enabled, "Status_Enabled", _localization)
        ];
    }

    public ObservableCollection<GameListItemViewModel> FilteredGames { get; } = [];
    public ObservableCollection<LocalizedEnumOption<GamePowerManagementOption>> PowerOptions { get; }
    public ObservableCollection<LocalizedEnumOption<GameFrameRateLimitMode>> FrameRateModeOptions { get; }
    public ObservableCollection<LocalizedEnumOption<GameLowLatencyOption>> LowLatencyOptions { get; }
    public ObservableCollection<LocalizedEnumOption<GameAnisotropicFilteringOption>> AnisoOptions { get; }
    public ObservableCollection<LocalizedEnumOption<GameVSyncOption>> VSyncOptions { get; }
    public ObservableCollection<LocalizedEnumOption<GameResizableBarOption>> ReBarOptions { get; }

    public bool IsLiveMode => !IsDryRunMode;
    public bool IsNotBusy => !IsBusy;
    public bool IsNvApiUnavailable => !IsNvApiAvailable;
    public bool HasSelectedGame => SelectedGame is not null;
    public bool NoGameSelected => SelectedGame is null;
    public bool HasGames => FilteredGames.Count > 0;
    public bool NoGamesFound => FilteredGames.Count == 0;
    public bool HasPendingNipImport => IsNipImportPreviewVisible && _pendingNipProfiles is { Count: > 0 };
    public bool IsFpsCustomCapSelected => SelectedFrameRateMode == GameFrameRateLimitMode.CustomCap;
    public bool HasReBarLegacyNotice => IsPreAmpereGpu;
    public bool HasLinkedProfileBadge => _currentInspection?.HasProfile == true;

    public string GamesCountSummary => _localization.Format("GameProf_GamesCountFormat", FilteredGames.Count, _allGames.Count);

    public string SelectedGameTitle => SelectedGame?.Name ?? string.Empty;
    public string SelectedGameExe => SelectedGame?.ExecutableName ?? string.Empty;

    public string SelectedDrsProfileDisplay
    {
        get
        {
            if (SelectedGame is null)
            {
                return string.Empty;
            }

            if (_currentInspection is { IsNvApiAvailable: false })
            {
                return _localization.GetString("Tweaks_NvApiShortUnavailable");
            }

            if (_currentInspection is { HasProfile: true })
            {
                string profileType = _currentInspection.IsPredefinedProfile
                    ? _localization.GetString("GameProf_ProfileType_Predefined")
                    : _localization.GetString("GameProf_ProfileType_Custom");
                return $"{_currentInspection.ProfileName} ({profileType})";
            }

            return _localization.GetString("GameProf_NoDrsProfileYet");
        }
    }

    public string ReBarLegacyNoticeText => IsPreAmpereGpu
        ? _localization.Format(
            "GameProf_ReBarLegacyNotice",
            string.IsNullOrWhiteSpace(DetectedGpuArchitectureName) ? "Pre-Ampere" : DetectedGpuArchitectureName)
        : string.Empty;

    public string ApplyButtonText => IsDryRunMode
        ? _localization.GetString("Tweaks_ApplyDryRunButton")
        : _localization.GetString("GameProf_ApplyLiveButton");

    public string ResetButtonText => IsDryRunMode
        ? _localization.GetString("GameProf_ResetDryRunButton")
        : _localization.GetString("GameProf_ResetLiveButton");

    public string ConfirmNipImportButtonText => IsDryRunMode
        ? _localization.GetString("GameProf_NipPreviewApplyButton")
        : _localization.GetString("GameProf_NipConfirmApplyButton");

    public string CurrentPowerDisplay => FormatCurrentSetting(
        _currentInspection?.PowerManagement ?? GamePowerManagementOption.InheritGlobal,
        _currentInspection?.IsPowerPredefinedDefault ?? false,
        val => val switch
        {
            GamePowerManagementOption.Normal => _localization.GetString("Tweaks_Power_Normal"),
            GamePowerManagementOption.PreferMaximumPerformance => _localization.GetString("Tweaks_Power_PreferMax"),
            _ => _localization.GetString("GameProf_State_Inherited")
        },
        val => val == GamePowerManagementOption.InheritGlobal);

    public string CurrentFpsDisplay => FormatCurrentSetting(
        _currentInspection?.FrameRateLimitFps,
        _currentInspection?.IsFpsPredefinedDefault ?? false,
        val => val switch
        {
            null => _localization.GetString("GameProf_State_Inherited"),
            0 => _localization.GetString("Tweaks_Opt_Off"),
            _ => $"{val.Value} FPS"
        },
        val => val is null);

    public string CurrentLowLatencyDisplay => FormatCurrentSetting(
        _currentInspection?.LowLatency ?? GameLowLatencyOption.InheritGlobal,
        _currentInspection?.IsLowLatencyPredefinedDefault ?? false,
        val => val switch
        {
            GameLowLatencyOption.Off => _localization.GetString("Tweaks_Opt_Off"),
            GameLowLatencyOption.On => _localization.GetString("Tweaks_Opt_On"),
            GameLowLatencyOption.Ultra => _localization.GetString("Tweaks_Opt_Ultra"),
            _ => _localization.GetString("GameProf_State_Inherited")
        },
        val => val == GameLowLatencyOption.InheritGlobal);

    public string CurrentAnisoDisplay => FormatCurrentSetting(
        _currentInspection?.AnisotropicFiltering ?? GameAnisotropicFilteringOption.InheritGlobal,
        _currentInspection?.IsAnisoPredefinedDefault ?? false,
        val => val switch
        {
            GameAnisotropicFilteringOption.ApplicationControlled => _localization.GetString("GameProf_Opt_AppControlled"),
            GameAnisotropicFilteringOption.X2 => _localization.GetString("GameProf_Aniso_2x"),
            GameAnisotropicFilteringOption.X4 => _localization.GetString("GameProf_Aniso_4x"),
            GameAnisotropicFilteringOption.X8 => _localization.GetString("GameProf_Aniso_8x"),
            GameAnisotropicFilteringOption.X16 => _localization.GetString("GameProf_Aniso_16x"),
            _ => _localization.GetString("GameProf_State_Inherited")
        },
        val => val == GameAnisotropicFilteringOption.InheritGlobal);

    public string CurrentVSyncDisplay => FormatCurrentSetting(
        _currentInspection?.VSync ?? GameVSyncOption.InheritGlobal,
        _currentInspection?.IsVSyncPredefinedDefault ?? false,
        val => val switch
        {
            GameVSyncOption.ApplicationControlled => _localization.GetString("GameProf_Opt_AppControlled"),
            GameVSyncOption.ForceOff => _localization.GetString("GameProf_VSync_ForceOff"),
            GameVSyncOption.ForceOn => _localization.GetString("GameProf_VSync_ForceOn"),
            GameVSyncOption.FastSync => _localization.GetString("GameProf_VSync_FastSync"),
            _ => _localization.GetString("GameProf_State_Inherited")
        },
        val => val == GameVSyncOption.InheritGlobal);

    public string CurrentReBarDisplay => FormatCurrentSetting(
        _currentInspection?.ResizableBar ?? GameResizableBarOption.InheritGlobal,
        _currentInspection?.IsReBarPredefinedDefault ?? false,
        val => val switch
        {
            GameResizableBarOption.Disabled => _localization.GetString("Status_Disabled"),
            GameResizableBarOption.Enabled => _localization.GetString("Status_Enabled"),
            _ => _localization.GetString("GameProf_State_Inherited")
        },
        val => val == GameResizableBarOption.InheritGlobal);

    public void UpdateGpuContext(GpuInfo? primaryGpu)
    {
        if (primaryGpu is null || !primaryGpu.IsDetected || !primaryGpu.IsNvidia)
        {
            IsPreAmpereGpu = false;
            DetectedGpuArchitectureName = string.Empty;
            return;
        }

        GpuArchitecture arch = primaryGpu.Architecture;
        IsPreAmpereGpu = arch is GpuArchitecture.Kepler or
                                 GpuArchitecture.Maxwell or
                                 GpuArchitecture.Pascal or
                                 GpuArchitecture.Volta or
                                 GpuArchitecture.Turing;
        DetectedGpuArchitectureName = arch == GpuArchitecture.Unknown ? string.Empty : arch.ToDisplayName();
    }

    partial void OnSearchQueryChanged(string value)
    {
        ApplySearchFilter();
    }

    partial void OnSelectedGameChanged(GameListItemViewModel? value)
    {
        CancelPendingSelectionInspection();

        if (value is null || _isSyncingControls)
        {
            _currentInspection = null;
            RaiseCurrentValueProperties();
            return;
        }

        if (_disposed)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _selectionInspectCts = cts;
        _ = InspectSelectedGameAsync(value, cts);
    }

    [RelayCommand]
    private async Task InitializeReadOnlyIfNeededAsync()
    {
        if (IsBusy || Interlocked.CompareExchange(ref _initStarted, 1, 0) != 0)
        {
            return;
        }

        await ScanGamesAsync();
    }

    [RelayCommand]
    private async Task ScanGamesAsync()
    {
        if (IsBusy)
        {
            return;
        }

        CancelPendingSelectionInspection();
        IsBusy = true;
        try
        {
            string? previousExe = SelectedGame?.ExecutableName;

            IReadOnlyList<DiscoveredGame> games = await Task.Run(() =>
            {
                IReadOnlyList<DiscoveredGame> discovered = _discoveryService.DiscoverAllGames();
                return _profileService.EnrichWithDrsStatus(discovered);
            });

            _allGames.Clear();
            foreach (DiscoveredGame game in games)
            {
                _allGames.Add(new GameListItemViewModel(game, _localization));
            }

            ApplySearchFilter();

            GameListItemViewModel? toSelect = !string.IsNullOrWhiteSpace(previousExe)
                ? FilteredGames.FirstOrDefault(g => string.Equals(g.ExecutableName, previousExe, StringComparison.OrdinalIgnoreCase))
                : null;
            toSelect ??= FilteredGames.FirstOrDefault();

            _isSyncingControls = true;
            try
            {
                SelectedGame = toSelect;
            }
            finally
            {
                _isSyncingControls = false;
            }

            if (SelectedGame is not null)
            {
                await InspectGameCoreAsync(SelectedGame.Model);
            }
            else
            {
                bool avail = await Task.Run(() => _profileService.InspectGameProfile(new DiscoveredGame { ExecutableName = "explorer.exe" }).IsNvApiAvailable);
                IsNvApiAvailable = avail;
                _currentInspection = null;
                RaiseCurrentValueProperties();
            }

            SetStatus("GameProf_ScanComplete", isError: false, _allGames.Count);
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("GameProfiles", $"Game scan failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddCustomGameAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Executable files (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        string selectedExePath = dialog.FileName;
        (bool ok, DiscoveredGame? added, string error) = await Task.Run(() =>
            _discoveryService.AddCustomGame(selectedExePath));
        if (!ok || added is null)
        {
            SetStatus("GameProf_AddCustomError", isError: true, error);
            return;
        }

        await ScanGamesAsync();

        GameListItemViewModel? item = FilteredGames.FirstOrDefault(g =>
            string.Equals(g.ExecutableName, added.ExecutableName, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
        {
            SelectedGame = item;
        }

        SetStatus("GameProf_AddCustomSuccess", isError: false, added.Name, added.ExecutableName);
    }

    [RelayCommand]
    private async Task RemoveCustomGameAsync(GameListItemViewModel? item)
    {
        if (item is null || !item.IsCustom)
        {
            return;
        }

        bool removed = await Task.Run(() => _discoveryService.RemoveCustomGame(item.ExecutableName));
        if (removed)
        {
            SetStatus("GameProf_RemoveCustomSuccess", isError: false, item.Name);
            await ScanGamesAsync();
        }
    }

    [RelayCommand]
    private void SetFpsChip(string? chipValue)
    {
        if (string.IsNullOrWhiteSpace(chipValue))
        {
            return;
        }

        string trimmed = chipValue.Trim();
        if (string.Equals(trimmed, "inherit", StringComparison.OrdinalIgnoreCase))
        {
            SelectedFrameRateMode = GameFrameRateLimitMode.InheritGlobal;
            return;
        }

        if (string.Equals(trimmed, "0", StringComparison.Ordinal))
        {
            SelectedFrameRateMode = GameFrameRateLimitMode.Off;
            return;
        }

        SelectedFrameRateMode = GameFrameRateLimitMode.CustomCap;
        TargetFpsLimitText = trimmed;
    }

    [RelayCommand]
    private async Task ApplyProfileAsync()
    {
        if (IsBusy || SelectedGame is null)
        {
            return;
        }

        if (!TryBuildDesiredSettings(out GameProfileDesiredSettings? desired, out string validationError))
        {
            SetRawStatus(validationError, isError: true);
            return;
        }

        IsBusy = true;
        try
        {
            DiscoveredGame targetGame = SelectedGame.Model;
            GameProfileApplyResult result = await Task.Run(() =>
                _profileService.ApplyGameProfile(targetGame, desired!, IsDryRunMode));

            if (result.NvApiUnavailable)
            {
                IsNvApiAvailable = false;
                SetStatus("Tweaks_NvApiUnavailableBanner", isError: true);
                return;
            }

            if (!result.Succeeded)
            {
                SetStatus("GameProf_ApplyFailed", isError: true, ErrorGuidanceResolver.ResolveFormatted(_localization, result.SummaryMessage));
                return;
            }

            if (result.WasDryRun)
            {
                SetStatus("GameProf_ApplyDryRunComplete", isError: false, result.SettingsSetCount, result.SettingsDeletedCount, targetGame.Name);
            }
            else
            {
                SetStatus("GameProf_ApplyLiveComplete", isError: false, result.SettingsSetCount, result.SettingsDeletedCount, targetGame.Name);
                await RefreshSelectedGameAfterMutationAsync(targetGame.ExecutableName);
            }
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("GameProfiles", $"Apply failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ResetProfileAsync()
    {
        if (IsBusy || SelectedGame is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            DiscoveredGame targetGame = SelectedGame.Model;
            GameProfileResetResult result = await Task.Run(() =>
                _profileService.ResetGameProfile(targetGame, IsDryRunMode));

            if (result.NvApiUnavailable)
            {
                IsNvApiAvailable = false;
                SetStatus("Tweaks_NvApiUnavailableBanner", isError: true);
                return;
            }

            if (!result.Succeeded)
            {
                SetStatus("GameProf_ResetFailed", isError: true, ErrorGuidanceResolver.ResolveFormatted(_localization, result.SummaryMessage));
                return;
            }

            if (result.WasDryRun)
            {
                SetStatus("GameProf_ResetDryRunComplete", isError: false, targetGame.Name);
            }
            else
            {
                SetStatus("GameProf_ResetLiveComplete", isError: false, targetGame.Name);
                await RefreshSelectedGameAfterMutationAsync(targetGame.ExecutableName);
            }
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("GameProfiles", $"Reset failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportNipAsync()
    {
        if (SelectedGame is null)
        {
            return;
        }

        if (!TryBuildDesiredSettings(out GameProfileDesiredSettings? desired, out string validationError))
        {
            SetRawStatus(validationError, isError: true);
            return;
        }

        string safeFileBase = SanitizeFileName(Path.GetFileNameWithoutExtension(SelectedGame.ExecutableName));
        var dialog = new SaveFileDialog
        {
            Filter = "NVIDIA Profile Inspector (*.nip)|*.nip|XML (*.xml)|*.xml",
            FileName = $"{safeFileBase}.nip",
            DefaultExt = ".nip"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        string filePath = dialog.FileName;
        DiscoveredGame gameModel = SelectedGame.Model;
        GameProfileInspectionState? inspection = _currentInspection;
        try
        {
            NipProfileDocument doc = await Task.Run(() =>
            {
                NipProfileDocument built = _profileService.BuildExportDocument(gameModel, inspection, desired!);
                string xml = NipProfileSerializer.Serialize(built);
                WindowsFileSystemOperator.WriteTextAtomically(filePath, xml);
                return built;
            });

            _logger.LogInfo("GameProfiles.NIP", $"Exported .nip profile '{doc.ProfileName}' ({doc.Settings.Count} settings) to '{filePath}'.");
            SetStatus("GameProf_NipExportSuccess", isError: false, doc.Settings.Count, filePath);
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("GameProfiles.NIP", $"Export .nip failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task ImportNipAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "NVIDIA Profile Inspector (*.nip)|*.nip|XML (*.xml)|*.xml|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        string filePath = dialog.FileName;
        NipParseResult parsed = await Task.Run(() => NipProfileSerializer.ParseFromFile(filePath, _fileSystem));
        if (!parsed.IsValid || parsed.Profiles.Count == 0)
        {
            _logger.LogWarning("GameProfiles.NIP", $"Rejected invalid .nip file '{filePath}': {parsed.ErrorMessage}");
            SetStatus("GameProf_NipImportInvalid", isError: true, parsed.ErrorMessage);
            return;
        }

        _pendingNipProfiles = parsed.Profiles;
        _pendingNipFileName = Path.GetFileName(filePath);
        _pendingNipProfileCount = parsed.Profiles.Count;
        _pendingNipSettingCount = parsed.Profiles.Sum(p => p.Settings.Count);
        IsNipImportPreviewVisible = true;
        UpdatePendingNipPreviewTexts();

        _logger.LogInfo(
            "GameProfiles.NIP",
            $"Validated .nip '{_pendingNipFileName}': {_pendingNipProfileCount} profile(s), {_pendingNipSettingCount} setting(s). Ready to apply.");
        SetStatus("GameProf_NipReadyToApply", isError: false, _pendingNipFileName, _pendingNipProfileCount, _pendingNipSettingCount);
    }

    [RelayCommand]
    private async Task ConfirmPendingNipImportAsync()
    {
        if (IsBusy || _pendingNipProfiles is not { Count: > 0 })
        {
            return;
        }

        IsBusy = true;
        try
        {
            IReadOnlyList<NipProfileDocument> profiles = _pendingNipProfiles;
            NipImportResult result = await Task.Run(() => _profileService.ImportNipProfiles(profiles, IsDryRunMode));

            if (result.NvApiUnavailable)
            {
                IsNvApiAvailable = false;
                SetStatus("Tweaks_NvApiUnavailableBanner", isError: true);
                return;
            }

            if (!result.Succeeded)
            {
                SetStatus("GameProf_ApplyFailed", isError: true, ErrorGuidanceResolver.ResolveFormatted(_localization, result.SummaryMessage));
                return;
            }

            IsNipImportPreviewVisible = false;
            _pendingNipProfiles = null;

            if (result.WasDryRun)
            {
                SetStatus("GameProf_NipImportDryRunComplete", isError: false, result.ProfilesApplied, result.SettingsApplied);
            }
            else
            {
                SetStatus("GameProf_NipImportLiveComplete", isError: false, result.ProfilesApplied, result.SettingsApplied);
                string? currentExe = SelectedGame?.ExecutableName;
                if (!string.IsNullOrWhiteSpace(currentExe))
                {
                    await RefreshSelectedGameAfterMutationAsync(currentExe);
                }
            }
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("GameProfiles.NIP", $"Import .nip failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelPendingNipImport()
    {
        _pendingNipProfiles = null;
        _pendingNipFileName = string.Empty;
        IsNipImportPreviewVisible = false;
        ClearStatus();
    }

    public void RefreshLocalizedTexts()
    {
        foreach (var opt in PowerOptions) opt.Refresh();
        foreach (var opt in FrameRateModeOptions) opt.Refresh();
        foreach (var opt in LowLatencyOptions) opt.Refresh();
        foreach (var opt in AnisoOptions) opt.Refresh();
        foreach (var opt in VSyncOptions) opt.Refresh();
        foreach (var opt in ReBarOptions) opt.Refresh();
        foreach (var game in _allGames) game.RefreshLocalizedTexts();

        OnPropertyChanged(nameof(GamesCountSummary));
        OnPropertyChanged(nameof(ApplyButtonText));
        OnPropertyChanged(nameof(ResetButtonText));
        OnPropertyChanged(nameof(ConfirmNipImportButtonText));
        OnPropertyChanged(nameof(ReBarLegacyNoticeText));
        RaiseCurrentValueProperties();
        UpdatePendingNipPreviewTexts();
        RefreshStatusBanner();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingSelectionInspection();
    }

    private void CancelPendingSelectionInspection()
    {
        CancellationTokenSource? previous = _selectionInspectCts;
        _selectionInspectCts = null;
        if (previous is not null)
        {
            try
            {
                // Cancel only; InspectSelectedGameAsync owns disposing its CTS after the async call exits.
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by a completing inspection.
            }
        }
    }

    private async Task InspectSelectedGameAsync(GameListItemViewModel targetItem, CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        IsBusy = true;
        try
        {
            await InspectGameCoreAsync(targetItem.Model, token);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer game selection.
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_selectionInspectCts, cts))
            {
                _logger.LogWarning("GameProfiles", $"Failed to inspect DRS profile for '{targetItem.Name}': {ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_selectionInspectCts, cts))
            {
                _selectionInspectCts = null;
                IsBusy = false;
            }

            cts.Dispose();
        }
    }

    private async Task InspectGameCoreAsync(DiscoveredGame game, CancellationToken cancellationToken = default)
    {
        GameProfileInspectionState state = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _profileService.InspectGameProfile(game);
        }, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed ||
            SelectedGame is null ||
            !string.Equals(SelectedGame.ExecutableName, game.ExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _currentInspection = state;
        IsNvApiAvailable = state.IsNvApiAvailable;

        // Populate desired controls from current user overrides (predefined defaults start as InheritGlobal unless overridden).
        SelectedPowerManagement = state.IsPowerPredefinedDefault ? GamePowerManagementOption.InheritGlobal : state.PowerManagement;

        if (state.FrameRateLimitFps is null || state.IsFpsPredefinedDefault)
        {
            SelectedFrameRateMode = GameFrameRateLimitMode.InheritGlobal;
        }
        else if (state.FrameRateLimitFps.Value == 0)
        {
            SelectedFrameRateMode = GameFrameRateLimitMode.Off;
        }
        else
        {
            SelectedFrameRateMode = GameFrameRateLimitMode.CustomCap;
            TargetFpsLimitText = state.FrameRateLimitFps.Value.ToString(CultureInfo.InvariantCulture);
        }

        SelectedLowLatency = state.IsLowLatencyPredefinedDefault ? GameLowLatencyOption.InheritGlobal : state.LowLatency;
        SelectedAnisotropicFiltering = state.IsAnisoPredefinedDefault ? GameAnisotropicFilteringOption.InheritGlobal : state.AnisotropicFiltering;
        SelectedVSync = state.IsVSyncPredefinedDefault ? GameVSyncOption.InheritGlobal : state.VSync;
        SelectedResizableBar = state.IsReBarPredefinedDefault ? GameResizableBarOption.InheritGlobal : state.ResizableBar;

        RaiseCurrentValueProperties();
    }

    private async Task RefreshSelectedGameAfterMutationAsync(string exeName)
    {
        IReadOnlyList<DiscoveredGame> refreshedList = await Task.Run(() =>
        {
            IReadOnlyList<DiscoveredGame> rawModels = _allGames.Select(vm => vm.Model).ToList();
            return _profileService.EnrichWithDrsStatus(rawModels);
        });

        for (int i = 0; i < refreshedList.Count && i < _allGames.Count; i++)
        {
            _allGames[i].Model = refreshedList[i];
            _allGames[i].RefreshLocalizedTexts();
        }

        GameListItemViewModel? current = _allGames.FirstOrDefault(g =>
            string.Equals(g.ExecutableName, exeName, StringComparison.OrdinalIgnoreCase));
        if (current is not null)
        {
            await InspectGameCoreAsync(current.Model);
        }
    }

    private void ApplySearchFilter()
    {
        string query = SearchQuery.Trim();
        FilteredGames.Clear();

        foreach (GameListItemViewModel item in _allGames)
        {
            if (string.IsNullOrEmpty(query) ||
                item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.ExecutableName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredGames.Add(item);
            }
        }

        OnPropertyChanged(nameof(HasGames));
        OnPropertyChanged(nameof(NoGamesFound));
        OnPropertyChanged(nameof(GamesCountSummary));
    }

    private bool TryBuildDesiredSettings(out GameProfileDesiredSettings? desired, out string errorMessage)
    {
        int? fps = null;
        if (SelectedFrameRateMode == GameFrameRateLimitMode.Off)
        {
            fps = 0;
        }
        else if (SelectedFrameRateMode == GameFrameRateLimitMode.CustomCap)
        {
            if (!int.TryParse(TargetFpsLimitText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedFps) ||
                parsedFps < GameProfileService.MinFpsCap ||
                parsedFps > GameProfileService.MaxFpsCap)
            {
                desired = null;
                errorMessage = _localization.Format(
                    "GameProf_FpsValidationError",
                    GameProfileService.MinFpsCap,
                    GameProfileService.MaxFpsCap);
                return false;
            }

            fps = parsedFps;
        }

        desired = new GameProfileDesiredSettings
        {
            PowerManagement = SelectedPowerManagement,
            FrameRateLimitFps = fps,
            LowLatency = SelectedLowLatency,
            AnisotropicFiltering = SelectedAnisotropicFiltering,
            VSync = SelectedVSync,
            ResizableBar = SelectedResizableBar
        };
        errorMessage = string.Empty;
        return true;
    }

    private string FormatCurrentSetting<T>(
        T value,
        bool isPredefinedDefault,
        Func<T, string> labelFormatter,
        Func<T, bool> isInherited)
    {
        if (_currentInspection is null)
        {
            return "--";
        }

        if (!_currentInspection.IsNvApiAvailable)
        {
            return _localization.GetString("Tweaks_NvApiShortUnavailable");
        }

        if (isInherited(value))
        {
            return _localization.GetString("GameProf_State_Inherited");
        }

        string baseLabel = labelFormatter(value);
        return isPredefinedDefault
            ? _localization.Format("GameProf_State_DriverDefaultFormat", baseLabel)
            : baseLabel;
    }

    private void UpdatePendingNipPreviewTexts()
    {
        if (!IsNipImportPreviewVisible || _pendingNipProfiles is null)
        {
            PendingNipPreviewTitle = string.Empty;
            PendingNipPreviewSummary = string.Empty;
            return;
        }

        PendingNipPreviewTitle = _localization.Format("GameProf_NipPreviewTitle", _pendingNipFileName);
        PendingNipPreviewSummary = _localization.Format(
            "GameProf_NipPreviewSummary",
            _pendingNipProfileCount,
            _pendingNipSettingCount);
    }

    private void SetStatus(string key, bool isError, params object[] args)
    {
        _statusKey = key;
        _statusArgs = args;
        _rawStatusMessage = null;
        IsStatusError = isError;
        HasStatusMessage = true;
        RefreshStatusBanner();
    }

    private void SetRawStatus(string message, bool isError)
    {
        _statusKey = null;
        _statusArgs = [];
        _rawStatusMessage = message;
        IsStatusError = isError;
        HasStatusMessage = true;
        StatusMessage = message;
    }

    private void ClearStatus()
    {
        _statusKey = null;
        _statusArgs = [];
        _rawStatusMessage = null;
        HasStatusMessage = false;
        IsStatusError = false;
        StatusMessage = string.Empty;
    }

    private void RefreshStatusBanner()
    {
        if (!string.IsNullOrWhiteSpace(_statusKey))
        {
            StatusMessage = _statusArgs.Length > 0
                ? _localization.Format(_statusKey, _statusArgs)
                : _localization.GetString(_statusKey);
        }
        else if (_rawStatusMessage is not null)
        {
            StatusMessage = _rawStatusMessage;
        }
    }

    private void RaiseCurrentValueProperties()
    {
        OnPropertyChanged(nameof(SelectedDrsProfileDisplay));
        OnPropertyChanged(nameof(HasLinkedProfileBadge));
        OnPropertyChanged(nameof(CurrentPowerDisplay));
        OnPropertyChanged(nameof(CurrentFpsDisplay));
        OnPropertyChanged(nameof(CurrentLowLatencyDisplay));
        OnPropertyChanged(nameof(CurrentAnisoDisplay));
        OnPropertyChanged(nameof(CurrentVSyncDisplay));
        OnPropertyChanged(nameof(CurrentReBarDisplay));
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "nvforge-game-profile";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        char[] cleaned = name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        return new string(cleaned).Trim();
    }
}
