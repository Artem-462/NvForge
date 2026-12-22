using NvForge.Core.Abstractions;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Tests.TestDoubles;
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
    public void DetectPresentMonPath_SurvivesUnreadablePathEntriesAndFindsLaterMatch()
    {
        string restrictedDir = Path.Combine(_tempRoot, "RestrictedDir");
        string offlineShareDir = @"\\offline-share\missing";
        string readableDir = Path.GetDirectoryName(_validExePath)!;
        _env.PathEnvironmentVariable = $"{restrictedDir};{offlineShareDir};{readableDir}";

        var logger = new DiagnosticLogger();
        var throwingFs = new UnreadableDirectoryFileSystem(
            new WindowsFileSystemOperator(),
            restrictedDir,
            offlineShareDir);

        var service = new PresentMonCaptureService(
            new FakeCommandRunner(),
            throwingFs,
            new FakePrivilegeChecker(isAdmin: false),
            _env,
            logger);

        string? detected = service.DetectPresentMonPath();

        Assert.Equal(_validExePath, detected);
        Assert.Contains(logger.Entries, e => e.Message.Contains("Skipping unreadable directory", StringComparison.OrdinalIgnoreCase));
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
        Assert.Contains("--stop_existing_session", result.CommandPreview, StringComparison.Ordinal);
        Assert.Contains("--session_name NvForgePresentMon", result.CommandPreview, StringComparison.Ordinal);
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
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.IntelCorporation),
            stopEtwSession: _ => { });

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
        Assert.Contains("--stop_existing_session", runner.Invocations[0].Args);
        Assert.True(File.Exists(result.OutputCsvPath));
    }

    [Fact]
    public async Task StartCaptureAsync_CancellationStopsEtwSessionGracefullyBeforeHardKill()
    {
        var events = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gracefulExit = new TaskCompletionSource<CommandExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var runner = new BlockingCommandRunner(async (_, _, ct) =>
        {
            started.TrySetResult();
            using var reg = ct.Register(() =>
            {
                events.Add("hard_kill");
                gracefulExit.TrySetCanceled(ct);
            });
            return await gracefulExit.Task;
        });

        var service = new PresentMonCaptureService(
            runner,
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(isAdmin: true),
            _env,
            new DiagnosticLogger(),
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.IntelCorporation),
            stopEtwSession: sessionName =>
            {
                events.Add($"stop_etw:{sessionName}");
                gracefulExit.TrySetResult(new CommandExecutionResult(0, string.Empty, string.Empty));
            },
            gracefulStopTimeout: TimeSpan.FromSeconds(2));

        using var cts = new CancellationTokenSource();
        Task<PresentMonCaptureResult> captureTask = service.StartCaptureAsync(new PresentMonCaptureRequest
        {
            Slot = BenchmarkRunSlot.RunA,
            PresentMonExePath = _validExePath,
            DurationSeconds = 30,
            IsDryRun = false
        }, cts.Token);

        await started.Task;
        cts.Cancel();

        PresentMonCaptureResult result = await captureTask;

        Assert.False(result.Succeeded);
        Assert.True(result.WasCancelled);
        Assert.Equal(["stop_etw:NvForgePresentMon"], events);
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

    private sealed class UnreadableDirectoryFileSystem(
        IFileSystemOperator inner,
        string unauthorizedDir,
        string ioErrorDir) : IFileSystemOperator
    {
        public bool DirectoryExists(string path)
        {
            if (string.Equals(path, unauthorizedDir, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, ioErrorDir, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return inner.DirectoryExists(path);
        }

        public IReadOnlyList<string> EnumerateFiles(string path, string searchPattern = "*", bool recursive = false)
        {
            if (string.Equals(path, unauthorizedDir, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("Access denied.");
            }

            if (string.Equals(path, ioErrorDir, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Network path unavailable.");
            }

            return inner.EnumerateFiles(path, searchPattern, recursive);
        }

        public bool FileExists(string path) => inner.FileExists(path);
        public bool IsReparsePoint(string path) => inner.IsReparsePoint(path);
        public long? TryGetFileLength(string path) => inner.TryGetFileLength(path);
        public DirectoryScanStats ScanDirectory(string path) => inner.ScanDirectory(path);
        public IReadOnlyList<string> EnumerateDirectories(string path) => inner.EnumerateDirectories(path);
        public void CreateDirectory(string path) => inner.CreateDirectory(path);
        public string ReadAllText(string path) => inner.ReadAllText(path);
        public void WriteAllText(string path, string contents) => inner.WriteAllText(path, contents);
        public void CopyFile(string sourcePath, string destinationPath, bool overwrite = true) => inner.CopyFile(sourcePath, destinationPath, overwrite);
        public bool TryDeleteFile(string path, out string? errorReason, out bool isLocked) => inner.TryDeleteFile(path, out errorReason, out isLocked);
        public DirectoryCleanupResult CleanDirectoryContents(string path, bool removeRootDirectory, CancellationToken cancellationToken = default) =>
            inner.CleanDirectoryContents(path, removeRootDirectory, cancellationToken);
    }

    private sealed class BlockingCommandRunner(
        Func<string, IReadOnlyList<string>, CancellationToken, Task<CommandExecutionResult>> handler) : ISystemCommandRunner
    {
        public Task<CommandExecutionResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) =>
            handler(fileName, arguments, cancellationToken);

        public Task<CommandExecutionResult> RunWithRawArgumentsAsync(
            string fileName,
            string rawArguments,
            string? workingDirectory = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) =>
            handler(fileName, [rawArguments], cancellationToken);
    }
}
