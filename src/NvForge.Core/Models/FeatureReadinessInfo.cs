namespace NvForge.Core.Models;

/// <summary>
/// Hardware-Accelerated GPU Scheduling (HAGS) state.
/// </summary>
public enum HagsStatus
{
    Unknown = 0,
    Enabled = 1,
    Disabled = 2,
    Unsupported = 3
}

/// <summary>
/// PCI Resizable BAR (ReBAR) state.
/// </summary>
public enum ResizableBarStatus
{
    Unknown = 0,
    Enabled = 1,
    Disabled = 2,
    Unsupported = 3
}

/// <summary>
/// Windows and platform feature readiness indicators collected via read-only probes.
/// </summary>
public sealed record FeatureReadinessInfo
{
    public HagsStatus HagsStatus { get; init; } = HagsStatus.Unknown;
    public int? HagsRawRegistryValue { get; init; }
    public ResizableBarStatus ResizableBarStatus { get; init; } = ResizableBarStatus.Unknown;
    public ulong? MaxBarMemoryRangeBytes { get; init; }
    public string ResizableBarDetails { get; init; } = string.Empty;
    public string ResizableBarDetailsKey { get; init; } = string.Empty;
    public string ResizableBarDetailsArg { get; init; } = string.Empty;
}
