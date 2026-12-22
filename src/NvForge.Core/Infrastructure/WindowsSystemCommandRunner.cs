using System.Diagnostics;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Runs OS commands via ProcessStartInfo with timeout and redirected stdout/stderr capture.
/// </summary>
public sealed class WindowsSystemCommandRunner : ISystemCommandRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    public Task<CommandExecutionResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        ProcessStartInfo startInfo = CreateBaseStartInfo(fileName, workingDirectory);
        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return RunProcessAsync(startInfo, timeout, cancellationToken);
    }

    public Task<CommandExecutionResult> RunWithRawArgumentsAsync(
        string fileName,
        string rawArguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(rawArguments);

        foreach (char c in rawArguments)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException("Raw command arguments cannot contain control characters.", nameof(rawArguments));
            }
        }

        ProcessStartInfo startInfo = CreateBaseStartInfo(fileName, workingDirectory);
        startInfo.Arguments = rawArguments;

        return RunProcessAsync(startInfo, timeout, cancellationToken);
    }

    private static ProcessStartInfo CreateBaseStartInfo(string fileName, string? workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        return startInfo;
    }

    private static async Task<CommandExecutionResult> RunProcessAsync(
        ProcessStartInfo startInfo,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            return new CommandExecutionResult(-1, string.Empty, $"Failed to start '{startInfo.FileName}'.");
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        TimeSpan effectiveTimeout = timeout ?? DefaultTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            return new CommandExecutionResult(process.ExitCode, stdout, stderr, TimedOut: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcess(process);
            string stdout = await SafeAwaitOutputAsync(stdoutTask).ConfigureAwait(false);
            string stderr = await SafeAwaitOutputAsync(stderrTask).ConfigureAwait(false);
            return new CommandExecutionResult(-1, stdout, stderr, TimedOut: true);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            throw;
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore cleanup failure when process exits concurrently.
        }
    }

    private static async Task<string> SafeAwaitOutputAsync(Task<string> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }
}
