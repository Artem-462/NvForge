namespace NvForge.Core.Abstractions;

public sealed record StartupTaskOperationResult(
    bool Succeeded,
    bool WasDryRun,
    bool BlockedAdminRequired,
    string ErrorMessage);

/// <summary>
/// Manages the strictly opt-in Windows Scheduled Task for logon startup tuning.
/// </summary>
public interface IStartupTaskManager
{
    Task<StartupTaskOperationResult> RegisterStartupTaskAsync(
        string executablePath,
        bool isDryRun,
        CancellationToken cancellationToken = default);

    Task<StartupTaskOperationResult> UnregisterStartupTaskAsync(
        bool isDryRun,
        CancellationToken cancellationToken = default);

    Task<bool> IsTaskRegisteredAsync(CancellationToken cancellationToken = default);
}
