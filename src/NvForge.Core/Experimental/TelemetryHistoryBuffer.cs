namespace NvForge.Core.Experimental;

public readonly record struct SparklinePoint(double X, double Y);

public sealed record SparklineGeometry(
    IReadOnlyList<SparklinePoint> LinePoints,
    IReadOnlyList<SparklinePoint> AreaPoints,
    double ScaleMin,
    double ScaleMax);

/// <summary>
/// Fixed-capacity ring buffer storing recent telemetry samples and normalizing them into canvas coordinates.
/// </summary>
public sealed class TelemetryHistoryBuffer
{
    private readonly double[] _buffer;
    private int _head;
    private int _count;

    public TelemetryHistoryBuffer(int capacity = 60)
    {
        if (capacity < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Sparkline buffer capacity must be at least 2.");
        }

        Capacity = capacity;
        _buffer = new double[capacity];
    }

    public int Capacity { get; }
    public int Count => _count;

    public double? Min
    {
        get
        {
            if (_count == 0)
            {
                return null;
            }

            double min = double.MaxValue;
            int start = (_head - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
            {
                double val = _buffer[(start + i) % Capacity];
                if (val < min)
                {
                    min = val;
                }
            }

            return min;
        }
    }

    public double? Max
    {
        get
        {
            if (_count == 0)
            {
                return null;
            }

            double max = double.MinValue;
            int start = (_head - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
            {
                double val = _buffer[(start + i) % Capacity];
                if (val > max)
                {
                    max = val;
                }
            }

            return max;
        }
    }

    public double? Latest => _count == 0
        ? null
        : _buffer[(_head - 1 + Capacity) % Capacity];

    public IReadOnlyList<double> Samples
    {
        get
        {
            if (_count == 0)
            {
                return Array.Empty<double>();
            }

            var result = new double[_count];
            int start = (_head - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
            {
                result[i] = _buffer[(start + i) % Capacity];
            }

            return result;
        }
    }

    public void Add(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return;
        }

        _buffer[_head] = value;
        _head = (_head + 1) % Capacity;
        if (_count < Capacity)
        {
            _count++;
        }
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
        Array.Clear(_buffer, 0, _buffer.Length);
    }

    public SparklineGeometry BuildSparkline(
        double width,
        double height,
        double paddingTop = 6.0,
        double paddingBottom = 6.0,
        double minSpan = 4.0)
    {
        if (_count == 0 || width <= 1.0 || height <= paddingTop + paddingBottom + 1.0)
        {
            return new SparklineGeometry(Array.Empty<SparklinePoint>(), Array.Empty<SparklinePoint>(), 0.0, 0.0);
        }

        IReadOnlyList<double> samples = Samples;
        double rawMin = samples[0];
        double rawMax = samples[0];
        for (int i = 1; i < samples.Count; i++)
        {
            if (samples[i] < rawMin) rawMin = samples[i];
            if (samples[i] > rawMax) rawMax = samples[i];
        }

        double effectiveMinSpan = Math.Max(minSpan, 0.5);
        double scaleMin;
        double scaleMax;

        if (rawMax - rawMin < effectiveMinSpan)
        {
            double mid = (rawMin + rawMax) * 0.5;
            scaleMin = mid - effectiveMinSpan * 0.5;
            if (rawMin >= 0.0 && scaleMin < 0.0)
            {
                scaleMin = 0.0;
            }

            scaleMax = scaleMin + effectiveMinSpan;
        }
        else
        {
            double pad = (rawMax - rawMin) * 0.08;
            scaleMin = rawMin - pad;
            if (rawMin >= 0.0 && scaleMin < 0.0)
            {
                scaleMin = 0.0;
            }

            scaleMax = rawMax + pad;
        }

        double span = scaleMax - scaleMin;
        double usableHeight = height - paddingTop - paddingBottom;
        double stepX = width / (Capacity - 1);
        int slotOffset = Capacity - samples.Count;

        var linePoints = new List<SparklinePoint>(samples.Count + 1);
        for (int i = 0; i < samples.Count; i++)
        {
            double x = (slotOffset + i) * stepX;
            double normalized = Math.Clamp((samples[i] - scaleMin) / span, 0.0, 1.0);
            double y = paddingTop + (1.0 - normalized) * usableHeight;
            linePoints.Add(new SparklinePoint(x, y));
        }

        if (samples.Count == 1)
        {
            double y = linePoints[0].Y;
            double xLeft = Math.Max(0.0, width - stepX);
            linePoints.Clear();
            linePoints.Add(new SparklinePoint(xLeft, y));
            linePoints.Add(new SparklinePoint(width, y));
        }

        var areaPoints = new List<SparklinePoint>(linePoints.Count + 2)
        {
            new(linePoints[0].X, height)
        };
        areaPoints.AddRange(linePoints);
        areaPoints.Add(new SparklinePoint(linePoints[^1].X, height));

        return new SparklineGeometry(linePoints, areaPoints, scaleMin, scaleMax);
    }
}
