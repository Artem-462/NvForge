using NvForge.Core.Experimental.Benchmarking;
using Xunit;

namespace NvForge.Tests;

public sealed class TweakVerdictEvaluatorTests
{
    [Fact]
    public void Evaluate_ClassifiesImprovedWhenAvgOrOnePercentLowExceedsThreePercent()
    {
        BenchmarkRunData runA = CreateRun(BenchmarkRunSlot.RunA, "Baseline", "Game.exe", frameCount: 600, duration: 30, avgMs: 16.0, p99Ms: 24.0, stutterCount: 2);
        BenchmarkRunData runB = CreateRun(BenchmarkRunSlot.RunB, "After", "Game.exe", frameCount: 600, duration: 30, avgMs: 15.8, p99Ms: 22.0, stutterCount: 1);

        BenchmarkComparisonResult result = TweakVerdictEvaluator.Evaluate(runA, runB);

        Assert.Equal(BenchmarkVerdict.Improved, result.Verdict);
        Assert.False(result.HasAnyWarning);
        Assert.True(result.Delta.OnePercentLowFpsDeltaPercent >= 3.0);
    }

    [Fact]
    public void Evaluate_ClassifiesImprovedWhenStuttersDropSignificantlyWithNoFpsRegression()
    {
        BenchmarkRunData runA = CreateRun(BenchmarkRunSlot.RunA, "Baseline", "Game.exe", frameCount: 600, duration: 30, avgMs: 16.0, p99Ms: 20.0, stutterCount: 10);
        BenchmarkRunData runB = CreateRun(BenchmarkRunSlot.RunB, "After", "Game.exe", frameCount: 600, duration: 30, avgMs: 16.0, p99Ms: 20.0, stutterCount: 5);

        BenchmarkComparisonResult result = TweakVerdictEvaluator.Evaluate(runA, runB);

        Assert.Equal(BenchmarkVerdict.Improved, result.Verdict);
        Assert.Equal(-5, result.Delta.StutterCountDelta);
    }

    [Fact]
    public void Evaluate_ClassifiesNoMeasurableDifferenceWithinThreePercentMargin()
    {
        BenchmarkRunData runA = CreateRun(BenchmarkRunSlot.RunA, "Baseline", "Game.exe", frameCount: 600, duration: 30, avgMs: 16.0, p99Ms: 22.0, stutterCount: 2);
        BenchmarkRunData runB = CreateRun(BenchmarkRunSlot.RunB, "After", "Game.exe", frameCount: 600, duration: 30, avgMs: 15.8, p99Ms: 21.8, stutterCount: 2);

        BenchmarkComparisonResult result = TweakVerdictEvaluator.Evaluate(runA, runB);

        Assert.Equal(BenchmarkVerdict.NoMeasurableDifference, result.Verdict);
        Assert.False(result.HasAnyWarning);
    }

    [Fact]
    public void Evaluate_ClassifiesRegressedWhenOnePercentLowDropsEvenIfAvgImproves()
    {
        // Avg FPS improves ~4.2% (16.0 -> 15.35 ms), but 1% Low regresses ~5% (22.0 -> 23.2 ms)
        BenchmarkRunData runA = CreateRun(BenchmarkRunSlot.RunA, "Baseline", "Game.exe", frameCount: 600, duration: 30, avgMs: 16.0, p99Ms: 22.0, stutterCount: 1);
        BenchmarkRunData runB = CreateRun(BenchmarkRunSlot.RunB, "After", "Game.exe", frameCount: 600, duration: 30, avgMs: 15.35, p99Ms: 23.2, stutterCount: 1);

        BenchmarkComparisonResult result = TweakVerdictEvaluator.Evaluate(runA, runB);

        Assert.Equal(BenchmarkVerdict.Regressed, result.Verdict);
        Assert.True(result.Delta.OnePercentLowFpsDeltaPercent <= -3.0);
    }

    [Fact]
    public void Evaluate_SetsValidityWarningsForLowSampleAppMismatchAndDurationMismatch()
    {
        BenchmarkRunData runA = CreateRun(BenchmarkRunSlot.RunA, "Base", "GameA.exe", frameCount: 150, duration: 10, avgMs: 16.0, p99Ms: 22.0, stutterCount: 0);
        BenchmarkRunData runB = CreateRun(BenchmarkRunSlot.RunB, "Tweak", "GameB.exe", frameCount: 500, duration: 30, avgMs: 16.0, p99Ms: 22.0, stutterCount: 0);

        BenchmarkComparisonResult result = TweakVerdictEvaluator.Evaluate(runA, runB);

        Assert.True(result.HasAnyWarning);
        Assert.True(result.LowSampleWarning);
        Assert.True(result.AppMismatchWarning);
        Assert.True(result.DurationMismatchWarning);

        string markdown = BenchmarkReportFormatter.ToMarkdown(result);
        Assert.Contains("## NvForge PresentMon A/B Tweak Report", markdown);
        Assert.Contains("| Metric | Run A (Base) | Run B (Tweak) | Delta |", markdown);
        Assert.Contains("| Median Frame Time (ms) | 16.00 | 16.00 | 0.0% |", markdown);
        Assert.Contains("| Frame Time StdDev (ms) | 2.00 | 2.00 | 0.00 ms |", markdown);
        Assert.Contains("### Validity Warnings", markdown);
        Assert.Contains("GameA.exe", markdown);
        Assert.Contains("GameB.exe", markdown);
        Assert.DoesNotContain('\u2014', markdown);
        Assert.DoesNotContain('\u2013', markdown);
    }

    [Fact]
    public void ToMarkdown_FormatsSignedMedianFrameTimeAndStdDevDeltas()
    {
        BenchmarkRunData runA = CreateRun(
            BenchmarkRunSlot.RunA,
            "Baseline",
            "Game.exe",
            frameCount: 600,
            duration: 30,
            avgMs: 16.0,
            p99Ms: 22.0,
            stutterCount: 6,
            medianMs: 15.72,
            stdDevMs: 2.67);
        BenchmarkRunData runB = CreateRun(
            BenchmarkRunSlot.RunB,
            "After Tweak",
            "Game.exe",
            frameCount: 600,
            duration: 30,
            avgMs: 12.62,
            p99Ms: 13.17,
            stutterCount: 0,
            medianMs: 12.62,
            stdDevMs: 0.27);

        BenchmarkComparisonResult result = TweakVerdictEvaluator.Evaluate(runA, runB);
        string markdown = BenchmarkReportFormatter.ToMarkdown(result);

        Assert.Contains("| Median Frame Time (ms) | 15.72 | 12.62 | -19.7% |", markdown);
        Assert.Contains("| Frame Time StdDev (ms) | 2.67 | 0.27 | -2.40 ms |", markdown);
        Assert.DoesNotContain('\u2014', markdown);
        Assert.DoesNotContain('\u2013', markdown);
    }

    private static BenchmarkRunData CreateRun(
        BenchmarkRunSlot slot,
        string label,
        string appName,
        int frameCount,
        double duration,
        double avgMs,
        double p99Ms,
        int stutterCount,
        double? medianMs = null,
        double stdDevMs = 2.0)
    {
        double effectiveMedianMs = medianMs ?? avgMs;
        var metrics = new FrameTimeMetrics(
            FrameCount: frameCount,
            DurationSeconds: duration,
            AverageFrameTimeMs: avgMs,
            AverageFps: 1000.0 / avgMs,
            MedianFrameTimeMs: effectiveMedianMs,
            P95FrameTimeMs: p99Ms * 0.95,
            OnePercentLowFrameTimeMs: p99Ms,
            OnePercentLowFps: 1000.0 / p99Ms,
            ZeroPointOnePercentLowFrameTimeMs: p99Ms * 1.15,
            ZeroPointOnePercentLowFps: 1000.0 / (p99Ms * 1.15),
            MinFrameTimeMs: avgMs * 0.85,
            MaxFrameTimeMs: p99Ms * 1.2,
            FrameTimeStdDevMs: stdDevMs,
            StutterThresholdMs: Math.Max(2.0 * effectiveMedianMs, effectiveMedianMs + 15.0),
            StutterCount: stutterCount,
            StutterPercent: (stutterCount * 100.0) / frameCount);

        return new BenchmarkRunData(
            Slot: slot,
            Label: label,
            SourceFilePath: $"run_{slot}.csv",
            ApplicationName: appName,
            SkippedRowCount: 0,
            Metrics: metrics,
            ChartFrameTimesMs: [avgMs, p99Ms],
            LoadedAtUtc: DateTime.UtcNow);
    }
}
