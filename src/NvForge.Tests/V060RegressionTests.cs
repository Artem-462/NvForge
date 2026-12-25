using System.Net;
using System.Text;
using NvForge.Core.Abstractions;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using NvForge.Core.Tweaks;
using NvForge.Core.Tweaks.GameProfiles;
using NvForge.Core.Updates;
using NvForge.Tests.TestDoubles;
using NvForge.UI.ViewModels;
using Xunit;

namespace NvForge.Tests;

public sealed class V060RegressionTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public V060RegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_V060Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _env = new SandboxEnvironmentPathProvider(_tempRoot);
        Directory.CreateDirectory(_env.LocalAppData);
        Directory.CreateDirectory(_env.ProgramData);
        Directory.CreateDirectory(_env.TempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DriverStripper_SetupCfgUtf8RoundTrip_PreservesCyrillicUkrainianArabicAndSmartQuotes()
    {
        string fakeInstaller = Path.Combine(_tempRoot, "582.78-desktop.exe");
        string fakeSevenZip = Path.Combine(_tempRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub");
        File.WriteAllText(fakeSevenZip, "stub");

        const string unicodeSetupCfg = """
            <?xml version="1.0" encoding="utf-8"?>
            <setup title="${{Title}}">
              <strings>
                <localized locale="0x0419">
                  <string name="Title" value="Графический драйвер NVIDIA" />
                </localized>
                <localized locale="0x0422">
                  <string name="Title" value="Графічний драйвер NVIDIA" />
                </localized>
                <localized locale="0x0401">
                  <string name="Title" value="برنامج تشغيل الرسومات NVIDIA" />
                </localized>
                <localized locale="0x0409">
                  <string name="Note" value="It’s ready — clean install" />
                </localized>
              </strings>
              <manifest>
                <file name="${{EulaHtmlFile}}" />
                <file name="Display.Driver\nvlddmkm.sy_" />
                <file name="NvTelemetry\NvTelemetry64.dll" />
              </manifest>
              <install>
                <package name="Display.Driver" />
                <package name="NvTelemetry" />
              </install>
            </setup>
            """;

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var runner = new FakeCommandRunner(resultFactory: (_, args) =>
        {
            if (args[0] == "l")
            {
                return new CommandExecutionResult(0, "----------\nPath = setup.cfg\nAttributes = A\n\nPath = setup.exe\nAttributes = A\n\nPath = Display.Driver\\nvlddmkm.sy_\nAttributes = A\n", string.Empty);
            }

            string? outArg = args.FirstOrDefault(a => a.StartsWith("-o", StringComparison.Ordinal));
            if (outArg is not null)
            {
                string outDir = outArg[2..];
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "setup.cfg"), unicodeSetupCfg, utf8NoBom);
                if (args.Contains("setup.exe", StringComparer.OrdinalIgnoreCase))
                {
                    File.WriteAllText(Path.Combine(outDir, "setup.exe"), "signed-stub");
                }
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        var service = new DriverStripperService(
            runner,
            new WindowsFileSystemOperator(),
            _env,
            new DiagnosticLogger(),
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation),
            availableFreeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        DriverInstallerInspectionResult inspected = await service.InspectInstallerAsync(fakeInstaller, fakeSevenZip);
        Assert.True(inspected.Succeeded);
        Assert.NotNull(inspected.RawSetupCfgXml);
        Assert.Contains("Графический драйвер NVIDIA", inspected.RawSetupCfgXml!, StringComparison.Ordinal);
        Assert.Contains("Графічний драйвер NVIDIA", inspected.RawSetupCfgXml!, StringComparison.Ordinal);
        Assert.Contains("برنامج تشغيل الرسومات NVIDIA", inspected.RawSetupCfgXml!, StringComparison.Ordinal);
        Assert.Contains("It’s ready", inspected.RawSetupCfgXml!, StringComparison.Ordinal);

        DriverStripperBuildResult built = await service.BuildCleanInstallerAsync(new DriverStripperBuildRequest
        {
            InstallerExePath = fakeInstaller,
            SevenZipPath = fakeSevenZip,
            Components = inspected.Components,
            RootFiles = inspected.RootFiles,
            RawSetupCfgXml = inspected.RawSetupCfgXml,
            IsDryRun = false
        });

        Assert.True(built.Succeeded, built.ErrorMessage);
        byte[] rawBytes = await File.ReadAllBytesAsync(Path.Combine(built.OutputDirectory, "setup.cfg"));
        // Must be clean UTF-8 without BOM.
        Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);

        string roundTripped = Encoding.UTF8.GetString(rawBytes);
        Assert.Contains("Графический драйвер NVIDIA", roundTripped, StringComparison.Ordinal);
        Assert.Contains("Графічний драйвер NVIDIA", roundTripped, StringComparison.Ordinal);
        Assert.Contains("برنامج تشغيل الرسومات NVIDIA", roundTripped, StringComparison.Ordinal);
        Assert.Contains("It’s ready", roundTripped, StringComparison.Ordinal);
        Assert.DoesNotContain("NvTelemetry", roundTripped, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DriverStudioViewModel_CleanInstallerBuildTransitionsAndPurgeStaleErrorClear()
    {
        string fakeInstaller = Path.Combine(_tempRoot, "582.78-desktop.exe");
        string fakeSevenZip = Path.Combine(_tempRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub");
        File.WriteAllText(fakeSevenZip, "stub");

        var runner = new FakeCommandRunner(resultFactory: (_, args) =>
        {
            if (args[0] == "l")
            {
                return new CommandExecutionResult(
                    0,
                    "----------\nPath = setup.exe\nAttributes = A\n\nPath = setup.cfg\nAttributes = A\n\nPath = Display.Driver\\a.sys\nAttributes = A\n\nPath = MSVCRT\\vc.dll\nAttributes = A\n\nPath = PPC\\ppc.inf\nAttributes = A\n",
                    string.Empty);
            }

            string? outArg = args.FirstOrDefault(a => a.StartsWith("-o", StringComparison.Ordinal));
            if (outArg is not null)
            {
                string outDir = outArg[2..];
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "setup.cfg"), "<setup><manifest /><install /></setup>");
                File.WriteAllText(Path.Combine(outDir, "setup.exe"), "setup");
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");
        var fs = new WindowsFileSystemOperator();
        var logger = new DiagnosticLogger();
        var priv = new FakePrivilegeChecker(isAdmin: false);
        var boot = new FakeBootModeProvider(WindowsBootMode.Normal);
        var shell = new TrackingShellLauncher();

        var stripper = new DriverStripperService(
            runner, fs, _env, logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation),
            availableFreeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        using var vm = new DriverStudioViewModel(
            new NvPurgeService(new FakePnpDriverEnumerator([]), new FakeServiceOperator(), new FakeScheduledTaskOperator([]), new FakeRegistryOperator(), fs, runner, boot, new FakeRestorePointProvider(), priv, _env, logger),
            stripper,
            new CacheCleanerService(fs, priv, _env, logger),
            new EmptyCatalogService(),
            new EmptyDownloadService(),
            shell,
            boot,
            priv,
            loc,
            logger);

        // First trigger a blocked NvPurge error banner (Live mode in Normal boot).
        vm.IsDryRunMode = false;
        await vm.ExecutePurgeCommand.ExecuteAsync(null);
        Assert.True(vm.HasPurgeStatusMessage);
        Assert.True(vm.IsPurgeStatusError);

        // Starting a new Scan or Dry-Run MUST clear the stale error flag immediately.
        vm.IsDryRunMode = true;
        await vm.ExecutePurgeCommand.ExecuteAsync(null);
        Assert.False(vm.IsPurgeStatusError);

        // Test Clean Installer state transitions and PropertyChanged notifications for Launch / Open buttons.
        var changedProps = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        vm.UpdateSystemContext(new GpuInfo { IsDetected = true, IsNvidia = true, Name = "NVIDIA GeForce GTX 1060 6GB", Architecture = GpuArchitecture.Pascal }, new WindowsSystemInfo());
        vm.SelectedInstallerPath = fakeInstaller;
        vm.SevenZipPath = fakeSevenZip;
        vm.IsSevenZipDetected = true;
        vm.IsDryRunMode = false;

        await vm.InspectInstallerCommand.ExecuteAsync(null);
        Assert.True(vm.HasInspectedInstaller);

        // Verify MSVCRT is optional and checked by default, and PPC shows GPU-aware guidance.
        SelectableStripperComponent msvcrt = vm.OptionalComponents.Single(c => c.Name == "MSVCRT");
        Assert.True(msvcrt.IsSelected);
        Assert.True(msvcrt.IsRecommendedBadge);

        SelectableStripperComponent ppc = vm.OptionalComponents.Single(c => c.Name == "PPC");
        Assert.False(ppc.IsSelected);
        Assert.True(ppc.IsNotNeededBadge);
        Assert.Contains("no VirtualLink USB-C port", ppc.HelpText, StringComparison.OrdinalIgnoreCase);

        // Switching GPU context to Turing (RTX 2000) updates PPC guidance dynamically.
        vm.UpdateSystemContext(new GpuInfo { IsDetected = true, IsNvidia = true, Name = "NVIDIA GeForce RTX 2080", Architecture = GpuArchitecture.Turing }, new WindowsSystemInfo());
        Assert.False(ppc.IsNotNeededBadge);
        Assert.Contains("RTX 2000", ppc.HelpText, StringComparison.OrdinalIgnoreCase);

        changedProps.Clear();
        await vm.BuildCleanInstallerCommand.ExecuteAsync(null);

        Assert.True(vm.LastBuildWasLive);
        Assert.True(vm.CanLaunchSetupExe);
        Assert.True(vm.CanOpenBuiltOutputFolder);
        Assert.Contains(nameof(DriverStudioViewModel.CanLaunchSetupExe), changedProps);
        Assert.Contains(nameof(DriverStudioViewModel.CanOpenBuiltOutputFolder), changedProps);
        Assert.Contains("-clean", vm.LaunchSetupButtonText, StringComparison.Ordinal);

        bool exitedFired = false;
        vm.SetupInstallerExited += (_, _) => exitedFired = true;
        await vm.LaunchCleanSetupCommand.ExecuteAsync(null);
        Assert.True(exitedFired);
        Assert.Equal(1, shell.WaitLaunchCount);
    }

    [Fact]
    public void ErrorGuidanceResolver_TranslatesCommonTechnicalErrorsAcrossLocales()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");

        Assert.Equal("ErrGuide_NvApiSettingNotFound", ErrorGuidanceResolver.Resolve("NvAPI_DRS_SetSetting(0x0005F543) failed (-160).").LocalizationKey);
        Assert.Equal("ErrGuide_NvApiNotSupported", ErrorGuidanceResolver.Resolve("NVAPI returned (-157)").LocalizationKey);
        Assert.Equal("ErrGuide_MissingNvDriverLibs", ErrorGuidanceResolver.Resolve("nvapi64.dll was not found in System32.").LocalizationKey);
        Assert.Equal("ErrGuide_AccessDenied", ErrorGuidanceResolver.Resolve("Access is denied.", exception: new UnauthorizedAccessException()).LocalizationKey);
        Assert.Equal("ErrGuide_AuthenticodeFailed", ErrorGuidanceResolver.Resolve("WinVerifyTrust failed with status 0x800B0100.").LocalizationKey);
        Assert.Equal("ErrGuide_PnpUtilRebootRequired", ErrorGuidanceResolver.Resolve("pnputil exited with 3010", errorCode: 3010).LocalizationKey);
        Assert.Equal("ErrGuide_LowDiskSpace", ErrorGuidanceResolver.Resolve("InsufficientDiskSpace: requires at least 3.0 GB").LocalizationKey);
        Assert.Equal("ErrGuide_NetworkOffline", ErrorGuidanceResolver.Resolve("Request timed out").LocalizationKey);

        string enMsg = ErrorGuidanceResolver.ResolveFormatted(loc, "failed (-160)");
        Assert.Contains("-160", enMsg, StringComparison.Ordinal);

        loc.SetLanguage("ru");
        Assert.Contains("-160", ErrorGuidanceResolver.ResolveFormatted(loc, "failed (-160)"), StringComparison.Ordinal);

        loc.SetLanguage("uk");
        Assert.Contains("-160", ErrorGuidanceResolver.ResolveFormatted(loc, "failed (-160)"), StringComparison.Ordinal);
    }

    [Fact]
    public void DriverProfileAndGameProfile_LowLatencyGracefullyDegradesOnDriverReturningMinus160()
    {
        var logger = new DiagnosticLogger();

        // Case 1: Driver reports auxiliary IDs 0x0005F543 / 0x10835000 unsupported (like driver 582.78).
        var drs = new AuxiliaryRejectingDrsClient(advertiseUnsupported: true);
        var globalService = new DriverProfileTweakService(drs, logger);

        (bool changed, bool ok, string err) = globalService.Apply(
            new SafeTweaksDesiredConfig { LowLatencyMode = LowLatencyModeOption.Ultra, PowerManagementMode = PowerManagementOption.PreferMaximumPerformance },
            isDryRun: false);

        Assert.True(changed);
        Assert.True(ok, err);
        Assert.Equal(1u, drs.BaseWritten[NvApiDrsSettingIds.MaxPreRenderedFrames]);
        Assert.Equal(NvApiDrsSettingIds.PowerModePreferMax, drs.BaseWritten[NvApiDrsSettingIds.PowerManagementMode]);
        Assert.DoesNotContain(NvApiDrsSettingIds.UltraLowLatencyCplState, drs.BaseWritten.Keys);

        // Case 2: Driver advertises supported, then unexpectedly returns -160 on write -> retry fallback succeeds!
        var drsRetry = new AuxiliaryRejectingDrsClient(advertiseUnsupported: false);
        var globalServiceRetry = new DriverProfileTweakService(drsRetry, logger);
        (_, bool retryOk, string retryErr) = globalServiceRetry.Apply(
            new SafeTweaksDesiredConfig { LowLatencyMode = LowLatencyModeOption.Ultra, FrameRateLimitFps = 144 },
            isDryRun: false);

        Assert.True(retryOk, retryErr);
        Assert.Equal(1u, drsRetry.BaseWritten[NvApiDrsSettingIds.MaxPreRenderedFrames]);
        Assert.Equal(144u, drsRetry.BaseWritten[NvApiDrsSettingIds.FrameRateLimiterV3]);

        // Case 3: Per-game profile also degrades gracefully when -160 is returned on auxiliary IDs.
        var snapshots = new TweakSnapshotService(new WindowsFileSystemOperator(), _env, logger);
        var gameService = new GameProfileService(drsRetry, snapshots, logger);
        GameProfileApplyResult gameRes = gameService.ApplyGameProfile(
            new DiscoveredGame { Name = "Test Game", ExecutableName = "testgame.exe" },
            new GameProfileDesiredSettings { LowLatency = GameLowLatencyOption.Ultra, FrameRateLimitFps = 120 },
            isDryRun: false);

        Assert.True(gameRes.Succeeded, gameRes.SummaryMessage);
        Assert.Equal(1u, drsRetry.LastGameWrite!.DwordSettingsToSet[NvApiDrsSettingIds.MaxPreRenderedFrames]);
        Assert.Equal(120u, drsRetry.LastGameWrite!.DwordSettingsToSet[NvApiDrsSettingIds.FrameRateLimiterV3]);
    }

    [Fact]
    public void DriverProfileTweakService_AllowsResettingExistingFpsCapAbove500BackToOff()
    {
        var drs = new FakeNvApiDrsClient();
        drs.SeedDword(NvApiDrsSettingIds.FrameRateLimiterV3, 1000u);
        var service = new DriverProfileTweakService(drs, new DiagnosticLogger());

        (bool changed, bool ok, string err) = service.Apply(
            new SafeTweaksDesiredConfig { FrameRateLimitFps = 0 },
            isDryRun: false);

        Assert.True(changed);
        Assert.True(ok, err);
        Assert.Null(drs.GetCurrentDword(NvApiDrsSettingIds.FrameRateLimiterV3));
    }

    [Fact]
    public void NipProfileSerializer_SupportsUppercaseHexBinaryStringValueTypeAndGlobalBaseProfile()
    {
        var baseProfileDoc = new NipProfileDocument(
            ProfileName: "Base Profile",
            Executables: [],
            Settings:
            [
                new NipProfileSettingEntry("rBAR - Size Limit", NvApiDrsSettingIds.RbarSizeLimit, 0u, NvApiDrsSettingIds.RbarSizeLimitDefaultBytes, NvApiDrsValueType.Binary),
                new NipProfileSettingEntry("Custom Tag", 0x000F00BFu, 0u, null, NvApiDrsValueType.UnicodeString, "0x00001234")
            ]);

        string xml = NipProfileSerializer.Serialize(baseProfileDoc);
        Assert.Contains("<SettingValue>0000004000000000</SettingValue>", xml, StringComparison.Ordinal);
        Assert.Contains("<ValueType>String</ValueType>", xml, StringComparison.Ordinal);

        NipParseResult parsed = NipProfileSerializer.Parse(xml);
        Assert.True(parsed.IsValid, parsed.ErrorMessage);
        Assert.Single(parsed.Profiles);
        Assert.Empty(parsed.Profiles[0].Executables);
        Assert.Equal(NvApiDrsSettingIds.RbarSizeLimitDefaultBytes, parsed.Profiles[0].Settings[0].BinaryValue);
        Assert.Equal(NvApiDrsValueType.UnicodeString, parsed.Profiles[0].Settings[1].ValueType);
        Assert.Equal("0x00001234", parsed.Profiles[0].Settings[1].StringValue);

        // Legacy Base64 binary fallback still works when value is not valid hex.
        string legacyBase64Xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <ArrayOfProfile>
              <Profile>
                <ProfileName>Legacy Base64</ProfileName>
                <Executeables><string>legacy.exe</string></Executeables>
                <Settings>
                  <ProfileSetting>
                    <SettingNameInfo>rBAR - Size Limit</SettingNameInfo>
                    <SettingID>983295</SettingID>
                    <SettingValue>AAAAQAAAAAA=</SettingValue>
                    <ValueType>Binary</ValueType>
                  </ProfileSetting>
                </Settings>
              </Profile>
            </ArrayOfProfile>
            """;
        NipParseResult legacyParsed = NipProfileSerializer.Parse(legacyBase64Xml);
        Assert.True(legacyParsed.IsValid, legacyParsed.ErrorMessage);
        Assert.Equal(NvApiDrsSettingIds.RbarSizeLimitDefaultBytes, legacyParsed.Profiles[0].Settings[0].BinaryValue);
    }

    [Theory]
    [InlineData("10.0.19041.3636")]
    [InlineData("10.0.22621.1")]
    [InlineData("10.0.26100.1742")]
    public void NvidiaDriverVersionFormatter_RejectsMicrosoftBasicDisplayVersions(string rawVersion)
    {
        Assert.Equal("Unknown", NvidiaDriverVersionFormatter.FormatDriverVersion(rawVersion));
        Assert.True(NvidiaDriverVersionFormatter.IsMicrosoftBasicDisplayVersion(rawVersion));

        (DriverComparisonStatus status, _) = NvidiaCatalogMatcher.EvaluateComparison(rawVersion, "582.78");
        Assert.Equal(DriverComparisonStatus.Unknown, status);
    }

    [Fact]
    public void ClassifiersAndSemVerAndHagsWin11Default_BehaveAccurately()
    {
        // Workstation / Quadro / Hopper / Blackwell DC classification
        Assert.Equal(GpuArchitecture.AdaLovelace, GpuArchitectureClassifier.Classify((uint?)null, "NVIDIA RTX 5000 Ada Generation"));
        Assert.Equal(GpuArchitecture.AdaLovelace, GpuArchitectureClassifier.Classify((uint?)null, "NVIDIA RTX 2000 Ada Generation"));
        Assert.Equal(GpuArchitecture.Turing, GpuArchitectureClassifier.Classify((uint?)null, "NVIDIA Quadro RTX 5000"));
        Assert.Equal(GpuArchitecture.Hopper, GpuArchitectureClassifier.Classify((uint?)null, "NVIDIA H100 PCIe"));
        Assert.Equal(GpuArchitecture.Hopper, GpuArchitectureClassifier.Classify(0x2330u, "NVIDIA H200"));
        Assert.Equal(GpuArchitecture.Blackwell, GpuArchitectureClassifier.Classify((uint?)null, "NVIDIA B200"));
        Assert.Equal(GpuArchitecture.Blackwell, GpuArchitectureClassifier.Classify(0x2901u, "NVIDIA GB200"));

        // Catalog matcher checks Quadro / RTX Ada Generation before consumer GeForce RTX
        IReadOnlyList<NvidiaCatalogEntry> mixedSeries =
        [
            new(140, "GeForce RTX 50 Series"),
            new(131, "GeForce RTX 40 Series"),
            new(105, "Quadro RTX Series"),
            new(130, "NVIDIA RTX Series")
        ];
        Assert.Equal(105, NvidiaCatalogMatcher.MatchSeries("NVIDIA Quadro RTX 5000", mixedSeries)?.Id);
        Assert.Equal(130, NvidiaCatalogMatcher.MatchSeries("NVIDIA RTX 5000 Ada Generation", mixedSeries)?.Id);

        // ARM64 Windows 11 must NOT fall back to Windows 10 64-bit (x64)
        var armWin11 = new WindowsSystemInfo { ProductName = "Windows 11 Pro", BuildNumber = 26100, IsWindows11 = true, OsArchitecture = "Arm64" };
        IReadOnlyList<NvidiaCatalogEntry> x64OnlyOs = [new(57, "Windows 10 64-bit"), new(135, "Windows 11")];
        Assert.Null(NvidiaCatalogMatcher.MatchOperatingSystem(armWin11, x64OnlyOs));

        // SemVer prerelease numeric comparison (rc.10 > rc.2)
        Assert.True(AppUpdateService.CompareSemanticVersions("0.6.0-rc.10", "0.6.0-rc.2") > 0);
        Assert.True(AppUpdateService.CompareSemanticVersions("0.6.0-rc.2", "0.6.0-rc.10") < 0);
        Assert.True(AppUpdateService.CompareSemanticVersions("0.6.0", "0.6.0-rc.10") > 0);

        // Windows 11 HAGS absent registry value defaults to Enabled; Win10 defaults to Disabled.
        var emptyReg = new FakeRegistryOperator();
        var hagsWin11 = new HagsTweak(emptyReg, new DiagnosticLogger(), osBuildProvider: () => 22631);
        var hagsWin10 = new HagsTweak(emptyReg, new DiagnosticLogger(), osBuildProvider: () => 19045);
        Assert.True(hagsWin11.Inspect().IsEnabled);
        Assert.False(hagsWin10.Inspect().IsEnabled);
        Assert.False(hagsWin11.Apply(enableHags: true, isDryRun: false));
    }

    [Fact]
    public void DiagnosticLogger_Enforces5000EntryRingBufferCap()
    {
        var logger = new DiagnosticLogger();
        for (int i = 1; i <= 5050; i++)
        {
            logger.LogInfo("Perf", $"Entry {i}");
        }

        IReadOnlyList<DiagnosticLogEntry> entries = logger.Entries;
        Assert.Equal(DiagnosticLogger.MaxEntries, entries.Count);
        Assert.Equal("Entry 51", entries[0].Message);
        Assert.Equal("Entry 5050", entries[^1].Message);
    }

    [Fact]
    public async Task DiskSpaceGuards_RejectDownloadUnder2GbAndExtractionUnder3Gb()
    {
        var logger = new DiagnosticLogger();
        using var http = new HttpClient(new AsyncStubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var downloader = new NvidiaDriverDownloadService(
            http,
            _env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation),
            availableFreeSpaceProvider: _ => 500L * 1024 * 1024);

        DriverDownloadResult dlResult = await downloader.DownloadDriverAsync(
            new DriverLookupResult
            {
                Succeeded = true,
                LatestVersion = "582.78",
                DownloadUrl = "https://us.download.nvidia.com/Windows/582.78/582.78-desktop.exe",
                DownloadHost = "us.download.nvidia.com",
                SuggestedFileName = "582.78-desktop.exe"
            },
            isDryRun: false);

        Assert.False(dlResult.Succeeded);
        Assert.Contains("InsufficientDiskSpace", dlResult.ErrorMessage, StringComparison.Ordinal);

        string fakeInstaller = Path.Combine(_tempRoot, "582.78.exe");
        string fakeSevenZip = Path.Combine(_tempRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub");
        File.WriteAllText(fakeSevenZip, "stub");

        var runner = new FakeCommandRunner();
        var stripper = new DriverStripperService(
            runner,
            new WindowsFileSystemOperator(),
            _env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation),
            availableFreeSpaceProvider: _ => 1L * 1024 * 1024 * 1024);

        DriverStripperBuildResult buildResult = await stripper.BuildCleanInstallerAsync(new DriverStripperBuildRequest
        {
            InstallerExePath = fakeInstaller,
            SevenZipPath = fakeSevenZip,
            Components = [],
            RootFiles = ["setup.exe"],
            IsDryRun = false
        });

        Assert.False(buildResult.Succeeded);
        Assert.Contains("InsufficientDiskSpace", buildResult.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(runner.Invocations);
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

    [Fact]
    public async Task TelemetryTweak_TreatsAbsentServiceAndTasksAsNoOpAndReportsFailuresOnInstalledService()
    {
        var reg = new FakeRegistryOperator();
        var absentSvc = new FakeServiceOperator();
        var emptyTasks = new FakeScheduledTaskOperator([]);
        var tweak = new TelemetryTweak(reg, absentSvc, emptyTasks, new DiagnosticLogger());

        bool changed = await tweak.ApplyAsync(disableTelemetry: true, isDryRun: false);
        Assert.True(changed);
        Assert.Equal(0, reg.GetValue(RegistryHiveKind.LocalMachine, TelemetryTweak.NvCplClientPath, TelemetryTweak.OptInOrOutValueName));

        // When an installed service fails to stop/disable, TelemetryTweak throws so SafeTweaksService isolates & reports it.
        var failingSvc = new FailingTelemetryServiceOperator();
        var failingTweak = new TelemetryTweak(new FakeRegistryOperator(), failingSvc, emptyTasks, new DiagnosticLogger());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failingTweak.ApplyAsync(disableTelemetry: true, isDryRun: false));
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

        throw new DirectoryNotFoundException("Unable to locate NvForge.sln.");
    }

    private sealed class AuxiliaryRejectingDrsClient(bool advertiseUnsupported) : INvApiDrsClient
    {
        public Dictionary<uint, uint> BaseWritten { get; } = [];
        public NvApiDrsProfileWriteRequest? LastGameWrite { get; private set; }

        public NvApiDrsAvailability ProbeAvailability() => new(true, "OK", "Mock R582 DRS");

        public bool IsSettingIdSupported(uint settingId) =>
            !advertiseUnsupported || !NvApiDrsSettingIds.IsAuxiliaryLowLatencySettingId(settingId);

        public IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> ReadBaseProfileDwordSettings(IReadOnlyCollection<uint> settingIds) =>
            settingIds.ToDictionary(id => id, _ => new NvApiDrsSettingReadResult(true, true, 0, 0, -160, string.Empty));

        public NvApiDrsOperationResult WriteBaseProfileDwordSettings(
            IReadOnlyDictionary<uint, uint> settingsToSet,
            IReadOnlyCollection<uint> settingsToRestoreDefault)
        {
            foreach (uint id in settingsToSet.Keys)
            {
                if (NvApiDrsSettingIds.IsAuxiliaryLowLatencySettingId(id))
                {
                    return new NvApiDrsOperationResult(false, -160, $"NvAPI_DRS_SetSetting(0x{id:X8}) failed (-160).");
                }
            }

            foreach ((uint k, uint v) in settingsToSet)
            {
                BaseWritten[k] = v;
            }

            return new NvApiDrsOperationResult(true, 0, "OK");
        }

        public NvApiDrsProfileSnapshot ReadProfileByApplication(string executableName, IReadOnlyCollection<uint> settingIdsToQuery) =>
            new(false, string.Empty, false, [], new Dictionary<uint, NvApiDrsProfileSettingValue>(), -166, string.Empty);

        public NvApiDrsProfileSnapshot ReadProfileByName(string profileName, IReadOnlyCollection<uint> settingIdsToQuery) =>
            new(false, string.Empty, false, [], new Dictionary<uint, NvApiDrsProfileSettingValue>(), -163, string.Empty);

        public IReadOnlyDictionary<string, NvApiDrsAppProfileSummary> QueryApplicationProfileSummaries(IReadOnlyCollection<string> executableNames, IReadOnlyCollection<uint> trackedSettingIds) =>
            new Dictionary<string, NvApiDrsAppProfileSummary>();

        public IReadOnlyList<string> EnumerateProfileNames(int maxCount = 5000) => [];

        public NvApiDrsOperationResult WriteProfileSettings(NvApiDrsProfileWriteRequest request)
        {
            foreach (uint id in request.DwordSettingsToSet.Keys)
            {
                if (NvApiDrsSettingIds.IsAuxiliaryLowLatencySettingId(id))
                {
                    return new NvApiDrsOperationResult(false, -160, $"NvAPI_DRS_SetSetting(0x{id:X8}) failed (-160).");
                }
            }

            LastGameWrite = request;
            return new NvApiDrsOperationResult(true, 0, "OK");
        }

        public NvApiDrsOperationResult ResetProfileToGlobal(string executableName, string? profileName, IReadOnlyCollection<uint> settingIdsToDelete) =>
            new(true, 0, "OK");
    }

    private sealed class FailingTelemetryServiceOperator : IServiceOperator
    {
        public WindowsServiceInfo? GetService(string serviceName) =>
            new(serviceName, serviceName, "Running", "Auto");
        public Task<bool> StartServiceAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> StopServiceAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> SetServiceStartModeAsync(string serviceName, string startMode, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> DeleteServiceAsync(string serviceName, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class TrackingShellLauncher : IShellLauncher
    {
        public int WaitLaunchCount { get; private set; }
        public bool LaunchProcess(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false) => true;
        public Task<bool> LaunchProcessAndWaitForExitAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false, CancellationToken cancellationToken = default)
        {
            WaitLaunchCount++;
            return Task.FromResult(true);
        }
        public bool OpenFolder(string folderPath) => true;
        public bool OpenUrl(string url) => true;
    }

    private sealed class EmptyCatalogService : INvidiaDriverCatalogService
    {
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductSeriesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetProductsForSeriesAsync(int seriesId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);
        public Task<IReadOnlyList<NvidiaCatalogEntry>> GetOperatingSystemsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<NvidiaCatalogEntry>>([]);
        public Task<DriverLookupResult> LookupLatestDriverAsync(DriverLookupRequest request, CancellationToken cancellationToken = default) => Task.FromResult(new DriverLookupResult { Succeeded = false });
    }

    private sealed class EmptyDownloadService : INvidiaDriverDownloadService
    {
        public string GetDefaultDownloadsDirectory() => Path.Combine(Path.GetTempPath(), "NvForge_V060Dl");
        public string? FindExistingInstallerPath(string? fileName, string? targetDirectory = null) => null;
        public Task<DriverDownloadResult> DownloadDriverAsync(DriverLookupResult lookup, bool isDryRun, string? targetDirectory = null, IProgress<DriverDownloadProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriverDownloadResult { Succeeded = true, WasDryRun = isDryRun });
    }
}
