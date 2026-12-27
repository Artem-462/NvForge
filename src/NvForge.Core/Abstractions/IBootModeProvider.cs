namespace NvForge.Core.Abstractions;

public enum WindowsBootMode
{
    Normal = 0,
    SafeMode = 1,
    SafeModeWithNetwork = 2
}

public interface IBootModeProvider
{
    WindowsBootMode GetBootMode();
}
