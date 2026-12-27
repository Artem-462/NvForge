namespace NvForge.Core.Models;

public enum HagsStatus
{
    Unknown = 0,
    Enabled = 1,
    Disabled = 2,
    Unsupported = 3
}

public enum ResizableBarStatus
{
    Unknown = 0,
    Enabled = 1,
    Disabled = 2,
    Unsupported = 3
}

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
