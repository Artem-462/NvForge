using System.Text;
using NvForge.Core.Models;

namespace NvForge.Core.Logging;

public sealed class DiagnosticLogger : IDiagnosticLogger
{
    public const int MaxEntries = 5000;

    private readonly object _syncRoot = new();
    private readonly Queue<DiagnosticLogEntry> _entries;
    private readonly int _capacity;

    public DiagnosticLogger(int capacity = MaxEntries)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Log capacity must be positive.");
        }

        _capacity = capacity;
        _entries = new Queue<DiagnosticLogEntry>(Math.Min(capacity, 256));
    }

    public int Capacity => _capacity;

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

    /// <summary>
    /// Raised after each log entry is appended. Always invoked outside <c>_syncRoot</c>
    /// so subscribers cannot deadlock if they re-enter the logger.
    /// </summary>
    public event EventHandler<DiagnosticLogEntry>? EntryLogged;

    /// <summary>
    /// Raised after entries are cleared. Always invoked outside <c>_syncRoot</c>.
    /// </summary>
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
            while (_entries.Count >= _capacity)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(entry);
        }

        EntryLogged?.Invoke(this, entry);
    }
}
