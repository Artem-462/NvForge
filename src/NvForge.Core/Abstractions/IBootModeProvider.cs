namespace NvForge.Core.Abstractions;

/// <summary>
/// Windows boot state reported by SM_CLEANBOOT.
/// </summary>
public enum WindowsBootMode
{
    Normal = 0,
    SafeMode = 1,
    SafeModeWithNetwork = 2
}

/// <summary>
/// Detects the current Windows boot mode (Normal, Safe Mode, or Safe Mode with Networking).
/// </summary>
public interface IBootModeProvider
{
    WindowsBootMode GetBootMode();
}
