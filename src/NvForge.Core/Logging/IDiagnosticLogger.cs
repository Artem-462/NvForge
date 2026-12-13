using NvForge.Core.Models;

namespace NvForge.Core.Logging;

public interface IDiagnosticLogger
{
    IReadOnlyList<DiagnosticLogEntry> Entries { get; }

    event EventHandler<DiagnosticLogEntry>? EntryLogged;
    event EventHandler? LogsCleared;

    void LogInfo(string category, string message);
    void LogWarning(string category, string message);
    void LogError(string category, string message);
    void Clear();
    string ExportPlainText();
}
