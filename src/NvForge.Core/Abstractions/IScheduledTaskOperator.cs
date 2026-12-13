namespace NvForge.Core.Abstractions;

/// <summary>
/// Metadata for a Windows scheduled task.
/// </summary>
public sealed record ScheduledTaskEntry(
    string TaskPath,
    string TaskName,
    string State);

/// <summary>
/// Enumerates, enables/disables, and deletes verified Windows scheduled tasks.
/// </summary>
public interface IScheduledTaskOperator
{
    Task<IReadOnlyList<ScheduledTaskEntry>> EnumerateTasksAsync(CancellationToken cancellationToken = default);

    Task<bool> SetTaskEnabledAsync(
        string taskPath,
        bool enabled,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteTaskAsync(
        string taskPath,
        CancellationToken cancellationToken = default);
}
