namespace NvForge.Core.Experimental.Benchmarking;

/// <summary>
/// Computes accurate frame-time and FPS percentile statistics without averaging per-frame FPS.
/// </summary>
public static class FrameTimeAnalyzer
{
    public static FrameTimeMetrics Analyze(IReadOnlyList<double> frameTimesMs, double? explicitDurationSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(frameTimesMs);

        var valid = new List<double>(frameTimesMs.Count);
        double sum = 0.0;
        for (int i = 0; i < frameTimesMs.Count; i++)
        {
            double value = frameTimesMs[i];
            if (value > 0.0 && !double.IsNaN(value) && !double.IsInfinity(value))
            {
                valid.Add(value);
                sum += value;
            }
        }

        if (valid.Count == 0)
        {
            throw new ArgumentException("At least one positive finite frame time in milliseconds is required.", nameof(frameTimesMs));
        }

        int n = valid.Count;
        double meanMs = sum / n;
        double averageFps = 1000.0 / meanMs;

        double[] sorted = valid.ToArray();
        Array.Sort(sorted);

        double medianMs = CalculatePercentile(sorted, 50.0);
        double p95Ms = CalculatePercentile(sorted, 95.0);
        double p99Ms = CalculatePercentile(sorted, 99.0);
        double p999Ms = CalculatePercentile(sorted, 99.9);

        double onePercentLowFps = 1000.0 / p99Ms;
        double zeroPointOnePercentLowFps = 1000.0 / p999Ms;

        double sumSqDiff = 0.0;
        for (int i = 0; i < n; i++)
        {
            double diff = sorted[i] - meanMs;
            sumSqDiff += diff * diff;
        }

        double stdDevMs = Math.Sqrt(sumSqDiff / n);

        double stutterThresholdMs = Math.Max(2.0 * medianMs, medianMs + 15.0);
        int stutterCount = 0;
        for (int i = 0; i < n; i++)
        {
            if (sorted[i] > stutterThresholdMs)
            {
                stutterCount++;
            }
        }

        double stutterPercent = (stutterCount * 100.0) / n;
        double durationSeconds = explicitDurationSeconds is > 0.0
            ? explicitDurationSeconds.Value
            : sum / 1000.0;

        return new FrameTimeMetrics(
            FrameCount: n,
            DurationSeconds: durationSeconds,
            AverageFrameTimeMs: meanMs,
            AverageFps: averageFps,
            MedianFrameTimeMs: medianMs,
            P95FrameTimeMs: p95Ms,
            OnePercentLowFrameTimeMs: p99Ms,
            OnePercentLowFps: onePercentLowFps,
            ZeroPointOnePercentLowFrameTimeMs: p999Ms,
            ZeroPointOnePercentLowFps: zeroPointOnePercentLowFps,
            MinFrameTimeMs: sorted[0],
            MaxFrameTimeMs: sorted[^1],
            FrameTimeStdDevMs: stdDevMs,
            StutterThresholdMs: stutterThresholdMs,
            StutterCount: stutterCount,
            StutterPercent: stutterPercent);
    }

    /// <summary>
    /// Computes deterministic linear-interpolation percentile on an ascending sorted array.
    /// </summary>
    public static double CalculatePercentile(double[] sortedAscending, double percentile)
    {
        ArgumentNullException.ThrowIfNull(sortedAscending);
        if (sortedAscending.Length == 0)
        {
            throw new ArgumentException("Sorted array cannot be empty.", nameof(sortedAscending));
        }

        if (percentile <= 0.0)
        {
            return sortedAscending[0];
        }

        if (percentile >= 100.0)
        {
            return sortedAscending[^1];
        }

        double rank = (percentile / 100.0) * (sortedAscending.Length - 1);
        int lower = (int)Math.Floor(rank);
        int upper = (int)Math.Ceiling(rank);
        if (lower == upper)
        {
            return sortedAscending[lower];
        }

        double weight = rank - lower;
        return sortedAscending[lower] + (sortedAscending[upper] - sortedAscending[lower]) * weight;
    }
}
