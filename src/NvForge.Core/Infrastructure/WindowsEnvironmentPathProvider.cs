using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Resolves standard Windows environment directories for NvForge services.
/// </summary>
public sealed class WindowsEnvironmentPathProvider : IEnvironmentPathProvider
{
    public string ProgramFiles =>
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    public string ProgramFilesX86 =>
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

    public string ProgramData =>
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    public string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public string SystemDriveRoot =>
        Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

    public string TempDirectory => Path.GetTempPath();

    public string NvForgeBackupsDirectory =>
        Path.Combine(LocalAppData, "NvForge", "Backups");

    public string SystemRoot =>
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public string PathEnvironmentVariable =>
        Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
}
