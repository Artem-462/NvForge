using NvForge.Core.Experimental.Benchmarking;
using Xunit;

namespace NvForge.Tests;

public sealed class FrameTimeAnalyzerTests
{
    [Fact]
    public void Analyze_ComputesAverageFpsFromMeanFrameTime_NotMeanOfPerFrameFps()
    {
        // Four 10 ms frames (100 FPS each) + one 100 ms hitch (10 FPS):
        // Naive mean(FPS) = (100*4 + 10) / 5 = 82.0 FPS (WRONG!)
        // True Avg FPS = 1000 / mean(ms) = 1000 / 28.0 = 35.7143 FPS
        double[] frames = [10.0, 10.0, 10.0, 10.0, 100.0];

        FrameTimeMetrics metrics = FrameTimeAnalyzer.Analyze(frames);

        Assert.Equal(5, metrics.FrameCount);
        Assert.Equal(28.0, metrics.AverageFrameTimeMs, precision: 6);
        Assert.Equal(1000.0 / 28.0, metrics.AverageFps, precision: 6);
        Assert.NotEqual(82.0, metrics.AverageFps, precision: 1);
        Assert.Equal(10.0, metrics.MedianFrameTimeMs, precision: 6);
        Assert.Equal(0.14, metrics.DurationSeconds, precision: 6);
    }

    [Fact]
    public void Analyze_ComputesDeterministicLinearInterpolationPercentilesAndStutters()
    {
        // 1001 frames: 1.0, 2.0, ..., 1001.0 ms (clean exact integer indices for P50/P95/P99/P99.9)
        var frames = new double[1001];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = 1.0 + i;
        }

        FrameTimeMetrics metrics = FrameTimeAnalyzer.Analyze(frames);

        Assert.Equal(501.0, metrics.MedianFrameTimeMs, precision: 6);
        Assert.Equal(951.0, metrics.P95FrameTimeMs, precision: 6);
        Assert.Equal(991.0, metrics.OnePercentLowFrameTimeMs, precision: 6);
        Assert.Equal(1000.0 / 991.0, metrics.OnePercentLowFps, precision: 6);
        Assert.Equal(1000.0, metrics.ZeroPointOnePercentLowFrameTimeMs, precision: 6);
        Assert.Equal(1.0, metrics.ZeroPointOnePercentLowFps, precision: 6);

        // Stutter threshold = max(2 * 501, 501 + 15) = 1002 -> 0 frames exceed 1002
        Assert.Equal(1002.0, metrics.StutterThresholdMs, precision: 6);
        Assert.Equal(0, metrics.StutterCount);
    }

    [Fact]
    public void Analyze_DetectsStuttersAboveTwoTimesMedianOrPlus15Ms()
    {
        // 10 ms median -> threshold = max(20, 25) = 25 ms
        var frames = new List<double>();
        for (int i = 0; i < 98; i++)
        {
            frames.Add(10.0);
        }

        frames.Add(25.0);  // Equal to threshold -> NOT a stutter
        frames.Add(40.0);  // Above threshold -> stutter

        FrameTimeMetrics metrics = FrameTimeAnalyzer.Analyze(frames);

        Assert.Equal(25.0, metrics.StutterThresholdMs, precision: 6);
        Assert.Equal(1, metrics.StutterCount);
        Assert.Equal(1.0, metrics.StutterPercent, precision: 6);
    }

    [Fact]
    public void FrameTimeChartSampler_PreservesExtremeSpikesInLargeSeries()
    {
        var frames = new double[5000];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = 16.0;
        }

        const double spikeValue = 142.5;
        frames[2379] = spikeValue;

        IReadOnlyList<double> downsampled = FrameTimeChartSampler.Downsample(frames, targetPoints: 240);

        Assert.InRange(downsampled.Count, 2, 240);
        Assert.Contains(spikeValue, downsampled);
    }

    [Fact]
    public void FrameTimeChartSampler_BuildOverlayGeometryMapsSharedYAxisWithinBounds()
    {
        double[] runA = [16.0, 18.0, 20.0, 40.0];
        double[] runB = [10.0, 12.0, 14.0, 15.0];

        FrameTimeChartGeometry geo = FrameTimeChartSampler.BuildOverlayGeometry(
            runA,
            runAP99Ms: 39.0,
            runB,
            runBP99Ms: 14.9,
            width: 400,
            height: 180,
            paddingTop: 10,
            paddingBottom: 10);

        Assert.Equal(4, geo.RunAPoints.Count);
        Assert.Equal(4, geo.RunBPoints.Count);
        Assert.True(geo.ScaleMaxMs >= 40.0);
        Assert.True(geo.ScaleMinMs <= 10.0);
        Assert.NotNull(geo.RunAP99Y);
        Assert.NotNull(geo.RunBP99Y);
        Assert.InRange(geo.RunAP99Y!.Value, 10.0, 170.0);
        Assert.InRange(geo.RunBP99Y!.Value, 10.0, 170.0);
        Assert.True(geo.RunAP99Y.Value < geo.RunBP99Y.Value); // Higher ms sits higher on Y-axis (smaller Y)
    }
}
