namespace NvForge.Core.Models;

public sealed record WindowsSystemInfo
{
    public string Edition { get; init; } = "Windows";
    public string ProductName { get; init; } = "Windows";
    public string DisplayVersion { get; init; } = "Unknown";
    public int BuildNumber { get; init; }
    public int UpdateBuildRevision { get; init; }
    public bool IsWindows11 { get; init; }
    public string OsArchitecture { get; init; } = "x64";
    public string FullDisplayString { get; init; } = "Unknown";
}
