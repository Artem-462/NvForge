using System.Runtime.InteropServices;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Queries Windows SM_CLEANBOOT via user32.dll to detect Safe Mode accurately.
/// </summary>
public sealed class WindowsBootModeProvider : IBootModeProvider
{
    private const int SmCleanBoot = 67;

    public WindowsBootMode GetBootMode()
    {
        try
        {
            int state = GetSystemMetrics(SmCleanBoot);
            return state switch
            {
                1 => WindowsBootMode.SafeMode,
                2 => WindowsBootMode.SafeModeWithNetwork,
                _ => WindowsBootMode.Normal
            };
        }
        catch
        {
            return WindowsBootMode.Normal;
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetSystemMetrics(int nIndex);
}
