using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NvForge.Core.Abstractions;
using NvForge.Core.Experimental;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using NvForge.Core.Tools;

namespace NvForge.UI.ViewModels;

public sealed record BenchmarkDurationOption(int Seconds, string Label);

public sealed record BenchmarkComparisonRow(
    string MetricLabel,
    string RunAValue,
    string RunBValue,
    string DeltaValue,
    bool IsPositiveDelta,
    bool IsNegativeDelta);

/// <summary>
/// ViewModel for the PresentMon A/B Tweak Verifier tab in Experimental Lab.
/// </summary>
public sealed partial class BenchmarkVerifierViewModel : ObservableObject, IDisposable
{
    private static readonly PointCollection EmptyPointCollection = CreateFrozenPointCollection(Array.Empty<SparklinePoint>());

    private readonly PresentMonCsvParser _csvParser;
    private readonly PresentMonCaptureService _captureService;
    private readonly AppSettingsService _settingsService;
    private readonly IPresentMonProvisioningService? _presentMonProvisioningService;
    private readonly IShellLauncher _shellLauncher;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly ILocalizationService _localization;
    private readonly IDiagnosticLogger _logger;

    private BenchmarkRunData? _runA;
    private BenchmarkRunData? _runB;
    private BenchmarkComparisonResult? _comparison;
    private CancellationTokenSource? _captureCts;
    private CancellationTokenSource? _presentMonDownloadCts;
    private double _chartWidth = 560.0;
    private double _chartHeight = 176.0;
    private bool _isApplyingDefaultLabels;
    private bool _isRunALabelCustom;
    private bool _isRunBLabelCustom;
    private string? _statusKey;
    private object[] _statusArgs = [];
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveMode))]
    [NotifyPropertyChangedFor(nameof(CaptureButtonText))]
    [NotifyPropertyChangedFor(nameof(DownloadPresentMonButtonText))]
    private bool _isDryRunMode = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNonAdmin))]
    private bool _isAdministrator;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPresentMonDetected))]
    [NotifyPropertyChangedFor(nameof(PresentMonStatusText))]
    private string _presentMonPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CaptureButtonText))]
    private int _selectedDurationSeconds = 60;

    [ObservableProperty]
    private string _processNameFilter = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotCapturing))]
    private bool _isCapturing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotDownloadingPresentMon))]
    private bool _isDownloadingPresentMon;

    [ObservableProperty]
    private double _presentMonDownloadProgressPercent;

    [ObservableProperty]
    private string _presentMonDownloadProgressText = string.Empty;

    [ObservableProperty]
    private string _captureProgressText = string.Empty;

    [ObservableProperty]
    private string _runALabel = string.Empty;

    [ObservableProperty]
    private string _runBLabel = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRunA))]
    [NotifyPropertyChangedFor(nameof(HasAnyRun))]
    [NotifyPropertyChangedFor(nameof(HasComparison))]
    [NotifyPropertyChangedFor(nameof(HasChartData))]
    private bool _isRunALoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRunB))]
    [NotifyPropertyChangedFor(nameof(HasAnyRun))]
    [NotifyPropertyChangedFor(nameof(HasComparison))]
    [NotifyPropertyChangedFor(nameof(HasChartData))]
    private bool _isRunBLoaded;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _hasStatusMessage;

    [ObservableProperty]
    private bool _isStatusError;

    [ObservableProperty]
    private bool _copiedFeedbackVisible;

    [ObservableProperty]
    private PointCollection _runAChartPoints = EmptyPointCollection;

    [ObservableProperty]
    private PointCollection _runBChartPoints = EmptyPointCollection;

    [ObservableProperty]
    private double _chartCanvasWidth = 560.0;

    [ObservableProperty]
    private string _chartScaleMinDisplay = "--";

    [ObservableProperty]
    private string _chartScaleMidDisplay = "--";

    [ObservableProperty]
    private string _chartScaleMaxDisplay = "--";

    [ObservableProperty]
    private string _chartFooterSummaryDisplay = string.Empty;

    [ObservableProperty]
    private string _runAP99LegendDisplay = string.Empty;

    [ObservableProperty]
    private string _runBP99LegendDisplay = string.Empty;

    [ObservableProperty]
    private double _runAP99LineY;

    [ObservableProperty]
    private double _runBP99LineY;

    [ObservableProperty]
    private bool _hasRunAP99Line;

    [ObservableProperty]
    private bool _hasRunBP99Line;

    public BenchmarkVerifierViewModel(
        PresentMonCsvParser csvParser,
        PresentMonCaptureService captureService,
        AppSettingsService settingsService,
        IShellLauncher shellLauncher,
        IPrivilegeChecker privilegeChecker,
        ILocalizationService localization,
        IDiagnosticLogger logger,
        IPresentMonProvisioningService? presentMonProvisioningService = null)
    {
        _csvParser = csvParser ?? throw new ArgumentNullException(nameof(csvParser));
        _captureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _shellLauncher = shellLauncher ?? throw new ArgumentNullException(nameof(shellLauncher));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _presentMonProvisioningService = presentMonProvisioningService;

        DurationOptions =
        [
            new BenchmarkDurationOption(30, "30s"),
            new BenchmarkDurationOption(60, "60s"),
            new BenchmarkDurationOption(90, "90s"),
            new BenchmarkDurationOption(120, "120s")
        ];

        IsAdministrator = _privilegeChecker.IsAdministrator();
        ApplyDefaultRunLabels();
    }

    private int _presentMonInitStarted;

    public async Task InitializePresentMonDetectionAsync()
    {
        if (_disposed || !string.IsNullOrWhiteSpace(PresentMonPath) ||
            Interlocked.CompareExchange(ref _presentMonInitStarted, 1, 0) != 0)
        {
            return;
        }

        string? detected = await Task.Run(() =>
        {
            AppSettings settings = _settingsService.Load();
            return _captureService.DetectPresentMonPath(settings.PresentMonPath);
        });

        if (!_disposed && string.IsNullOrWhiteSpace(PresentMonPath) && !string.IsNullOrWhiteSpace(detected))
        {
            PresentMonPath = detected;
        }
    }

    public IReadOnlyList<BenchmarkDurationOption> DurationOptions { get; }
    public ObservableCollection<BenchmarkComparisonRow> ComparisonRows { get; } = [];

    public bool IsLiveMode => !IsDryRunMode;
    public bool IsNonAdmin => !IsAdministrator;
    public bool IsNotCapturing => !IsCapturing;
    public bool IsNotDownloadingPresentMon => !IsDownloadingPresentMon;
    public bool CanDownloadPresentMon => _presentMonProvisioningService is not null;
    public bool IsPresentMonDetected => !string.IsNullOrWhiteSpace(PresentMonPath);
    public bool HasRunA => IsRunALoaded && _runA is not null;
    public bool HasRunB => IsRunBLoaded && _runB is not null;
    public bool HasAnyRun => HasRunA || HasRunB;
    public bool HasComparison => _comparison is not null;
    public bool HasChartData => HasRunA || HasRunB;

    public string PresentMonStatusText => IsPresentMonDetected
        ? _localization.Format("Bench_PresentMonFound", PresentMonPath)
        : _localization.GetString("Bench_PresentMonMissing");

    public string CaptureButtonText => IsDryRunMode
        ? _localization.Format("Bench_CaptureDryRunFormat", SelectedDurationSeconds)
        : _localization.Format("Bench_CaptureLiveFormat", SelectedDurationSeconds);

    public string DownloadPresentMonButtonText => IsDryRunMode
        ? _localization.GetString("Bench_DownloadPresentMonDryRunButton")
        : _localization.GetString("Bench_DownloadPresentMonButton");

    // Run A formatted summary
    public string RunASourceDisplay => FormatSourceDisplay(_runA);
    public string RunAAppDisplay => FormatAppDisplay(_runA);
    public string RunAFramesDurationDisplay => FormatFramesDuration(_runA);
    public string RunAAvgFpsDisplay => _runA is null ? "--" : string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", _runA.Metrics.AverageFps);
    public string RunAOnePercentLowDisplay => _runA is null ? "--" : string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", _runA.Metrics.OnePercentLowFps);
    public string RunAZeroPointOnePercentLowDisplay => _runA is null ? "--" : string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", _runA.Metrics.ZeroPointOnePercentLowFps);
    public string RunAStuttersDisplay => FormatStuttersDisplay(_runA);
    public string RunAFrameTimeDetailDisplay => FormatFrameTimeDetail(_runA);

    // Run B formatted summary
    public string RunBSourceDisplay => FormatSourceDisplay(_runB);
    public string RunBAppDisplay => FormatAppDisplay(_runB);
    public string RunBFramesDurationDisplay => FormatFramesDuration(_runB);
    public string RunBAvgFpsDisplay => _runB is null ? "--" : string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", _runB.Metrics.AverageFps);
    public string RunBOnePercentLowDisplay => _runB is null ? "--" : string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", _runB.Metrics.OnePercentLowFps);
    public string RunBZeroPointOnePercentLowDisplay => _runB is null ? "--" : string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", _runB.Metrics.ZeroPointOnePercentLowFps);
    public string RunBStuttersDisplay => FormatStuttersDisplay(_runB);
    public string RunBFrameTimeDetailDisplay => FormatFrameTimeDetail(_runB);

    // Verdict & warnings
    public bool IsVerdictImproved => _comparison?.Verdict == BenchmarkVerdict.Improved;
    public bool IsVerdictRegressed => _comparison?.Verdict == BenchmarkVerdict.Regressed;
    public bool IsVerdictNeutral => _comparison?.Verdict == BenchmarkVerdict.NoMeasurableDifference;

    public string VerdictBadgeText => _comparison?.Verdict switch
    {
        BenchmarkVerdict.Improved => _localization.GetString("Bench_Verdict_Improved"),
        BenchmarkVerdict.Regressed => _localization.GetString("Bench_Verdict_Regressed"),
        BenchmarkVerdict.NoMeasurableDifference => _localization.GetString("Bench_Verdict_Neutral"),
        _ => string.Empty
    };

    public string VerdictSummaryText
    {
        get
        {
            if (_comparison is null)
            {
                return string.Empty;
            }

            BenchmarkMetricDelta d = _comparison.Delta;
            return _comparison.Verdict switch
            {
                BenchmarkVerdict.Improved => _localization.Format(
                    "Bench_VerdictSummary_Improved",
                    FormatSignedPercent(d.AverageFpsDeltaPercent),
                    FormatSignedPercent(d.OnePercentLowFpsDeltaPercent)),
                BenchmarkVerdict.Regressed => _localization.Format(
                    "Bench_VerdictSummary_Regressed",
                    FormatSignedPercent(d.AverageFpsDeltaPercent),
                    FormatSignedPercent(d.OnePercentLowFpsDeltaPercent)),
                _ => _localization.Format(
                    "Bench_VerdictSummary_Neutral",
                    FormatSignedPercent(d.AverageFpsDeltaPercent),
                    FormatSignedPercent(d.OnePercentLowFpsDeltaPercent))
            };
        }
    }

    public bool HasAnyWarning => _comparison?.HasAnyWarning == true;
    public bool HasLowSampleWarning => _comparison?.LowSampleWarning == true;
    public bool HasAppMismatchWarning => _comparison?.AppMismatchWarning == true;
    public bool HasDurationMismatchWarning => _comparison?.DurationMismatchWarning == true;

    public string LowSampleWarningText => HasLowSampleWarning
        ? _localization.Format("Bench_Warn_LowSamples", TweakVerdictEvaluator.MinimumRecommendedFrames)
        : string.Empty;

    public string AppMismatchWarningText => HasAppMismatchWarning && _comparison is not null
        ? _localization.Format(
            "Bench_Warn_AppMismatch",
            _comparison.RunA.ApplicationName,
            _comparison.RunB.ApplicationName)
        : string.Empty;

    public string DurationMismatchWarningText => HasDurationMismatchWarning && _comparison is not null
        ? _localization.Format(
            "Bench_Warn_DurationMismatch",
            string.Format(CultureInfo.InvariantCulture, "{0:F0}%", _comparison.DurationDifferencePercent))
        : string.Empty;

    partial void OnRunALabelChanged(string value)
    {
        if (!_isApplyingDefaultLabels)
        {
            _isRunALabelCustom = !string.IsNullOrWhiteSpace(value);
        }

        if (_runA is not null)
        {
            _runA = _runA with { Label = EffectiveLabel(value, "Bench_DefaultRunALabel") };
            RecomputeComparisonAndChart();
        }
    }

    partial void OnRunBLabelChanged(string value)
    {
        if (!_isApplyingDefaultLabels)
        {
            _isRunBLabelCustom = !string.IsNullOrWhiteSpace(value);
        }

        if (_runB is not null)
        {
            _runB = _runB with { Label = EffectiveLabel(value, "Bench_DefaultRunBLabel") };
            RecomputeComparisonAndChart();
        }
    }

    public void UpdateChartCanvasSize(double width, double height)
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
        ChartCanvasWidth = width;
        RebuildChartGeometry();
    }

    [RelayCommand]
    private void BrowsePresentMon()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Intel PresentMon CLI (PresentMon*.exe)|PresentMon*.exe|Executable (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        (bool isValid, string? error) = PresentMonCaptureService.ValidateExecutablePath(dialog.FileName);
        if (!isValid)
        {
            SetStatus("Bench_ErrorInvalidPresentMonDetail", isError: true, error ?? string.Empty);
            _logger.LogWarning("PresentMonCapture", $"Rejected executable '{dialog.FileName}': {error}");
            return;
        }

        PresentMonPath = dialog.FileName;
        string savedPath = PresentMonPath;
        _ = Task.Run(() =>
        {
            AppSettings current = _settingsService.Load();
            _settingsService.Save(current with { SchemaVersion = 1, PresentMonPath = savedPath });
        });
        SetStatus("Bench_StatusPresentMonConfigured", isError: false, PresentMonPath);
        _logger.LogInfo("PresentMonCapture", $"Configured PresentMon executable: '{PresentMonPath}'.");
    }

    [RelayCommand]
    private void OpenPresentMonReleases()
    {
        _shellLauncher.OpenUrl(PresentMonCaptureService.OfficialReleasesUrl);
    }

    [RelayCommand]
    private async Task DownloadPresentMonAsync()
    {
        if (IsDownloadingPresentMon || _presentMonProvisioningService is null)
        {
            return;
        }

        _presentMonDownloadCts?.Cancel();
        _presentMonDownloadCts?.Dispose();
        _presentMonDownloadCts = new CancellationTokenSource();
        CancellationToken ct = _presentMonDownloadCts.Token;

        IsDownloadingPresentMon = true;
        PresentMonDownloadProgressPercent = 0;
        PresentMonDownloadProgressText = _localization.GetString("ToolDl_StageDownloading");

        try
        {
            var progress = new Progress<ToolDownloadProgress>(p =>
            {
                PresentMonDownloadProgressPercent = p.Percentage;
                string stageText = p.Stage switch
                {
                    "verifying" => _localization.GetString("ToolDl_StageVerifying"),
                    _ => _localization.GetString("ToolDl_StageDownloading")
                };
                PresentMonDownloadProgressText = p.TotalBytes is > 0
                    ? $"{stageText} ({p.Percentage:F0}%)"
                    : stageText;
            });

            ToolProvisioningResult result = await _presentMonProvisioningService
                .ProvisionAsync(IsDryRunMode, progress, ct);

            if (result.WasDryRun)
            {
                SetStatus("ToolDl_PresentMonDryRunSuccess", isError: false, result.DownloadUrl, result.ExecutablePath);
                return;
            }

            if (result.WasCancelled)
            {
                SetStatus("ToolDl_Cancelled", isError: false);
                return;
            }

            if (!result.Succeeded)
            {
                if (!string.IsNullOrWhiteSpace(result.ErrorLocalizationKey))
                {
                    SetStatus(result.ErrorLocalizationKey, isError: true);
                }
                else
                {
                    SetRawStatus(result.ErrorMessage, isError: true);
                }

                return;
            }

            PresentMonPath = result.ExecutablePath;
            string savedPath = PresentMonPath;
            _ = Task.Run(() =>
            {
                AppSettings current = _settingsService.Load();
                _settingsService.Save(current with { SchemaVersion = 1, PresentMonPath = savedPath });
            });
            SetStatus("ToolDl_PresentMonLiveSuccess", isError: false, result.Version, result.ExecutablePath);
        }
        catch (OperationCanceledException)
        {
            SetStatus("ToolDl_Cancelled", isError: false);
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("ToolProvisioning.PresentMon", $"Unexpected error: {ex.Message}");
        }
        finally
        {
            IsDownloadingPresentMon = false;
            PresentMonDownloadProgressPercent = 0;
            PresentMonDownloadProgressText = string.Empty;
        }
    }

    [RelayCommand]
    private void CancelPresentMonDownload()
    {
        _presentMonDownloadCts?.Cancel();
    }

    [RelayCommand]
    private async Task ImportRunACsvAsync()
    {
        await BrowseAndImportCsvAsync(BenchmarkRunSlot.RunA);
    }

    [RelayCommand]
    private async Task ImportRunBCsvAsync()
    {
        await BrowseAndImportCsvAsync(BenchmarkRunSlot.RunB);
    }

    [RelayCommand]
    private async Task CaptureRunAAsync()
    {
        await CaptureSlotAsync(BenchmarkRunSlot.RunA);
    }

    [RelayCommand]
    private async Task CaptureRunBAsync()
    {
        await CaptureSlotAsync(BenchmarkRunSlot.RunB);
    }

    [RelayCommand]
    private void CancelCapture()
    {
        _captureCts?.Cancel();
    }

    [RelayCommand]
    private void ClearRunA()
    {
        _runA = null;
        IsRunALoaded = false;
        NotifyRunPropertiesChanged(BenchmarkRunSlot.RunA);
        RecomputeComparisonAndChart();
    }

    [RelayCommand]
    private void ClearRunB()
    {
        _runB = null;
        IsRunBLoaded = false;
        NotifyRunPropertiesChanged(BenchmarkRunSlot.RunB);
        RecomputeComparisonAndChart();
    }

    [RelayCommand]
    private void ClearAllRuns()
    {
        _runA = null;
        _runB = null;
        IsRunALoaded = false;
        IsRunBLoaded = false;
        ClearStatus();
        NotifyRunPropertiesChanged(BenchmarkRunSlot.RunA);
        NotifyRunPropertiesChanged(BenchmarkRunSlot.RunB);
        RecomputeComparisonAndChart();
    }

    [RelayCommand]
    private async Task CopyMarkdownReportAsync()
    {
        if (_comparison is null)
        {
            return;
        }

        try
        {
            string markdown = BenchmarkReportFormatter.ToMarkdown(_comparison);
            Clipboard.SetText(markdown);
            _logger.LogInfo("PresentMonVerifier", "Copied PresentMon A/B Markdown report to clipboard.");

            CopiedFeedbackVisible = true;
            await Task.Delay(2200);
            CopiedFeedbackVisible = false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("PresentMonVerifier", $"Unable to copy benchmark report: {ex.Message}");
        }
    }

    public async Task LoadCsvFileAsync(BenchmarkRunSlot slot, string filePath, string? targetProcessFilter = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        ClearStatus();
        PresentMonParseResult parsed = await _csvParser.ParseFileAsync(filePath, targetProcessFilter);
        if (!parsed.Succeeded)
        {
            SetStatus("Bench_StatusCsvLoadFailed", isError: true, parsed.ErrorMessage);
            return;
        }

        (FrameTimeMetrics metrics, IReadOnlyList<double> downsampled) = await Task.Run(() =>
        {
            FrameTimeMetrics analyzed = FrameTimeAnalyzer.Analyze(parsed.FrameTimesMs, parsed.DurationSeconds);
            IReadOnlyList<double> sampled = FrameTimeChartSampler.Downsample(parsed.FrameTimesMs, FrameTimeChartSampler.DefaultTargetPoints);
            return (analyzed, sampled);
        });

        string label = slot == BenchmarkRunSlot.RunA
            ? EffectiveLabel(RunALabel, "Bench_DefaultRunALabel")
            : EffectiveLabel(RunBLabel, "Bench_DefaultRunBLabel");

        var run = new BenchmarkRunData(
            Slot: slot,
            Label: label,
            SourceFilePath: parsed.FilePath,
            ApplicationName: parsed.ApplicationName,
            SkippedRowCount: parsed.SkippedRowCount,
            Metrics: metrics,
            ChartFrameTimesMs: downsampled,
            LoadedAtUtc: DateTime.UtcNow);

        if (slot == BenchmarkRunSlot.RunA)
        {
            _runA = run;
            IsRunALoaded = true;
        }
        else
        {
            _runB = run;
            IsRunBLoaded = true;
        }

        NotifyRunPropertiesChanged(slot);
        RecomputeComparisonAndChart();

        string slotTag = slot == BenchmarkRunSlot.RunA ? "Run A" : "Run B";
        SetStatus("Bench_StatusCsvLoaded", isError: false, slotTag, metrics.FrameCount, Path.GetFileName(parsed.FilePath));
    }

    public void RefreshLocalizedTexts()
    {
        ApplyDefaultRunLabels();
        OnPropertyChanged(nameof(PresentMonStatusText));
        OnPropertyChanged(nameof(CaptureButtonText));
        OnPropertyChanged(nameof(DownloadPresentMonButtonText));

        NotifyRunPropertiesChanged(BenchmarkRunSlot.RunA);
        NotifyRunPropertiesChanged(BenchmarkRunSlot.RunB);

        if (_runA is not null)
        {
            _runA = _runA with { Label = EffectiveLabel(RunALabel, "Bench_DefaultRunALabel") };
        }

        if (_runB is not null)
        {
            _runB = _runB with { Label = EffectiveLabel(RunBLabel, "Bench_DefaultRunBLabel") };
        }

        RecomputeComparisonAndChart();
        RefreshStatusBanner();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _captureCts?.Cancel();
        _captureCts?.Dispose();
        _presentMonDownloadCts?.Cancel();
        _presentMonDownloadCts?.Dispose();
    }

    private async Task BrowseAndImportCsvAsync(BenchmarkRunSlot slot)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "PresentMon CSV (*.csv)|*.csv|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() == true)
        {
            await LoadCsvFileAsync(slot, dialog.FileName);
        }
    }

    private async Task CaptureSlotAsync(BenchmarkRunSlot slot)
    {
        if (IsCapturing)
        {
            return;
        }

        if (!IsPresentMonDetected)
        {
            SetStatus("Bench_ErrorPresentMonMissing", isError: true);
            return;
        }

        _captureCts?.Cancel();
        _captureCts?.Dispose();
        _captureCts = new CancellationTokenSource();
        CancellationToken ct = _captureCts.Token;

        IsCapturing = true;
        ClearStatus();
        string slotTag = slot == BenchmarkRunSlot.RunA ? "Run A" : "Run B";
        CaptureProgressText = IsDryRunMode
            ? _localization.Format("Bench_CapturingDryRun", slotTag)
            : _localization.Format("Bench_CapturingLive", slotTag, SelectedDurationSeconds);

        try
        {
            var request = new PresentMonCaptureRequest
            {
                Slot = slot,
                PresentMonExePath = PresentMonPath,
                DurationSeconds = SelectedDurationSeconds,
                ProcessNameFilter = ProcessNameFilter,
                IsDryRun = IsDryRunMode
            };

            PresentMonCaptureResult result = await _captureService.StartCaptureAsync(request, ct);
            if (result.WasDryRun)
            {
                SetStatus("Bench_StatusDryRunPreview", isError: false, result.CommandPreview);
                return;
            }

            if (result.WasCancelled)
            {
                SetStatus("Bench_StatusCaptureCancelled", isError: false);
                return;
            }

            if (!result.Succeeded)
            {
                if (!string.IsNullOrWhiteSpace(result.ErrorLocalizationKey))
                {
                    SetStatus(result.ErrorLocalizationKey, isError: true);
                }
                else
                {
                    SetRawStatus(result.ErrorMessage, isError: true);
                }

                return;
            }

            await LoadCsvFileAsync(slot, result.OutputCsvPath, request.ProcessNameFilter);
        }
        catch (Exception ex)
        {
            SetRawStatus(ex.Message, isError: true);
            _logger.LogError("PresentMonCapture", $"Unexpected capture error: {ex.Message}");
        }
        finally
        {
            IsCapturing = false;
            CaptureProgressText = string.Empty;
        }
    }

    private void RecomputeComparisonAndChart()
    {
        ComparisonRows.Clear();

        if (_runA is not null && _runB is not null)
        {
            _comparison = TweakVerdictEvaluator.Evaluate(_runA, _runB);
            PopulateComparisonRows(_comparison);
        }
        else
        {
            _comparison = null;
        }

        OnPropertyChanged(nameof(HasComparison));
        OnPropertyChanged(nameof(IsVerdictImproved));
        OnPropertyChanged(nameof(IsVerdictRegressed));
        OnPropertyChanged(nameof(IsVerdictNeutral));
        OnPropertyChanged(nameof(VerdictBadgeText));
        OnPropertyChanged(nameof(VerdictSummaryText));
        OnPropertyChanged(nameof(HasAnyWarning));
        OnPropertyChanged(nameof(HasLowSampleWarning));
        OnPropertyChanged(nameof(HasAppMismatchWarning));
        OnPropertyChanged(nameof(HasDurationMismatchWarning));
        OnPropertyChanged(nameof(LowSampleWarningText));
        OnPropertyChanged(nameof(AppMismatchWarningText));
        OnPropertyChanged(nameof(DurationMismatchWarningText));

        RebuildChartGeometry();
    }

    private void PopulateComparisonRows(BenchmarkComparisonResult cmp)
    {
        FrameTimeMetrics a = cmp.RunA.Metrics;
        FrameTimeMetrics b = cmp.RunB.Metrics;
        BenchmarkMetricDelta d = cmp.Delta;

        ComparisonRows.Add(new BenchmarkComparisonRow(
            _localization.GetString("Bench_Row_AvgFps"),
            string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", a.AverageFps),
            string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", b.AverageFps),
            FormatSignedPercent(d.AverageFpsDeltaPercent),
            IsPositiveDelta: d.AverageFpsDeltaPercent >= TweakVerdictEvaluator.MarginOfErrorPercent,
            IsNegativeDelta: d.AverageFpsDeltaPercent <= -TweakVerdictEvaluator.MarginOfErrorPercent));

        ComparisonRows.Add(new BenchmarkComparisonRow(
            _localization.GetString("Bench_Row_OnePercentLow"),
            string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", a.OnePercentLowFps),
            string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", b.OnePercentLowFps),
            FormatSignedPercent(d.OnePercentLowFpsDeltaPercent),
            IsPositiveDelta: d.OnePercentLowFpsDeltaPercent >= TweakVerdictEvaluator.MarginOfErrorPercent,
            IsNegativeDelta: d.OnePercentLowFpsDeltaPercent <= -TweakVerdictEvaluator.MarginOfErrorPercent));

        ComparisonRows.Add(new BenchmarkComparisonRow(
            _localization.GetString("Bench_Row_ZeroPointOnePercentLow"),
            string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", a.ZeroPointOnePercentLowFps),
            string.Format(CultureInfo.InvariantCulture, "{0:F1} FPS", b.ZeroPointOnePercentLowFps),
            FormatSignedPercent(d.ZeroPointOnePercentLowFpsDeltaPercent),
            IsPositiveDelta: d.ZeroPointOnePercentLowFpsDeltaPercent >= TweakVerdictEvaluator.MarginOfErrorPercent,
            IsNegativeDelta: d.ZeroPointOnePercentLowFpsDeltaPercent <= -TweakVerdictEvaluator.MarginOfErrorPercent));

        ComparisonRows.Add(new BenchmarkComparisonRow(
            _localization.GetString("Bench_Row_AvgFrameTime"),
            string.Format(CultureInfo.InvariantCulture, "{0:F2} ms", a.AverageFrameTimeMs),
            string.Format(CultureInfo.InvariantCulture, "{0:F2} ms", b.AverageFrameTimeMs),
            FormatSignedPercent(d.AverageFrameTimeDeltaPercent),
            IsPositiveDelta: d.AverageFrameTimeDeltaPercent <= -TweakVerdictEvaluator.MarginOfErrorPercent,
            IsNegativeDelta: d.AverageFrameTimeDeltaPercent >= TweakVerdictEvaluator.MarginOfErrorPercent));

        double medianDeltaPct = a.MedianFrameTimeMs > 0.0
            ? ((b.MedianFrameTimeMs - a.MedianFrameTimeMs) / a.MedianFrameTimeMs) * 100.0
            : 0.0;
        ComparisonRows.Add(new BenchmarkComparisonRow(
            _localization.GetString("Bench_Row_MedianFrameTime"),
            string.Format(CultureInfo.InvariantCulture, "{0:F2} ms", a.MedianFrameTimeMs),
            string.Format(CultureInfo.InvariantCulture, "{0:F2} ms", b.MedianFrameTimeMs),
            FormatSignedPercent(medianDeltaPct),
            IsPositiveDelta: medianDeltaPct <= -TweakVerdictEvaluator.MarginOfErrorPercent,
            IsNegativeDelta: medianDeltaPct >= TweakVerdictEvaluator.MarginOfErrorPercent));

        ComparisonRows.Add(new BenchmarkComparisonRow(
            _localization.GetString("Bench_Row_StdDev"),
            string.Format(CultureInfo.InvariantCulture, "{0:F2} ms", a.FrameTimeStdDevMs),
            string.Format(CultureInfo.InvariantCulture, "{0:F2} ms", b.FrameTimeStdDevMs),
            string.Format(CultureInfo.InvariantCulture, "{0:+0.00;-0.00;0.00} ms", b.FrameTimeStdDevMs - a.FrameTimeStdDevMs),
            IsPositiveDelta: false,
            IsNegativeDelta: false));

        string stutterDeltaDisplay = d.StutterCountDeltaPercent.HasValue
            ? string.Format(CultureInfo.InvariantCulture, "{0:+0;-0;0} ({1:+0.0;-0.0;0.0}%)", d.StutterCountDelta, d.StutterCountDeltaPercent.Value)
            : string.Format(CultureInfo.InvariantCulture, "{0:+0;-0;0}", d.StutterCountDelta);

        bool stutterImproved = a.StutterCount >= 5 && d.StutterCountDelta < 0 &&
                               ((a.StutterCount - b.StutterCount) * 100.0 / a.StutterCount) >= 35.0;
        bool stutterRegressed = d.StutterCountDelta >= 5 &&
                                (a.StutterCount == 0 || (d.StutterCountDelta * 100.0 / a.StutterCount) >= 50.0);

        ComparisonRows.Add(new BenchmarkComparisonRow(
            _localization.GetString("Bench_Row_Stutters"),
            string.Format(CultureInfo.InvariantCulture, "{0} ({1:F2}%)", a.StutterCount, a.StutterPercent),
            string.Format(CultureInfo.InvariantCulture, "{0} ({1:F2}%)", b.StutterCount, b.StutterPercent),
            stutterDeltaDisplay,
            IsPositiveDelta: stutterImproved,
            IsNegativeDelta: stutterRegressed));
    }

    private void RebuildChartGeometry()
    {
        FrameTimeChartGeometry geo = FrameTimeChartSampler.BuildOverlayGeometry(
            _runA?.ChartFrameTimesMs,
            _runA?.Metrics.OnePercentLowFrameTimeMs,
            _runB?.ChartFrameTimesMs,
            _runB?.Metrics.OnePercentLowFrameTimeMs,
            _chartWidth,
            _chartHeight);

        RunAChartPoints = CreateFrozenPointCollection(geo.RunAPoints);
        RunBChartPoints = CreateFrozenPointCollection(geo.RunBPoints);

        if (_runA is null && _runB is null)
        {
            ChartScaleMinDisplay = "--";
            ChartScaleMidDisplay = "--";
            ChartScaleMaxDisplay = "--";
            RunAP99LegendDisplay = string.Empty;
            RunBP99LegendDisplay = string.Empty;
            ChartFooterSummaryDisplay = string.Empty;
            HasRunAP99Line = false;
            HasRunBP99Line = false;
            return;
        }

        double mid = (geo.ScaleMinMs + geo.ScaleMaxMs) * 0.5;
        ChartScaleMinDisplay = string.Format(CultureInfo.InvariantCulture, "{0:F1} ms", geo.ScaleMinMs);
        ChartScaleMidDisplay = string.Format(CultureInfo.InvariantCulture, "{0:F1} ms", mid);
        ChartScaleMaxDisplay = string.Format(CultureInfo.InvariantCulture, "{0:F1} ms", geo.ScaleMaxMs);

        HasRunAP99Line = geo.RunAP99Y.HasValue;
        RunAP99LineY = geo.RunAP99Y ?? 0.0;
        RunAP99LegendDisplay = _runA is null
            ? string.Empty
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0} (P99 {1:F2} ms)",
                _runA.Label,
                _runA.Metrics.OnePercentLowFrameTimeMs);

        HasRunBP99Line = geo.RunBP99Y.HasValue;
        RunBP99LineY = geo.RunBP99Y ?? 0.0;
        RunBP99LegendDisplay = _runB is null
            ? string.Empty
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0} (P99 {1:F2} ms)",
                _runB.Label,
                _runB.Metrics.OnePercentLowFrameTimeMs);

        ChartFooterSummaryDisplay = _localization.Format(
            "Bench_ChartFooterFormat",
            _runA?.ChartFrameTimesMs.Count ?? 0,
            _runB?.ChartFrameTimesMs.Count ?? 0);
    }

    private void NotifyRunPropertiesChanged(BenchmarkRunSlot slot)
    {
        OnPropertyChanged(nameof(HasAnyRun));
        OnPropertyChanged(nameof(HasChartData));

        if (slot == BenchmarkRunSlot.RunA)
        {
            OnPropertyChanged(nameof(HasRunA));
            OnPropertyChanged(nameof(RunASourceDisplay));
            OnPropertyChanged(nameof(RunAAppDisplay));
            OnPropertyChanged(nameof(RunAFramesDurationDisplay));
            OnPropertyChanged(nameof(RunAAvgFpsDisplay));
            OnPropertyChanged(nameof(RunAOnePercentLowDisplay));
            OnPropertyChanged(nameof(RunAZeroPointOnePercentLowDisplay));
            OnPropertyChanged(nameof(RunAStuttersDisplay));
            OnPropertyChanged(nameof(RunAFrameTimeDetailDisplay));
        }
        else
        {
            OnPropertyChanged(nameof(HasRunB));
            OnPropertyChanged(nameof(RunBSourceDisplay));
            OnPropertyChanged(nameof(RunBAppDisplay));
            OnPropertyChanged(nameof(RunBFramesDurationDisplay));
            OnPropertyChanged(nameof(RunBAvgFpsDisplay));
            OnPropertyChanged(nameof(RunBOnePercentLowDisplay));
            OnPropertyChanged(nameof(RunBZeroPointOnePercentLowDisplay));
            OnPropertyChanged(nameof(RunBStuttersDisplay));
            OnPropertyChanged(nameof(RunBFrameTimeDetailDisplay));
        }
    }

    private void ApplyDefaultRunLabels()
    {
        _isApplyingDefaultLabels = true;
        try
        {
            if (!_isRunALabelCustom)
            {
                RunALabel = _localization.GetString("Bench_DefaultRunALabel");
            }

            if (!_isRunBLabelCustom)
            {
                RunBLabel = _localization.GetString("Bench_DefaultRunBLabel");
            }
        }
        finally
        {
            _isApplyingDefaultLabels = false;
        }
    }

    private string EffectiveLabel(string current, string fallbackKey) =>
        string.IsNullOrWhiteSpace(current) ? _localization.GetString(fallbackKey) : current.Trim();

    private void SetStatus(string key, bool isError, params object[] args)
    {
        _statusKey = key;
        _statusArgs = args;
        StatusMessage = args.Length > 0
            ? _localization.Format(key, args)
            : _localization.GetString(key);
        HasStatusMessage = true;
        IsStatusError = isError;
    }

    private void SetRawStatus(string message, bool isError)
    {
        _statusKey = null;
        _statusArgs = [];
        StatusMessage = message;
        HasStatusMessage = !string.IsNullOrWhiteSpace(message);
        IsStatusError = isError;
    }

    private void ClearStatus()
    {
        _statusKey = null;
        _statusArgs = [];
        StatusMessage = string.Empty;
        HasStatusMessage = false;
        IsStatusError = false;
    }

    private void RefreshStatusBanner()
    {
        if (HasStatusMessage && !string.IsNullOrWhiteSpace(_statusKey))
        {
            StatusMessage = _statusArgs.Length > 0
                ? _localization.Format(_statusKey, _statusArgs)
                : _localization.GetString(_statusKey);
        }
    }

    private string FormatSourceDisplay(BenchmarkRunData? run) =>
        run is null ? _localization.GetString("Bench_NoRunLoaded") : Path.GetFileName(run.SourceFilePath);

    private string FormatAppDisplay(BenchmarkRunData? run) =>
        run is null
            ? "--"
            : string.IsNullOrWhiteSpace(run.ApplicationName)
                ? _localization.GetString("Status_Unknown")
                : run.ApplicationName;

    private string FormatFramesDuration(BenchmarkRunData? run) =>
        run is null
            ? "--"
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0:N0} ({1:F1} s)",
                run.Metrics.FrameCount,
                run.Metrics.DurationSeconds);

    private static string FormatStuttersDisplay(BenchmarkRunData? run) =>
        run is null
            ? "--"
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0} ({1:F2}%)",
                run.Metrics.StutterCount,
                run.Metrics.StutterPercent);

    private static string FormatFrameTimeDetail(BenchmarkRunData? run) =>
        run is null
            ? "--"
            : string.Format(
                CultureInfo.InvariantCulture,
                "Avg {0:F2} ms | P50 {1:F2} ms | P99 {2:F2} ms",
                run.Metrics.AverageFrameTimeMs,
                run.Metrics.MedianFrameTimeMs,
                run.Metrics.OnePercentLowFrameTimeMs);

    private static string FormatSignedPercent(double value) =>
        string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0}%", value);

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
