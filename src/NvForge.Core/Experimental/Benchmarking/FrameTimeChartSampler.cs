namespace NvForge.Core.Experimental.Benchmarking;

/// <summary>
/// Downsamples large frame-time series while preserving local stutter maxima and generates WPF chart coordinates.
/// </summary>
public static class FrameTimeChartSampler
{
    public const int DefaultTargetPoints = 240;

    public static IReadOnlyList<double> Downsample(
        IReadOnlyList<double> frameTimesMs,
        int targetPoints = DefaultTargetPoints)
    {
        ArgumentNullException.ThrowIfNull(frameTimesMs);

        if (targetPoints < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(targetPoints), "Target point count must be at least 2.");
        }

        if (frameTimesMs.Count <= targetPoints)
        {
            return frameTimesMs.ToArray();
        }

        int bucketCount = Math.Max(1, targetPoints / 2);
        var result = new List<double>(bucketCount * 2);
        int total = frameTimesMs.Count;

        for (int b = 0; b < bucketCount; b++)
        {
            int start = (int)((long)b * total / bucketCount);
            int end = (int)((long)(b + 1) * total / bucketCount);
            if (end <= start)
            {
                end = Math.Min(total, start + 1);
            }

            int minIdx = start;
            int maxIdx = start;
            double minVal = frameTimesMs[start];
            double maxVal = frameTimesMs[start];

            for (int i = start + 1; i < end; i++)
            {
                double v = frameTimesMs[i];
                if (v < minVal)
                {
                    minVal = v;
                    minIdx = i;
                }

                if (v > maxVal)
                {
                    maxVal = v;
                    maxIdx = i;
                }
            }

            if (minIdx == maxIdx)
            {
                result.Add(minVal);
            }
            else if (minIdx < maxIdx)
            {
                result.Add(minVal);
                result.Add(maxVal);
            }
            else
            {
                result.Add(maxVal);
                result.Add(minVal);
            }
        }

        return result;
    }

    public static FrameTimeChartGeometry BuildOverlayGeometry(
        IReadOnlyList<double>? runASamples,
        double? runAP99Ms,
        IReadOnlyList<double>? runBSamples,
        double? runBP99Ms,
        double width,
        double height,
        double paddingTop = 10.0,
        double paddingBottom = 10.0)
    {
        bool hasA = runASamples is { Count: > 0 };
        bool hasB = runBSamples is { Count: > 0 };

        if ((!hasA && !hasB) || width <= 1.0 || height <= paddingTop + paddingBottom + 1.0)
        {
            return new FrameTimeChartGeometry(
                Array.Empty<SparklinePoint>(),
                Array.Empty<SparklinePoint>(),
                0.0,
                0.0,
                null,
                null);
        }

        double rawMin = double.MaxValue;
        double rawMax = double.MinValue;

        if (hasA)
        {
            UpdateMinMax(runASamples!, ref rawMin, ref rawMax);
        }

        if (hasB)
        {
            UpdateMinMax(runBSamples!, ref rawMin, ref rawMax);
        }

        if (runAP99Ms is > 0.0)
        {
            rawMin = Math.Min(rawMin, runAP99Ms.Value);
            rawMax = Math.Max(rawMax, runAP99Ms.Value);
        }

        if (runBP99Ms is > 0.0)
        {
            rawMin = Math.Min(rawMin, runBP99Ms.Value);
            rawMax = Math.Max(rawMax, runBP99Ms.Value);
        }

        double minSpan = 4.0;
        double scaleMin;
        double scaleMax;

        if (rawMax - rawMin < minSpan)
        {
            double mid = (rawMin + rawMax) * 0.5;
            scaleMin = Math.Max(0.0, mid - minSpan * 0.5);
            scaleMax = scaleMin + minSpan;
        }
        else
        {
            double pad = (rawMax - rawMin) * 0.08;
            scaleMin = Math.Max(0.0, rawMin - pad);
            scaleMax = rawMax + pad;
        }

        double span = scaleMax - scaleMin;
        double usableHeight = height - paddingTop - paddingBottom;

        IReadOnlyList<SparklinePoint> pointsA = hasA
            ? MapSeries(runASamples!, width, paddingTop, usableHeight, scaleMin, span)
            : Array.Empty<SparklinePoint>();

        IReadOnlyList<SparklinePoint> pointsB = hasB
            ? MapSeries(runBSamples!, width, paddingTop, usableHeight, scaleMin, span)
            : Array.Empty<SparklinePoint>();

        double? p99YA = runAP99Ms is > 0.0
            ? MapY(runAP99Ms.Value, paddingTop, usableHeight, scaleMin, span)
            : null;

        double? p99YB = runBP99Ms is > 0.0
            ? MapY(runBP99Ms.Value, paddingTop, usableHeight, scaleMin, span)
            : null;

        return new FrameTimeChartGeometry(pointsA, pointsB, scaleMin, scaleMax, p99YA, p99YB);
    }

    private static void UpdateMinMax(IReadOnlyList<double> samples, ref double min, ref double max)
    {
        for (int i = 0; i < samples.Count; i++)
        {
            double v = samples[i];
            if (v < min) min = v;
            if (v > max) max = v;
        }
    }

    private static IReadOnlyList<SparklinePoint> MapSeries(
        IReadOnlyList<double> samples,
        double width,
        double paddingTop,
        double usableHeight,
        double scaleMin,
        double span)
    {
        if (samples.Count == 1)
        {
            double y = MapY(samples[0], paddingTop, usableHeight, scaleMin, span);
            return [new SparklinePoint(0.0, y), new SparklinePoint(width, y)];
        }

        var points = new List<SparklinePoint>(samples.Count);
        double stepX = width / (samples.Count - 1);
        for (int i = 0; i < samples.Count; i++)
        {
            double x = i * stepX;
            double y = MapY(samples[i], paddingTop, usableHeight, scaleMin, span);
            points.Add(new SparklinePoint(x, y));
        }

        return points;
    }

    private static double MapY(double value, double paddingTop, double usableHeight, double scaleMin, double span)
    {
        double normalized = Math.Clamp((value - scaleMin) / span, 0.0, 1.0);
        return paddingTop + (1.0 - normalized) * usableHeight;
    }
}
