namespace NvForge.Core.Models;

/// <summary>
/// Supported NVIDIA GPU microarchitectures.
/// </summary>
public enum GpuArchitecture
{
    Unknown = 0,
    Kepler = 1,
    Maxwell = 2,
    Pascal = 3,
    Volta = 4,
    Turing = 5,
    Ampere = 6,
    AdaLovelace = 7,
    Blackwell = 8,
    Hopper = 9
}

/// <summary>
/// Formatting helpers for <see cref="GpuArchitecture"/>.
/// </summary>
public static class GpuArchitectureExtensions
{
    /// <summary>
    /// Returns a human-readable display name for the GPU architecture.
    /// </summary>
    public static string ToDisplayName(this GpuArchitecture architecture) => architecture switch
    {
        GpuArchitecture.Kepler => "Kepler",
        GpuArchitecture.Maxwell => "Maxwell",
        GpuArchitecture.Pascal => "Pascal",
        GpuArchitecture.Volta => "Volta",
        GpuArchitecture.Turing => "Turing",
        GpuArchitecture.Ampere => "Ampere",
        GpuArchitecture.AdaLovelace => "Ada Lovelace",
        GpuArchitecture.Blackwell => "Blackwell",
        GpuArchitecture.Hopper => "Hopper",
        _ => "Unknown"
    };
}
