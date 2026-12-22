namespace NvForge.Core.Experimental.Benchmarking;

/// <summary>
/// Compares Run A (Baseline) against Run B (After Tweak) using a +/-3% noise threshold and sample-validity checks.
/// </summary>
public static class TweakVerdictEvaluator
{
    public const int MinimumRecommendedFrames = 300;
    public const double MarginOfErrorPercent = 3.0;
    public const double MinorRegressionGuardPercent = -1.5;
    public const double DurationMismatchThresholdPercent = 40.0;

    public static BenchmarkComparisonResult Evaluate(BenchmarkRunData runA, BenchmarkRunData runB)
    {
        ArgumentNullException.ThrowIfNull(runA);
        ArgumentNullException.ThrowIfNull(runB);

        FrameTimeMetrics a = runA.Metrics;
        FrameTimeMetrics b = runB.Metrics;

        double avgFpsDeltaPct = ComputeDeltaPercent(a.AverageFps, b.AverageFps);
        double onePctLowDeltaPct = ComputeDeltaPercent(a.OnePercentLowFps, b.OnePercentLowFps);
        double zeroPointOnePctLowDeltaPct = ComputeDeltaPercent(a.ZeroPointOnePercentLowFps, b.ZeroPointOnePercentLowFps);
        double avgFrameTimeDeltaPct = ComputeDeltaPercent(a.AverageFrameTimeMs, b.AverageFrameTimeMs);

        int stutterDelta = b.StutterCount - a.StutterCount;
        double? stutterDeltaPct = a.StutterCount > 0
            ? (stutterDelta * 100.0) / a.StutterCount
            : null;

        var delta = new BenchmarkMetricDelta(
            AverageFpsDeltaPercent: avgFpsDeltaPct,
            OnePercentLowFpsDeltaPercent: onePctLowDeltaPct,
            ZeroPointOnePercentLowFpsDeltaPercent: zeroPointOnePctLowDeltaPct,
            AverageFrameTimeDeltaPercent: avgFrameTimeDeltaPct,
            StutterCountDelta: stutterDelta,
            StutterCountDeltaPercent: stutterDeltaPct);

        bool lowSampleWarning = a.FrameCount < MinimumRecommendedFrames || b.FrameCount < MinimumRecommendedFrames;

        bool appMismatchWarning =
            !string.IsNullOrWhiteSpace(runA.ApplicationName) &&
            !string.IsNullOrWhiteSpace(runB.ApplicationName) &&
            !string.Equals(runA.ApplicationName.Trim(), runB.ApplicationName.Trim(), StringComparison.OrdinalIgnoreCase);

        double maxDuration = Math.Max(a.DurationSeconds, b.DurationSeconds);
        double durationDiffPct = maxDuration > 0.0
            ? Math.Abs(a.DurationSeconds - b.DurationSeconds) / maxDuration * 100.0
            : 0.0;
        bool durationMismatchWarning = durationDiffPct > DurationMismatchThresholdPercent;

        BenchmarkVerdict verdict = ClassifyVerdict(a, b, delta);

        return new BenchmarkComparisonResult(
            RunA: runA,
            RunB: runB,
            Verdict: verdict,
            Delta: delta,
            LowSampleWarning: lowSampleWarning,
            AppMismatchWarning: appMismatchWarning,
            DurationMismatchWarning: durationMismatchWarning,
            DurationDifferencePercent: durationDiffPct);
    }

    private static BenchmarkVerdict ClassifyVerdict(
        FrameTimeMetrics a,
        FrameTimeMetrics b,
        BenchmarkMetricDelta delta)
    {
        bool stutterRegressed = delta.StutterCountDelta >= 5 &&
                                (a.StutterCount == 0 ||
                                 (delta.StutterCountDelta * 100.0 / a.StutterCount) >= 50.0);

        bool isRegressed =
            delta.OnePercentLowFpsDeltaPercent <= -MarginOfErrorPercent ||
            delta.AverageFpsDeltaPercent <= -MarginOfErrorPercent ||
            stutterRegressed;

        if (isRegressed)
        {
            return BenchmarkVerdict.Regressed;
        }

        bool stutterImproved =
            a.StutterCount >= 5 &&
            ((a.StutterCount - b.StutterCount) * 100.0 / a.StutterCount) >= 35.0 &&
            delta.AverageFpsDeltaPercent >= MinorRegressionGuardPercent &&
            delta.OnePercentLowFpsDeltaPercent >= MinorRegressionGuardPercent;

        bool isImproved =
            (delta.OnePercentLowFpsDeltaPercent >= MarginOfErrorPercent &&
             delta.AverageFpsDeltaPercent >= MinorRegressionGuardPercent) ||
            (delta.AverageFpsDeltaPercent >= MarginOfErrorPercent &&
             delta.OnePercentLowFpsDeltaPercent >= MinorRegressionGuardPercent) ||
            stutterImproved;

        return isImproved
            ? BenchmarkVerdict.Improved
            : BenchmarkVerdict.NoMeasurableDifference;
    }

    private static double ComputeDeltaPercent(double baseline, double candidate)
    {
        if (baseline <= 0.0)
        {
            return 0.0;
        }

        return ((candidate - baseline) / baseline) * 100.0;
    }
}
