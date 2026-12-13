namespace NvForge.Core.Abstractions;

/// <summary>
/// Launches external interactive tools, folders, or verified HTTPS links on user request.
/// </summary>
public interface IShellLauncher
{
    bool LaunchProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        bool runAsAdmin = false);

    bool OpenFolder(string folderPath);
    bool OpenUrl(string url);
}
