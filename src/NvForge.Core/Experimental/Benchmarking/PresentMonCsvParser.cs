using System.Diagnostics;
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
        "MsBetweenDisplayChange"
    ];

    private static readonly HashSet<string> ExcludedSystemApplications = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm.exe",
        "NvForge.exe",
        "NvForge.UI.exe",
        "explorer.exe",
        "csrss.exe",
        "SearchHost.exe",
        "ShellExperienceHost.exe",
        "StartMenuExperienceHost.exe"
    };

    private static readonly string[] DateTimeColumnCandidates =
    [
        "CPUStartDateTime",
        "DateTime",
        "StartDateTime"
    ];

    private static readonly string[] MillisecondTimestampCandidates =
    [
        "CPUStartTimeInMs",
        "CPUStartQPCTimeInMs",
        "QPCTimeInMs",
        "TimeInMs"
    ];

    private readonly IDiagnosticLogger? _logger;
    private readonly double _qpcFrequencyHz;

    public PresentMonCsvParser(IDiagnosticLogger? logger = null, double? qpcFrequencyHz = null)
    {
        _logger = logger;
        _qpcFrequencyHz = qpcFrequencyHz is > 0.0
            ? qpcFrequencyHz.Value
            : (Stopwatch.Frequency > 0 ? (double)Stopwatch.Frequency : 10_000_000.0);
    }

    public Task<PresentMonParseResult> ParseFileAsync(
        string filePath,
        CancellationToken cancellationToken = default) =>
        ParseFileAsync(filePath, targetProcessFilter: null, cancellationToken);

    public async Task<PresentMonParseResult> ParseFileAsync(
        string filePath,
        string? targetProcessFilter,
        CancellationToken cancellationToken = default)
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
            return ParseReader(reader, fullPath, cancellationToken, targetProcessFilter);
        }, cancellationToken).ConfigureAwait(false);
    }

    public PresentMonParseResult ParseReader(
        TextReader reader,
        string sourcePath = "",
        CancellationToken cancellationToken = default,
        string? targetProcessFilter = null)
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
        int cpuStartQpcIdx = headerIndex.TryGetValue("CPUStartQPC", out int qpcV2Idx) ? qpcV2Idx : -1;
        int qpcTimeIdx = headerIndex.TryGetValue("QPCTime", out int qpcV1Idx) ? qpcV1Idx : -1;
        int dateTimeIdx = FindFirstColumn(headerIndex, DateTimeColumnCandidates);
        int msTimestampIdx = FindFirstColumn(headerIndex, MillisecondTimestampCandidates);

        string? normalizedTargetFilter = string.IsNullOrWhiteSpace(targetProcessFilter)
            ? null
            : targetProcessFilter.Trim();

        var buckets = new Dictionary<string, AppFrameBucket>(StringComparer.OrdinalIgnoreCase);
        int totalAcceptedRows = 0;
        int skippedRows = 0;
        int explicitlyFilteredOutRows = 0;
        int excludedSystemRows = 0;
        int sequence = 0;

        string? rowLine;
        while ((rowLine = reader.ReadLine()) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(rowLine))
            {
                continue;
            }

            List<string> fields = SplitCsvLine(rowLine);

            string appName = string.Empty;
            if (appIdx >= 0 && appIdx < fields.Count)
            {
                appName = fields[appIdx].Trim();
            }

            if (appIdx >= 0)
            {
                if (normalizedTargetFilter is not null)
                {
                    if (!MatchesTargetProcess(appName, normalizedTargetFilter))
                    {
                        explicitlyFilteredOutRows++;
                        continue;
                    }
                }
                else if (IsExcludedSystemApplication(appName))
                {
                    excludedSystemRows++;
                    continue;
                }
            }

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

            string bucketKey = appIdx >= 0 ? appName : string.Empty;
            if (!buckets.TryGetValue(bucketKey, out AppFrameBucket? bucket))
            {
                bucket = new AppFrameBucket(appName, sequence++, useCpuStartTimeFallback);
                buckets[bucketKey] = bucket;
            }

            if (useCpuStartTimeFallback)
            {
                if (value < 0.0)
                {
                    skippedRows++;
                    continue;
                }

                if (bucket.CpuTimestamps!.Count > 0 && value <= bucket.CpuTimestamps[^1])
                {
                    skippedRows++;
                    continue;
                }

                if (bucket.CpuTimestamps.Count >= MaxFrames + 1)
                {
                    break;
                }

                bucket.CpuTimestamps.Add(value);
            }
            else
            {
                if (value <= 0.0)
                {
                    skippedRows++;
                    continue;
                }

                if (totalAcceptedRows >= MaxFrames)
                {
                    break;
                }

                bucket.FrameTimesMs.Add(value);
                totalAcceptedRows++;
            }

            RecordTimestamps(
                bucket,
                fields,
                timeSecIdx,
                useCpuStartTimeFallback ? -1 : cpuStartIdx,
                cpuStartQpcIdx,
                qpcTimeIdx,
                dateTimeIdx,
                msTimestampIdx);
        }

        if (buckets.Count == 0)
        {
            if (normalizedTargetFilter is not null && explicitlyFilteredOutRows > 0)
            {
                return Failure(
                    sourcePath,
                    $"No valid frame-time rows matched process filter '{normalizedTargetFilter}' ({explicitlyFilteredOutRows} non-target row(s) filtered out).");
            }

            if (excludedSystemRows > 0)
            {
                return Failure(
                    sourcePath,
                    $"No non-system application frame-time rows were found ({excludedSystemRows} desktop/system row(s) excluded).");
            }

            return Failure(sourcePath, "No valid positive frame-time rows were found in the CSV file.");
        }

        // Choose the dominant non-system application when multiple applications are present.
        AppFrameBucket selected = SelectDominantBucket(buckets.Values);
        int otherAppRowsFiltered = 0;
        foreach (AppFrameBucket candidate in buckets.Values)
        {
            if (!ReferenceEquals(candidate, selected))
            {
                otherAppRowsFiltered += candidate.RawRowCount;
            }
        }

        int totalFilteredOutRows = explicitlyFilteredOutRows + excludedSystemRows + otherAppRowsFiltered;

        List<double> frameTimesMs = selected.FrameTimesMs;
        if (useCpuStartTimeFallback && selected.CpuTimestamps is not null)
        {
            if (selected.CpuTimestamps.Count < 2)
            {
                return Failure(sourcePath, "CSV contains fewer than 2 valid CPUStartTime samples.");
            }

            var rawDeltas = new List<double>(selected.CpuTimestamps.Count - 1);
            for (int i = 1; i < selected.CpuTimestamps.Count; i++)
            {
                double delta = selected.CpuTimestamps[i] - selected.CpuTimestamps[i - 1];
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

            double[] sortedForScale = rawDeltas.ToArray();
            Array.Sort(sortedForScale);
            double medianDelta = sortedForScale[sortedForScale.Length / 2];
            double multiplier = medianDelta < 1.0 ? 1000.0 : 1.0;

            foreach (double delta in rawDeltas)
            {
                frameTimesMs.Add(delta * multiplier);
            }

            if (multiplier > 1.0)
            {
                selected.RecordCpuStartSeconds(selected.CpuTimestamps[0]);
                selected.RecordCpuStartSeconds(selected.CpuTimestamps[^1]);
            }
            else
            {
                selected.RecordTimestampMs(selected.CpuTimestamps[0]);
                selected.RecordTimestampMs(selected.CpuTimestamps[^1]);
            }
        }

        if (frameTimesMs.Count == 0)
        {
            return Failure(sourcePath, "No valid positive frame-time rows were found in the CSV file.");
        }

        double sumMs = 0.0;
        for (int i = 0; i < frameTimesMs.Count; i++)
        {
            sumMs += frameTimesMs[i];
        }

        double durationSeconds = ComputeDurationSeconds(selected, sumMs, _qpcFrequencyHz);

        if (totalFilteredOutRows > 0)
        {
            _logger?.LogInfo(
                "PresentMonParser",
                $"Filtered out {totalFilteredOutRows} non-target row(s) while isolating '{selected.CanonicalName}' from '{Path.GetFileName(sourcePath)}'.");
        }

        if (skippedRows > 0)
        {
            _logger?.LogWarning(
                "PresentMonParser",
                $"Skipped {skippedRows} malformed or non-positive row(s) while parsing '{Path.GetFileName(sourcePath)}'.");
        }

        _logger?.LogInfo(
            "PresentMonParser",
            $"Parsed {frameTimesMs.Count} frames from '{Path.GetFileName(sourcePath)}' (column={frameTimeColName}, app='{selected.CanonicalName}', duration={durationSeconds:F1}s, filtered={totalFilteredOutRows}, skipped={skippedRows}).");

        return new PresentMonParseResult
        {
            Succeeded = true,
            FilePath = sourcePath,
            ApplicationName = selected.CanonicalName,
            FrameTimeColumnName = frameTimeColName,
            DurationSeconds = durationSeconds,
            ValidFrameCount = frameTimesMs.Count,
            SkippedRowCount = skippedRows,
            FilteredRowCount = totalFilteredOutRows,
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

    private static int FindFirstColumn(Dictionary<string, int> headerIndex, string[] candidates)
    {
        foreach (string candidate in candidates)
        {
            if (headerIndex.TryGetValue(candidate, out int idx))
            {
                return idx;
            }
        }

        return -1;
    }

    private static bool MatchesTargetProcess(string rowApplication, string targetFilter)
    {
        if (string.IsNullOrWhiteSpace(rowApplication))
        {
            return false;
        }

        string rowExe = Path.GetFileName(rowApplication.Trim());
        string targetExe = Path.GetFileName(targetFilter.Trim());

        if (string.Equals(rowExe, targetExe, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!targetExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(rowExe, targetExe + ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!rowExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(rowExe + ".exe", targetExe, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsExcludedSystemApplication(string rowApplication)
    {
        if (string.IsNullOrWhiteSpace(rowApplication))
        {
            return false;
        }

        string fileName = Path.GetFileName(rowApplication.Trim());
        return ExcludedSystemApplications.Contains(fileName);
    }

    private static void RecordTimestamps(
        AppFrameBucket bucket,
        List<string> fields,
        int timeSecIdx,
        int cpuStartIdx,
        int cpuStartQpcIdx,
        int qpcTimeIdx,
        int dateTimeIdx,
        int msTimestampIdx)
    {
        if (timeSecIdx >= 0 && timeSecIdx < fields.Count &&
            TryParseFiniteDouble(fields[timeSecIdx], out double timeSec) &&
            timeSec >= 0.0)
        {
            bucket.RecordTimeInSeconds(timeSec);
        }

        if (cpuStartIdx >= 0 && cpuStartIdx < fields.Count)
        {
            string rawCpuStart = fields[cpuStartIdx].Trim();
            if (TryParseFiniteDouble(rawCpuStart, out double cpuSec) && cpuSec >= 0.0)
            {
                bucket.RecordCpuStartSeconds(cpuSec);
            }
            else if (TryParseTimestampDateTime(rawCpuStart, out DateTime cpuDt))
            {
                bucket.RecordDateTime(cpuDt);
            }
        }

        if (dateTimeIdx >= 0 && dateTimeIdx < fields.Count &&
            TryParseTimestampDateTime(fields[dateTimeIdx], out DateTime dt))
        {
            bucket.RecordDateTime(dt);
        }

        if (msTimestampIdx >= 0 && msTimestampIdx < fields.Count &&
            TryParseFiniteDouble(fields[msTimestampIdx], out double msVal) &&
            msVal >= 0.0)
        {
            bucket.RecordTimestampMs(msVal);
        }

        if (cpuStartQpcIdx >= 0 && cpuStartQpcIdx < fields.Count &&
            TryParseFiniteDouble(fields[cpuStartQpcIdx], out double qpcV2) &&
            qpcV2 >= 0.0)
        {
            bucket.RecordCpuStartQpc(qpcV2);
        }
        else if (qpcTimeIdx >= 0 && qpcTimeIdx < fields.Count &&
                 TryParseFiniteDouble(fields[qpcTimeIdx], out double qpcV1) &&
                 qpcV1 >= 0.0)
        {
            bucket.RecordLegacyQpc(qpcV1);
        }
    }

    private static double ComputeDurationSeconds(AppFrameBucket bucket, double sumMs, double qpcFrequencyHz)
    {
        if (bucket.HasTimeInSeconds && bucket.MaxTimeInSeconds > bucket.MinTimeInSeconds)
        {
            return bucket.MaxTimeInSeconds - bucket.MinTimeInSeconds;
        }

        if (bucket.HasCpuStartSeconds && bucket.MaxCpuStartSeconds > bucket.MinCpuStartSeconds)
        {
            return bucket.MaxCpuStartSeconds - bucket.MinCpuStartSeconds;
        }

        if (bucket.HasDateTime && bucket.MaxDateTime > bucket.MinDateTime)
        {
            return (bucket.MaxDateTime - bucket.MinDateTime).TotalSeconds;
        }

        if (bucket.HasTimestampMs && bucket.MaxTimestampMs > bucket.MinTimestampMs)
        {
            return (bucket.MaxTimestampMs - bucket.MinTimestampMs) / 1000.0;
        }

        if (bucket.HasCpuStartQpc && bucket.MaxCpuStartQpc > bucket.MinCpuStartQpc)
        {
            return (bucket.MaxCpuStartQpc - bucket.MinCpuStartQpc) / qpcFrequencyHz;
        }

        if (bucket.HasLegacyQpc && bucket.MaxLegacyQpc > bucket.MinLegacyQpc)
        {
            double delta = bucket.MaxLegacyQpc - bucket.MinLegacyQpc;
            return bucket.LegacyQpcHasFractional ? delta : delta / qpcFrequencyHz;
        }

        return sumMs / 1000.0;
    }

    private static AppFrameBucket SelectDominantBucket(IEnumerable<AppFrameBucket> buckets)
    {
        AppFrameBucket? best = null;
        foreach (AppFrameBucket candidate in buckets)
        {
            if (best is null ||
                candidate.RawRowCount > best.RawRowCount ||
                (candidate.RawRowCount == best.RawRowCount && candidate.FirstSeenOrder < best.FirstSeenOrder))
            {
                best = candidate;
            }
        }

        return best!;
    }

    private static bool TryParseFiniteDouble(string raw, out double value)
    {
        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        return false;
    }

    private static bool TryParseTimestampDateTime(string raw, out DateTime value)
    {
        string trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            value = default;
            return false;
        }

        return DateTime.TryParse(
            trimmed,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out value);
    }

    private static PresentMonParseResult Failure(string filePath, string message) => new()
    {
        Succeeded = false,
        FilePath = filePath,
        ErrorMessage = message
    };

    private sealed class AppFrameBucket
    {
        public AppFrameBucket(string canonicalName, int firstSeenOrder, bool useCpuStartTimeFallback)
        {
            CanonicalName = canonicalName;
            FirstSeenOrder = firstSeenOrder;
            FrameTimesMs = new List<double>(1024);
            CpuTimestamps = useCpuStartTimeFallback ? new List<double>(1024) : null;
        }

        public string CanonicalName { get; }
        public int FirstSeenOrder { get; }
        public List<double> FrameTimesMs { get; }
        public List<double>? CpuTimestamps { get; }
        public int RawRowCount => CpuTimestamps?.Count ?? FrameTimesMs.Count;

        public bool HasTimeInSeconds { get; private set; }
        public double MinTimeInSeconds { get; private set; } = double.MaxValue;
        public double MaxTimeInSeconds { get; private set; } = double.MinValue;

        public bool HasCpuStartSeconds { get; private set; }
        public double MinCpuStartSeconds { get; private set; } = double.MaxValue;
        public double MaxCpuStartSeconds { get; private set; } = double.MinValue;

        public bool HasDateTime { get; private set; }
        public DateTime MinDateTime { get; private set; } = DateTime.MaxValue;
        public DateTime MaxDateTime { get; private set; } = DateTime.MinValue;

        public bool HasTimestampMs { get; private set; }
        public double MinTimestampMs { get; private set; } = double.MaxValue;
        public double MaxTimestampMs { get; private set; } = double.MinValue;

        public bool HasCpuStartQpc { get; private set; }
        public double MinCpuStartQpc { get; private set; } = double.MaxValue;
        public double MaxCpuStartQpc { get; private set; } = double.MinValue;

        public bool HasLegacyQpc { get; private set; }
        public double MinLegacyQpc { get; private set; } = double.MaxValue;
        public double MaxLegacyQpc { get; private set; } = double.MinValue;
        public bool LegacyQpcHasFractional { get; private set; }

        public void RecordTimeInSeconds(double v)
        {
            HasTimeInSeconds = true;
            if (v < MinTimeInSeconds) MinTimeInSeconds = v;
            if (v > MaxTimeInSeconds) MaxTimeInSeconds = v;
        }

        public void RecordCpuStartSeconds(double v)
        {
            HasCpuStartSeconds = true;
            if (v < MinCpuStartSeconds) MinCpuStartSeconds = v;
            if (v > MaxCpuStartSeconds) MaxCpuStartSeconds = v;
        }

        public void RecordDateTime(DateTime dt)
        {
            HasDateTime = true;
            if (dt < MinDateTime) MinDateTime = dt;
            if (dt > MaxDateTime) MaxDateTime = dt;
        }

        public void RecordTimestampMs(double v)
        {
            HasTimestampMs = true;
            if (v < MinTimestampMs) MinTimestampMs = v;
            if (v > MaxTimestampMs) MaxTimestampMs = v;
        }

        public void RecordCpuStartQpc(double v)
        {
            HasCpuStartQpc = true;
            if (v < MinCpuStartQpc) MinCpuStartQpc = v;
            if (v > MaxCpuStartQpc) MaxCpuStartQpc = v;
        }

        public void RecordLegacyQpc(double v)
        {
            HasLegacyQpc = true;
            if (v < MinLegacyQpc) MinLegacyQpc = v;
            if (v > MaxLegacyQpc) MaxLegacyQpc = v;
            if (Math.Abs(v - Math.Truncate(v)) > 1e-9)
            {
                LegacyQpcHasFractional = true;
            }
        }
    }
}
