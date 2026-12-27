namespace NvForge.Core.Models;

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

public static class GpuArchitectureExtensions
{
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
