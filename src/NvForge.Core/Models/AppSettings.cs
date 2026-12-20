namespace NvForge.Core.Models;

public sealed record AppSettings
{
    public int SchemaVersion { get; init; } = 1;
    public bool EnableExperimentalLab { get; init; }
    public string? PresentMonPath { get; init; }
    public string? SevenZipPath { get; init; }
}
