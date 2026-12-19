using System.Globalization;
using System.Text;

namespace NvForge.Core.Experimental.Benchmarking;

/// <summary>
/// Formats A/B PresentMon comparisons as clean GitHub/Reddit-ready Markdown tables.
/// </summary>
public static class BenchmarkReportFormatter
{
    public static string ToMarkdown(BenchmarkComparisonResult comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);

        BenchmarkRunData a = comparison.RunA;
        BenchmarkRunData b = comparison.RunB;
        BenchmarkMetricDelta d = comparison.Delta;

        string verdictText = comparison.Verdict switch
        {
            BenchmarkVerdict.Improved => "Improved",
            BenchmarkVerdict.Regressed => "Regressed",
            _ => "No Measurable Difference (within +/-3% margin)"
        };

        string labelA = string.IsNullOrWhiteSpace(a.Label) ? "Baseline" : a.Label.Trim();
        string labelB = string.IsNullOrWhiteSpace(b.Label) ? "After Tweak" : b.Label.Trim();
        string appA = string.IsNullOrWhiteSpace(a.ApplicationName) ? "Unknown" : a.ApplicationName;
        string appB = string.IsNullOrWhiteSpace(b.ApplicationName) ? "Unknown" : b.ApplicationName;

        var sb = new StringBuilder();
        sb.AppendLine("## NvForge PresentMon A/B Tweak Report");
        sb.AppendLine();
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- **Verdict:** {0}", verdictText));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- **Run A ({0}):** `{1}` ({2} frames, {3:F1} s)", labelA, appA, a.Metrics.FrameCount, a.Metrics.DurationSeconds));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "- **Run B ({0}):** `{1}` ({2} frames, {3:F1} s)", labelB, appB, b.Metrics.FrameCount, b.Metrics.DurationSeconds));
        sb.AppendLine();
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Metric | Run A ({0}) | Run B ({1}) | Delta |", labelA, labelB));
        sb.AppendLine("| --- | ---: | ---: | ---: |");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Avg FPS | {0:F1} | {1:F1} | {2:+0.0;-0.0;0.0}% |", a.Metrics.AverageFps, b.Metrics.AverageFps, d.AverageFpsDeltaPercent));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| 1% Low FPS (P99) | {0:F1} | {1:F1} | {2:+0.0;-0.0;0.0}% |", a.Metrics.OnePercentLowFps, b.Metrics.OnePercentLowFps, d.OnePercentLowFpsDeltaPercent));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| 0.1% Low FPS (P99.9) | {0:F1} | {1:F1} | {2:+0.0;-0.0;0.0}% |", a.Metrics.ZeroPointOnePercentLowFps, b.Metrics.ZeroPointOnePercentLowFps, d.ZeroPointOnePercentLowFpsDeltaPercent));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Avg Frame Time (ms) | {0:F2} | {1:F2} | {2:+0.0;-0.0;0.0}% |", a.Metrics.AverageFrameTimeMs, b.Metrics.AverageFrameTimeMs, d.AverageFrameTimeDeltaPercent));
        double medianFrameTimeDeltaPct = a.Metrics.MedianFrameTimeMs > 0.0
            ? ((b.Metrics.MedianFrameTimeMs - a.Metrics.MedianFrameTimeMs) / a.Metrics.MedianFrameTimeMs) * 100.0
            : 0.0;
        double stdDevDeltaMs = b.Metrics.FrameTimeStdDevMs - a.Metrics.FrameTimeStdDevMs;

        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Median Frame Time (ms) | {0:F2} | {1:F2} | {2:+0.0;-0.0;0.0}% |", a.Metrics.MedianFrameTimeMs, b.Metrics.MedianFrameTimeMs, medianFrameTimeDeltaPct));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Frame Time StdDev (ms) | {0:F2} | {1:F2} | {2:+0.00;-0.00;0.00} ms |", a.Metrics.FrameTimeStdDevMs, b.Metrics.FrameTimeStdDevMs, stdDevDeltaMs));

        string stutterDeltaText = d.StutterCountDeltaPercent.HasValue
            ? string.Format(CultureInfo.InvariantCulture, "{0:+0;-0;0} ({1:+0.0;-0.0;0.0}%)", d.StutterCountDelta, d.StutterCountDeltaPercent.Value)
            : string.Format(CultureInfo.InvariantCulture, "{0:+0;-0;0}", d.StutterCountDelta);

        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "| Stutters (>2x median or +15 ms) | {0} ({1:F2}%) | {2} ({3:F2}%) | {4} |",
            a.Metrics.StutterCount,
            a.Metrics.StutterPercent,
            b.Metrics.StutterCount,
            b.Metrics.StutterPercent,
            stutterDeltaText));

        if (comparison.HasAnyWarning)
        {
            sb.AppendLine();
            sb.AppendLine("### Validity Warnings");
            if (comparison.LowSampleWarning)
            {
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "- Low sample count: one or both runs have fewer than {0} frames.",
                    TweakVerdictEvaluator.MinimumRecommendedFrames));
            }

            if (comparison.AppMismatchWarning)
            {
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "- Application mismatch: Run A (`{0}`) vs Run B (`{1}`).",
                    appA,
                    appB));
            }

            if (comparison.DurationMismatchWarning)
            {
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "- Capture duration differs by {0:F0}% (Run A: {1:F1} s, Run B: {2:F1} s).",
                    comparison.DurationDifferencePercent,
                    a.Metrics.DurationSeconds,
                    b.Metrics.DurationSeconds));
            }
        }

        return sb.ToString().TrimEnd();
    }
}
