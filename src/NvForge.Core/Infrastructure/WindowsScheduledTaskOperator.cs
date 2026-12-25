using System.Management;
using System.Text.RegularExpressions;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Enumerates Windows scheduled tasks via language-independent WMI/filesystem inspection and deletes verified tasks via schtasks.exe.
/// </summary>
public sealed partial class WindowsScheduledTaskOperator : IScheduledTaskOperator
{
    private readonly ISystemCommandRunner _commandRunner;
    private readonly IEnvironmentPathProvider _env;

    public WindowsScheduledTaskOperator(
        ISystemCommandRunner commandRunner,
        IEnvironmentPathProvider env)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _env = env ?? throw new ArgumentNullException(nameof(env));
    }

    public Task<IReadOnlyList<ScheduledTaskEntry>> EnumerateTasksAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => EnumerateInternal(cancellationToken), cancellationToken);
    }

    public static bool IsSafeTaskPath(string? taskPath)
    {
        if (string.IsNullOrWhiteSpace(taskPath) ||
            taskPath.Length != taskPath.Trim().Length)
        {
            return false;
        }

        if (!taskPath.StartsWith('\\') ||
            taskPath.Contains("..", StringComparison.Ordinal) ||
            taskPath.Contains('*', StringComparison.Ordinal) ||
            taskPath.Contains('?', StringComparison.Ordinal) ||
            taskPath.Contains('/', StringComparison.Ordinal) ||
            taskPath.Contains(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char c in taskPath)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        return SafeTaskPathRegex().IsMatch(taskPath);
    }

    public async Task<bool> SetTaskEnabledAsync(
        string taskPath,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeTaskPath(taskPath))
        {
            return false;
        }

        string toggleFlag = enabled ? "/ENABLE" : "/DISABLE";
        CommandExecutionResult result = await _commandRunner.RunAsync(
            WindowsSystemPaths.SchTasks,
            ["/Change", "/TN", taskPath, toggleFlag],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.IsSuccess;
    }

    public async Task<bool> DeleteTaskAsync(string taskPath, CancellationToken cancellationToken = default)
    {
        if (!IsSafeTaskPath(taskPath))
        {
            return false;
        }

        CommandExecutionResult result = await _commandRunner.RunAsync(
            WindowsSystemPaths.SchTasks,
            ["/Delete", "/TN", taskPath, "/F"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.IsSuccess;
    }

    [GeneratedRegex(@"\A\\(?:[A-Za-z0-9._ {}\-]+\\)*[A-Za-z0-9._ {}\-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeTaskPathRegex();

    private IReadOnlyList<ScheduledTaskEntry> EnumerateInternal(CancellationToken cancellationToken)
    {
        var results = new List<ScheduledTaskEntry>();

        try
        {
            var scope = new ManagementScope(@"\\.\ROOT\Microsoft\Windows\TaskScheduler");
            scope.Options.Timeout = TimeSpan.FromSeconds(10);
            scope.Connect();
            var query = new ObjectQuery("SELECT TaskName, TaskPath, State FROM MSFT_ScheduledTask");
            using var searcher = new ManagementObjectSearcher(scope, query);
            searcher.Options.Timeout = TimeSpan.FromSeconds(10);
            using ManagementObjectCollection collection = searcher.Get();
            foreach (ManagementBaseObject obj in collection)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (obj)
                {
                    string taskName = obj["TaskName"]?.ToString()?.Trim() ?? string.Empty;
                    string taskFolder = obj["TaskPath"]?.ToString()?.Trim() ?? @"\";
                    string state = obj["State"]?.ToString()?.Trim() ?? "Unknown";

                    if (string.IsNullOrWhiteSpace(taskName))
                    {
                        continue;
                    }

                    string normalizedFolder = taskFolder.EndsWith('\\') ? taskFolder : $"{taskFolder}\\";
                    string fullTaskPath = $"{normalizedFolder}{taskName}";
                    results.Add(new ScheduledTaskEntry(fullTaskPath, taskName, state));
                }
            }

            return results;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall back to read-only inspection of %SystemRoot%\System32\Tasks without parsing localized CLI output.
        }

        string tasksDir = Path.Combine(_env.SystemRoot, "System32", "Tasks");
        if (!Directory.Exists(tasksDir))
        {
            return results;
        }

        try
        {
            foreach (string filePath in Directory.EnumerateFiles(tasksDir, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(tasksDir, filePath);
                if (string.IsNullOrWhiteSpace(relative) || relative.StartsWith("..", StringComparison.Ordinal))
                {
                    continue;
                }

                string fullTaskPath = @"\" + relative.Replace('/', '\\');
                string taskName = Path.GetFileName(filePath);
                results.Add(new ScheduledTaskEntry(fullTaskPath, taskName, "Discovered"));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore protected task subdirectories when running unprivileged.
        }

        return results;
    }
}
