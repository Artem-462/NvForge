namespace NvForge.Core.Models;

public enum StripperComponentCategory
{
    Mandatory = 0,
    Optional = 1,
    AutoStripped = 2
}

public sealed record DriverStripperComponent(
    string Name,
    StripperComponentCategory Category,
    bool IsDirectory,
    bool IsMandatory,
    bool CanToggle)
{
    public bool IsSelected { get; set; } = IsMandatory;
}

public sealed record DriverInstallerInspectionResult(
    bool Succeeded,
    string InstallerExePath,
    string SevenZipPath,
    IReadOnlyList<DriverStripperComponent> Components,
    IReadOnlyList<string> RootFiles,
    string? RawSetupCfgXml,
    string ErrorMessage = "");

public sealed record SetupCfgSanitizationResult(
    string SanitizedXml,
    IReadOnlyList<string> RemovedEntries);

public sealed record DriverStripperBuildRequest
{
    public required string InstallerExePath { get; init; }
    public required string SevenZipPath { get; init; }
    public required IReadOnlyList<DriverStripperComponent> Components { get; init; }
    public required IReadOnlyList<string> RootFiles { get; init; }
    public string? RawSetupCfgXml { get; init; }
    public bool IsDryRun { get; init; } = true;
}

public sealed record DriverStripperBuildResult(
    bool Succeeded,
    bool WasDryRun,
    string OutputDirectory,
    string SetupExePath,
    IReadOnlyList<string> KeptModules,
    IReadOnlyList<string> StrippedModules,
    string SanitizedSetupCfgXml,
    IReadOnlyList<string> RemovedSetupCfgEntries,
    string ErrorMessage = "");
