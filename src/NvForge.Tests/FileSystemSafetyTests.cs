using System.Diagnostics;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using Xunit;

namespace NvForge.Tests;

public sealed class FileSystemSafetyTests : IDisposable
{
    private readonly string _sandboxRoot;

    public FileSystemSafetyTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_FsSafetyTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
    }

    public void Dispose()
    {
        // Remove any junctions inside _sandboxRoot without deleting their targets.
        try
        {
            if (Directory.Exists(_sandboxRoot))
            {
                RemoveReparseDirsOnly(_sandboxRoot);
                Directory.Delete(_sandboxRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp test directory.
        }
    }

    [Fact]
    public void WindowsSystemPaths_ResolvesRootedSystemBinaries()
    {
        Assert.True(Path.IsPathRooted(WindowsSystemPaths.PnpUtil));
        Assert.True(Path.IsPathRooted(WindowsSystemPaths.BcdEdit));
        Assert.True(Path.IsPathRooted(WindowsSystemPaths.MsiExec));
        Assert.True(Path.IsPathRooted(WindowsSystemPaths.Sc));
        Assert.True(Path.IsPathRooted(WindowsSystemPaths.SchTasks));
        Assert.True(Path.IsPathRooted(WindowsSystemPaths.MsConfig));
        Assert.True(Path.IsPathRooted(WindowsSystemPaths.Explorer));
        Assert.EndsWith("pnputil.exe", WindowsSystemPaths.PnpUtil, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("explorer.exe", WindowsSystemPaths.Explorer, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(@"\NvTmRep_CrashReport1_{B2FE1952-0186-46C3-BAEC-A80AA35AC5B8}", true)]
    [InlineData(@"\NVIDIA\NvDriverUpdateCheckDaily", true)]
    [InlineData(@"NvTmRep_CrashReport", false)]
    [InlineData(@"\NVIDIA\*", false)]
    [InlineData(@"\NVIDIA\Task?", false)]
    [InlineData(@"\NVIDIA\..\Windows\Task", false)]
    [InlineData(@"\NVIDIA\Bad/Task", false)]
    [InlineData(@"\NVIDIA\\DoubleSlash", false)]
    [InlineData(@"\NVIDIA\""Quoted""", false)]
    [InlineData("\\NVIDIA\nEvil", false)]
    [InlineData(" ", false)]
    public void ScheduledTaskOperator_IsSafeTaskPath_ValidatesTaskPaths(string taskPath, bool expectedValid)
    {
        Assert.Equal(expectedValid, WindowsScheduledTaskOperator.IsSafeTaskPath(taskPath));
    }

    [Fact]
    public void WindowsFileSystemOperator_IsPathReparsePoint_ReturnsTrueOnMissingOrBlankPath()
    {
        string missing = Path.Combine(_sandboxRoot, "does_not_exist_12345");
        Assert.True(WindowsFileSystemOperator.IsPathReparsePoint(missing));
        Assert.True(WindowsFileSystemOperator.IsPathReparsePoint(null));
        Assert.True(WindowsFileSystemOperator.IsPathReparsePoint("   "));
    }

    [Fact]
    public void WindowsFileSystemOperator_CleanDirectoryContents_RejectsJunctionAndAncestorJunction()
    {
        string victimDir = Path.Combine(_sandboxRoot, "victim");
        Directory.CreateDirectory(victimDir);
        string victimFile = Path.Combine(victimDir, "keep_me.txt");
        File.WriteAllText(victimFile, "do not delete");

        string junctionPath = Path.Combine(_sandboxRoot, "junction_link");
        Assert.True(TryCreateJunction(junctionPath, victimDir));

        var fs = new WindowsFileSystemOperator();

        DirectoryCleanupResult directResult = fs.CleanDirectoryContents(junctionPath, removeRootDirectory: true);
        Assert.Equal(0, directResult.DeletedFiles);
        Assert.True(directResult.SkippedFiles >= 1);
        Assert.True(File.Exists(victimFile));

        string victimSub = Path.Combine(victimDir, "sub");
        Directory.CreateDirectory(victimSub);
        string victimSubFile = Path.Combine(victimSub, "keep_sub.txt");
        File.WriteAllText(victimSubFile, "do not delete");

        string viaAncestor = Path.Combine(junctionPath, "sub");
        DirectoryCleanupResult ancestorResult = fs.CleanDirectoryContents(viaAncestor, removeRootDirectory: true);
        Assert.Equal(0, ancestorResult.DeletedFiles);
        Assert.True(ancestorResult.SkippedFiles >= 1);
        Assert.True(File.Exists(victimSubFile));

        string realDir = Path.Combine(_sandboxRoot, "real_dir");
        Directory.CreateDirectory(realDir);
        string realFile = Path.Combine(realDir, "safe_to_delete.txt");
        File.WriteAllText(realFile, "delete me");
        string nestedJunction = Path.Combine(realDir, "nested_link");
        Assert.True(TryCreateJunction(nestedJunction, victimDir));

        DirectoryCleanupResult nestedResult = fs.CleanDirectoryContents(realDir, removeRootDirectory: false);
        Assert.Equal(1, nestedResult.DeletedFiles);
        Assert.False(File.Exists(realFile));
        Assert.True(File.Exists(victimFile));
        Assert.True(File.Exists(victimSubFile));
    }

    [Fact]
    public async Task CommandRunner_ReadStreamBoundedAsync_CapsOutputAtLimitAndRespectsCancellation()
    {
        string largeInput = new string('X', 2048);
        using var reader = new StringReader(largeInput);
        string bounded = await WindowsSystemCommandRunner.ReadStreamBoundedAsync(reader, maxBytes: 512, CancellationToken.None);
        Assert.Equal(512, bounded.Length);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var reader2 = new StringReader("hello");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsSystemCommandRunner.ReadStreamBoundedAsync(reader2, maxBytes: 512, cts.Token));
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(linkPath);
        startInfo.ArgumentList.Add(targetPath);

        using var proc = Process.Start(startInfo);
        if (proc is null)
        {
            return false;
        }

        proc.WaitForExit(5000);
        return proc.ExitCode == 0 && Directory.Exists(linkPath);
    }

    private static void RemoveReparseDirsOnly(string root)
    {
        foreach (string dir in Directory.GetDirectories(root))
        {
            var info = new DirectoryInfo(dir);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(dir, recursive: false);
            }
            else
            {
                RemoveReparseDirsOnly(dir);
            }
        }
    }
}
