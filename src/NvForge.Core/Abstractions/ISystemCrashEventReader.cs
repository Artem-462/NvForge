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

public interface ISystemCrashEventReader
{
    Task<IReadOnlyList<SystemCrashEventRecord>> ReadCrashEventsSinceAsync(
        DateTimeOffset sinceUtc,
        CancellationToken cancellationToken = default);
}
