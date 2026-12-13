namespace NvForge.Core.Abstractions;

/// <summary>
/// Read-only metadata for a Windows service.
/// </summary>
public sealed record WindowsServiceInfo(
    string ServiceName,
    string DisplayName,
    string State,
    string StartMode);

/// <summary>
/// Inspects, configures, starts, stops, and deletes verified Windows services.
/// </summary>
public interface IServiceOperator
{
    WindowsServiceInfo? GetService(string serviceName);

    Task<bool> StartServiceAsync(
        string serviceName,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<bool> StopServiceAsync(
        string serviceName,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<bool> SetServiceStartModeAsync(
        string serviceName,
        string startMode,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteServiceAsync(
        string serviceName,
        CancellationToken cancellationToken = default);
}
