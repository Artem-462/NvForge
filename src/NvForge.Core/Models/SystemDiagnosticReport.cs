namespace NvForge.Core.Models;

public sealed record SystemDiagnosticReport
{
    public DateTime CollectedAtUtc { get; init; } = DateTime.UtcNow;
    public string AppVersion { get; init; } = "0.1.0";
    public GpuInfo PrimaryGpu { get; init; } = GpuInfo.NotDetected();
    public IReadOnlyList<SecondaryAdapterInfo> OtherAdapters { get; init; } = Array.Empty<SecondaryAdapterInfo>();
    public WindowsSystemInfo Windows { get; init; } = new();
    public FeatureReadinessInfo Features { get; init; } = new();
    public DriverBranchRecommendation DriverRecommendation { get; init; } = new();
}
