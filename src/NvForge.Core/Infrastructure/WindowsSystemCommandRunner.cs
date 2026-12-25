using System.Diagnostics;
using System.Text;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Runs OS commands via ProcessStartInfo with timeout and bounded redirected stdout/stderr capture.
/// </summary>
public sealed class WindowsSystemCommandRunner : ISystemCommandRunner
{
    public const int MaxOutputBytesPerStream = 16 * 1024 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);
    private const int StreamReadChunkChars = 8192;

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

        TimeSpan effectiveTimeout = timeout ?? DefaultTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);

        Task<string> stdoutTask = ReadStreamBoundedAsync(process.StandardOutput, MaxOutputBytesPerStream, timeoutCts.Token);
        Task<string> stderrTask = ReadStreamBoundedAsync(process.StandardError, MaxOutputBytesPerStream, timeoutCts.Token);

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

    internal static async Task<string> ReadStreamBoundedAsync(
        TextReader reader,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        char[] buffer = new char[StreamReadChunkChars];
        int totalBytes = 0;

        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (totalBytes < maxBytes)
            {
                int remainingBytes = maxBytes - totalBytes;
                int chunkBytes = Encoding.UTF8.GetByteCount(buffer, 0, read);
                if (chunkBytes <= remainingBytes)
                {
                    sb.Append(buffer, 0, read);
                    totalBytes += chunkBytes;
                }
                else
                {
                    // Append character-by-character up to the byte limit, then drain remaining pipe bytes.
                    for (int i = 0; i < read; i++)
                    {
                        int charBytes = Encoding.UTF8.GetByteCount(buffer, i, 1);
                        if (totalBytes + charBytes > maxBytes)
                        {
                            totalBytes = maxBytes;
                            break;
                        }

                        sb.Append(buffer[i]);
                        totalBytes += charBytes;
                    }
                }
            }
        }

        return sb.ToString();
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
