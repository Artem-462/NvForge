using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Tweaks;

namespace NvForge.UI.ViewModels;

public enum SafeTweaksTab
{
    SystemAndGlobal = 0,
    GameProfiles = 1
}

public sealed partial class LocalizedEnumOption<T> : ObservableObject where T : struct, Enum
{
    private readonly ILocalizationService _localization;
    private readonly string _labelKey;

    public LocalizedEnumOption(T value, string labelKey, ILocalizationService localization)
    {
        Value = value;
        _labelKey = labelKey;
        _localization = localization;
    }

    public T Value { get; }
    public string Label => _localization.GetString(_labelKey);

    public void Refresh() => OnPropertyChanged(nameof(Label));
}

public sealed record MsiGpuDisplayItem(
    string DeviceName,
    string DeviceInstanceId,
    string CurrentStatusText);

/// <summary>
/// ViewModel for Safe Tweaks, global NVAPI DRS settings, presets, and JSON rollback/profiles.
/// </summary>
public sealed partial class SafeTweaksViewModel : ObservableObject
{
    private readonly SafeTweaksService _tweaksService;
    private readonly ILocalizationService _localization;
    private readonly IDiagnosticLogger _logger;

    private SafeTweaksSystemState? _lastState;
    private GpuArchitecture _primaryGpuArchitecture = GpuArchitecture.Unknown;
    private bool _hasInitializedReadOnly;
    private string? _statusKey;
    private object[] _statusArgs = [];
    private string? _rawStatusMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSystemAndGlobalTab))]
    [NotifyPropertyChangedFor(nameof(IsGameProfilesTab))]
    private SafeTweaksTab _activeTab = SafeTweaksTab.SystemAndGlobal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveMode))]
    [NotifyPropertyChangedFor(nameof(ApplyButtonText))]
    [NotifyPropertyChangedFor(nameof(RestoreBaselineButtonText))]
    private bool _isDryRunMode = true;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AdminBadgeText))]
    private bool _isAdministrator;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BaselineStatusText))]
    private bool _hasBaselineSnapshot;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NvApiStatusText))]
    [NotifyPropertyChangedFor(nameof(IsNvApiUnavailable))]
    private bool _isNvApiAvailable;

    [ObservableProperty]
    private string _nvApiAvailabilityDetail = string.Empty;

    [ObservableProperty]
    private bool _hasStatusMessage;

    [ObservableProperty]
    private bool _isStatusError;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _showRebootRecommendation;

    // --- Target Configuration Controls ---
    [ObservableProperty]
    private bool _targetEnableMsiMode;

    [ObservableProperty]
    private MsiDevicePriority _selectedMsiPriority = MsiDevicePriority.Undefined;

    [ObservableProperty]
    private bool _targetDisableMpo;

    [ObservableProperty]
    private bool _targetEnableHags = true;

    [ObservableProperty]
    private bool _targetDisableTelemetry;

    [ObservableProperty]
    private LowLatencyModeOption _selectedLowLatencyMode = LowLatencyModeOption.Off;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFpsChipOff))]
    [NotifyPropertyChangedFor(nameof(IsFpsChip60))]
    [NotifyPropertyChangedFor(nameof(IsFpsChip120))]
    [NotifyPropertyChangedFor(nameof(IsFpsChip141))]
    [NotifyPropertyChangedFor(nameof(IsFpsChip144))]
    [NotifyPropertyChangedFor(nameof(IsFpsChip162))]
    private string _targetFpsLimitText = "0";

    [ObservableProperty]
    private PowerManagementOption _selectedPowerManagement = PowerManagementOption.Normal;

    [ObservableProperty]
    private ShaderCacheSizeOption _selectedShaderCacheSize = ShaderCacheSizeOption.DriverDefault;

    public SafeTweaksViewModel(
        SafeTweaksService tweaksService,
        GameProfilesViewModel gameProfiles,
        ILocalizationService localization,
        IDiagnosticLogger logger)
    {
        _tweaksService = tweaksService ?? throw new ArgumentNullException(nameof(tweaksService));
        GameProfiles = gameProfiles ?? throw new ArgumentNullException(nameof(gameProfiles));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        GameProfiles.IsDryRunMode = IsDryRunMode;

        MsiPriorityOptions =
        [
            new(MsiDevicePriority.Undefined, "Tweaks_MsiPriority_Undefined", _localization),
            new(MsiDevicePriority.Normal, "Tweaks_MsiPriority_Normal", _localization),
            new(MsiDevicePriority.High, "Tweaks_MsiPriority_High", _localization)
        ];

        LowLatencyOptions =
        [
            new(LowLatencyModeOption.Off, "Tweaks_Opt_Off", _localization),
            new(LowLatencyModeOption.On, "Tweaks_Opt_On", _localization),
            new(LowLatencyModeOption.Ultra, "Tweaks_Opt_Ultra", _localization)
        ];

        PowerManagementOptions =
        [
            new(PowerManagementOption.Normal, "Tweaks_Power_Normal", _localization),
            new(PowerManagementOption.PreferMaximumPerformance, "Tweaks_Power_PreferMax", _localization)
        ];

        ShaderCacheOptions =
        [
            new(ShaderCacheSizeOption.DriverDefault, "Tweaks_Cache_DriverDefault", _localization),
            new(ShaderCacheSizeOption.Disabled, "Tweaks_Cache_Disabled", _localization),
            new(ShaderCacheSizeOption.Size1Gb, "Tweaks_Cache_1Gb", _localization),
            new(ShaderCacheSizeOption.Size5Gb, "Tweaks_Cache_5Gb", _localization),
            new(ShaderCacheSizeOption.Size10Gb, "Tweaks_Cache_10Gb", _localization),
            new(ShaderCacheSizeOption.Unlimited, "Tweaks_Cache_Unlimited", _localization)
        ];
    }

    public GameProfilesViewModel GameProfiles { get; }

    public ObservableCollection<MsiGpuDisplayItem> DetectedNvidiaMsiDevices { get; } = [];
    public ObservableCollection<LocalizedEnumOption<MsiDevicePriority>> MsiPriorityOptions { get; }
    public ObservableCollection<LocalizedEnumOption<LowLatencyModeOption>> LowLatencyOptions { get; }
    public ObservableCollection<LocalizedEnumOption<PowerManagementOption>> PowerManagementOptions { get; }
    public ObservableCollection<LocalizedEnumOption<ShaderCacheSizeOption>> ShaderCacheOptions { get; }

    public bool IsSystemAndGlobalTab => ActiveTab == SafeTweaksTab.SystemAndGlobal;
    public bool IsGameProfilesTab => ActiveTab == SafeTweaksTab.GameProfiles;
    public bool IsLiveMode => !IsDryRunMode;
    public bool IsNvApiUnavailable => !IsNvApiAvailable;
    public bool HasNvidiaMsiDevices => DetectedNvidiaMsiDevices.Count > 0;

    public bool IsFpsChipOff => string.Equals(TargetFpsLimitText.Trim(), "0", StringComparison.Ordinal);
    public bool IsFpsChip60 => string.Equals(TargetFpsLimitText.Trim(), "60", StringComparison.Ordinal);
    public bool IsFpsChip120 => string.Equals(TargetFpsLimitText.Trim(), "120", StringComparison.Ordinal);
    public bool IsFpsChip141 => string.Equals(TargetFpsLimitText.Trim(), "141", StringComparison.Ordinal);
    public bool IsFpsChip144 => string.Equals(TargetFpsLimitText.Trim(), "144", StringComparison.Ordinal);
    public bool IsFpsChip162 => string.Equals(TargetFpsLimitText.Trim(), "162", StringComparison.Ordinal);

    public string AdminBadgeText => IsAdministrator
        ? _localization.GetString("NvPurge_AdminYes")
        : _localization.GetString("NvPurge_AdminNo");

    public string BaselineStatusText => HasBaselineSnapshot
        ? _localization.GetString("Tweaks_BaselineReady")
        : _localization.GetString("Tweaks_BaselineNone");

    public string NvApiStatusText => IsNvApiAvailable
        ? _localization.GetString("Tweaks_NvApiReady")
        : _localization.GetString("Tweaks_NvApiUnavailable");

    public string ApplyButtonText => IsDryRunMode
        ? _localization.GetString("Tweaks_ApplyDryRunButton")
        : _localization.GetString("Tweaks_ApplyLiveButton");

    public string RestoreBaselineButtonText => IsDryRunMode
        ? _localization.GetString("Tweaks_RestoreDryRunButton")
        : _localization.GetString("Tweaks_RestoreLiveButton");

    public string CurrentMsiDisplay
    {
        get
        {
            if (_lastState is null)
            {
                return "--";
            }

            if (_lastState.MsiMode.Devices.Count == 0)
            {
                return _localization.GetString("Tweaks_NoNvidiaGpu");
            }

            string stateStr = _lastState.MsiMode.AnyEnabled
                ? _localization.GetString("Status_Enabled")
                : _localization.GetString("Status_Disabled");
            string prioStr = GetPriorityLabel(_lastState.MsiMode.EffectivePriority);
            return $"{stateStr} ({prioStr})";
        }
    }

    public string CurrentMpoDisplay => _lastState is null
        ? "--"
        : (_lastState.Mpo.IsDisabled
            ? _localization.GetString("Tweaks_Mpo_DisabledValue")
            : _localization.GetString("Tweaks_Mpo_DefaultValue"));

    public string CurrentHagsDisplay => _lastState is null
        ? "--"
        : (_lastState.Hags.IsEnabled
            ? _localization.GetString("Status_Enabled")
            : _localization.GetString("Status_Disabled"));

    public string CurrentTelemetryDisplay => _lastState is null
        ? "--"
        : (_lastState.Telemetry.IsOptedOut
            ? _localization.GetString("Tweaks_Telemetry_OptOut")
            : _localization.GetString("Tweaks_Telemetry_Default"));

    public string CurrentLowLatencyDisplay => _lastState is null || !_lastState.DriverProfile.IsNvApiAvailable
        ? _localization.GetString("Tweaks_NvApiShortUnavailable")
        : _lastState.DriverProfile.LowLatencyMode switch
        {
            LowLatencyModeOption.On => _localization.GetString("Tweaks_Opt_On"),
            LowLatencyModeOption.Ultra => _localization.GetString("Tweaks_Opt_Ultra"),
            _ => _localization.GetString("Tweaks_Opt_Off")
        };

    public string CurrentFpsLimitDisplay => _lastState is null || !_lastState.DriverProfile.IsNvApiAvailable
        ? _localization.GetString("Tweaks_NvApiShortUnavailable")
        : (_lastState.DriverProfile.FrameRateLimitFps == 0
            ? _localization.GetString("Tweaks_Opt_Off")
            : $"{_lastState.DriverProfile.FrameRateLimitFps} FPS");

    public string CurrentPowerManagementDisplay => _lastState is null || !_lastState.DriverProfile.IsNvApiAvailable
        ? _localization.GetString("Tweaks_NvApiShortUnavailable")
        : (_lastState.DriverProfile.PowerManagementMode == PowerManagementOption.PreferMaximumPerformance
            ? _localization.GetString("Tweaks_Power_PreferMax")
            : _localization.GetString("Tweaks_Power_Normal"));

    public string CurrentShaderCacheDisplay => _lastState is null || !_lastState.DriverProfile.IsNvApiAvailable
        ? _localization.GetString("Tweaks_NvApiShortUnavailable")
        : _lastState.DriverProfile.ShaderCacheSize switch
        {
            ShaderCacheSizeOption.Disabled => _localization.GetString("Tweaks_Cache_Disabled"),
            ShaderCacheSizeOption.Size1Gb => _localization.GetString("Tweaks_Cache_1Gb"),
            ShaderCacheSizeOption.Size5Gb => _localization.GetString("Tweaks_Cache_5Gb"),
            ShaderCacheSizeOption.Size10Gb => _localization.GetString("Tweaks_Cache_10Gb"),
            ShaderCacheSizeOption.Unlimited => _localization.GetString("Tweaks_Cache_Unlimited"),
            _ => _localization.GetString("Tweaks_Cache_DriverDefault")
        };

    partial void OnIsDryRunModeChanged(bool value)
    {
        if (GameProfiles is not null)
        {
            GameProfiles.IsDryRunMode = value;
        }
    }

    public void UpdateGpuContext(GpuInfo? primaryGpu)
    {
        _primaryGpuArchitecture = primaryGpu is { IsDetected: true, IsNvidia: true }
            ? primaryGpu.Architecture
            : GpuArchitecture.Unknown;
        GameProfiles.UpdateGpuContext(primaryGpu);
    }

    [RelayCommand]
    private void SelectTab(SafeTweaksTab tab)
    {
        ActiveTab = tab;
        if (tab == SafeTweaksTab.GameProfiles)
        {
            _ = GameProfiles.InitializeReadOnlyIfNeededCommand.ExecuteAsync(null);
        }
    }

    [RelayCommand]
    private async Task InitializeReadOnlyIfNeededAsync()
    {
        if (_hasInitializedReadOnly)
        {
            return;
        }

        _hasInitializedReadOnly = true;
        await RefreshStateAsync();
    }

    [RelayCommand]
    private async Task RefreshStateAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            SafeTweaksSystemState state = await _tweaksService.ScanStateAsync();
            _lastState = state;

            IsAdministrator = state.IsAdministrator;
            HasBaselineSnapshot = state.HasBaselineSnapshot;
            IsNvApiAvailable = state.DriverProfile.IsNvApiAvailable;
            NvApiAvailabilityDetail = state.DriverProfile.AvailabilityMessage;

            RebuildMsiDevicesList(state);
            SyncControlsFromState(state);
            RaiseCurrentValueProperties();
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("SafeTweaks", $"Scan failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplyTweaksAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (!TryBuildDesiredConfig(out SafeTweaksDesiredConfig? desired, out string validationError))
        {
            SetRawStatus(validationError, isError: true);
            return;
        }

        IsBusy = true;
        ShowRebootRecommendation = false;

        try
        {
            SafeTweaksApplyResult result = await _tweaksService.ApplyTweaksAsync(desired!, IsDryRunMode);
            if (result.BlockedAdminRequired)
            {
                SetStatus("NvPurge_BlockedAdmin", isError: true);
                return;
            }

            if (result.WasDryRun)
            {
                SetStatus("Tweaks_ApplyDryRunComplete", isError: false, result.AppliedCount);
            }
            else
            {
                SetStatus("Tweaks_ApplyLiveComplete", isError: result.ErrorsCount > 0, result.AppliedCount, result.ErrorsCount);
                ShowRebootRecommendation = result.RebootRecommended;

                SafeTweaksSystemState refreshed = await _tweaksService.ScanStateAsync();
                _lastState = refreshed;
                HasBaselineSnapshot = refreshed.HasBaselineSnapshot;
                RebuildMsiDevicesList(refreshed);
                RaiseCurrentValueProperties();
            }
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("SafeTweaks", $"Apply failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestoreBaselineAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ShowRebootRecommendation = false;

        try
        {
            SafeTweaksRestoreResult result = await _tweaksService.RestoreBaselineAsync(IsDryRunMode);
            if (result.BlockedAdminRequired)
            {
                SetStatus("NvPurge_BlockedAdmin", isError: true);
                return;
            }

            if (result.WasDryRun)
            {
                SetStatus("Tweaks_RestoreDryRunComplete", isError: false, result.RestoredCount);
            }
            else
            {
                SetStatus("Tweaks_RestoreLiveComplete", isError: result.ErrorsCount > 0, result.RestoredCount, result.ErrorsCount);
                ShowRebootRecommendation = result.RebootRecommended;

                SafeTweaksSystemState refreshed = await _tweaksService.ScanStateAsync();
                _lastState = refreshed;
                HasBaselineSnapshot = refreshed.HasBaselineSnapshot;
                RebuildMsiDevicesList(refreshed);
                SyncControlsFromState(refreshed);
                RaiseCurrentValueProperties();
            }
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("SafeTweaks", $"Restore baseline failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void LoadDefaultsPreset()
    {
        ApplyDesiredConfigToUi(SafeTweaksPresets.WindowsAndNvidiaDefaultsForState(
            _lastState?.MsiMode,
            _primaryGpuArchitecture));
        SetStatus("Tweaks_PresetLoaded", isError: false, _localization.GetString("Tweaks_Preset_Defaults"));
    }

    [RelayCommand]
    private void LoadCompetitivePreset()
    {
        ApplyDesiredConfigToUi(SafeTweaksPresets.CompetitiveLowLatency());
        SetStatus("Tweaks_PresetLoaded", isError: false, _localization.GetString("Tweaks_Preset_Competitive"));
    }

    [RelayCommand]
    private void LoadQuietLegacyPreset()
    {
        ApplyDesiredConfigToUi(SafeTweaksPresets.QuietAndStableLegacy());
        SetStatus("Tweaks_PresetLoaded", isError: false, _localization.GetString("Tweaks_Preset_QuietLegacy"));
    }

    [RelayCommand]
    private void SetFpsChip(string? fpsValue)
    {
        if (!string.IsNullOrWhiteSpace(fpsValue))
        {
            TargetFpsLimitText = fpsValue.Trim();
        }
    }

    [RelayCommand]
    private void ExportProfile()
    {
        if (!TryBuildDesiredConfig(out SafeTweaksDesiredConfig? desired, out string validationError))
        {
            StatusMessage = validationError;
            HasStatusMessage = true;
            IsStatusError = true;
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = "NvForge Tweak Profile (*.json)|*.json",
            FileName = "nvforge-profile.json",
            DefaultExt = ".json"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            string profileName = Path.GetFileNameWithoutExtension(dialog.FileName);
            string json = SafeTweaksProfileSerializer.Serialize(desired!, profileName);
            File.WriteAllText(dialog.FileName, json);
            _logger.LogInfo("SafeTweaks", $"Exported JSON profile to '{dialog.FileName}'.");

            SetStatus("Tweaks_ExportSuccess", isError: false, dialog.FileName);
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("SafeTweaks", $"Export profile failed: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ImportProfile()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "NvForge Tweak Profile (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            string json = File.ReadAllText(dialog.FileName);
            ProfileValidationResult validation = SafeTweaksProfileSerializer.DeserializeAndValidate(json);
            if (!validation.IsValid || validation.Config is null)
            {
                SetStatus("Tweaks_ImportInvalid", isError: true, validation.ErrorMessage);
                _logger.LogWarning("SafeTweaks", $"Rejected invalid profile '{dialog.FileName}': {validation.ErrorMessage}");
                return;
            }

            ApplyDesiredConfigToUi(validation.Config);
            _logger.LogInfo("SafeTweaks", $"Imported profile '{validation.ProfileName}' from '{dialog.FileName}' into pending selection.");

            SetStatus("Tweaks_ImportSuccess", isError: false, validation.ProfileName);
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("SafeTweaks", $"Import profile failed: {ex.Message}");
        }
    }

    public void RefreshLocalizedTexts()
    {
        foreach (LocalizedEnumOption<MsiDevicePriority> opt in MsiPriorityOptions)
        {
            opt.Refresh();
        }

        foreach (LocalizedEnumOption<LowLatencyModeOption> opt in LowLatencyOptions)
        {
            opt.Refresh();
        }

        foreach (LocalizedEnumOption<PowerManagementOption> opt in PowerManagementOptions)
        {
            opt.Refresh();
        }

        foreach (LocalizedEnumOption<ShaderCacheSizeOption> opt in ShaderCacheOptions)
        {
            opt.Refresh();
        }

        if (_lastState is not null)
        {
            RebuildMsiDevicesList(_lastState);
        }

        OnPropertyChanged(nameof(AdminBadgeText));
        OnPropertyChanged(nameof(BaselineStatusText));
        OnPropertyChanged(nameof(NvApiStatusText));
        OnPropertyChanged(nameof(ApplyButtonText));
        OnPropertyChanged(nameof(RestoreBaselineButtonText));
        RaiseCurrentValueProperties();
        RefreshStatusBanner();
        GameProfiles.RefreshLocalizedTexts();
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

    private void ApplyDesiredConfigToUi(SafeTweaksDesiredConfig config)
    {
        TargetEnableMsiMode = config.EnableMsiMode;
        SelectedMsiPriority = config.MsiPriority;
        TargetDisableMpo = config.DisableMpo;
        TargetEnableHags = config.EnableHags;
        TargetDisableTelemetry = config.DisableNvidiaTelemetry;
        SelectedLowLatencyMode = config.LowLatencyMode;
        TargetFpsLimitText = config.FrameRateLimitFps.ToString(CultureInfo.InvariantCulture);
        SelectedPowerManagement = config.PowerManagementMode;
        SelectedShaderCacheSize = config.ShaderCacheSize;
    }

    private void SyncControlsFromState(SafeTweaksSystemState state)
    {
        TargetEnableMsiMode = state.MsiMode.AnyEnabled;
        SelectedMsiPriority = state.MsiMode.EffectivePriority;
        TargetDisableMpo = state.Mpo.IsDisabled;
        TargetEnableHags = state.Hags.IsEnabled;
        TargetDisableTelemetry = state.Telemetry.IsOptedOut;
        SelectedLowLatencyMode = state.DriverProfile.LowLatencyMode;
        TargetFpsLimitText = state.DriverProfile.FrameRateLimitFps.ToString(CultureInfo.InvariantCulture);
        SelectedPowerManagement = state.DriverProfile.PowerManagementMode;
        SelectedShaderCacheSize = state.DriverProfile.ShaderCacheSize;
    }

    private bool TryBuildDesiredConfig(out SafeTweaksDesiredConfig? config, out string errorMessage)
    {
        if (!int.TryParse(TargetFpsLimitText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps) ||
            !DriverProfileTweakService.IsValidFpsLimit(fps))
        {
            config = null;
            errorMessage = _localization.Format(
                "Tweaks_FpsValidationError",
                DriverProfileTweakService.MinFpsCap,
                DriverProfileTweakService.MaxFpsCap);
            return false;
        }

        config = new SafeTweaksDesiredConfig
        {
            EnableMsiMode = TargetEnableMsiMode,
            MsiPriority = SelectedMsiPriority,
            DisableMpo = TargetDisableMpo,
            EnableHags = TargetEnableHags,
            DisableNvidiaTelemetry = TargetDisableTelemetry,
            LowLatencyMode = SelectedLowLatencyMode,
            FrameRateLimitFps = fps,
            PowerManagementMode = SelectedPowerManagement,
            ShaderCacheSize = SelectedShaderCacheSize
        };
        errorMessage = string.Empty;
        return true;
    }

    private void RebuildMsiDevicesList(SafeTweaksSystemState state)
    {
        DetectedNvidiaMsiDevices.Clear();
        foreach (MsiModeDeviceState dev in state.MsiMode.Devices)
        {
            string msiLabel = dev.IsMsiEnabled
                ? _localization.GetString("Status_Enabled")
                : _localization.GetString("Status_Disabled");
            string prioLabel = GetPriorityLabel(dev.Priority);
            DetectedNvidiaMsiDevices.Add(new MsiGpuDisplayItem(
                dev.DeviceName,
                dev.DeviceInstanceId,
                $"{msiLabel} | {prioLabel}"));
        }

        OnPropertyChanged(nameof(HasNvidiaMsiDevices));
    }

    private string GetPriorityLabel(MsiDevicePriority priority) => priority switch
    {
        MsiDevicePriority.Normal => _localization.GetString("Tweaks_MsiPriority_Normal"),
        MsiDevicePriority.High => _localization.GetString("Tweaks_MsiPriority_High"),
        _ => _localization.GetString("Tweaks_MsiPriority_Undefined")
    };

    private void RaiseCurrentValueProperties()
    {
        OnPropertyChanged(nameof(CurrentMsiDisplay));
        OnPropertyChanged(nameof(CurrentMpoDisplay));
        OnPropertyChanged(nameof(CurrentHagsDisplay));
        OnPropertyChanged(nameof(CurrentTelemetryDisplay));
        OnPropertyChanged(nameof(CurrentLowLatencyDisplay));
        OnPropertyChanged(nameof(CurrentFpsLimitDisplay));
        OnPropertyChanged(nameof(CurrentPowerManagementDisplay));
        OnPropertyChanged(nameof(CurrentShaderCacheDisplay));
    }
}
