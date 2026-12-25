using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Reads BSOD (1001), Kernel-Power dirty shutdown (41), and Display TDR (4101) events
/// from the Windows System log in read-only mode via wevtutil.exe.
/// </summary>
public sealed class SystemCrashEventReader : ISystemCrashEventReader
{
    private const string EventQueryFilter = "/q:*[System[(EventID=1001 or EventID=41 or EventID=4101)]]";
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);

    private readonly ISystemCommandRunner _commandRunner;
    private readonly IDiagnosticLogger _logger;

    public SystemCrashEventReader(
        ISystemCommandRunner commandRunner,
        IDiagnosticLogger logger)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<SystemCrashEventRecord>> ReadCrashEventsSinceAsync(
        DateTimeOffset sinceUtc,
        CancellationToken cancellationToken = default)
    {
        try
        {
            CommandExecutionResult result = await _commandRunner.RunAsync(
                WindowsSystemPaths.WevtUtil,
                ["qe", "System", EventQueryFilter, "/f:xml", "/rd:true", "/c:30"],
                timeout: QueryTimeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                if (result.TimedOut)
                {
                    _logger.LogWarning("Tuning.StartupGuard", "System Event Log query timed out after 5 seconds.");
                }

                return Array.Empty<SystemCrashEventRecord>();
            }

            return ParseWevtUtilXml(result.StandardOutput, sinceUtc);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tuning.StartupGuard", $"Read-only System Event Log check failed: {ex.Message}");
            return Array.Empty<SystemCrashEventRecord>();
        }
    }

    public static IReadOnlyList<SystemCrashEventRecord> ParseWevtUtilXml(
        string? xmlOutput,
        DateTimeOffset sinceUtc)
    {
        if (string.IsNullOrWhiteSpace(xmlOutput))
        {
            return Array.Empty<SystemCrashEventRecord>();
        }

        string wrapped = $"<Events>{xmlOutput}</Events>";
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true
        };

        XDocument doc;
        try
        {
            using var stringReader = new StringReader(wrapped);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            doc = XDocument.Load(xmlReader);
        }
        catch
        {
            return Array.Empty<SystemCrashEventRecord>();
        }

        var results = new List<SystemCrashEventRecord>();
        DateTimeOffset normalizedSince = sinceUtc.ToUniversalTime();

        foreach (XElement eventEl in doc.Root?.Elements().Where(e => e.Name.LocalName == "Event") ?? [])
        {
            XElement? sysEl = eventEl.Elements().FirstOrDefault(e => e.Name.LocalName == "System");
            if (sysEl is null)
            {
                continue;
            }

            XElement? providerEl = sysEl.Elements().FirstOrDefault(e => e.Name.LocalName == "Provider");
            XElement? eventIdEl = sysEl.Elements().FirstOrDefault(e => e.Name.LocalName == "EventID");
            XElement? timeEl = sysEl.Elements().FirstOrDefault(e => e.Name.LocalName == "TimeCreated");
            if (providerEl is null || eventIdEl is null || timeEl is null)
            {
                continue;
            }

            if (!int.TryParse(eventIdEl.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int eventId))
            {
                continue;
            }

            string? systemTimeRaw = timeEl.Attribute("SystemTime")?.Value;
            if (string.IsNullOrWhiteSpace(systemTimeRaw) ||
                !DateTimeOffset.TryParse(
                    systemTimeRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTimeOffset timeCreatedUtc))
            {
                continue;
            }

            // Strictly newer than LastAppliedUtc so historical crashes do not false-trip.
            if (timeCreatedUtc <= normalizedSince)
            {
                continue;
            }

            string providerName = providerEl.Attribute("Name")?.Value?.Trim() ?? string.Empty;
            string eventSourceName = providerEl.Attribute("EventSourceName")?.Value?.Trim() ?? string.Empty;

            SystemCrashEventKind? kind = ClassifyCrashEvent(eventId, providerName, eventSourceName);
            if (!kind.HasValue)
            {
                continue;
            }

            results.Add(new SystemCrashEventRecord(
                kind.Value,
                eventId,
                string.IsNullOrWhiteSpace(providerName) ? eventSourceName : providerName,
                timeCreatedUtc));
        }

        return results;
    }

    private static SystemCrashEventKind? ClassifyCrashEvent(
        int eventId,
        string providerName,
        string eventSourceName)
    {
        if (eventId == 1001 &&
            (string.Equals(providerName, "BugCheck", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(providerName, "Microsoft-Windows-WER-SystemErrorReporting", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(eventSourceName, "BugCheck", StringComparison.OrdinalIgnoreCase)))
        {
            return SystemCrashEventKind.BsodBugCheck;
        }

        if (eventId == 41 &&
            string.Equals(providerName, "Microsoft-Windows-Kernel-Power", StringComparison.OrdinalIgnoreCase))
        {
            return SystemCrashEventKind.UnexpectedShutdownKernelPower;
        }

        if (eventId == 4101 &&
            string.Equals(providerName, "Display", StringComparison.OrdinalIgnoreCase))
        {
            return SystemCrashEventKind.GpuDriverTdr;
        }

        return null;
    }
}
