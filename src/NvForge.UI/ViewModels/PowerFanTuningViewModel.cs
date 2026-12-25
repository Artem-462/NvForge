using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NvForge.Core.Abstractions;
using NvForge.Core.Experimental;
using NvForge.Core.Experimental.Tuning;
using NvForge.Core.Localization;
using NvForge.Core.Logging;

namespace NvForge.UI.ViewModels;

/// <summary>
/// Editable control point item rendered both in the native fan curve graph and compact row editor.
/// </summary>
public sealed partial class FanCurvePointViewModel : ObservableObject
{
    private const double DotRadius = 6.5;

    [ObservableProperty]
    private int _index;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TemperatureDisplay))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    private int _temperatureC;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FanSpeedDisplay))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    private int _fanSpeedPercent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveFanDisplay))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    private int _effectiveFanSpeedPercent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    private bool _isSafetyFloorRaised;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanvasLeft))]
    private double _canvasX;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanvasTop))]
    private double _canvasY;

    public string TemperatureDisplay => $"{TemperatureC} °C";
    public string FanSpeedDisplay => $"{FanSpeedPercent}%";
    public string EffectiveFanDisplay => $"{EffectiveFanSpeedPercent}%";
    public double CanvasLeft => CanvasX - DotRadius;
    public double CanvasTop => CanvasY - DotRadius;

    public string TooltipText => IsSafetyFloorRaised
        ? $"{TemperatureC} °C -> {FanSpeedPercent}% (floor: {EffectiveFanSpeedPercent}%)"
        : $"{TemperatureC} °C -> {FanSpeedPercent}%";
}

/// <summary>
/// ViewModel for session-only NVML power limit and software fan curve control.
/// </summary>
public sealed partial class PowerFanTuningViewModel : ObservableObject, IDisposable
{
    private const double GraphMinTempC = FanCurveSafetyPolicy.MinTemperatureC;
    private const double GraphMaxTempC = FanCurveSafetyPolicy.MaxTemperatureC;
    private const double GraphMinFanPct = FanCurveSafetyPolicy.MinFanPercent;
    private const double GraphMaxFanPct = FanCurveSafetyPolicy.MaxFanPercent;
    private const double LiveDotRadius = 5.0;

    private static readonly PointCollection EmptyPoints = FreezePoints([]);

    private readonly GpuTuningService _tuningService;
    private readonly NvmlTelemetryService _telemetryService;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly ILocalizationService _localization;
    private readonly IDiagnosticLogger _logger;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _passivePollTimer;
    private readonly StartupTuningStore? _startupStore;
    private readonly IStartupTaskManager? _startupTaskManager;
    private readonly Func<string> _executablePathProvider;

    private FanCurveLoopState? _pendingLoopState;
    private int _loopStateDrainScheduled;
    private GpuTuningCapabilities? _capabilities;
    private double _graphWidth = 520.0;
    private double _graphHeight = 200.0;
    private uint? _lastTempC;
    private uint? _lastFanPercent;
    private double? _lastPowerUsageWatts;
    private bool _isTabVisible;
    private bool _isRefreshing;
    private bool _suppressCurveEvents;
    private string? _statusKey;
    private object[] _statusArgs = [];
    private string? _startupFeedbackKey;
    private object[] _startupFeedbackArgs = [];
    private string _controlModeKey = "Tuning_Mode_HardwareAuto";
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveMode))]
    [NotifyPropertyChangedFor(nameof(ApplyPowerButtonText))]
    [NotifyPropertyChangedFor(nameof(FanCurveActionButtonText))]
    [NotifyPropertyChangedFor(nameof(EnableStartupButtonText))]
    [NotifyPropertyChangedFor(nameof(CanDisableStartup))]
    [NotifyPropertyChangedFor(nameof(ShowNonAdminLiveNotice))]
    private bool _isDryRunMode = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AdminStatusText))]
    [NotifyPropertyChangedFor(nameof(ShowNonAdminLiveNotice))]
    private bool _isAdministrator;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNvmlUnavailable))]
    private bool _isNvmlAvailable = true;

    [ObservableProperty]
    private string _nvmlUnavailableMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPowerControlUnsupported))]
    [NotifyPropertyChangedFor(nameof(CanApplyPowerLimit))]
    private bool _isPowerControlSupported;

    [ObservableProperty]
    private string _powerUnsupportedMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFanControlUnsupported))]
    [NotifyPropertyChangedFor(nameof(CanToggleFanCurve))]
    private bool _isFanControlSupported;

    [ObservableProperty]
    private string _fanUnsupportedMessage = string.Empty;

    [ObservableProperty]
    private string _gpuTempDisplay = "--";

    [ObservableProperty]
    private bool _isTempWarm;

    [ObservableProperty]
    private bool _isTempHot;

    [ObservableProperty]
    private string _powerStatusDisplay = "--";

    [ObservableProperty]
    private string _fanSpeedDisplay = "--";

    [ObservableProperty]
    private string _fanCountDisplay = "--";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FanCurveActionButtonText))]
    private bool _isLiveFanCurveActive;

    [ObservableProperty]
    private bool _isEmergencyOverrideActive;

    [ObservableProperty]
    private bool _isWatchdogTriggered;

    [ObservableProperty]
    private string _controlModeDisplay = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isStatusError;

    [ObservableProperty]
    private bool _isStatusWarning;

    [ObservableProperty]
    private bool _hasStatusMessage;

    [ObservableProperty]
    private double _minPowerWatts = 60.0;

    [ObservableProperty]
    private double _maxPowerWatts = 140.0;

    [ObservableProperty]
    private double _defaultPowerWatts = 120.0;

    [ObservableProperty]
    private double _currentPowerLimitWatts = 120.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetPowerPercentDisplay))]
    private double _targetPowerWatts = 120.0;

    [ObservableProperty]
    private string _vbiosRangeDisplay = "--";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHysteresis2))]
    [NotifyPropertyChangedFor(nameof(IsHysteresis3))]
    [NotifyPropertyChangedFor(nameof(IsHysteresis5))]
    private int _selectedHysteresisC = FanCurveSafetyPolicy.DefaultHysteresisC;

    [ObservableProperty]
    private int _effectiveEmergencyTempC = FanCurveSafetyPolicy.DefaultEmergencyTempC;

    [ObservableProperty]
    private string _safetyNoteDisplay = string.Empty;

    [ObservableProperty]
    private PointCollection _safetyFloorPolygonPoints = EmptyPoints;

    [ObservableProperty]
    private PointCollection _safetyFloorOutlinePoints = EmptyPoints;

    [ObservableProperty]
    private PointCollection _userCurveLinePoints = EmptyPoints;

    [ObservableProperty]
    private PointCollection _effectiveCurveLinePoints = EmptyPoints;

    [ObservableProperty]
    private PointCollection _effectiveCurveAreaPoints = EmptyPoints;

    [ObservableProperty]
    private double _graphCanvasWidth = 520.0;

    [ObservableProperty]
    private double _graphCanvasHeight = 200.0;

    [ObservableProperty]
    private double _axis35LineX;

    [ObservableProperty]
    private double _axis50LineX;

    [ObservableProperty]
    private double _axis35LabelLeft;

    [ObservableProperty]
    private double _axis50LabelLeft;

    [ObservableProperty]
    private double _floor65LineX;

    [ObservableProperty]
    private double _floor75LineX;

    [ObservableProperty]
    private double _emergencyLineX;

    [ObservableProperty]
    private bool _hasLiveDot;

    [ObservableProperty]
    private double _liveDotLeft;

    [ObservableProperty]
    private double _liveDotTop;

    [ObservableProperty]
    private double _liveCrosshairX;

    [ObservableProperty]
    private double _liveCrosshairY;

    [ObservableProperty]
    private string _emergencyAxisLabel = "83°C";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyPowerLimit))]
    [NotifyPropertyChangedFor(nameof(CanToggleFanCurve))]
    [NotifyPropertyChangedFor(nameof(CanEnableStartup))]
    [NotifyPropertyChangedFor(nameof(CanDisableStartup))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableStartup))]
    private bool _startupApplyPowerLimit = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableStartup))]
    private bool _startupApplyFanCurve;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartupStatusDisplay))]
    [NotifyPropertyChangedFor(nameof(CanDisableStartup))]
    private bool _isStartupEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStartupAutoResetWarning))]
    [NotifyPropertyChangedFor(nameof(StartupAutoResetBannerText))]
    [NotifyPropertyChangedFor(nameof(StartupStatusDisplay))]
    private string? _startupAutoResetReason;

    [ObservableProperty]
    private string _startupFeedbackMessage = string.Empty;

    [ObservableProperty]
    private bool _hasStartupFeedbackMessage;

    [ObservableProperty]
    private bool _isStartupFeedbackError;

    [ObservableProperty]
    private bool _isStartupFeedbackWarning;

    public PowerFanTuningViewModel(
        GpuTuningService tuningService,
        NvmlTelemetryService telemetryService,
        IPrivilegeChecker privilegeChecker,
        ILocalizationService localization,
        IDiagnosticLogger logger,
        Dispatcher? dispatcher = null,
        StartupTuningStore? startupStore = null,
        IStartupTaskManager? startupTaskManager = null,
        Func<string>? executablePathProvider = null)
    {
        _tuningService = tuningService ?? throw new ArgumentNullException(nameof(tuningService));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _startupStore = startupStore;
        _startupTaskManager = startupTaskManager;
        _executablePathProvider = executablePathProvider ?? (() => Environment.ProcessPath ?? string.Empty);

        _isAdministrator = _privilegeChecker.IsAdministrator();
        _controlModeDisplay = _localization.GetString(_controlModeKey);

        LoadCurvePoints(FanCurveSafetyPolicy.GetDefaultCurvePoints());
        UpdateSafetyNoteText();
        RebuildGraphGeometry();

        if (_startupStore is not null)
        {
            StartupTuningProfile saved = _startupStore.Load();
            ApplyLoadedStartupProfile(saved);
        }

        _tuningService.LoopStateChanged += OnLoopStateChanged;

        _passivePollTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1500)
        };
        _passivePollTimer.Tick += OnPassivePollTick;
    }

    public ObservableCollection<FanCurvePointViewModel> CurvePoints { get; } = [];

    public bool IsLiveMode => !IsDryRunMode;
    public bool IsNvmlUnavailable => !IsNvmlAvailable;
    public bool IsPowerControlUnsupported => IsNvmlAvailable && !IsPowerControlSupported;
    public bool IsFanControlUnsupported => IsNvmlAvailable && !IsFanControlSupported;
    public bool ShowNonAdminLiveNotice => IsLiveMode && !IsAdministrator;
    public bool CanApplyPowerLimit => !IsBusy && IsPowerControlSupported;
    public bool CanToggleFanCurve => !IsBusy && (IsLiveFanCurveActive || IsFanControlSupported || IsDryRunMode);
    public bool HasStartupAutoResetWarning => !string.IsNullOrWhiteSpace(StartupAutoResetReason);
    public bool CanEnableStartup => !IsBusy && (StartupApplyPowerLimit || StartupApplyFanCurve);
    public bool CanDisableStartup => !IsBusy && (IsStartupEnabled || IsDryRunMode);

    public string EnableStartupButtonText => IsDryRunMode
        ? _localization.GetString("Tuning_Startup_PreviewButton")
        : _localization.GetString("Tuning_Startup_EnableButton");

    public string StartupStatusDisplay
    {
        get
        {
            if (HasStartupAutoResetWarning)
            {
                return _localization.GetString("Tuning_Startup_StatusAutoReset");
            }

            return IsStartupEnabled
                ? _localization.GetString("Tuning_Startup_StatusArmed")
                : _localization.GetString("Tuning_Startup_StatusDisabled");
        }
    }

    public string StartupAutoResetBannerText => StartupAutoResetReason switch
    {
        StartupAutoResetReasons.PendingLockFound => _localization.GetString("Tuning_Startup_WarnPendingLock"),
        StartupAutoResetReasons.BsodDetected => _localization.GetString("Tuning_Startup_WarnBsod"),
        StartupAutoResetReasons.DirtyShutdownDetected => _localization.GetString("Tuning_Startup_WarnDirtyShutdown"),
        StartupAutoResetReasons.GpuTdrDetected => _localization.GetString("Tuning_Startup_WarnGpuTdr"),
        StartupAutoResetReasons.GpuChanged => _localization.GetString("Tuning_Startup_WarnGpuChanged"),
        StartupAutoResetReasons.PowerLimitOutOfBounds => _localization.GetString("Tuning_Startup_WarnPowerBounds"),
        _ => string.Empty
    };

    public bool IsHysteresis2 => SelectedHysteresisC == 2;
    public bool IsHysteresis3 => SelectedHysteresisC == 3;
    public bool IsHysteresis5 => SelectedHysteresisC == 5;

    public string AdminStatusText => IsAdministrator
        ? _localization.GetString("Tuning_AdminBadge_Elevated")
        : _localization.GetString("Tuning_AdminBadge_Standard");

    public string ApplyPowerButtonText => IsDryRunMode
        ? _localization.GetString("Tuning_Power_PreviewButton")
        : _localization.GetString("Tuning_Power_ApplyButton");

    public string FanCurveActionButtonText
    {
        get
        {
            if (IsLiveFanCurveActive)
            {
                return _localization.GetString("Tuning_Fan_StopRestoreButton");
            }

            return IsDryRunMode
                ? _localization.GetString("Tuning_Fan_PreviewButton")
                : _localization.GetString("Tuning_Fan_StartButton");
        }
    }

    public string TargetPowerPercentDisplay
    {
        get
        {
            double pct = DefaultPowerWatts > 0.1
                ? (TargetPowerWatts / DefaultPowerWatts) * 100.0
                : 100.0;
            return string.Format(CultureInfo.InvariantCulture, "{0:F0}% ({1:F0} W)", pct, TargetPowerWatts);
        }
    }

    public void SetTabVisible(bool isVisible)
    {
        if (_disposed)
        {
            return;
        }

        _isTabVisible = isVisible;
        if (isVisible)
        {
            IsAdministrator = _privilegeChecker.IsAdministrator();
            _ = RefreshCapabilitiesAsync();
            _ = RefreshStartupStateAsync();
        }

        UpdatePassiveTimerState();
    }

    public void UpdateGraphCanvasSize(double width, double height)
    {
        if (width <= 10.0 || height <= 10.0)
        {
            return;
        }

        if (Math.Abs(width - _graphWidth) < 0.5 && Math.Abs(height - _graphHeight) < 0.5)
        {
            return;
        }

        _graphWidth = width;
        _graphHeight = height;
        RebuildGraphGeometry();
    }

    public void DragCurvePoint(FanCurvePointViewModel point, double canvasX, double canvasY)
    {
        if (_graphWidth <= 10.0 || _graphHeight <= 10.0)
        {
            return;
        }

        double tempRange = GraphMaxTempC - GraphMinTempC;
        int temp = (int)Math.Round(GraphMinTempC + (Math.Clamp(canvasX, 0.0, _graphWidth) / _graphWidth) * tempRange);
        int fan = (int)Math.Round(GraphMaxFanPct - (Math.Clamp(canvasY, 0.0, _graphHeight) / _graphHeight) * GraphMaxFanPct);

        temp = Math.Clamp(temp, FanCurveSafetyPolicy.MinTemperatureC, FanCurveSafetyPolicy.MaxTemperatureC);
        fan = Math.Clamp(fan, FanCurveSafetyPolicy.MinFanPercent, FanCurveSafetyPolicy.MaxFanPercent);

        // Keep control points ordered with a minimum 1 C gap from neighbors while dragging.
        int idx = CurvePoints.IndexOf(point);
        if (idx > 0)
        {
            temp = Math.Max(temp, CurvePoints[idx - 1].TemperatureC + 1);
        }

        if (idx >= 0 && idx < CurvePoints.Count - 1)
        {
            temp = Math.Min(temp, CurvePoints[idx + 1].TemperatureC - 1);
        }

        temp = Math.Clamp(temp, FanCurveSafetyPolicy.MinTemperatureC, FanCurveSafetyPolicy.MaxTemperatureC);

        _suppressCurveEvents = true;
        try
        {
            point.TemperatureC = temp;
            point.FanSpeedPercent = fan;
        }
        finally
        {
            _suppressCurveEvents = false;
        }

        RebuildGraphGeometry();
        PushCurveUpdateIfRunning();
    }

    public void EnsureSafeShutdown() => _tuningService.EnsureSafeShutdown();

    partial void OnIsDryRunModeChanged(bool value)
    {
        if (value && IsLiveFanCurveActive && !_disposed)
        {
            // Safety rule: toggling Dry-Run ON immediately stops any active Live fan curve.
            _ = StopLiveCurveForDryRunAsync();
        }
    }

    partial void OnTargetPowerWattsChanged(double value)
    {
        double clamped = Math.Clamp(Math.Round(value), MinPowerWatts, MaxPowerWatts);
        if (Math.Abs(clamped - value) > 0.01)
        {
            TargetPowerWatts = clamped;
        }
    }

    [RelayCommand]
    private async Task RefreshCapabilitiesAsync()
    {
        if (_isRefreshing || _disposed)
        {
            return;
        }

        _isRefreshing = true;
        try
        {
            Task<GpuTuningCapabilities> capsTask = _tuningService.RefreshCapabilitiesAsync();
            Task<NvmlTelemetrySnapshot> telemetryTask = Task.Run(() => _telemetryService.Sample());
            await Task.WhenAll(capsTask, telemetryTask);

            GpuTuningCapabilities caps = await capsTask;
            NvmlTelemetrySnapshot telemetry = await telemetryTask;

            if (_disposed)
            {
                return;
            }

            ApplyCapabilities(caps, telemetry);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tuning", $"Failed to read NVML tuning capabilities: {ex.Message}");
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    [RelayCommand]
    private void SetPowerPercentPreset(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset) || DefaultPowerWatts <= 0.1)
        {
            return;
        }

        double desired = preset.Equals("max", StringComparison.OrdinalIgnoreCase)
            ? MaxPowerWatts
            : double.TryParse(preset, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct)
                ? DefaultPowerWatts * (pct / 100.0)
                : DefaultPowerWatts;

        TargetPowerWatts = Math.Clamp(Math.Round(desired), MinPowerWatts, MaxPowerWatts);
    }

    [RelayCommand]
    private async Task ApplyPowerLimitAsync()
    {
        if (IsBusy || _disposed)
        {
            return;
        }

        IsBusy = true;
        try
        {
            TuningActionResult result = await Task.Run(() =>
                _tuningService.ApplyPowerLimitAsync(TargetPowerWatts, IsDryRunMode));

            SetStatusFromResult(result);
            if (result.Succeeded && !result.WasDryRun)
            {
                await RefreshCapabilitiesAsync();
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SelectHysteresis(object? value)
    {
        int hysteresis = value switch
        {
            int i => i,
            string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => FanCurveSafetyPolicy.DefaultHysteresisC
        };

        SelectedHysteresisC = Math.Clamp(hysteresis, FanCurveSafetyPolicy.MinHysteresisC, FanCurveSafetyPolicy.MaxHysteresisC);
        PushCurveUpdateIfRunning();
    }

    [RelayCommand]
    private void LoadPreset(GpuTuningPresetId presetId)
    {
        GpuTuningPreset? preset = FanCurveSafetyPolicy.GetPresets()
            .FirstOrDefault(p => p.Id == presetId);
        if (preset is null)
        {
            return;
        }

        if (DefaultPowerWatts > 0.1)
        {
            double target = DefaultPowerWatts * (preset.PowerLimitPercentOfDefault / 100.0);
            TargetPowerWatts = Math.Clamp(Math.Round(target), MinPowerWatts, MaxPowerWatts);
        }

        SelectedHysteresisC = preset.HysteresisC;
        LoadCurvePoints(preset.CurvePoints);
        RebuildGraphGeometry();
        PushCurveUpdateIfRunning();

        SetStatus("Tuning_Status_PresetLoaded", error: false, warning: false, _localization.GetString(preset.NameKey));
    }

    [RelayCommand]
    private async Task ToggleFanCurveAsync()
    {
        if (IsBusy || _disposed)
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (IsLiveFanCurveActive)
            {
                TuningActionResult stopResult = await Task.Run(() => _tuningService.StopFanCurveAsync());
                SetStatusFromResult(stopResult);
            }
            else
            {
                List<FanCurvePoint> points = BuildCurvePointList();
                int hysteresis = SelectedHysteresisC;
                bool dryRun = IsDryRunMode;
                TuningActionResult startResult = await Task.Run(() =>
                    _tuningService.StartFanCurveAsync(points, hysteresis, dryRun));
                SetStatusFromResult(startResult);
            }
        }
        finally
        {
            IsBusy = false;
            UpdatePassiveTimerState();
        }
    }

    [RelayCommand]
    private async Task RestoreDefaultsAsync()
    {
        if (IsBusy || _disposed)
        {
            return;
        }

        IsBusy = true;
        try
        {
            bool dryRun = IsDryRunMode;
            TuningActionResult result = await Task.Run(() => _tuningService.RestoreDefaultsAsync(dryRun));
            SetStatusFromResult(result);

            if (result.Succeeded)
            {
                TargetPowerWatts = Math.Clamp(DefaultPowerWatts, MinPowerWatts, MaxPowerWatts);
                if (!dryRun)
                {
                    await RefreshCapabilitiesAsync();
                }
            }
        }
        finally
        {
            IsBusy = false;
            UpdatePassiveTimerState();
        }
    }

    [RelayCommand]
    private void IncrementPointTemp(FanCurvePointViewModel? point) => AdjustPointTemp(point, 1);

    [RelayCommand]
    private void DecrementPointTemp(FanCurvePointViewModel? point) => AdjustPointTemp(point, -1);

    [RelayCommand]
    private void IncrementPointFan(FanCurvePointViewModel? point) => AdjustPointFan(point, 5);

    [RelayCommand]
    private void DecrementPointFan(FanCurvePointViewModel? point) => AdjustPointFan(point, -5);

    public async Task RefreshStartupStateAsync()
    {
        if (_startupStore is null || _disposed)
        {
            return;
        }

        StartupTuningProfile profile = await Task.Run(() => _startupStore.Load());
        if (_disposed)
        {
            return;
        }

        ApplyLoadedStartupProfile(profile);
    }

    [RelayCommand]
    private async Task EnableStartupAutoApplyAsync()
    {
        if (IsBusy || _disposed)
        {
            return;
        }

        if (!StartupApplyPowerLimit && !StartupApplyFanCurve)
        {
            SetStartupStatus("Tuning_Startup_StatusSelectOne", error: false, warning: true);
            return;
        }

        if (_startupStore is null || _startupTaskManager is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            string exePath = _executablePathProvider();
            bool dryRun = IsDryRunMode;

            if (dryRun)
            {
                StartupTaskOperationResult preview = await _startupTaskManager.RegisterStartupTaskAsync(exePath, isDryRun: true);
                if (!preview.Succeeded)
                {
                    SetStartupStatus("Tuning_Startup_StatusTaskError", error: true, warning: false, preview.ErrorMessage);
                    return;
                }

                SetStartupStatus("Tuning_Startup_StatusDryRunPreview", error: false, warning: false);
                return;
            }

            if (!_privilegeChecker.IsAdministrator())
            {
                SetStartupStatus("Tuning_ErrorAdminRequired", error: false, warning: true);
                return;
            }

            GpuTuningCapabilities caps = await _tuningService.RefreshCapabilitiesAsync();
            if (!caps.IsNvmlAvailable || !caps.CapabilitiesSucceeded)
            {
                SetStartupStatus("Tuning_ErrorNvmlUnavailable", error: true, warning: false);
                return;
            }

            StartupTaskOperationResult regResult = await _startupTaskManager.RegisterStartupTaskAsync(exePath, isDryRun: false);
            if (regResult.BlockedAdminRequired)
            {
                SetStartupStatus("Tuning_ErrorAdminRequired", error: false, warning: true);
                return;
            }

            if (!regResult.Succeeded)
            {
                SetStartupStatus("Tuning_Startup_StatusTaskError", error: true, warning: false, regResult.ErrorMessage);
                return;
            }

            var profile = new StartupTuningProfile
            {
                SchemaVersion = 1,
                IsEnabled = true,
                ApplyPowerLimit = StartupApplyPowerLimit,
                TargetPowerLimitWatts = (int)Math.Round(TargetPowerWatts),
                ApplyFanCurve = StartupApplyFanCurve,
                FanCurvePoints = BuildCurvePointList(),
                HysteresisCelsius = SelectedHysteresisC,
                ExpectedGpuPciId = caps.PciDeviceId ?? string.Empty,
                LastAppliedUtc = DateTimeOffset.UtcNow,
                AutoResetReason = null
            };

            await Task.Run(() =>
            {
                _startupStore.ClearCanaryLock();
                _startupStore.Save(profile);
            });

            IsStartupEnabled = true;
            StartupAutoResetReason = null;
            SetStartupStatus("Tuning_Startup_StatusEnabledSaved", error: false, warning: false);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DisableStartupAutoApplyAsync()
    {
        if (IsBusy || _disposed || _startupStore is null || _startupTaskManager is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            bool dryRun = IsDryRunMode;
            StartupTaskOperationResult result = await _startupTaskManager.UnregisterStartupTaskAsync(dryRun);
            if (dryRun)
            {
                SetStartupStatus("Tuning_Startup_StatusDryRunPreview", error: false, warning: false);
                return;
            }

            if (result.BlockedAdminRequired)
            {
                SetStartupStatus("Tuning_ErrorAdminRequired", error: false, warning: true);
                return;
            }

            if (!result.Succeeded)
            {
                SetStartupStatus("Tuning_Startup_StatusTaskError", error: true, warning: false, result.ErrorMessage);
                return;
            }

            await Task.Run(() =>
            {
                StartupTuningProfile existing = _startupStore.Load();
                _startupStore.Save(existing with { IsEnabled = false });
                _startupStore.ClearCanaryLock();
            });

            IsStartupEnabled = false;
            SetStartupStatus("Tuning_Startup_StatusDisabledSaved", error: false, warning: false);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DismissStartupWarningAsync()
    {
        StartupAutoResetReason = null;
        if (_startupStore is null)
        {
            return;
        }

        await Task.Run(() =>
        {
            StartupTuningProfile existing = _startupStore.Load();
            if (!string.IsNullOrWhiteSpace(existing.AutoResetReason))
            {
                _startupStore.Save(existing with { AutoResetReason = null });
            }
        });
    }

    private void ApplyLoadedStartupProfile(StartupTuningProfile profile)
    {
        IsStartupEnabled = profile.IsEnabled;
        StartupAutoResetReason = profile.AutoResetReason;
        if (profile.IsEnabled || profile.ApplyPowerLimit || profile.ApplyFanCurve)
        {
            StartupApplyPowerLimit = profile.ApplyPowerLimit;
            StartupApplyFanCurve = profile.ApplyFanCurve;
        }
    }

    private void AdjustPointTemp(FanCurvePointViewModel? point, int delta)
    {
        if (point is null)
        {
            return;
        }

        int index = CurvePoints.IndexOf(point);
        if (index < 0)
        {
            return;
        }

        int nextTemp = Math.Clamp(point.TemperatureC + delta, FanCurveSafetyPolicy.MinTemperatureC, FanCurveSafetyPolicy.MaxTemperatureC);
        if (index > 0)
        {
            nextTemp = Math.Max(nextTemp, CurvePoints[index - 1].TemperatureC + 1);
        }

        if (index < CurvePoints.Count - 1)
        {
            nextTemp = Math.Min(nextTemp, CurvePoints[index + 1].TemperatureC - 1);
        }

        point.TemperatureC = nextTemp;
        RebuildGraphGeometry();
        PushCurveUpdateIfRunning();
    }

    private void AdjustPointFan(FanCurvePointViewModel? point, int delta)
    {
        if (point is null)
        {
            return;
        }

        point.FanSpeedPercent = Math.Clamp(point.FanSpeedPercent + delta, FanCurveSafetyPolicy.MinFanPercent, FanCurveSafetyPolicy.MaxFanPercent);
        RebuildGraphGeometry();
        PushCurveUpdateIfRunning();
    }

    public void RefreshLocalizedTexts()
    {
        OnPropertyChanged(nameof(AdminStatusText));
        OnPropertyChanged(nameof(ApplyPowerButtonText));
        OnPropertyChanged(nameof(FanCurveActionButtonText));
        OnPropertyChanged(nameof(EnableStartupButtonText));
        OnPropertyChanged(nameof(StartupStatusDisplay));
        OnPropertyChanged(nameof(StartupAutoResetBannerText));
        OnPropertyChanged(nameof(ControlModeDisplay));
        ControlModeDisplay = _localization.GetString(_controlModeKey);

        if (_capabilities is not null)
        {
            PowerUnsupportedMessage = _capabilities.IsPowerControlSupported
                ? string.Empty
                : _localization.GetString(_capabilities.PowerControlUnsupportedReasonKey);
            FanUnsupportedMessage = _capabilities.IsFanControlSupported
                ? string.Empty
                : _localization.GetString(_capabilities.FanControlUnsupportedReasonKey);
        }

        if (!string.IsNullOrWhiteSpace(_statusKey))
        {
            StatusMessage = _statusArgs.Length > 0
                ? _localization.Format(_statusKey, _statusArgs)
                : _localization.GetString(_statusKey);
        }

        if (!string.IsNullOrWhiteSpace(_startupFeedbackKey))
        {
            StartupFeedbackMessage = _startupFeedbackArgs.Length > 0
                ? _localization.Format(_startupFeedbackKey, _startupFeedbackArgs)
                : _localization.GetString(_startupFeedbackKey);
        }

        UpdateSafetyNoteText();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _passivePollTimer.Stop();
        _passivePollTimer.Tick -= OnPassivePollTick;
        _tuningService.LoopStateChanged -= OnLoopStateChanged;
        _tuningService.Dispose();
    }

    private void ApplyCapabilities(GpuTuningCapabilities caps, NvmlTelemetrySnapshot telemetry)
    {
        bool firstLoad = _capabilities is null;
        _capabilities = caps;

        IsNvmlAvailable = caps.IsNvmlAvailable;
        NvmlUnavailableMessage = caps.IsNvmlAvailable ? string.Empty : caps.StatusMessage;

        IsPowerControlSupported = caps.IsPowerControlSupported;
        PowerUnsupportedMessage = caps.IsPowerControlSupported
            ? string.Empty
            : _localization.GetString(caps.PowerControlUnsupportedReasonKey);

        IsFanControlSupported = caps.IsFanControlSupported;
        FanUnsupportedMessage = caps.IsFanControlSupported
            ? string.Empty
            : _localization.GetString(caps.FanControlUnsupportedReasonKey);

        EffectiveEmergencyTempC = caps.EffectiveEmergencyTemperatureC;
        EmergencyAxisLabel = $"{EffectiveEmergencyTempC}°C";
        FanCountDisplay = caps.FanCount > 0 ? caps.FanCount.ToString(CultureInfo.InvariantCulture) : "--";

        if (caps.MinPowerLimitWatts.HasValue && caps.MaxPowerLimitWatts.HasValue && caps.MaxPowerLimitWatts.Value >= caps.MinPowerLimitWatts.Value)
        {
            MinPowerWatts = Math.Round(caps.MinPowerLimitWatts.Value);
            MaxPowerWatts = Math.Round(caps.MaxPowerLimitWatts.Value);
            DefaultPowerWatts = Math.Clamp(Math.Round(caps.DefaultPowerLimitWatts ?? caps.CurrentPowerLimitWatts ?? MaxPowerWatts), MinPowerWatts, MaxPowerWatts);
            CurrentPowerLimitWatts = Math.Clamp(Math.Round(caps.CurrentPowerLimitWatts ?? DefaultPowerWatts), MinPowerWatts, MaxPowerWatts);

            if (firstLoad)
            {
                TargetPowerWatts = CurrentPowerLimitWatts;
            }
            else
            {
                TargetPowerWatts = Math.Clamp(TargetPowerWatts, MinPowerWatts, MaxPowerWatts);
            }

            VbiosRangeDisplay = string.Format(
                CultureInfo.InvariantCulture,
                "{0:F0} W / {1:F0} W / {2:F0} W",
                MinPowerWatts,
                DefaultPowerWatts,
                MaxPowerWatts);
        }
        else
        {
            VbiosRangeDisplay = "--";
        }

        UpdateLiveReadings(
            telemetry.TemperatureC ?? caps.CurrentTemperatureC,
            telemetry.FanSpeedPercent ?? caps.CurrentFanSpeedPercent,
            telemetry.PowerUsageWatts,
            telemetry.PowerLimitWatts ?? caps.CurrentPowerLimitWatts);

        UpdateSafetyNoteText();
        RebuildGraphGeometry();
    }

    private void UpdateLiveReadings(uint? tempC, uint? fanPercent, double? powerUsageWatts, double? powerLimitWatts)
    {
        _lastTempC = tempC;
        _lastFanPercent = fanPercent;
        _lastPowerUsageWatts = powerUsageWatts;

        if (tempC.HasValue)
        {
            GpuTempDisplay = $"{tempC.Value} °C";
            IsTempHot = tempC.Value >= EffectiveEmergencyTempC;
            IsTempWarm = tempC.Value >= FanCurveSafetyPolicy.Tier2TempC && tempC.Value < EffectiveEmergencyTempC;
        }
        else
        {
            GpuTempDisplay = "--";
            IsTempWarm = false;
            IsTempHot = false;
        }

        FanSpeedDisplay = fanPercent.HasValue ? $"{fanPercent.Value}%" : "--";

        if (powerUsageWatts.HasValue && powerLimitWatts.HasValue && powerLimitWatts.Value > 0.1)
        {
            PowerStatusDisplay = string.Format(
                CultureInfo.InvariantCulture,
                "{0:F1} W / {1:F0} W",
                powerUsageWatts.Value,
                powerLimitWatts.Value);
        }
        else if (powerLimitWatts.HasValue)
        {
            PowerStatusDisplay = string.Format(CultureInfo.InvariantCulture, "-- / {0:F0} W", powerLimitWatts.Value);
        }
        else
        {
            PowerStatusDisplay = "--";
        }

        UpdateLiveDotGeometry();
    }

    private void OnLoopStateChanged(object? sender, FanCurveLoopState state)
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Exchange(ref _pendingLoopState, state);
        if (_dispatcher.CheckAccess())
        {
            DrainPendingLoopState();
            return;
        }

        if (Interlocked.CompareExchange(ref _loopStateDrainScheduled, 1, 0) == 0)
        {
            _ = _dispatcher.InvokeAsync(DrainPendingLoopState, DispatcherPriority.Background);
        }
    }

    private void DrainPendingLoopState()
    {
        try
        {
            if (_disposed)
            {
                return;
            }

            FanCurveLoopState? next = Interlocked.Exchange(ref _pendingLoopState, null);
            if (next is not null)
            {
                ApplyLoopState(next);
            }
        }
        finally
        {
            Volatile.Write(ref _loopStateDrainScheduled, 0);
            if (!_disposed && Volatile.Read(ref _pendingLoopState) is not null &&
                Interlocked.CompareExchange(ref _loopStateDrainScheduled, 1, 0) == 0)
            {
                _ = _dispatcher.InvokeAsync(DrainPendingLoopState, DispatcherPriority.Background);
            }
        }
    }

    private void ApplyLoopState(FanCurveLoopState state)
    {
        if (_disposed)
        {
            return;
        }

        IsLiveFanCurveActive = state.IsRunning;
        IsEmergencyOverrideActive = state.EmergencyOverrideActive;
        IsWatchdogTriggered = state.WatchdogTriggered;
        _controlModeKey = state.StatusKey;
        ControlModeDisplay = _localization.GetString(_controlModeKey);

        if (state.LastTemperatureC.HasValue || state.LastHardwareFanPercent.HasValue || state.LastPowerUsageWatts.HasValue)
        {
            UpdateLiveReadings(
                state.LastTemperatureC ?? _lastTempC,
                state.LastHardwareFanPercent ?? _lastFanPercent,
                state.LastPowerUsageWatts ?? _lastPowerUsageWatts,
                state.LastPowerLimitWatts ?? CurrentPowerLimitWatts);
        }

        if (state.WatchdogTriggered)
        {
            SetStatus("Tuning_Status_WatchdogBanner", error: false, warning: true);
        }

        UpdatePassiveTimerState();
    }

    private async Task StopLiveCurveForDryRunAsync()
    {
        TuningActionResult result = await Task.Run(() => _tuningService.StopFanCurveAsync());
        if (!_disposed && result.Succeeded)
        {
            SetStatus("Tuning_Status_StoppedForDryRun", error: false, warning: true);
        }
    }

    private void OnPassivePollTick(object? sender, EventArgs e)
    {
        if (!_isTabVisible || IsLiveFanCurveActive || _disposed || _isRefreshing)
        {
            return;
        }

        _ = PollTelemetryLightAsync();
    }

    private async Task PollTelemetryLightAsync()
    {
        if (_isRefreshing || _disposed)
        {
            return;
        }

        _isRefreshing = true;
        try
        {
            NvmlTelemetrySnapshot telemetry = await Task.Run(() => _telemetryService.Sample());
            if (_disposed || !telemetry.SampleSucceeded)
            {
                return;
            }

            UpdateLiveReadings(
                telemetry.TemperatureC,
                telemetry.FanSpeedPercent,
                telemetry.PowerUsageWatts,
                telemetry.PowerLimitWatts ?? CurrentPowerLimitWatts);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void UpdatePassiveTimerState()
    {
        bool shouldPoll = !_disposed && _isTabVisible && !IsLiveFanCurveActive;
        if (shouldPoll)
        {
            if (!_passivePollTimer.IsEnabled)
            {
                _passivePollTimer.Start();
            }
        }
        else if (_passivePollTimer.IsEnabled)
        {
            _passivePollTimer.Stop();
        }
    }

    private void LoadCurvePoints(IReadOnlyList<FanCurvePoint> points)
    {
        _suppressCurveEvents = true;
        try
        {
            CurvePoints.Clear();
            for (int i = 0; i < points.Count; i++)
            {
                CurvePoints.Add(new FanCurvePointViewModel
                {
                    Index = i + 1,
                    TemperatureC = points[i].TemperatureC,
                    FanSpeedPercent = points[i].FanSpeedPercent,
                    EffectiveFanSpeedPercent = points[i].FanSpeedPercent
                });
            }
        }
        finally
        {
            _suppressCurveEvents = false;
        }
    }

    private List<FanCurvePoint> BuildCurvePointList() =>
        CurvePoints.Select(p => new FanCurvePoint(p.TemperatureC, p.FanSpeedPercent)).ToList();

    private void PushCurveUpdateIfRunning()
    {
        if (_suppressCurveEvents || !IsLiveFanCurveActive)
        {
            return;
        }

        _tuningService.UpdateActiveCurve(BuildCurvePointList(), SelectedHysteresisC);
    }

    private void RebuildGraphGeometry()
    {
        double w = Math.Max(100.0, _graphWidth);
        double h = Math.Max(80.0, _graphHeight);

        GraphCanvasWidth = w;
        GraphCanvasHeight = h;

        Axis35LineX = TempToX(35, w);
        Axis50LineX = TempToX(50, w);
        Axis35LabelLeft = Math.Max(0.0, Axis35LineX - 16.0);
        Axis50LabelLeft = Math.Max(0.0, Axis50LineX - 16.0);
        Floor65LineX = TempToX(FanCurveSafetyPolicy.Tier1TempC, w);
        Floor75LineX = TempToX(FanCurveSafetyPolicy.Tier2TempC, w);
        EmergencyLineX = TempToX(EffectiveEmergencyTempC, w);

        // Safety floor shaded zone polygon.
        double x65 = Floor65LineX;
        double x75 = Floor75LineX;
        double xEm = EmergencyLineX;
        double tier1X = Math.Min(x65, xEm);
        double tier2X = Math.Min(x75, xEm);
        double y0 = FanToY(0, h);
        double y40 = FanToY(FanCurveSafetyPolicy.Tier1MinFanPercent, h);
        double y65 = FanToY(FanCurveSafetyPolicy.Tier2MinFanPercent, h);
        double y100 = FanToY(100, h);

        SafetyFloorPolygonPoints = FreezePoints([
            new Point(tier1X, y0),
            new Point(tier1X, y40),
            new Point(tier2X, y40),
            new Point(tier2X, y65),
            new Point(xEm, y65),
            new Point(xEm, y100),
            new Point(w, y100),
            new Point(w, y0)
        ]);

        SafetyFloorOutlinePoints = FreezePoints([
            new Point(tier1X, y0),
            new Point(tier1X, y40),
            new Point(tier2X, y40),
            new Point(tier2X, y65),
            new Point(xEm, y65),
            new Point(xEm, y100),
            new Point(w, y100)
        ]);

        List<FanCurvePoint> rawPoints = BuildCurvePointList();
        FanCurveValidationResult validation = FanCurveSafetyPolicy.ValidateAndNormalizeCurve(rawPoints);
        IReadOnlyList<FanCurvePoint> normalized = validation.IsValid ? validation.NormalizedPoints : rawPoints;

        var userLine = new List<Point>(CurvePoints.Count + 2);
        if (CurvePoints.Count > 0)
        {
            userLine.Add(new Point(0, FanToY(CurvePoints[0].FanSpeedPercent, h)));
        }

        for (int i = 0; i < CurvePoints.Count; i++)
        {
            FanCurvePointViewModel pt = CurvePoints[i];
            int floor = FanCurveSafetyPolicy.GetHardSafetyFloorPercent(pt.TemperatureC, _capabilities?.ShutdownTemperatureThresholdC);
            int effective = Math.Max(pt.FanSpeedPercent, floor);
            pt.EffectiveFanSpeedPercent = effective;
            pt.IsSafetyFloorRaised = floor > pt.FanSpeedPercent;
            pt.CanvasX = TempToX(pt.TemperatureC, w);
            pt.CanvasY = FanToY(pt.FanSpeedPercent, h);
            userLine.Add(new Point(pt.CanvasX, pt.CanvasY));
        }

        if (CurvePoints.Count > 0)
        {
            userLine.Add(new Point(w, FanToY(CurvePoints[^1].FanSpeedPercent, h)));
        }

        UserCurveLinePoints = FreezePoints(userLine);

        // Effective curve sampled every 1 C to show exact hard safety steps.
        var effLine = new List<Point>((int)(GraphMaxTempC - GraphMinTempC) + 1);
        var effArea = new List<Point>((int)(GraphMaxTempC - GraphMinTempC) + 3) { new(0, h) };
        for (int t = (int)GraphMinTempC; t <= (int)GraphMaxTempC; t++)
        {
            int rawFan = FanCurveSafetyPolicy.EvaluateRawCurve(normalized, t);
            int floor = FanCurveSafetyPolicy.GetHardSafetyFloorPercent(t, _capabilities?.ShutdownTemperatureThresholdC);
            int effective = Math.Max(rawFan, floor);
            var p = new Point(TempToX(t, w), FanToY(effective, h));
            effLine.Add(p);
            effArea.Add(p);
        }

        effArea.Add(new Point(w, h));
        EffectiveCurveLinePoints = FreezePoints(effLine);
        EffectiveCurveAreaPoints = FreezePoints(effArea);

        UpdateLiveDotGeometry();
    }

    private void UpdateLiveDotGeometry()
    {
        if (!_lastTempC.HasValue || !_lastFanPercent.HasValue || _graphWidth <= 10.0 || _graphHeight <= 10.0)
        {
            HasLiveDot = false;
            return;
        }

        double x = TempToX(_lastTempC.Value, _graphWidth);
        double y = FanToY(_lastFanPercent.Value, _graphHeight);
        LiveCrosshairX = x;
        LiveCrosshairY = y;
        LiveDotLeft = x - LiveDotRadius;
        LiveDotTop = y - LiveDotRadius;
        HasLiveDot = true;
    }

    private void UpdateSafetyNoteText()
    {
        SafetyNoteDisplay = _localization.Format("Tuning_SafetyNoteBody", EffectiveEmergencyTempC);
    }

    private void SetStatusFromResult(TuningActionResult result)
    {
        bool isError = !result.Succeeded && !result.RequiresAdmin;
        bool isWarning = result.RequiresAdmin || result.IsNotSupported;
        SetStatus(result.MessageKey, isError, isWarning, result.MessageArgs);
    }

    private void SetStartupStatus(string key, bool error, bool warning, params object[] args)
    {
        SetStatus(key, error, warning, args);
        _startupFeedbackKey = key;
        _startupFeedbackArgs = args;
        IsStartupFeedbackError = error;
        IsStartupFeedbackWarning = warning;
        StartupFeedbackMessage = StatusMessage;
        HasStartupFeedbackMessage = HasStatusMessage;
    }

    private void SetStatus(string key, bool error, bool warning, params object[] args)
    {
        _statusKey = key;
        _statusArgs = args;
        IsStatusError = error;
        IsStatusWarning = warning;
        StatusMessage = args.Length > 0 ? _localization.Format(key, args) : _localization.GetString(key);
        HasStatusMessage = !string.IsNullOrWhiteSpace(StatusMessage);
    }

    private static double TempToX(double tempC, double width)
    {
        double normalized = (Math.Clamp(tempC, GraphMinTempC, GraphMaxTempC) - GraphMinTempC) / (GraphMaxTempC - GraphMinTempC);
        return normalized * width;
    }

    private static double FanToY(double fanPercent, double height)
    {
        double normalized = (Math.Clamp(fanPercent, GraphMinFanPct, GraphMaxFanPct) - GraphMinFanPct) / (GraphMaxFanPct - GraphMinFanPct);
        return height - (normalized * height);
    }

    private static PointCollection FreezePoints(IReadOnlyList<Point> points)
    {
        var collection = new PointCollection(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            collection.Add(points[i]);
        }

        collection.Freeze();
        return collection;
    }
}
