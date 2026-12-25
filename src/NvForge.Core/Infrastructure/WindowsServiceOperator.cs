using System.Management;
using System.Text.RegularExpressions;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Inspects, stops, and deletes Windows services via read-only WMI and structured sc.exe calls.
/// </summary>
public sealed partial class WindowsServiceOperator : IServiceOperator
{
    private readonly ISystemCommandRunner _commandRunner;

    public WindowsServiceOperator(ISystemCommandRunner commandRunner)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
    }

    public WindowsServiceInfo? GetService(string serviceName)
    {
        if (!IsSafeServiceIdentifier(serviceName))
        {
            return null;
        }

        try
        {
            string query = $"SELECT Name, DisplayName, State, StartMode FROM Win32_Service WHERE Name = '{serviceName}'";
            using var searcher = new ManagementObjectSearcher(query);
            searcher.Options.Timeout = TimeSpan.FromSeconds(10);
            using ManagementObjectCollection collection = searcher.Get();
            foreach (ManagementBaseObject obj in collection)
            {
                using (obj)
                {
                    return new WindowsServiceInfo(
                        obj["Name"]?.ToString()?.Trim() ?? serviceName,
                        obj["DisplayName"]?.ToString()?.Trim() ?? serviceName,
                        obj["State"]?.ToString()?.Trim() ?? "Unknown",
                        obj["StartMode"]?.ToString()?.Trim() ?? "Unknown");
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    public async Task<bool> StartServiceAsync(
        string serviceName,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeServiceIdentifier(serviceName))
        {
            return false;
        }

        WindowsServiceInfo? current = await Task.Run(() => GetService(serviceName), cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return false;
        }

        if (string.Equals(current.State, "Running", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        CommandExecutionResult result = await _commandRunner.RunAsync(
            WindowsSystemPaths.Sc,
            ["start", serviceName],
            timeout: timeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // sc.exe returns 0 on start initiation or 1056 if an instance is already running.
        return result.ExitCode == 0 || result.ExitCode == 1056;
    }

    public async Task<bool> StopServiceAsync(
        string serviceName,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeServiceIdentifier(serviceName))
        {
            return false;
        }

        WindowsServiceInfo? current = await Task.Run(() => GetService(serviceName), cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return true;
        }

        if (string.Equals(current.State, "Stopped", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        CommandExecutionResult result = await _commandRunner.RunAsync(
            WindowsSystemPaths.Sc,
            ["stop", serviceName],
            timeout: timeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // sc.exe returns 0 on stop initiation or 1062 if already stopped.
        if (result.ExitCode != 0 && result.ExitCode != 1062)
        {
            return false;
        }

        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WindowsServiceInfo? polled = await Task.Run(() => GetService(serviceName), cancellationToken).ConfigureAwait(false);
            if (polled is null || string.Equals(polled.State, "Stopped", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        WindowsServiceInfo? finalCheck = await Task.Run(() => GetService(serviceName), cancellationToken).ConfigureAwait(false);
        return finalCheck is null || string.Equals(finalCheck.State, "Stopped", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> SetServiceStartModeAsync(
        string serviceName,
        string startMode,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeServiceIdentifier(serviceName) || string.IsNullOrWhiteSpace(startMode))
        {
            return false;
        }

        string? scMode = startMode.Trim().ToLowerInvariant() switch
        {
            "disabled" => "disabled",
            "manual" or "demand" => "demand",
            "auto" or "automatic" => "auto",
            "delayed-auto" => "delayed-auto",
            _ => null
        };

        if (scMode is null)
        {
            return false;
        }

        CommandExecutionResult result = await _commandRunner.RunAsync(
            WindowsSystemPaths.Sc,
            ["config", serviceName, "start=", scMode],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.IsSuccess;
    }

    public async Task<bool> DeleteServiceAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        if (!IsSafeServiceIdentifier(serviceName))
        {
            return false;
        }

        CommandExecutionResult result = await _commandRunner.RunAsync(
            WindowsSystemPaths.Sc,
            ["delete", serviceName],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // Exit code 1060 means service does not exist.
        return result.IsSuccess || result.ExitCode == 1060;
    }

    private static bool IsSafeServiceIdentifier(string? name) =>
        !string.IsNullOrWhiteSpace(name) && SafeServiceNameRegex().IsMatch(name);

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeServiceNameRegex();
}
