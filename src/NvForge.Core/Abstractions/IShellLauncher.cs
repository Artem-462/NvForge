namespace NvForge.Core.Abstractions;

public interface IShellLauncher
{
    bool LaunchProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        bool runAsAdmin = false);

    Task<bool> LaunchProcessAndWaitForExitAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        bool runAsAdmin = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(LaunchProcess(fileName, arguments, workingDirectory, runAsAdmin));

    bool OpenFolder(string folderPath);
    bool OpenUrl(string url);
}
