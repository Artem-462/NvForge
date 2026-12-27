namespace NvForge.Core.Models;

public enum DiagnosticLogLevel
{
    Info = 0,
    Warning = 1,
    Error = 2
}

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
