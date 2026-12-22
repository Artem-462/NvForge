namespace NvForge.Core.Experimental.Benchmarking;

public enum BenchmarkRunSlot
{
    RunA = 0,
    RunB = 1
}

public enum BenchmarkVerdict
{
    Improved = 0,
    NoMeasurableDifference = 1,
    Regressed = 2
}

public sealed record PresentMonParseResult
{
    public bool Succeeded { get; init; }
    public string FilePath { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public string ApplicationName { get; init; } = string.Empty;
    public string FrameTimeColumnName { get; init; } = string.Empty;
    public double DurationSeconds { get; init; }
    public int ValidFrameCount { get; init; }
    public int SkippedRowCount { get; init; }
    public int FilteredRowCount { get; init; }
    public IReadOnlyList<double> FrameTimesMs { get; init; } = Array.Empty<double>();
}

public sealed record FrameTimeMetrics(
    int FrameCount,
    double DurationSeconds,
    double AverageFrameTimeMs,
    double AverageFps,
    double MedianFrameTimeMs,
    double P95FrameTimeMs,
    double OnePercentLowFrameTimeMs,
    double OnePercentLowFps,
    double ZeroPointOnePercentLowFrameTimeMs,
    double ZeroPointOnePercentLowFps,
    double MinFrameTimeMs,
    double MaxFrameTimeMs,
    double FrameTimeStdDevMs,
    double StutterThresholdMs,
    int StutterCount,
    double StutterPercent);

public sealed record BenchmarkRunData(
    BenchmarkRunSlot Slot,
    string Label,
    string SourceFilePath,
    string ApplicationName,
    int SkippedRowCount,
    FrameTimeMetrics Metrics,
    IReadOnlyList<double> ChartFrameTimesMs,
    DateTime LoadedAtUtc);

public sealed record BenchmarkMetricDelta(
    double AverageFpsDeltaPercent,
    double OnePercentLowFpsDeltaPercent,
    double ZeroPointOnePercentLowFpsDeltaPercent,
    double AverageFrameTimeDeltaPercent,
    int StutterCountDelta,
    double? StutterCountDeltaPercent);

public sealed record BenchmarkComparisonResult(
    BenchmarkRunData RunA,
    BenchmarkRunData RunB,
    BenchmarkVerdict Verdict,
    BenchmarkMetricDelta Delta,
    bool LowSampleWarning,
    bool AppMismatchWarning,
    bool DurationMismatchWarning,
    double DurationDifferencePercent)
{
    public bool HasAnyWarning => LowSampleWarning || AppMismatchWarning || DurationMismatchWarning;
}

public sealed record PresentMonCaptureRequest
{
    public BenchmarkRunSlot Slot { get; init; }
    public string PresentMonExePath { get; init; } = string.Empty;
    public int DurationSeconds { get; init; } = 60;
    public string? ProcessNameFilter { get; init; }
    public bool IsDryRun { get; init; } = true;
}

public sealed record PresentMonCaptureResult
{
    public bool Succeeded { get; init; }
    public bool WasDryRun { get; init; }
    public bool WasCancelled { get; init; }
    public bool BlockedByPrivilege { get; init; }
    public bool BlockedByValidation { get; init; }
    public string OutputCsvPath { get; init; } = string.Empty;
    public string CommandPreview { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public string? ErrorLocalizationKey { get; init; }
}

public sealed record FrameTimeChartGeometry(
    IReadOnlyList<SparklinePoint> RunAPoints,
    IReadOnlyList<SparklinePoint> RunBPoints,
    double ScaleMinMs,
    double ScaleMaxMs,
    double? RunAP99Y,
    double? RunBP99Y);
