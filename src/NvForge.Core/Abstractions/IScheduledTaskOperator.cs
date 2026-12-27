namespace NvForge.Core.Abstractions;

public sealed record ScheduledTaskEntry(
    string TaskPath,
    string TaskName,
    string State);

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
