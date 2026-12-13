using NvForge.Core.Models;

namespace NvForge.Core.Services;

/// <summary>
/// Strictly read-only diagnostic service gathering NVIDIA GPU and Windows readiness data.
/// </summary>
public interface IHardwareDiagnosticService
{
    Task<SystemDiagnosticReport> CollectDiagnosticsAsync(CancellationToken cancellationToken = default);
}
