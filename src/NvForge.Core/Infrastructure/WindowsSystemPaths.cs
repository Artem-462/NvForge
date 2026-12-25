namespace NvForge.Core.Infrastructure;

/// <summary>
/// Resolves Windows system executables to fully qualified System32 or Windows directory paths.
/// </summary>
internal static class WindowsSystemPaths
{
    public static string PnpUtil => ResolveSystem32Binary("pnputil.exe");
    public static string BcdEdit => ResolveSystem32Binary("bcdedit.exe");
    public static string ManageBde => ResolveSystem32Binary("manage-bde.exe");
    public static string MsiExec => ResolveSystem32Binary("msiexec.exe");
    public static string Sc => ResolveSystem32Binary("sc.exe");
    public static string SchTasks => ResolveSystem32Binary("schtasks.exe");
    public static string SchtasksExe => SchTasks;
    public static string WevtUtil => ResolveSystem32Binary("wevtutil.exe");
    public static string MsConfig => ResolveSystem32Binary("msconfig.exe");

    public static string Explorer
    {
        get
        {
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrWhiteSpace(windowsDir))
            {
                string systemDir = Environment.SystemDirectory;
                windowsDir = !string.IsNullOrWhiteSpace(systemDir)
                    ? Path.GetDirectoryName(systemDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? string.Empty
                    : string.Empty;
            }

            if (string.IsNullOrWhiteSpace(windowsDir) || !Path.IsPathRooted(windowsDir))
            {
                throw new InvalidOperationException("Unable to resolve Windows directory path.");
            }

            return Path.Combine(windowsDir, "explorer.exe");
        }
    }

    private static string ResolveSystem32Binary(string fileName)
    {
        string systemDir = Environment.SystemDirectory;
        if (string.IsNullOrWhiteSpace(systemDir) || !Path.IsPathRooted(systemDir))
        {
            throw new InvalidOperationException($"Unable to resolve System32 directory for '{fileName}'.");
        }

        return Path.Combine(systemDir, fileName);
    }
}
