using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NvForge.Core.Experimental;
using NvForge.Core.Localization;
using NvForge.Core.Logging;

namespace NvForge.UI.ViewModels;

public enum ExperimentalLabTab
{
    GpuHealth = 0,
    AbTweakVerifier = 1,
    PowerAndFan = 2
}

public sealed partial class ThrottlePillDisplayItem : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly string _localizationKey;

    public ThrottlePillDisplayItem(string code, string localizationKey, ThrottlePillSeverity severity, ILocalizationService localization)
    {
        Code = code;
        _localizationKey = localizationKey;
        Severity = severity;
        _localization = localization;
    }

    public string Code { get; }
    public ThrottlePillSeverity Severity { get; }
    public string Label => _localization.GetString(_localizationKey);

    public bool IsOptimal => Severity == ThrottlePillSeverity.Optimal;
    public bool IsWarning => Severity == ThrottlePillSeverity.Warning;
    public bool IsCritical => Severity == ThrottlePillSeverity.Critical;
    public bool IsInfo => Severity == ThrottlePillSeverity.Info;

    public void Refresh() => OnPropertyChanged(nameof(Label));
}

/// <summary>
/// ViewModel for the opt-in Experimental Lab NVML telemetry monitor and sub-tabs.
/// </summary>
public sealed partial class ExperimentalLabViewModel : ObservableObject, IDisposable
{
    private const int SparklineCapacity = 60;

    private static readonly PointCollection EmptyPointCollection = CreateFrozenPointCollection(Array.Empty<SparklinePoint>());

    private readonly NvmlTelemetryService _telemetryService;
    private readonly ILocalizationService _localization;
    private readonly IDiagnosticLogger _logger;
    private readonly DispatcherTimer _pollTimer;
    private readonly TelemetryHistoryBuffer _tempHistory = new(SparklineCapacity);
    private readonly TelemetryHistoryBuffer _powerHistory = new(SparklineCapacity);

    private NvmlTelemetrySnapshot? _lastSnapshot;
    private ulong? _lastThrottleBitmask;
    private bool _lastThrottleNvmlAvailable;
    private double _chartWidth = 360.0;
    private double _chartHeight = 96.0;
    private bool _isViewActive;
    private bool _isSampling;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGpuHealthTab))]
    [NotifyPropertyChangedFor(nameof(IsAbVerifierTab))]
    [NotifyPropertyChangedFor(nameof(IsPowerAndFanTab))]
    private ExperimentalLabTab _activeTab = ExperimentalLabTab.GpuHealth;

    [ObservableProperty]
    private bool _isDryRunMode = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseResumeButtonText))]
    [NotifyPropertyChangedFor(nameof(PollingStateBadgeText))]
    private bool _isPaused;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNvmlUnavailable))]
    private bool _isNvmlAvailable;

    [ObservableProperty]
    private string _nvmlUnavailableMessage = string.Empty;

    [ObservableProperty]
    private string _lastUpdatedDisplay = "--";

    [ObservableProperty]
    private string _gpuTempDisplay = "--";

    [ObservableProperty]
    private bool _isTempWarm;

    [ObservableProperty]
    private bool _isTempHot;

    [ObservableProperty]
    private string _gpuUtilDisplay = "--";

    [ObservableProperty]
    private double _gpuUtilPercent;

    [ObservableProperty]
    private string _memoryUtilDisplay = "--";

    [ObservableProperty]
    private double _memoryUtilPercent;

    [ObservableProperty]
    private string _coreClockDisplay = "--";

    [ObservableProperty]
    private string _memoryClockDisplay = "--";

    [ObservableProperty]
    private string _powerUsageDisplay = "--";

    [ObservableProperty]
    private string _powerUsageShortDisplay = "--";

    [ObservableProperty]
    private double _powerUsagePercent;

    [ObservableProperty]
    private string _fanSpeedDisplay = "--";

    [ObservableProperty]
    private string _pcieCurrentLinkDisplay = "--";

    [ObservableProperty]
    private string _pcieMaxLinkDisplay = "--";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPcieHealthy))]
    [NotifyPropertyChangedFor(nameof(IsPcieIdlePowerSaving))]
    [NotifyPropertyChangedFor(nameof(IsPcieDegradedWarning))]
    [NotifyPropertyChangedFor(nameof(PcieHealthBadgeText))]
    private PcieLinkHealthStatus _pcieHealthStatus = PcieLinkHealthStatus.Unknown;

    [ObservableProperty]
    private PointCollection _tempLinePoints = EmptyPointCollection;

    [ObservableProperty]
    private PointCollection _tempAreaPoints = EmptyPointCollection;

    [ObservableProperty]
    private PointCollection _powerLinePoints = EmptyPointCollection;

    [ObservableProperty]
    private PointCollection _powerAreaPoints = EmptyPointCollection;

    [ObservableProperty]
    private string _tempMinMaxDisplay = "--";

    [ObservableProperty]
    private string _powerMinMaxDisplay = "--";

    [ObservableProperty]
    private string _historyWindowDisplay = "0 / 60s";

    [ObservableProperty]
    private bool _hasTempHistory;

    [ObservableProperty]
    private bool _hasPowerHistory;

    public ExperimentalLabViewModel(
        NvmlTelemetryService telemetryService,
        BenchmarkVerifierViewModel benchmarkVerifier,
        PowerFanTuningViewModel powerFanControl,
        ILocalizationService localization,
        IDiagnosticLogger logger,
        Dispatcher? dispatcher = null)
    {
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        BenchmarkVerifier = benchmarkVerifier ?? throw new ArgumentNullException(nameof(benchmarkVerifier));
        PowerFanControl = powerFanControl ?? throw new ArgumentNullException(nameof(powerFanControl));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        BenchmarkVerifier.IsDryRunMode = IsDryRunMode;
        PowerFanControl.IsDryRunMode = IsDryRunMode;
        PowerFanControl.PropertyChanged += OnPowerFanControlPropertyChanged;
        _historyWindowDisplay = _localization.Format("Lab_Sparkline_WindowFormat", 0, SparklineCapacity);

        Dispatcher targetDispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, targetDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1000)
        };
        _pollTimer.Tick += OnPollTimerTick;
    }

    public BenchmarkVerifierViewModel BenchmarkVerifier { get; }
    public PowerFanTuningViewModel PowerFanControl { get; }
    public ObservableCollection<ThrottlePillDisplayItem> ThrottlePills { get; } = [];

    public bool IsGpuHealthTab => ActiveTab == ExperimentalLabTab.GpuHealth;
    public bool IsAbVerifierTab => ActiveTab == ExperimentalLabTab.AbTweakVerifier;
    public bool IsPowerAndFanTab => ActiveTab == ExperimentalLabTab.PowerAndFan;
    public bool IsCustomFanCurveActive => PowerFanControl.IsLiveFanCurveActive;

    public bool IsNvmlUnavailable => !IsNvmlAvailable;
    public bool IsPcieHealthy => PcieHealthStatus == PcieLinkHealthStatus.Healthy;
    public bool IsPcieIdlePowerSaving => PcieHealthStatus == PcieLinkHealthStatus.IdlePowerSaving;
    public bool IsPcieDegradedWarning =>
        PcieHealthStatus is PcieLinkHealthStatus.DegradedLaneWidth or PcieLinkHealthStatus.DegradedGenerationUnderLoad;

    public string PauseResumeButtonText => IsPaused
        ? _localization.GetString("Lab_ResumeButton")
        : _localization.GetString("Lab_PauseButton");

    public string PollingStateBadgeText => IsPaused
        ? _localization.GetString("Lab_PollingPaused")
        : _localization.GetString("Lab_PollingActive");

    public string PcieHealthBadgeText => PcieHealthStatus switch
    {
        PcieLinkHealthStatus.Healthy => _localization.GetString("Lab_Pcie_BadgeHealthy"),
        PcieLinkHealthStatus.IdlePowerSaving => _localization.GetString("Lab_Pcie_BadgeIdle"),
        PcieLinkHealthStatus.DegradedLaneWidth or PcieLinkHealthStatus.DegradedGenerationUnderLoad =>
            _localization.GetString("Lab_Pcie_BadgeDegraded"),
        _ => _localization.GetString("Status_Unknown")
    };

    public string PcieExplanationDisplay => _lastSnapshot is null
        ? _localization.GetString("Lab_Pcie_Unknown")
        : _localization.GetString(_lastSnapshot.PcieLink.ExplanationKey);

    public string RawThrottleBitmaskDisplay => _lastSnapshot is null
        ? "0x0000000000000000"
        : $"0x{_lastSnapshot.RawThrottleBitmask:X16}";

    public void UpdateSparklineCanvasSize(double width, double height)
    {
        if (width <= 1.0 || height <= 1.0)
        {
            return;
        }

        if (Math.Abs(width - _chartWidth) < 0.5 && Math.Abs(height - _chartHeight) < 0.5)
        {
            return;
        }

        _chartWidth = width;
        _chartHeight = height;
        RebuildSparklines();
    }

    partial void OnActiveTabChanged(ExperimentalLabTab value)
    {
        UpdatePollingTimerState();
    }

    partial void OnIsDryRunModeChanged(bool value)
    {
        BenchmarkVerifier.IsDryRunMode = value;
        PowerFanControl.IsDryRunMode = value;
    }

    [RelayCommand]
    private void SelectTab(ExperimentalLabTab tab)
    {
        ActiveTab = tab;
    }

    public void SetViewActive(bool isActive)
    {
        if (_disposed)
        {
            return;
        }

        _isViewActive = isActive;
        UpdatePollingTimerState();
    }

    [RelayCommand]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        UpdatePollingTimerState();
    }

    private void UpdatePollingTimerState()
    {
        bool shouldPoll = !_disposed &&
                          _isViewActive &&
                          ActiveTab == ExperimentalLabTab.GpuHealth &&
                          !IsPaused;

        if (shouldPoll)
        {
            _ = SampleOnceAsync();
            if (!_pollTimer.IsEnabled)
            {
                _pollTimer.Start();
            }
        }
        else if (_pollTimer.IsEnabled)
        {
            _pollTimer.Stop();
        }

        if (!_disposed && _isViewActive && ActiveTab == ExperimentalLabTab.AbTweakVerifier)
        {
            _ = BenchmarkVerifier.InitializePresentMonDetectionAsync();
        }

        PowerFanControl.SetTabVisible(!_disposed && _isViewActive && ActiveTab == ExperimentalLabTab.PowerAndFan);
    }

    [RelayCommand]
    private async Task SampleNowAsync()
    {
        await SampleOnceAsync();
    }

    public void RefreshLocalizedTexts()
    {
        OnPropertyChanged(nameof(PauseResumeButtonText));
        OnPropertyChanged(nameof(PollingStateBadgeText));
        OnPropertyChanged(nameof(PcieHealthBadgeText));
        OnPropertyChanged(nameof(PcieExplanationDisplay));

        foreach (ThrottlePillDisplayItem pill in ThrottlePills)
        {
            pill.Refresh();
        }

        UpdateSparklineLabels();
        BenchmarkVerifier.RefreshLocalizedTexts();
        PowerFanControl.RefreshLocalizedTexts();
    }

    public void EnsureSafeHardwareShutdown() => PowerFanControl.EnsureSafeShutdown();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pollTimer.Stop();
        _pollTimer.Tick -= OnPollTimerTick;
        PowerFanControl.PropertyChanged -= OnPowerFanControlPropertyChanged;
        // Restore hardware Auto fan control before shutting down NVML in telemetry service.
        PowerFanControl.Dispose();
        BenchmarkVerifier.Dispose();
        _telemetryService.Dispose();
    }

    private void OnPowerFanControlPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PowerFanTuningViewModel.IsLiveFanCurveActive))
        {
            OnPropertyChanged(nameof(IsCustomFanCurveActive));
        }
    }

    private void OnPollTimerTick(object? sender, EventArgs e)
    {
        if (!_isViewActive || ActiveTab != ExperimentalLabTab.GpuHealth || IsPaused || _disposed)
        {
            return;
        }

        _ = SampleOnceAsync();
    }

    private async Task SampleOnceAsync()
    {
        if (_isSampling || _disposed)
        {
            return;
        }

        _isSampling = true;
        try
        {
            NvmlTelemetrySnapshot snapshot = await Task.Run(() => _telemetryService.Sample());
            if (_disposed)
            {
                return;
            }

            ApplySnapshot(snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("ExperimentalLab", $"NVML telemetry probe error: {ex.Message}");
        }
        finally
        {
            _isSampling = false;
        }
    }

    private void ApplySnapshot(NvmlTelemetrySnapshot snapshot)
    {
        _lastSnapshot = snapshot;
        IsNvmlAvailable = snapshot.IsNvmlAvailable;
        NvmlUnavailableMessage = snapshot.IsNvmlAvailable ? string.Empty : snapshot.StatusMessage;
        LastUpdatedDisplay = snapshot.SampledAtUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

        if (snapshot.TemperatureC.HasValue)
        {
            uint temp = snapshot.TemperatureC.Value;
            GpuTempDisplay = $"{temp} °C";
            IsTempHot = temp >= 86;
            IsTempWarm = temp is >= 78 and < 86;
        }
        else
        {
            GpuTempDisplay = "--";
            IsTempWarm = false;
            IsTempHot = false;
        }

        GpuUtilPercent = snapshot.GpuUtilizationPercent.HasValue
            ? Math.Clamp(snapshot.GpuUtilizationPercent.Value, 0.0, 100.0)
            : 0.0;
        GpuUtilDisplay = snapshot.GpuUtilizationPercent.HasValue ? $"{snapshot.GpuUtilizationPercent.Value}%" : "--";

        MemoryUtilPercent = snapshot.MemoryUtilizationPercent.HasValue
            ? Math.Clamp(snapshot.MemoryUtilizationPercent.Value, 0.0, 100.0)
            : 0.0;
        MemoryUtilDisplay = snapshot.MemoryUtilizationPercent.HasValue ? $"{snapshot.MemoryUtilizationPercent.Value}%" : "--";

        CoreClockDisplay = snapshot.GraphicsClockMHz.HasValue ? $"{snapshot.GraphicsClockMHz.Value} MHz" : "--";
        MemoryClockDisplay = snapshot.MemoryClockMHz.HasValue ? $"{snapshot.MemoryClockMHz.Value} MHz" : "--";

        if (snapshot.PowerUsageWatts.HasValue && snapshot.PowerLimitWatts.HasValue && snapshot.PowerLimitWatts.Value > 0.1)
        {
            double pct = Math.Clamp((snapshot.PowerUsageWatts.Value / snapshot.PowerLimitWatts.Value) * 100.0, 0.0, 100.0);
            PowerUsagePercent = pct;
            PowerUsageDisplay = string.Format(
                CultureInfo.InvariantCulture,
                "{0:F1} W / {1:F0} W",
                snapshot.PowerUsageWatts.Value,
                snapshot.PowerLimitWatts.Value);
            PowerUsageShortDisplay = string.Format(
                CultureInfo.InvariantCulture,
                "{0:F1} / {1:F0} W ({2:F0}%)",
                snapshot.PowerUsageWatts.Value,
                snapshot.PowerLimitWatts.Value,
                pct);
        }
        else if (snapshot.PowerUsageWatts.HasValue)
        {
            PowerUsagePercent = 0.0;
            PowerUsageDisplay = string.Format(CultureInfo.InvariantCulture, "{0:F1} W", snapshot.PowerUsageWatts.Value);
            PowerUsageShortDisplay = PowerUsageDisplay;
        }
        else
        {
            PowerUsagePercent = 0.0;
            PowerUsageDisplay = "--";
            PowerUsageShortDisplay = "--";
        }

        FanSpeedDisplay = snapshot.FanSpeedPercent.HasValue ? $"{snapshot.FanSpeedPercent.Value}%" : "--";

        PcieCurrentLinkDisplay = snapshot.PcieLink.CurrentLinkDisplay;
        PcieMaxLinkDisplay = snapshot.PcieLink.MaxLinkDisplay;
        PcieHealthStatus = snapshot.PcieLink.Status;

        if (!_lastThrottleBitmask.HasValue ||
            _lastThrottleBitmask.Value != snapshot.RawThrottleBitmask ||
            _lastThrottleNvmlAvailable != snapshot.IsNvmlAvailable)
        {
            _lastThrottleBitmask = snapshot.RawThrottleBitmask;
            _lastThrottleNvmlAvailable = snapshot.IsNvmlAvailable;
            ThrottlePills.Clear();
            foreach (ThrottleReasonPill pill in snapshot.ThrottlePills)
            {
                ThrottlePills.Add(new ThrottlePillDisplayItem(pill.Code, pill.LocalizationKey, pill.Severity, _localization));
            }
        }

        if (snapshot.SampleSucceeded)
        {
            if (snapshot.TemperatureC.HasValue)
            {
                _tempHistory.Add(snapshot.TemperatureC.Value);
            }

            if (snapshot.PowerUsageWatts.HasValue)
            {
                _powerHistory.Add(snapshot.PowerUsageWatts.Value);
            }
        }

        RebuildSparklines();

        OnPropertyChanged(nameof(PcieExplanationDisplay));
        OnPropertyChanged(nameof(RawThrottleBitmaskDisplay));
    }

    private void RebuildSparklines()
    {
        SparklineGeometry tempGeo = _tempHistory.BuildSparkline(_chartWidth, _chartHeight, paddingTop: 6, paddingBottom: 6, minSpan: 6.0);
        TempLinePoints = CreateFrozenPointCollection(tempGeo.LinePoints);
        TempAreaPoints = CreateFrozenPointCollection(tempGeo.AreaPoints);
        HasTempHistory = _tempHistory.Count > 0;

        SparklineGeometry powerGeo = _powerHistory.BuildSparkline(_chartWidth, _chartHeight, paddingTop: 6, paddingBottom: 6, minSpan: 10.0);
        PowerLinePoints = CreateFrozenPointCollection(powerGeo.LinePoints);
        PowerAreaPoints = CreateFrozenPointCollection(powerGeo.AreaPoints);
        HasPowerHistory = _powerHistory.Count > 0;

        int maxSamples = Math.Max(_tempHistory.Count, _powerHistory.Count);
        HistoryWindowDisplay = _localization.Format("Lab_Sparkline_WindowFormat", maxSamples, SparklineCapacity);
        UpdateSparklineLabels();
    }

    private void UpdateSparklineLabels()
    {
        int maxSamples = Math.Max(_tempHistory.Count, _powerHistory.Count);
        HistoryWindowDisplay = _localization.Format("Lab_Sparkline_WindowFormat", maxSamples, SparklineCapacity);

        string minLabel = _localization.GetString("Lab_Sparkline_Min");
        string maxLabel = _localization.GetString("Lab_Sparkline_Max");

        TempMinMaxDisplay = _tempHistory.Min.HasValue && _tempHistory.Max.HasValue
            ? string.Format(CultureInfo.InvariantCulture, "{0} {1:F0} °C  |  {2} {3:F0} °C", minLabel, _tempHistory.Min.Value, maxLabel, _tempHistory.Max.Value)
            : "--";

        PowerMinMaxDisplay = _powerHistory.Min.HasValue && _powerHistory.Max.HasValue
            ? string.Format(CultureInfo.InvariantCulture, "{0} {1:F1} W  |  {2} {3:F1} W", minLabel, _powerHistory.Min.Value, maxLabel, _powerHistory.Max.Value)
            : "--";
    }

    private static PointCollection CreateFrozenPointCollection(IReadOnlyList<SparklinePoint> points)
    {
        var collection = new PointCollection(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            collection.Add(new Point(points[i].X, points[i].Y));
        }

        collection.Freeze();
        return collection;
    }
}
