using System.Text;
using System.Xml.Linq;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using Xunit;

namespace NvForge.Tests;

public sealed class DriverStripperServiceTests : IDisposable
{
    private readonly string _sandboxRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public DriverStripperServiceTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_StripperTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
        _env = new SandboxEnvironmentPathProvider(_sandboxRoot);
        Directory.CreateDirectory(_env.ProgramFiles);
        Directory.CreateDirectory(_env.ProgramFilesX86);
        Directory.CreateDirectory(_env.TempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxRoot))
        {
            Directory.Delete(_sandboxRoot, recursive: true);
        }
    }

    [Fact]
    public void ClassifyComponents_AssignsMandatoryOptionalAndAutoStrippedCorrectly()
    {
        IReadOnlyList<DriverStripperComponent> classified = DriverStripperService.ClassifyComponents(
            ["Display.Driver", "NVI2", "PhysX", "HDAudio", "NvApp", "NvTelemetry", "NvCamera", "ShadowPlay", "GFExperience"],
            ["setup.exe", "setup.cfg", "EULA.txt", "ListDevices.txt", "readme.txt"]);

        DriverStripperComponent display = classified.Single(c => c.Name == "Display.Driver");
        Assert.Equal(StripperComponentCategory.Mandatory, display.Category);
        Assert.True(display.IsMandatory);
        Assert.True(display.IsSelected);
        Assert.False(display.CanToggle);

        DriverStripperComponent physx = classified.Single(c => c.Name == "PhysX");
        Assert.Equal(StripperComponentCategory.Optional, physx.Category);
        Assert.False(physx.IsMandatory);
        Assert.False(physx.IsSelected);
        Assert.True(physx.CanToggle);

        DriverStripperComponent telemetry = classified.Single(c => c.Name == "NvTelemetry");
        Assert.Equal(StripperComponentCategory.AutoStripped, telemetry.Category);
        Assert.False(telemetry.IsSelected);
        Assert.False(telemetry.CanToggle);

        Assert.DoesNotContain(classified, c => c.Name == "readme.txt");
    }

    [Fact]
    public void SanitizeSetupCfgXml_RemovesTelemetryEulaAndUncheckedPackagesWhileKeepingCoreAndSelected()
    {
        const string sampleXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <setup title="${{Title}}">
              <manifest>
                <file name="setup.exe" />
                <file name="${{EulaHtmlFile}}" />
                <file name="${{FunctionalConsentFile}}" />
                <file name="${{PrivacyPolicyFile}}" />
                <file name="Display.Driver\nvlddmkm.sy_" />
                <file name="NVI2\NVI2.dll" />
                <file name="PhysX\PhysX_Setup.msi" />
                <file name="NvTelemetry\NvTelemetry64.dll" />
              </manifest>
              <install>
                <package name="Display.Driver" />
                <package name="NVI2" />
                <package name="PhysX" />
                <sub-package name="HDAudio" />
                <package name="NvTelemetry" />
              </install>
            </setup>
            """;

        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Display.Driver",
            "NVI2",
            "PhysX"
        };

        SetupCfgSanitizationResult result = DriverStripperService.SanitizeSetupCfgXml(sampleXml, kept);

        XDocument parsed = XDocument.Parse(result.SanitizedXml);
        string[] remainingFiles = parsed.Descendants("file").Select(x => x.Attribute("name")!.Value).ToArray();
        string[] remainingPackages = parsed.Descendants()
            .Where(x => x.Name.LocalName is "package" or "sub-package")
            .Select(x => x.Attribute("name")!.Value)
            .ToArray();

        Assert.Equal(["setup.exe", @"Display.Driver\nvlddmkm.sy_", @"NVI2\NVI2.dll", @"PhysX\PhysX_Setup.msi"], remainingFiles);
        Assert.Equal(["Display.Driver", "NVI2", "PhysX"], remainingPackages);
        Assert.Contains(result.RemovedEntries, e => e.Contains("EulaHtmlFile", StringComparison.Ordinal));
        Assert.Contains(result.RemovedEntries, e => e.Contains("NvTelemetry", StringComparison.Ordinal));
        Assert.Contains(result.RemovedEntries, e => e.Contains("HDAudio", StringComparison.Ordinal));
    }

    [Fact]
    public void DetectSevenZipPath_FindsInstalledBinaryInSandboxProgramFiles()
    {
        string sevenZipDir = Path.Combine(_env.ProgramFiles, "7-Zip");
        Directory.CreateDirectory(sevenZipDir);
        string sevenZipExe = Path.Combine(sevenZipDir, "7z.exe");
        File.WriteAllText(sevenZipExe, "stub");

        var service = new DriverStripperService(
            new FakeCommandRunner(),
            new WindowsFileSystemOperator(),
            _env,
            new DiagnosticLogger());

        string? detected = service.DetectSevenZipPath();
        Assert.Equal(sevenZipExe, detected);
    }

    [Fact]
    public async Task InspectAndBuildCleanInstaller_RespectsDryRunAndActiveSandboxWrites()
    {
        string fakeInstaller = Path.Combine(_sandboxRoot, "582.66-desktop-win10-win11.exe");
        string fakeSevenZip = Path.Combine(_sandboxRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub-exe");
        File.WriteAllText(fakeSevenZip, "stub-7z");

        const string sltListing = """
            Path = setup.exe
            Attributes = A

            Path = setup.cfg
            Attributes = A

            Path = EULA.txt
            Attributes = A

            Path = Display.Driver\nvlddmkm.sy_
            Attributes = A

            Path = NVI2\NVI2.dll
            Attributes = A

            Path = PhysX\PhysX.msi
            Attributes = A

            Path = NvTelemetry\NvTelemetry64.dll
            Attributes = A
            """;

        const string rawCfg = """
            <setup>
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

        var spyFs = new SpyFileSystemOperator(new WindowsFileSystemOperator());
        var cmdRunner = new FakeCommandRunner(resultFactory: (_, args) =>
        {
            if (args[0] == "l")
            {
                return new CommandExecutionResult(0, sltListing, string.Empty);
            }

            if (args[0] == "x" && args[1] == "-so")
            {
                return new CommandExecutionResult(0, rawCfg, string.Empty);
            }

            // Simulate 7z extracting setup.cfg into -o<outputDir>.
            string? outArg = args.FirstOrDefault(a => a.StartsWith("-o", StringComparison.Ordinal));
            if (outArg is not null)
            {
                string outDir = outArg[2..];
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "setup.cfg"), rawCfg);
                File.WriteAllText(Path.Combine(outDir, "setup.exe"), "setup");
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        var service = new DriverStripperService(
            cmdRunner,
            spyFs,
            _env,
            new DiagnosticLogger(),
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation));

        DriverInstallerInspectionResult inspection = await service.InspectInstallerAsync(fakeInstaller, fakeSevenZip);
        Assert.True(inspection.Succeeded);
        Assert.Contains(cmdRunner.Invocations[0].Args, a => a == "--");
        int dashDashIdx = cmdRunner.Invocations[0].Args.ToList().IndexOf("--");
        Assert.Equal(fakeInstaller, cmdRunner.Invocations[0].Args[dashDashIdx + 1]);
        Assert.Contains(inspection.Components, c => c.Name == "Display.Driver" && c.IsMandatory);
        Assert.Contains(inspection.Components, c => c.Name == "PhysX" && c.Category == StripperComponentCategory.Optional);
        Assert.Contains(inspection.Components, c => c.Name == "NvTelemetry" && c.Category == StripperComponentCategory.AutoStripped);

        // Dry-Run build must invoke zero additional commands and write zero files.
        int invocationsBeforeDry = cmdRunner.Invocations.Count;
        DriverStripperBuildResult dryResult = await service.BuildCleanInstallerAsync(new DriverStripperBuildRequest
        {
            InstallerExePath = fakeInstaller,
            SevenZipPath = fakeSevenZip,
            Components = inspection.Components,
            RootFiles = inspection.RootFiles,
            RawSetupCfgXml = inspection.RawSetupCfgXml,
            IsDryRun = true
        });

        Assert.True(dryResult.Succeeded);
        Assert.True(dryResult.WasDryRun);
        Assert.Equal(invocationsBeforeDry, cmdRunner.Invocations.Count);
        Assert.Empty(spyFs.WrittenFiles);

        // Live build extracts and writes sanitized setup.cfg in temp sandbox.
        DriverStripperBuildResult liveResult = await service.BuildCleanInstallerAsync(new DriverStripperBuildRequest
        {
            InstallerExePath = fakeInstaller,
            SevenZipPath = fakeSevenZip,
            Components = inspection.Components,
            RootFiles = inspection.RootFiles,
            RawSetupCfgXml = inspection.RawSetupCfgXml,
            IsDryRun = false
        });

        Assert.True(liveResult.Succeeded);
        Assert.False(liveResult.WasDryRun);
        Assert.StartsWith(_env.TempDirectory, liveResult.OutputDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(@"^NvForge_CleanInstall_\d{8}_\d{6}_[0-9a-f]{12}$", Path.GetFileName(liveResult.OutputDirectory));

        IReadOnlyList<string> extractArgs = cmdRunner.Invocations.Last().Args;
        int extractDashDash = extractArgs.ToList().IndexOf("--");
        Assert.True(extractDashDash > 0);
        Assert.Equal(fakeInstaller, extractArgs[extractDashDash + 1]);

        string writtenCfg = File.ReadAllText(Path.Combine(liveResult.OutputDirectory, "setup.cfg"));
        Assert.DoesNotContain("NvTelemetry", writtenCfg, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EulaHtmlFile", writtenCfg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Display.Driver", writtenCfg, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(@"\\server\share\7z.exe")]
    [InlineData(@"C:\Tools\7zr.exe")]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData("relative\\7z.exe")]
    public void ValidateSevenZipPath_RejectsUncMissingAndUnexpectedBinaries(string candidate)
    {
        (bool isValid, _) = DriverStripperService.ValidateSevenZipPath(candidate, _ => true);
        Assert.False(isValid);
    }

    [Fact]
    public void ParseSevenZipSltOutput_IgnoresHeaderAndRejectsTraversalAndSymlinks()
    {
        const string validWithHeader = """
            7-Zip 26.06 (x64)

            Listing archive: C:\Downloads\582.80.exe

            --
            Path = C:\Downloads\582.80.exe
            Type = 7z

            ----------
            Path = setup.exe
            Attributes = A

            Path = Display.Driver\nvlddmkm.sy_
            Attributes = A
            """;

        DriverStripperService.SevenZipSltParseResult ok = DriverStripperService.ParseSevenZipSltOutput(validWithHeader);
        Assert.True(ok.IsValid);
        Assert.Equal(["Display.Driver"], ok.TopLevelDirectories);
        Assert.Equal(["setup.exe"], ok.RootFiles);

        string[] maliciousOutputs =
        [
            "----------\nPath = ..\\evil.dll\nAttributes = A",
            "----------\nPath = \\Windows\\System32\\evil.dll\nAttributes = A",
            "----------\nPath = C:\\Windows\\evil.dll\nAttributes = A",
            "----------\nPath = Display.Driver\\link.dll\nAttributes = AL",
            "----------\nPath = Display.Driver\\link.dll\nAttributes = D...L",
            "----------\nPath = Display.Driver\\link.dll\nAttributes = _ lrwxrwxrwx",
            "----------\nPath = Display.Driver\\link.dll\nSymbolic Link = C:\\Windows\\System32\\cmd.exe",
            "----------\nPath = Display.Driver\\reparse\nAttributes = Reparse Point"
        ];

        foreach (string sample in maliciousOutputs)
        {
            DriverStripperService.SevenZipSltParseResult bad = DriverStripperService.ParseSevenZipSltOutput(sample);
            Assert.False(bad.IsValid);
            Assert.False(string.IsNullOrWhiteSpace(bad.SecurityViolation));
        }
    }

    [Theory]
    [InlineData("-badmodule")]
    [InlineData("@response.txt")]
    [InlineData("..\\escape")]
    [InlineData("dir/sub")]
    public async Task BuildCleanInstallerAsync_RejectsUnsafeModuleNamesWithoutRunningSevenZip(string badModule)
    {
        string fakeInstaller = Path.Combine(_sandboxRoot, "driver.exe");
        string fakeSevenZip = Path.Combine(_sandboxRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub");
        File.WriteAllText(fakeSevenZip, "stub");

        var cmdRunner = new FakeCommandRunner();
        var logger = new DiagnosticLogger();
        var service = new DriverStripperService(
            cmdRunner,
            new WindowsFileSystemOperator(),
            _env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation));

        DriverStripperBuildResult result = await service.BuildCleanInstallerAsync(new DriverStripperBuildRequest
        {
            InstallerExePath = fakeInstaller,
            SevenZipPath = fakeSevenZip,
            Components =
            [
                new DriverStripperComponent(badModule, StripperComponentCategory.Optional, IsDirectory: true, IsMandatory: false, CanToggle: true)
                {
                    IsSelected = true
                }
            ],
            RootFiles = ["setup.exe"],
            IsDryRun = false
        });

        Assert.False(result.Succeeded);
        Assert.Empty(cmdRunner.Invocations);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public void SanitizeSetupCfgXml_ProhibitsDtdEntities()
    {
        const string xxe = """
            <!DOCTYPE foo [<!ENTITY xxe "boom">]>
            <setup><file name="&xxe;" /></setup>
            """;

        Assert.Throws<System.Xml.XmlException>(() =>
            DriverStripperService.SanitizeSetupCfgXml(xxe, new HashSet<string>()));
    }

    [Fact]
    public void SanitizeSetupCfgXml_RejectsOversizedPayloadAbove2Mb()
    {
        string oversized = "<setup>" + new string('a', (int)DriverStripperService.MaxSetupCfgBytes + 64) + "</setup>";
        Assert.Throws<InvalidDataException>(() =>
            DriverStripperService.SanitizeSetupCfgXml(oversized, new HashSet<string>()));
    }

    [Fact]
    public async Task BuildCleanInstallerAsync_RejectsOversizedExtractedSetupCfg()
    {
        string fakeInstaller = Path.Combine(_sandboxRoot, "driver.exe");
        string fakeSevenZip = Path.Combine(_sandboxRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub");
        File.WriteAllText(fakeSevenZip, "stub");

        var cmdRunner = new FakeCommandRunner(resultFactory: (_, args) =>
        {
            if (args[0] == "l")
            {
                return new CommandExecutionResult(0, "----------\nPath = setup.cfg\nAttributes = A\n", string.Empty);
            }

            string? outArg = args.FirstOrDefault(a => a.StartsWith("-o", StringComparison.Ordinal));
            if (outArg is not null)
            {
                string outDir = outArg[2..];
                Directory.CreateDirectory(outDir);
                using var fs = new FileStream(Path.Combine(outDir, "setup.cfg"), FileMode.Create, FileAccess.Write);
                fs.SetLength(DriverStripperService.MaxSetupCfgBytes + 1024);
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        var logger = new DiagnosticLogger();
        var service = new DriverStripperService(
            cmdRunner,
            new WindowsFileSystemOperator(),
            _env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation));

        DriverStripperBuildResult result = await service.BuildCleanInstallerAsync(new DriverStripperBuildRequest
        {
            InstallerExePath = fakeInstaller,
            SevenZipPath = fakeSevenZip,
            Components = [],
            RootFiles = ["setup.cfg"],
            IsDryRun = false
        });

        Assert.False(result.Succeeded);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildCleanInstallerAsync_RejectsUnsignedExtractedSetupExe()
    {
        string fakeInstaller = Path.Combine(_sandboxRoot, "driver.exe");
        string fakeSevenZip = Path.Combine(_sandboxRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub");
        File.WriteAllText(fakeSevenZip, "stub");

        var cmdRunner = new FakeCommandRunner(resultFactory: (_, args) =>
        {
            if (args[0] == "l")
            {
                return new CommandExecutionResult(0, "----------\nPath = setup.exe\nAttributes = A\n", string.Empty);
            }

            string? outArg = args.FirstOrDefault(a => a.StartsWith("-o", StringComparison.Ordinal));
            if (outArg is not null)
            {
                string outDir = outArg[2..];
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "setup.exe"), "unsigned-setup");
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        var logger = new DiagnosticLogger();
        var service = new DriverStripperService(
            cmdRunner,
            new WindowsFileSystemOperator(),
            _env,
            logger,
            new FakeAuthenticodeVerifier(shouldSucceed: false, failureReason: "Untrusted setup.exe"));

        DriverStripperBuildResult result = await service.BuildCleanInstallerAsync(new DriverStripperBuildRequest
        {
            InstallerExePath = fakeInstaller,
            SevenZipPath = fakeSevenZip,
            Components = [],
            RootFiles = ["setup.exe"],
            IsDryRun = false
        });

        Assert.False(result.Succeeded);
        Assert.False(File.Exists(result.SetupExePath));
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DriverStripper_SetupCfgUtf8RoundTrip_PreservesCyrillicUkrainianArabicAndSmartQuotes()
    {
        string fakeInstaller = Path.Combine(_sandboxRoot, "582.78-desktop.exe");
        string fakeSevenZip = Path.Combine(_sandboxRoot, "7z.exe");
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
                  <string name="Note" value="It’s ready… clean install" />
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
        Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);

        string roundTripped = Encoding.UTF8.GetString(rawBytes);
        Assert.Contains("Графический драйвер NVIDIA", roundTripped, StringComparison.Ordinal);
        Assert.Contains("Графічний драйвер NVIDIA", roundTripped, StringComparison.Ordinal);
        Assert.Contains("برنامج تشغيل الرسومات NVIDIA", roundTripped, StringComparison.Ordinal);
        Assert.Contains("It’s ready", roundTripped, StringComparison.Ordinal);
        Assert.DoesNotContain("NvTelemetry", roundTripped, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BuildCleanInstallerAsync_RejectsWhenFreeDiskSpaceBelow3Gb()
    {
        string fakeInstaller = Path.Combine(_sandboxRoot, "582.78.exe");
        string fakeSevenZip = Path.Combine(_sandboxRoot, "7z.exe");
        File.WriteAllText(fakeInstaller, "stub");
        File.WriteAllText(fakeSevenZip, "stub");

        var runner = new FakeCommandRunner();
        var stripper = new DriverStripperService(
            runner,
            new WindowsFileSystemOperator(),
            _env,
            new DiagnosticLogger(),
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
}
