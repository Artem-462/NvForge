using NvForge.Core.Abstractions;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using Xunit;

namespace NvForge.Tests;

public sealed class PresentMonCaptureServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SandboxEnvironmentPathProvider _env;
    private readonly string _validExePath;

    public PresentMonCaptureServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_PmCaptureTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _env = new SandboxEnvironmentPathProvider(_tempRoot);

        string toolsDir = Path.Combine(_tempRoot, "Tools");
        Directory.CreateDirectory(toolsDir);
        _validExePath = Path.Combine(toolsDir, "PresentMon-2.2.0-x64.exe");
        File.WriteAllText(_validExePath, "stub");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe")]
    [InlineData(@"C:\Tools\evil.exe")]
    [InlineData(@"PresentMon.exe")]
    [InlineData(@"C:\Tools\..\PresentMon.exe")]
    [InlineData(@"C:\Tools\PresentMon.exe;whoami")]
    [InlineData(@"C:\Tools\PresentMon.exe&calc")]
    public void ValidateExecutablePath_RejectsArbitraryOrInjectedExecutables(string candidate)
    {
        (bool isValid, _) = PresentMonCaptureService.ValidateExecutablePath(candidate);
        Assert.False(isValid);
    }

    [Theory]
    [InlineData(@"C:\Tools\PresentMon.exe")]
    [InlineData(@"C:\Tools\PresentMon-2.2.0-x64.exe")]
    [InlineData(@"D:\Bench\PresentMon_64.exe")]
    public void ValidateExecutablePath_AcceptsOfficialPresentMonFileNames(string candidate)
    {
        (bool isValid, string? error) = PresentMonCaptureService.ValidateExecutablePath(candidate);
        Assert.True(isValid, error);
    }

    [Fact]
    public async Task StartCaptureAsync_DryRunNeverLaunchesProcessOrCreatesDirectory()
    {
        var runner = new FakeCommandRunner();
        var logger = new DiagnosticLogger();
        var service = new PresentMonCaptureService(
            runner,
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(isAdmin: false),
            _env,
            logger);

        PresentMonCaptureResult result = await service.StartCaptureAsync(new PresentMonCaptureRequest
        {
            Slot = BenchmarkRunSlot.RunA,
            PresentMonExePath = _validExePath,
            DurationSeconds = 60,
            ProcessNameFilter = "Cyberpunk2077.exe",
            IsDryRun = true
        });

        Assert.True(result.Succeeded);
        Assert.True(result.WasDryRun);
        Assert.Empty(runner.Invocations);
        Assert.False(Directory.Exists(service.BenchmarksDirectory));
        Assert.Contains("[DRY-RUN]", logger.ExportPlainText(), StringComparison.Ordinal);
        Assert.Contains("--process_name Cyberpunk2077.exe", result.CommandPreview, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartCaptureAsync_BlocksUnprivilegedLiveCaptureGracefully()
    {
        var runner = new FakeCommandRunner();
        var logger = new DiagnosticLogger();
        var service = new PresentMonCaptureService(
            runner,
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(isAdmin: false),
            _env,
            logger);

        PresentMonCaptureResult result = await service.StartCaptureAsync(new PresentMonCaptureRequest
        {
            Slot = BenchmarkRunSlot.RunB,
            PresentMonExePath = _validExePath,
            DurationSeconds = 30,
            IsDryRun = false
        });

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedByPrivilege);
        Assert.Equal("Bench_ErrorAdminRequired", result.ErrorLocalizationKey);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task StartCaptureAsync_PrivilegedLiveCapturePassesStructuredArgsAndSucceeds()
    {
        var runner = new FakeCommandRunner(onRun: (_, args) =>
        {
            int idx = args.ToList().IndexOf("--output_file");
            Assert.True(idx >= 0 && idx + 1 < args.Count);
            File.WriteAllText(args[idx + 1], "Application,MsBetweenPresents\nGame.exe,16.6\n");
        });

        var service = new PresentMonCaptureService(
            runner,
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(isAdmin: true),
            _env,
            new DiagnosticLogger(),
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.IntelCorporation));

        PresentMonCaptureResult result = await service.StartCaptureAsync(new PresentMonCaptureRequest
        {
            Slot = BenchmarkRunSlot.RunA,
            PresentMonExePath = _validExePath,
            DurationSeconds = 30,
            ProcessNameFilter = "Game.exe",
            IsDryRun = false
        });

        Assert.True(result.Succeeded);
        Assert.False(result.WasDryRun);
        Assert.Single(runner.Invocations);
        Assert.Equal(_validExePath, runner.Invocations[0].FileName);
        Assert.Contains("--timed", runner.Invocations[0].Args);
        Assert.Contains("30", runner.Invocations[0].Args);
        Assert.True(File.Exists(result.OutputCsvPath));
    }

    [Fact]
    public async Task StartCaptureAsync_RejectsUntrustedPresentMonSignatureBeforeLaunch()
    {
        var runner = new FakeCommandRunner();
        var logger = new DiagnosticLogger();
        var service = new PresentMonCaptureService(
            runner,
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(isAdmin: true),
            _env,
            logger,
            new FakeAuthenticodeVerifier(shouldSucceed: false, failureReason: "Unsigned binary"));

        PresentMonCaptureResult result = await service.StartCaptureAsync(new PresentMonCaptureRequest
        {
            Slot = BenchmarkRunSlot.RunA,
            PresentMonExePath = _validExePath,
            DurationSeconds = 30,
            IsDryRun = false
        });

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedByValidation);
        Assert.Empty(runner.Invocations);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }
}
