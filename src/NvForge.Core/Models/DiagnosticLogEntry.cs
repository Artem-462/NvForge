namespace NvForge.Core.Models;

/// <summary>
/// Severity level for diagnostic log entries.
/// </summary>
public enum DiagnosticLogLevel
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>
/// Immutable log entry recorded during read-only diagnostic operations.
/// </summary>
public sealed record DiagnosticLogEntry(
    DateTime TimestampUtc,
    DiagnosticLogLevel Level,
    string Category,
    string Message)
{
    public string LevelTag => Level switch
    {
        DiagnosticLogLevel.Warning => "WARN",
        DiagnosticLogLevel.Error => "ERROR",
        _ => "INFO"
    };

    public string FormattedLine =>
        $"[{TimestampUtc.ToLocalTime():HH:mm:ss}] [{LevelTag}] [{Category}] {Message}";
}
