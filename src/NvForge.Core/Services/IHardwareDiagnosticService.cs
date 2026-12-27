using NvForge.Core.Models;

namespace NvForge.Core.Services;

public interface IHardwareDiagnosticService
{
    Task<SystemDiagnosticReport> CollectDiagnosticsAsync(CancellationToken cancellationToken = default);
}
