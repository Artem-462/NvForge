namespace NvForge.Core.Abstractions;

/// <summary>
/// Checks whether the user is holding an emergency bypass key during logon startup.
/// </summary>
public interface IStartupKeyBypassChecker
{
    bool IsBypassKeyPressed();
}
