using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using NvForge.Tests.TestDoubles;
using Xunit;

namespace NvForge.Tests;

public sealed class CacheCleanerServiceTests : IDisposable
{
    private readonly string _sandboxRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public CacheCleanerServiceTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_CacheTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
        _env = new SandboxEnvironmentPathProvider(_sandboxRoot);
        Directory.CreateDirectory(_env.LocalAppData);
        Directory.CreateDirectory(_env.SystemDriveRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxRoot))
        {
            Directory.Delete(_sandboxRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ScanCachesAsync_CountsFilesAndBytesAccurately()
    {
        string dxCache = Path.Combine(_env.LocalAppData, "NVIDIA", "DXCache");
        string glCache = Path.Combine(_env.LocalAppData, "NVIDIA", "GLCache");
        string cNvidia = Path.Combine(_env.SystemDriveRoot, "NVIDIA");
        Directory.CreateDirectory(dxCache);
        Directory.CreateDirectory(glCache);
        Directory.CreateDirectory(cNvidia);

        File.WriteAllBytes(Path.Combine(dxCache, "shader1.bin"), new byte[1024]);
        File.WriteAllBytes(Path.Combine(glCache, "shader2.bin"), new byte[2048]);
        File.WriteAllBytes(Path.Combine(cNvidia, "installer.dat"), new byte[4096]);

        var service = new CacheCleanerService(
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(false),
            _env,
            new DiagnosticLogger());

        IReadOnlyList<CacheTargetInfo> scanned = await service.ScanCachesAsync();

        Assert.Equal(5, scanned.Count);

        CacheTargetInfo dx = scanned.Single(t => t.Kind == CacheTargetKind.DxCache);
        Assert.True(dx.IsSelected);
        Assert.False(dx.RequiresAdmin);
        Assert.Equal(1, dx.FileCount);
        Assert.Equal(1024, dx.TotalBytes);

        CacheTargetInfo installer = scanned.Single(t => t.Kind == CacheTargetKind.NvidiaInstallerCache);
        Assert.False(installer.IsSelected);
        Assert.True(installer.RequiresAdmin);
        Assert.Equal(1, installer.FileCount);
        Assert.Equal(4096, installer.TotalBytes);
    }

    [Fact]
    public async Task CleanSelectedCachesAsync_DryRunDeletesZeroFiles()
    {
        string dxCache = Path.Combine(_env.LocalAppData, "NVIDIA", "DXCache");
        Directory.CreateDirectory(dxCache);
        string file = Path.Combine(dxCache, "shader.bin");
        File.WriteAllBytes(file, new byte[512]);

        var service = new CacheCleanerService(
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(false),
            _env,
            new DiagnosticLogger());

        IReadOnlyList<CacheTargetInfo> targets = await service.ScanCachesAsync();
        CacheCleanupSummary summary = await service.CleanSelectedCachesAsync(targets, isDryRun: true);

        Assert.True(summary.WasDryRun);
        Assert.Equal(0, summary.TotalDeletedFiles);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task CleanSelectedCachesAsync_LiveDeletesUnlockedAndGracefullySkipsLockedFiles()
    {
        string dxCache = Path.Combine(_env.LocalAppData, "NVIDIA", "DXCache");
        Directory.CreateDirectory(dxCache);
        string unlockedFile = Path.Combine(dxCache, "unlocked.bin");
        string lockedFile = Path.Combine(dxCache, "locked.bin");
        File.WriteAllBytes(unlockedFile, new byte[1500]);
        File.WriteAllBytes(lockedFile, new byte[2500]);

        var logger = new DiagnosticLogger();
        var service = new CacheCleanerService(
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(false),
            _env,
            logger);

        IReadOnlyList<CacheTargetInfo> targets = await service.ScanCachesAsync();

        using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            CacheCleanupSummary summary = await service.CleanSelectedCachesAsync(targets, isDryRun: false);

            Assert.False(summary.WasDryRun);
            Assert.Equal(1, summary.TotalDeletedFiles);
            Assert.Equal(1, summary.TotalSkippedFiles);
            Assert.Equal(1500, summary.TotalFreedBytes);
            Assert.False(File.Exists(unlockedFile));
            Assert.True(File.Exists(lockedFile));
            Assert.True(Directory.Exists(dxCache));
            Assert.Contains(logger.Entries, e => e.Message.Contains("[SKIP]", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task CleanSelectedCachesAsync_AdminRequiredTargetIsSkippedForStandardUserAndCleanedForAdmin()
    {
        string cNvidia = Path.Combine(_env.SystemDriveRoot, "NVIDIA");
        Directory.CreateDirectory(cNvidia);
        string installerFile = Path.Combine(cNvidia, "setup.exe");
        File.WriteAllBytes(installerFile, new byte[2048]);

        var standardService = new CacheCleanerService(
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(false),
            _env,
            new DiagnosticLogger());

        IReadOnlyList<CacheTargetInfo> targets = await standardService.ScanCachesAsync();
        foreach (CacheTargetInfo t in targets)
        {
            t.IsSelected = t.Kind == CacheTargetKind.NvidiaInstallerCache;
        }

        CacheCleanupSummary nonAdminSummary = await standardService.CleanSelectedCachesAsync(targets, isDryRun: false);
        Assert.Equal(1, nonAdminSummary.AdminSkippedTargets);
        Assert.True(File.Exists(installerFile));

        var adminService = new CacheCleanerService(
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(true),
            _env,
            new DiagnosticLogger());

        CacheCleanupSummary adminSummary = await adminService.CleanSelectedCachesAsync(targets, isDryRun: false);
        Assert.Equal(0, adminSummary.AdminSkippedTargets);
        Assert.Equal(1, adminSummary.TotalDeletedFiles);
        Assert.False(File.Exists(installerFile));
    }

    [Fact]
    public async Task CleanSelectedCachesAsync_RejectsTamperedNonAllowlistedPath()
    {
        var service = new CacheCleanerService(
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(true),
            _env,
            new DiagnosticLogger());

        var evilTarget = new CacheTargetInfo
        {
            Kind = CacheTargetKind.DxCache,
            Path = @"C:\Windows\System32",
            IsSelected = true
        };

        CacheCleanupSummary summary = await service.CleanSelectedCachesAsync([evilTarget], isDryRun: false);

        Assert.Equal(1, summary.RejectedTargets);
        Assert.Equal(0, summary.TotalDeletedFiles);
    }
}
