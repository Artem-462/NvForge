using System.Globalization;
using System.IO;
using NvForge.Core.Logging;

namespace NvForge.Core.Experimental.Benchmarking;

/// <summary>
/// Streams and parses Intel PresentMon v1.x and v2.x CSV files with case-insensitive header matching.
/// </summary>
public sealed class PresentMonCsvParser
{
    public const long MaxFileSizeBytes = 256L * 1024 * 1024;
    public const int MaxFrames = 2_000_000;

    private static readonly string[] FrameTimeColumnPriority =
    [
        "MsBetweenPresents",
        "FrameTime",
        "MsBetweenDisplayChange",
        "MsUntilRenderComplete"
    ];

    private readonly IDiagnosticLogger? _logger;

    public PresentMonCsvParser(IDiagnosticLogger? logger = null)
    {
        _logger = logger;
    }

    public async Task<PresentMonParseResult> ParseFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Failure(string.Empty, "CSV file path cannot be empty.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch (Exception ex)
        {
            return Failure(filePath, $"Invalid CSV path: {ex.Message}");
        }

        if (!File.Exists(fullPath))
        {
            return Failure(fullPath, $"CSV file does not exist: '{fullPath}'.");
        }

        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.Length == 0)
        {
            return Failure(fullPath, "CSV file is empty.");
        }

        if (fileInfo.Length > MaxFileSizeBytes)
        {
            return Failure(
                fullPath,
                $"CSV file size ({fileInfo.Length / (1024 * 1024)} MB) exceeds the {MaxFileSizeBytes / (1024 * 1024)} MB safety limit.");
        }

        return await Task.Run(() =>
        {
            using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 65536,
                useAsync: false);
            using var reader = new StreamReader(stream);
            return ParseReader(reader, fullPath, cancellationToken);
        }, cancellationToken).ConfigureAwait(false);
    }

    public PresentMonParseResult ParseReader(
        TextReader reader,
        string sourcePath = "",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);

        string? headerLine = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? line = reader.ReadLine();
            if (line is null)
            {
                break;
            }

            if (!string.IsNullOrWhiteSpace(line))
            {
                headerLine = line.TrimStart('\uFEFF');
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(headerLine))
        {
            return Failure(sourcePath, "CSV header row is missing.");
        }

        List<string> headers = SplitCsvLine(headerLine);
        var headerIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < headers.Count; i++)
        {
            string normalized = headers[i].Trim();
            if (!string.IsNullOrEmpty(normalized) && !headerIndex.ContainsKey(normalized))
            {
                headerIndex[normalized] = i;
            }
        }

        int frameTimeColIdx = -1;
        string frameTimeColName = string.Empty;
        bool useCpuStartTimeFallback = false;

        foreach (string candidate in FrameTimeColumnPriority)
        {
            if (headerIndex.TryGetValue(candidate, out int idx))
            {
                frameTimeColIdx = idx;
                frameTimeColName = headers[idx].Trim();
                break;
            }
        }

        int cpuStartIdx = headerIndex.TryGetValue("CPUStartTime", out int cpuIdx) ? cpuIdx : -1;
        if (frameTimeColIdx < 0)
        {
            if (cpuStartIdx < 0)
            {
                return Failure(
                    sourcePath,
                    "Unsupported PresentMon CSV header: missing MsBetweenPresents, FrameTime, MsBetweenDisplayChange, or CPUStartTime column.");
            }

            useCpuStartTimeFallback = true;
            frameTimeColIdx = cpuStartIdx;
            frameTimeColName = headers[cpuStartIdx].Trim();
        }

        int appIdx = headerIndex.TryGetValue("Application", out int aIdx) ? aIdx : -1;
        int timeSecIdx = headerIndex.TryGetValue("TimeInSeconds", out int tIdx) ? tIdx : -1;

        var frameTimesMs = new List<double>(1024);
        var cpuTimestamps = useCpuStartTimeFallback ? new List<double>(1024) : null;
        var appCounts = new Dictionary<string, (string Canonical, int Count)>(StringComparer.OrdinalIgnoreCase);

        int skippedRows = 0;
        double minTimeSec = double.MaxValue;
        double maxTimeSec = double.MinValue;
        bool hasTimeSec = false;

        string? rowLine;
        while ((rowLine = reader.ReadLine()) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(rowLine))
            {
                continue;
            }

            List<string> fields = SplitCsvLine(rowLine);
            if (frameTimeColIdx >= fields.Count)
            {
                skippedRows++;
                continue;
            }

            if (!TryParseFiniteDouble(fields[frameTimeColIdx], out double value))
            {
                skippedRows++;
                continue;
            }

            if (useCpuStartTimeFallback)
            {
                if (value < 0.0)
                {
                    skippedRows++;
                    continue;
                }

                if (cpuTimestamps!.Count > 0 && value <= cpuTimestamps[^1])
                {
                    skippedRows++;
                    continue;
                }

                if (cpuTimestamps.Count >= MaxFrames + 1)
                {
                    break;
                }

                cpuTimestamps.Add(value);
            }
            else
            {
                if (value <= 0.0)
                {
                    skippedRows++;
                    continue;
                }

                if (frameTimesMs.Count >= MaxFrames)
                {
                    break;
                }

                frameTimesMs.Add(value);
            }

            if (appIdx >= 0 && appIdx < fields.Count)
            {
                string appName = fields[appIdx].Trim();
                if (!string.IsNullOrWhiteSpace(appName))
                {
                    if (appCounts.TryGetValue(appName, out (string Canonical, int Count) existing))
                    {
                        appCounts[appName] = (existing.Canonical, existing.Count + 1);
                    }
                    else
                    {
                        appCounts[appName] = (appName, 1);
                    }
                }
            }

            if (timeSecIdx >= 0 && timeSecIdx < fields.Count &&
                TryParseFiniteDouble(fields[timeSecIdx], out double timeVal) &&
                timeVal >= 0.0)
            {
                hasTimeSec = true;
                if (timeVal < minTimeSec) minTimeSec = timeVal;
                if (timeVal > maxTimeSec) maxTimeSec = timeVal;
            }
        }

        if (useCpuStartTimeFallback && cpuTimestamps is not null)
        {
            if (cpuTimestamps.Count < 2)
            {
                return Failure(sourcePath, "CSV contains fewer than 2 valid CPUStartTime samples.");
            }

            var rawDeltas = new List<double>(cpuTimestamps.Count - 1);
            for (int i = 1; i < cpuTimestamps.Count; i++)
            {
                double delta = cpuTimestamps[i] - cpuTimestamps[i - 1];
                if (delta > 0.0 && !double.IsNaN(delta) && !double.IsInfinity(delta))
                {
                    rawDeltas.Add(delta);
                }
                else
                {
                    skippedRows++;
                }
            }

            if (rawDeltas.Count == 0)
            {
                return Failure(sourcePath, "Unable to derive positive frame deltas from CPUStartTime.");
            }

            var sortedForScale = rawDeltas.ToArray();
            Array.Sort(sortedForScale);
            double medianDelta = sortedForScale[sortedForScale.Length / 2];
            double multiplier = medianDelta < 1.0 ? 1000.0 : 1.0;

            foreach (double delta in rawDeltas)
            {
                frameTimesMs.Add(delta * multiplier);
            }
        }

        if (frameTimesMs.Count == 0)
        {
            return Failure(sourcePath, "No valid positive frame-time rows were found in the CSV file.");
        }

        string dominantApp = appCounts.Count > 0
            ? appCounts.Values.OrderByDescending(v => v.Count).First().Canonical
            : string.Empty;

        double sumMs = 0.0;
        for (int i = 0; i < frameTimesMs.Count; i++)
        {
            sumMs += frameTimesMs[i];
        }

        double durationSeconds = hasTimeSec && maxTimeSec > minTimeSec
            ? maxTimeSec - minTimeSec
            : sumMs / 1000.0;

        if (skippedRows > 0)
        {
            _logger?.LogWarning(
                "PresentMonParser",
                $"Skipped {skippedRows} malformed or non-positive row(s) while parsing '{Path.GetFileName(sourcePath)}'.");
        }

        _logger?.LogInfo(
            "PresentMonParser",
            $"Parsed {frameTimesMs.Count} frames from '{Path.GetFileName(sourcePath)}' (column={frameTimeColName}, app='{dominantApp}', duration={durationSeconds:F1}s, skipped={skippedRows}).");

        return new PresentMonParseResult
        {
            Succeeded = true,
            FilePath = sourcePath,
            ApplicationName = dominantApp,
            FrameTimeColumnName = frameTimeColName,
            DurationSeconds = durationSeconds,
            ValidFrameCount = frameTimesMs.Count,
            SkippedRowCount = skippedRows,
            FrameTimesMs = frameTimesMs
        };
    }

    internal static List<string> SplitCsvLine(string line)
    {
        var fields = new List<string>(16);
        var current = new System.Text.StringBuilder(32);
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }

    private static bool TryParseFiniteDouble(string raw, out double value)
    {
        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        return false;
    }

    private static PresentMonParseResult Failure(string filePath, string message) => new()
    {
        Succeeded = false,
        FilePath = filePath,
        ErrorMessage = message
    };
}
