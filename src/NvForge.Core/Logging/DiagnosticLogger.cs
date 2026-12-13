using System.Text;
using NvForge.Core.Models;

namespace NvForge.Core.Logging;

public sealed class DiagnosticLogger : IDiagnosticLogger
{
    private readonly object _syncRoot = new();
    private readonly List<DiagnosticLogEntry> _entries = [];

    public IReadOnlyList<DiagnosticLogEntry> Entries
    {
        get
        {
            lock (_syncRoot)
            {
                return _entries.ToArray();
            }
        }
    }

    public event EventHandler<DiagnosticLogEntry>? EntryLogged;
    public event EventHandler? LogsCleared;

    public void LogInfo(string category, string message) =>
        AddEntry(DiagnosticLogLevel.Info, category, message);

    public void LogWarning(string category, string message) =>
        AddEntry(DiagnosticLogLevel.Warning, category, message);

    public void LogError(string category, string message) =>
        AddEntry(DiagnosticLogLevel.Error, category, message);

    public void Clear()
    {
        lock (_syncRoot)
        {
            _entries.Clear();
        }

        LogsCleared?.Invoke(this, EventArgs.Empty);
    }

    public string ExportPlainText()
    {
        DiagnosticLogEntry[] snapshot;
        lock (_syncRoot)
        {
            snapshot = _entries.ToArray();
        }

        var sb = new StringBuilder();
        foreach (DiagnosticLogEntry entry in snapshot)
        {
            sb.AppendLine(entry.FormattedLine);
        }

        return sb.ToString();
    }

    private void AddEntry(DiagnosticLogLevel level, string category, string message)
    {
        var entry = new DiagnosticLogEntry(
            DateTime.UtcNow,
            level,
            string.IsNullOrWhiteSpace(category) ? "System" : category.Trim(),
            message);

        lock (_syncRoot)
        {
            _entries.Add(entry);
        }

        EntryLogged?.Invoke(this, entry);
    }
}
