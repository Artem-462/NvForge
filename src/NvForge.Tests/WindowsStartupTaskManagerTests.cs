using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Tests.TestDoubles;
using Xunit;

namespace NvForge.Tests;

public sealed class WindowsStartupTaskManagerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SandboxEnvironmentPathProvider _env;
    private readonly string _fakeExePath;

    public WindowsStartupTaskManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_StartupTaskTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _env = new SandboxEnvironmentPathProvider(_tempRoot);
        Directory.CreateDirectory(_env.TempDirectory);
        _fakeExePath = Path.Combine(_tempRoot, "NvForge.exe");
        File.WriteAllText(_fakeExePath, "stub");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DryRun_PerformsZeroSchtasksCallsAndZeroDiskWrites()
    {
        var runner = new FakeCommandRunner();
        var mgr = new WindowsStartupTaskManager(runner, new FakePrivilegeChecker(isAdmin: true), _env, new DiagnosticLogger());

        StartupTaskOperationResult reg = await mgr.RegisterStartupTaskAsync(_fakeExePath, isDryRun: true);
        StartupTaskOperationResult unreg = await mgr.UnregisterStartupTaskAsync(isDryRun: true);

        Assert.True(reg.Succeeded);
        Assert.True(reg.WasDryRun);
        Assert.True(unreg.Succeeded);
        Assert.True(unreg.WasDryRun);
        Assert.Empty(runner.Invocations);
        Assert.Empty(Directory.GetFiles(_env.TempDirectory));
    }

    [Fact]
    public async Task NonAdminLiveMode_IsBlockedWithZeroSchtasksCalls()
    {
        var runner = new FakeCommandRunner();
        var mgr = new WindowsStartupTaskManager(runner, new FakePrivilegeChecker(isAdmin: false), _env, new DiagnosticLogger());

        StartupTaskOperationResult reg = await mgr.RegisterStartupTaskAsync(_fakeExePath, isDryRun: false);
        StartupTaskOperationResult unreg = await mgr.UnregisterStartupTaskAsync(isDryRun: false);

        Assert.False(reg.Succeeded);
        Assert.True(reg.BlockedAdminRequired);
        Assert.False(unreg.Succeeded);
        Assert.True(unreg.BlockedAdminRequired);
        Assert.Empty(runner.Invocations);
    }

    [Theory]
    [InlineData(@"\\server\share\NvForge.exe")]
    [InlineData("//server/share/NvForge.exe")]
    [InlineData("C:\\NvForge\"bad.exe")]
    [InlineData("C:\\dir\\..\\NvForge.exe")]
    [InlineData("C:\\dir\\NvForge.bat")]
    [InlineData("C:\\dir\\NvForge\n.exe")]
    [InlineData("")]
    public async Task UnsafeExecutablePaths_AreRejectedWithZeroSchtasksCalls(string candidatePath)
    {
        var runner = new FakeCommandRunner();
        var mgr = new WindowsStartupTaskManager(runner, new FakePrivilegeChecker(isAdmin: true), _env, new DiagnosticLogger());

        StartupTaskOperationResult reg = await mgr.RegisterStartupTaskAsync(candidatePath, isDryRun: false);

        Assert.False(reg.Succeeded);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task ValidExeInLiveAdminMode_InvokesSchtasksExeWithExpectedXmlAndCleansTempFile()
    {
        string? capturedXml = null;
        var runner = new FakeCommandRunner(onRun: (_, args) =>
        {
            int xmlIdx = args.ToList().IndexOf("/XML");
            if (xmlIdx >= 0 && xmlIdx + 1 < args.Count && File.Exists(args[xmlIdx + 1]))
            {
                capturedXml = File.ReadAllText(args[xmlIdx + 1]);
            }
        });

        var mgr = new WindowsStartupTaskManager(
            runner,
            new FakePrivilegeChecker(isAdmin: true),
            _env,
            new DiagnosticLogger(),
            userSidProvider: () => "S-1-5-21-1000-2000-3000-1001");

        StartupTaskOperationResult reg = await mgr.RegisterStartupTaskAsync(_fakeExePath, isDryRun: false);
        Assert.True(reg.Succeeded, reg.ErrorMessage);
        Assert.Single(runner.Invocations);
        Assert.Equal(WindowsSystemPaths.SchtasksExe, runner.Invocations[0].FileName);
        Assert.Contains("/Create", runner.Invocations[0].Args);
        Assert.Contains(WindowsStartupTaskManager.StartupTaskName, runner.Invocations[0].Args);
        Assert.Contains("/F", runner.Invocations[0].Args);

        Assert.NotNull(capturedXml);
        Assert.Contains("HighestAvailable", capturedXml!, StringComparison.Ordinal);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", capturedXml!, StringComparison.Ordinal);
        Assert.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", capturedXml!, StringComparison.Ordinal);
        Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", capturedXml!, StringComparison.Ordinal);
        Assert.Contains("--startup", capturedXml!, StringComparison.Ordinal);

        // Temp XML must always be cleaned up after schtasks.exe returns.
        Assert.Empty(Directory.GetFiles(_env.TempDirectory));

        StartupTaskOperationResult unreg = await mgr.UnregisterStartupTaskAsync(isDryRun: false);
        Assert.True(unreg.Succeeded);
        Assert.Equal(2, runner.Invocations.Count);
        Assert.Contains("/Delete", runner.Invocations[1].Args);
        Assert.Contains(WindowsStartupTaskManager.StartupTaskName, runner.Invocations[1].Args);
    }
}
