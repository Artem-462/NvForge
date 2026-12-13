using System.Security.Principal;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Checks Windows administrator elevation using the current process token.
/// </summary>
public sealed class WindowsPrivilegeChecker : IPrivilegeChecker
{
    public bool IsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
