using NvForge.Core.Abstractions;

namespace NvForge.Tests.TestDoubles;

internal sealed class FakePrivilegeChecker(bool isAdmin) : IPrivilegeChecker
{
    public bool IsAdministrator() => isAdmin;
}
