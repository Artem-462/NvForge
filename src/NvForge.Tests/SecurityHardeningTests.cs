using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using NvForge.Core.Abstractions;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using NvForge.Tests.TestDoubles;
using NvForge.UI.ViewModels;
using Xunit;

namespace NvForge.Tests;

internal sealed class FakeAuthenticodeVerifier(
    string expectedPublisher = TrustedAuthenticodePublishers.NvidiaCorporation,
    bool shouldSucceed = true,
    string failureReason = "Untrusted signature") : IAuthenticodeVerifier
{
    public AuthenticodeVerificationResult VerifySignature(string filePath, string expectedPublisherName)
    {
        if (!shouldSucceed)
        {
            return new AuthenticodeVerificationResult(false, string.Empty, -2146762496, failureReason);
        }

        if (!string.Equals(expectedPublisherName, expectedPublisher, StringComparison.OrdinalIgnoreCase))
        {
            return new AuthenticodeVerificationResult(false, $"CN={expectedPublisher}", 0, "Unexpected publisher.");
        }

        return new AuthenticodeVerificationResult(true, $"CN={expectedPublisher}", 0, string.Empty);
    }
}

internal sealed class CallbackAuthenticodeVerifier(
    Func<string, string, AuthenticodeVerificationResult> handler) : IAuthenticodeVerifier
{
    public AuthenticodeVerificationResult VerifySignature(string filePath, string expectedPublisherName) =>
        handler(filePath, expectedPublisherName);
}

public sealed class SecurityHardeningTests : IDisposable
{
    private readonly string _sandboxRoot;

    public SecurityHardeningTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_HardeningTests_{Guid.NewGuid():N}");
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
    public void ScheduledTaskOperator_IsSafeTaskPath_EnforcesStrictAllowlist(string taskPath, bool expectedValid)
    {
        Assert.Equal(expectedValid, WindowsScheduledTaskOperator.IsSafeTaskPath(taskPath));
    }

    [Theory]
    [InlineData("CN=NVIDIA Corporation, OU=2-J, O=NVIDIA Corporation, L=Santa Clara, S=California, C=US", "NVIDIA Corporation", true)]
    [InlineData("CN=Intel Corporation, O=Intel Corporation, C=US", "Intel Corporation", true)]
    [InlineData("CN=Evil Corp, OU=NVIDIA Corporation, O=NVIDIA Corporation", "NVIDIA Corporation", false)]
    [InlineData("O=NVIDIA Corporation, C=US", "NVIDIA Corporation", false)]
    [InlineData("CN=NVIDIA Corporation, CN=Evil Corp", "NVIDIA Corporation", false)]
    [InlineData("CN=NVIDIA Corporation Fake, O=Fake", "NVIDIA Corporation", false)]
    public void WindowsAuthenticodeVerifier_MatchesExpectedPublisher_UsesExactCommonName(
        string subject,
        string expectedPublisher,
        bool expectedMatch)
    {
        var dn = new X500DistinguishedName(subject);
        bool matched = WindowsAuthenticodeVerifier.MatchesExpectedPublisher(dn, expectedPublisher, out _);
        Assert.Equal(expectedMatch, matched);
    }

    [Fact]
    public void WindowsAuthenticodeVerifier_UnsignedTempFile_FailsClosed()
    {
        string unsignedFile = Path.Combine(_sandboxRoot, "unsigned.exe");
        File.WriteAllText(unsignedFile, "not a signed PE");

        var verifier = new WindowsAuthenticodeVerifier();
        AuthenticodeVerificationResult result = verifier.VerifySignature(
            unsignedFile,
            TrustedAuthenticodePublishers.NvidiaCorporation);

        Assert.False(result.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
    }

    [Fact]
    public void WindowsFileSystemOperator_IsPathReparsePoint_FailsClosedOnMissingPath()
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

        // Direct junction target must be refused.
        DirectoryCleanupResult directResult = fs.CleanDirectoryContents(junctionPath, removeRootDirectory: true);
        Assert.Equal(0, directResult.DeletedFiles);
        Assert.True(directResult.SkippedFiles >= 1);
        Assert.True(File.Exists(victimFile));

        // Subdirectory reached through a junction ancestor must also be refused.
        string victimSub = Path.Combine(victimDir, "sub");
        Directory.CreateDirectory(victimSub);
        string victimSubFile = Path.Combine(victimSub, "keep_sub.txt");
        File.WriteAllText(victimSubFile, "do not delete");

        string viaAncestor = Path.Combine(junctionPath, "sub");
        DirectoryCleanupResult ancestorResult = fs.CleanDirectoryContents(viaAncestor, removeRootDirectory: true);
        Assert.Equal(0, ancestorResult.DeletedFiles);
        Assert.True(ancestorResult.SkippedFiles >= 1);
        Assert.True(File.Exists(victimSubFile));

        // Nested junction inside a normal directory must not be traversed.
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
    public void NvPurgeSafetyPolicy_RejectsEmptyOrRelativeEnvironmentRoots()
    {
        var badEnv = new BadEnvironmentPathProvider();
        IReadOnlyList<(string DirectoryPath, bool RequiresAdmin)> dirs =
            NvPurgeSafetyPolicy.GetAllowedDirectories(badEnv);

        Assert.Empty(dirs);
    }

    [Fact]
    public async Task DriverStudioViewModel_LaunchCleanSetup_BlocksUntrustedSetupExeBeforeShellLaunch()
    {
        var env = new SandboxEnvironmentPathProvider(_sandboxRoot);
        string fakeInstaller = Path.Combine(_sandboxRoot, "driver.exe");
        string fakeSevenZip = Path.Combine(_sandboxRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub");
        File.WriteAllText(fakeSevenZip, "stub");

        bool setupValid = true;
        var verifier = new CallbackAuthenticodeVerifier((_, _) =>
            setupValid
                ? new AuthenticodeVerificationResult(true, "CN=NVIDIA Corporation", 0, string.Empty)
                : new AuthenticodeVerificationResult(false, string.Empty, -2146762496, "Tampered setup.exe"));

        var cmdRunner = new FakeCommandRunner(resultFactory: (_, args) =>
        {
            if (args[0] == "l")
            {
                return new CommandExecutionResult(0, "----------\nPath = setup.exe\nAttributes = A\nPath = Display.Driver\\a.sys\nAttributes = A\n", string.Empty);
            }

            string? outArg = args.FirstOrDefault(a => a.StartsWith("-o", StringComparison.Ordinal));
            if (outArg is not null)
            {
                string outDir = outArg[2..];
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "setup.exe"), "setup");
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        var fs = new WindowsFileSystemOperator();
        var logger = new DiagnosticLogger();
        var privilege = new FakePrivilegeChecker(isAdmin: false);
        var bootMode = new FakeBootModeProvider(WindowsBootMode.Normal);
        var shellSpy = new SpyShellLauncher();
        var localization = CreateRepoLocalizationService();

        var purgeService = new NvPurgeService(
            new FakePnpDriverEnumerator([]),
            new FakeServiceOperator(),
            new FakeScheduledTaskOperator([]),
            new FakeRegistryOperator(),
            fs,
            cmdRunner,
            bootMode,
            new FakeRestorePointProvider(),
            privilege,
            env,
            logger);
        var stripper = new DriverStripperService(cmdRunner, fs, env, logger, verifier);
        var cache = new CacheCleanerService(fs, privilege, env, logger);

        using var vm = new DriverStudioViewModel(
            purgeService,
            stripper,
            cache,
            new StubCatalogService(),
            new StubDownloadService(),
            shellSpy,
            bootMode,
            privilege,
            localization,
            logger);

        vm.IsDryRunMode = false;
        vm.SelectedInstallerPath = fakeInstaller;
        vm.SevenZipPath = fakeSevenZip;
        vm.IsSevenZipDetected = true;

        await vm.InspectInstallerCommand.ExecuteAsync(null);
        await vm.BuildCleanInstallerCommand.ExecuteAsync(null);
        Assert.True(vm.CanLaunchSetupExe);

        // Simulate tampering with extracted setup.exe after build and before UAC launch.
        setupValid = false;
        await vm.LaunchCleanSetupCommand.ExecuteAsync(null);

        Assert.Equal(0, shellSpy.LaunchCount);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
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

    private static LocalizationService CreateRepoLocalizationService()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NvForge.sln")))
            {
                return new LocalizationService(Path.Combine(dir.FullName, "src", "NvForge.UI", "Locales"));
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private sealed class BadEnvironmentPathProvider : IEnvironmentPathProvider
    {
        public string ProgramFiles => "";
        public string ProgramFilesX86 => "   ";
        public string ProgramData => "relative\\path";
        public string LocalAppData => @"\\server\share";
        public string SystemDriveRoot => "";
        public string TempDirectory => "";
        public string NvForgeBackupsDirectory => "";
        public string SystemRoot => "";
        public string PathEnvironmentVariable => "";
    }

    private sealed class SpyShellLauncher : IShellLauncher
    {
        public int LaunchCount { get; private set; }

        public bool LaunchProcess(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false)
        {
            LaunchCount++;
            return true;
        }

        public bool OpenFolder(string folderPath) => true;
        public bool OpenUrl(string url) => true;
    }

    private sealed class StubCatalogService : INvidiaDriverCatalogService
    {
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductSeriesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);

        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductsForSeriesAsync(int seriesId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);

        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetOperatingSystemsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);

        public Task<DriverLookupResult> LookupLatestDriverAsync(DriverLookupRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverLookupResult { Succeeded = false });
    }

    private sealed class StubDownloadService : INvidiaDriverDownloadService
    {
        public string GetDefaultDownloadsDirectory() => Path.Combine(Path.GetTempPath(), "NvForge_Unused");
        public string? FindExistingInstallerPath(string? fileName, string? targetDirectory = null) => null;

        public Task<DriverDownloadResult> DownloadDriverAsync(
            DriverLookupResult lookup,
            bool isDryRun,
            string? targetDirectory = null,
            IProgress<DriverDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverDownloadResult { Succeeded = false });
    }
}
