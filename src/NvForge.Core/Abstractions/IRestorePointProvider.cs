namespace NvForge.Core.Abstractions;

public sealed record RestorePointResult(
    bool Succeeded,
    string Message,
    int? ReturnCode = null);

public interface IRestorePointProvider
{
    Task<RestorePointResult> CreateRestorePointAsync(
        string description,
        CancellationToken cancellationToken = default);
}
