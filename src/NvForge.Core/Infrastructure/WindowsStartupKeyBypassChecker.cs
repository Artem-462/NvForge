using System.Runtime.InteropServices;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Detects Left Ctrl or Left Shift held down at logon to bypass startup tuning safely.
/// </summary>
public sealed class WindowsStartupKeyBypassChecker : IStartupKeyBypassChecker
{
    private const int VkLShift = 0xA0;
    private const int VkLControl = 0xA2;
    private const short KeyPressedMask = unchecked((short)0x8000);

    public bool IsBypassKeyPressed()
    {
        try
        {
            return (GetAsyncKeyState(VkLControl) & KeyPressedMask) != 0 ||
                   (GetAsyncKeyState(VkLShift) & KeyPressedMask) != 0;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern short GetAsyncKeyState(int vKey);
}
