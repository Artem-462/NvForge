namespace NvForge.Core.Abstractions;

/// <summary>
/// Result of creating a Windows System Restore Point.
/// </summary>
public sealed record RestorePointResult(
    bool Succeeded,
    string Message,
    int? ReturnCode = null);

/// <summary>
/// Creates Windows System Restore Points before live system modifications.
/// </summary>
public interface IRestorePointProvider
{
    Task<RestorePointResult> CreateRestorePointAsync(
        string description,
        CancellationToken cancellationToken = default);
}
