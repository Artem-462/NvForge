namespace NvForge.Core.Abstractions;

public enum SystemCrashEventKind
{
    BsodBugCheck = 1001,
    UnexpectedShutdownKernelPower = 41,
    GpuDriverTdr = 4101
}

public sealed record SystemCrashEventRecord(
    SystemCrashEventKind Kind,
    int EventId,
    string ProviderName,
    DateTimeOffset TimeCreatedUtc);

/// <summary>
/// Strictly read-only reader for Windows System crash, BSOD, and GPU TDR events.
/// </summary>
public interface ISystemCrashEventReader
{
    Task<IReadOnlyList<SystemCrashEventRecord>> ReadCrashEventsSinceAsync(
        DateTimeOffset sinceUtc,
        CancellationToken cancellationToken = default);
}
