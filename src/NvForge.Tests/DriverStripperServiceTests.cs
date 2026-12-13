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

        var service = new DriverStripperService(cmdRunner, spyFs, _env, new DiagnosticLogger());

        DriverInstallerInspectionResult inspection = await service.InspectInstallerAsync(fakeInstaller, fakeSevenZip);
        Assert.True(inspection.Succeeded);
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

        string writtenCfg = File.ReadAllText(Path.Combine(liveResult.OutputDirectory, "setup.cfg"));
        Assert.DoesNotContain("NvTelemetry", writtenCfg, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EulaHtmlFile", writtenCfg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Display.Driver", writtenCfg, StringComparison.OrdinalIgnoreCase);
    }
}
