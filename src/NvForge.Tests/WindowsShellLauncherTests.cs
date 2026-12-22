using System.ComponentModel;
using System.Diagnostics;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using Xunit;

namespace NvForge.Tests;

public sealed class WindowsShellLauncherTests
{
    [Fact]
    public void FormatShellArguments_HandlesNullAndEmptyCollections()
    {
        Assert.Equal(string.Empty, WindowsShellLauncher.FormatShellArguments(null));
        Assert.Equal(string.Empty, WindowsShellLauncher.FormatShellArguments(Array.Empty<string>()));
    }

    [Fact]
    public void FormatShellArguments_PreservesSimpleFlagsWithoutExtraQuotes()
    {
        Assert.Equal("-clean", WindowsShellLauncher.FormatShellArguments(["-clean"]));
        Assert.Equal("-clean -s", WindowsShellLauncher.FormatShellArguments(["-clean", "-s"]));
    }

    [Fact]
    public void FormatShellArguments_QuotesSpacesQuotesAndTrailingBackslashes()
    {
        string withSpaces = WindowsShellLauncher.FormatShellArguments(
            ["-clean", @"C:\Program Files\NVIDIA\setup.exe"]);
        Assert.Equal("-clean \"C:\\Program Files\\NVIDIA\\setup.exe\"", withSpaces);

        string withQuotesAndBackslashes = WindowsShellLauncher.FormatShellArguments(
            ["hello \"world\"", @"C:\My Folder\"]);
        Assert.Equal("\"hello \\\"world\\\"\" \"C:\\My Folder\\\\\"", withQuotesAndBackslashes);
    }

    [Fact]
    public void FormatShellArguments_PreservesExplicitEmptyStringArguments()
    {
        Assert.Equal("\"\"", WindowsShellLauncher.FormatShellArguments([string.Empty]));
        Assert.Equal("-clean \"\"", WindowsShellLauncher.FormatShellArguments(["-clean", string.Empty]));
    }

    [Fact]
    public void BuildProcessStartInfo_WhenUseShellExecuteTrue_UsesArgumentsAndLeavesArgumentListEmpty()
    {
        ProcessStartInfo startInfo = WindowsShellLauncher.BuildProcessStartInfo(
            @"C:\NVIDIA\DisplayDriver\setup.exe",
            ["-clean"],
            workingDirectory: @"C:\NVIDIA\DisplayDriver",
            runAsAdmin: true,
            useShellExecute: true);

        Assert.True(startInfo.UseShellExecute);
        Assert.Equal("runas", startInfo.Verb);
        Assert.Equal("-clean", startInfo.Arguments);
        Assert.Empty(startInfo.ArgumentList);
        Assert.Equal(@"C:\NVIDIA\DisplayDriver", startInfo.WorkingDirectory);
    }

    [Fact]
    public void BuildProcessStartInfo_WhenUseShellExecuteFalse_UsesArgumentList()
    {
        ProcessStartInfo startInfo = WindowsShellLauncher.BuildProcessStartInfo(
            "pnputil.exe",
            ["/enum-drivers"],
            workingDirectory: null,
            runAsAdmin: false,
            useShellExecute: false);

        Assert.False(startInfo.UseShellExecute);
        Assert.Equal(string.Empty, startInfo.Arguments);
        Assert.Equal(["/enum-drivers"], startInfo.ArgumentList);
    }

    [Fact]
    public void LaunchProcess_PassesCleanFlagViaShellExecuteWithoutThrowing()
    {
        var logger = new DiagnosticLogger();
        ProcessStartInfo? captured = null;
        var launcher = new WindowsShellLauncher(logger, info =>
        {
            captured = info;
            return null;
        });

        bool ok = launcher.LaunchProcess(
            @"C:\Temp\NVIDIA\setup.exe",
            ["-clean"],
            workingDirectory: @"C:\Temp\NVIDIA",
            runAsAdmin: true);

        Assert.True(ok);
        Assert.NotNull(captured);
        Assert.True(captured!.UseShellExecute);
        Assert.Equal("runas", captured.Verb);
        Assert.Equal("-clean", captured.Arguments);
        Assert.Empty(captured.ArgumentList);
        Assert.Equal(@"C:\Temp\NVIDIA", captured.WorkingDirectory);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void LaunchProcess_WhenStarterThrowsException_LogsErrorAndReturnsFalse()
    {
        var logger = new DiagnosticLogger();
        var launcher = new WindowsShellLauncher(logger, _ =>
            throw new InvalidOperationException("Simulated shell failure"));

        bool ok = launcher.LaunchProcess(@"C:\Temp\setup.exe", ["-clean"], runAsAdmin: true);

        Assert.False(ok);
        DiagnosticLogEntry entry = Assert.Single(logger.Entries);
        Assert.Equal(DiagnosticLogLevel.Error, entry.Level);
        Assert.Equal("ShellLauncher", entry.Category);
        Assert.Contains("setup.exe", entry.Message);
        Assert.Contains("Simulated shell failure", entry.Message);
    }

    [Fact]
    public void LaunchProcess_WhenUserCancelsUac_LogsWarningAndReturnsFalse()
    {
        var logger = new DiagnosticLogger();
        var launcher = new WindowsShellLauncher(logger, _ =>
            throw new Win32Exception(1223, "The operation was canceled by the user."));

        bool ok = launcher.LaunchProcess(@"C:\Temp\setup.exe", ["-clean"], runAsAdmin: true);

        Assert.False(ok);
        DiagnosticLogEntry entry = Assert.Single(logger.Entries);
        Assert.Equal(DiagnosticLogLevel.Warning, entry.Level);
        Assert.Equal("ShellLauncher", entry.Category);
        Assert.Contains("cancelled by user", entry.Message);
    }

    [Fact]
    public void LaunchProcess_WhenNotElevated_UsesDirectExecutionWithArgumentList()
    {
        ProcessStartInfo? captured = null;
        var launcher = new WindowsShellLauncher(new DiagnosticLogger(), info =>
        {
            captured = info;
            return null;
        });

        bool ok = launcher.LaunchProcess(WindowsSystemPaths.PnpUtil, ["/enum-drivers"], runAsAdmin: false);

        Assert.True(ok);
        Assert.NotNull(captured);
        Assert.False(captured!.UseShellExecute);
        Assert.Equal(["/enum-drivers"], captured.ArgumentList);
    }

    [Fact]
    public void OpenFolder_UsesFullExplorerPathAndRejectsUncAndSwitches()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NvForge_ShellFolderTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            ProcessStartInfo? captured = null;
            var launcher = new WindowsShellLauncher(new DiagnosticLogger(), info =>
            {
                captured = info;
                return null;
            });

            Assert.True(launcher.OpenFolder(tempDir));
            Assert.NotNull(captured);
            Assert.Equal(WindowsSystemPaths.Explorer, captured!.FileName);
            Assert.False(captured.UseShellExecute);
            Assert.Equal([Path.GetFullPath(tempDir)], captured.ArgumentList);

            Assert.False(launcher.OpenFolder(@"\\server\share"));
            Assert.False(launcher.OpenFolder(@"/select,C:\Windows"));
            Assert.False(launcher.OpenFolder(Path.Combine(tempDir, "does_not_exist_12345")));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
