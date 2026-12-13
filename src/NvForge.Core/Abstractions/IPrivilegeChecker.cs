namespace NvForge.Core.Abstractions;

/// <summary>
/// Checks whether the current process runs with elevated Windows administrator privileges.
/// </summary>
public interface IPrivilegeChecker
{
    bool IsAdministrator();
}
