namespace NvForge.Core.Abstractions;

/// <summary>
/// Provides canonical system and application directory paths, allowing safe redirection in tests.
/// </summary>
public interface IEnvironmentPathProvider
{
    string ProgramFiles { get; }
    string ProgramFilesX86 { get; }
    string ProgramData { get; }
    string LocalAppData { get; }
    string SystemDriveRoot { get; }
    string TempDirectory { get; }
    string NvForgeBackupsDirectory { get; }
    string SystemRoot { get; }
    string PathEnvironmentVariable { get; }
}
