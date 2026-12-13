using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Tweaks;
using Xunit;

namespace NvForge.Tests;

public sealed class SafeTweaksEngineTests : IDisposable
{
    private const string NvidiaInstanceId = @"PCI\VEN_10DE&DEV_2786&SUBSYS_51111462&REV_A1\4&1A2B3C4D&0&0008";

    private readonly string _sandboxRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public SafeTweaksEngineTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_TweaksTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
        _env = new SandboxEnvironmentPathProvider(_sandboxRoot);
        Directory.CreateDirectory(_env.ProgramData);
        Directory.CreateDirectory(_env.LocalAppData);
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
    public async Task ApplyAndRestore_DryRunMode_PerformsZeroMutationsAcrossAllOperators()
    {
        var pci = new FakePciDeviceEnumerator(
        [
            new PciDisplayDeviceInfo(NvidiaInstanceId, "NVIDIA GeForce RTX 4070", "Display", "NVIDIA", "OK")
        ]);
        var reg = new FakeRegistryOperator();
        var svc = new FakeServiceOperator();
        svc.SeedService(TelemetryTweak.TelemetryServiceName, state: "Running", startMode: "Auto");
        var tasks = new FakeScheduledTaskOperator(
        [
            new ScheduledTaskEntry(@"\NvTmRep_CrashReport", "NvTmRep_CrashReport", "Ready")
        ]);
        var drs = new FakeNvApiDrsClient();
        var spyFs = new SpyFileSystemOperator(new WindowsFileSystemOperator());
        var logger = new DiagnosticLogger();

        var service = new SafeTweaksService(
            pci, reg, svc, tasks, drs, spyFs, _env, new FakePrivilegeChecker(isAdmin: false), logger);

        SafeTweaksApplyResult applyResult = await service.ApplyTweaksAsync(
            SafeTweaksPresets.CompetitiveLowLatency(),
            isDryRun: true);

        Assert.True(applyResult.WasDryRun);
        Assert.False(applyResult.BlockedAdminRequired);
        Assert.Empty(reg.WrittenDwords);
        Assert.Empty(reg.DeletedValues);
        Assert.Empty(svc.StoppedServices);
        Assert.Empty(svc.ConfiguredStartModes);
        Assert.Empty(tasks.ToggledTasks);
        Assert.Equal(0, drs.WriteCount);
        Assert.Empty(spyFs.WrittenFiles);

        SafeTweaksRestoreResult restoreResult = await service.RestoreBaselineAsync(isDryRun: true);
        Assert.True(restoreResult.WasDryRun);
        Assert.Empty(reg.WrittenDwords);
        Assert.Empty(reg.DeletedValues);
        Assert.Equal(0, drs.WriteCount);
        Assert.Empty(spyFs.WrittenFiles);
    }

    [Fact]
    public async Task LiveApplyAndRestoreBaseline_CreatesImmutableBaselineDrsBackupsAndRestoresExactPriorState()
    {
        // Seed fake ProgramData\NVIDIA Corporation\Drs\nvdrsdb0.bin & nvdrsdb1.bin
        string drsDir = Path.Combine(_env.ProgramData, "NVIDIA Corporation", "Drs");
        Directory.CreateDirectory(drsDir);
        File.WriteAllBytes(Path.Combine(drsDir, "nvdrsdb0.bin"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(drsDir, "nvdrsdb1.bin"), [5, 6, 7, 8]);

        var pci = new FakePciDeviceEnumerator(
        [
            new PciDisplayDeviceInfo(NvidiaInstanceId, "NVIDIA GeForce RTX 4070", "Display", "NVIDIA", "OK")
        ]);
        var reg = new FakeRegistryOperator();

        // Seed initial state: MSI=0, MPO absent (null), HAGS=1 (Disabled), Telemetry OptIn=1
        Assert.True(MsiModeSafetyPolicy.TryBuildValidatedRegistryPaths(NvidiaInstanceId, out string msiSubKey, out string affSubKey));
        reg.SeedValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiModeTweak.MsiSupportedValueName, 0);
        reg.SeedValue(RegistryHiveKind.LocalMachine, HagsTweak.GraphicsDriversPath, HagsTweak.HwSchModeValueName, 1);
        reg.SeedValue(RegistryHiveKind.LocalMachine, TelemetryTweak.NvCplClientPath, TelemetryTweak.OptInOrOutValueName, 1);

        var svc = new FakeServiceOperator();
        svc.SeedService(TelemetryTweak.TelemetryServiceName, state: "Running", startMode: "Auto");
        var tasks = new FakeScheduledTaskOperator(
        [
            new ScheduledTaskEntry(@"\NvTmRep_CrashReport", "NvTmRep_CrashReport", "Ready")
        ]);

        var drs = new FakeNvApiDrsClient();
        // Original baseline: FPS cap = 120, Low Latency = Off (unset), Power = Normal (unset), Cache = Default (unset)
        drs.SeedDword(NvApiDrsSettingIds.FrameRateLimiterV3, 120u);

        var spyFs = new SpyFileSystemOperator(new WindowsFileSystemOperator());
        var service = new SafeTweaksService(
            pci, reg, svc, tasks, drs, spyFs, _env, new FakePrivilegeChecker(isAdmin: true), new DiagnosticLogger());

        // First live apply -> Competitive Low Latency + 144 FPS cap
        var desired1 = SafeTweaksPresets.CompetitiveLowLatency() with { FrameRateLimitFps = 144 };
        SafeTweaksApplyResult apply1 = await service.ApplyTweaksAsync(desired1, isDryRun: false);

        Assert.False(apply1.WasDryRun);
        Assert.False(apply1.BlockedAdminRequired);
        Assert.Equal(0, apply1.ErrorsCount);
        Assert.True(apply1.RebootRecommended);
        Assert.NotNull(apply1.BaselineFilePath);
        Assert.True(File.Exists(apply1.BaselineFilePath));
        Assert.NotNull(apply1.SnapshotFilePath);
        Assert.True(File.Exists(apply1.SnapshotFilePath));
        Assert.NotNull(apply1.DrsBackupDirectory);
        Assert.True(File.Exists(Path.Combine(apply1.DrsBackupDirectory!, "nvdrsdb0.bin")));
        Assert.True(File.Exists(Path.Combine(apply1.DrsBackupDirectory!, "nvdrsdb1.bin")));

        string originalBaselineJson = File.ReadAllText(apply1.BaselineFilePath!);

        // Verify mutations took effect in fake providers
        Assert.Equal(1, reg.GetValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiModeTweak.MsiSupportedValueName));
        Assert.Equal(5, reg.GetValue(RegistryHiveKind.LocalMachine, MpoTweak.DwmRegistryPath, MpoTweak.OverlayTestModeValueName));
        Assert.Equal(2, reg.GetValue(RegistryHiveKind.LocalMachine, HagsTweak.GraphicsDriversPath, HagsTweak.HwSchModeValueName));
        Assert.Equal(0, reg.GetValue(RegistryHiveKind.LocalMachine, TelemetryTweak.NvCplClientPath, TelemetryTweak.OptInOrOutValueName));
        Assert.Equal(144u, drs.GetCurrentDword(NvApiDrsSettingIds.FrameRateLimiterV3));
        Assert.Equal(1u, drs.GetCurrentDword(NvApiDrsSettingIds.UltraLowLatencyCplState));

        // Second live apply with different settings must NOT overwrite tweaks_baseline.json
        var desired2 = SafeTweaksPresets.QuietAndStableLegacy() with { PowerManagementMode = PowerManagementOption.PreferMaximumPerformance };
        SafeTweaksApplyResult apply2 = await service.ApplyTweaksAsync(desired2, isDryRun: false);
        Assert.Equal(0, apply2.ErrorsCount);
        Assert.Equal(originalBaselineJson, File.ReadAllText(apply1.BaselineFilePath!));

        // Restore Baseline -> must restore exact original values, including DELETING OverlayTestMode (originally null) and restoring 120 FPS!
        SafeTweaksRestoreResult restore = await service.RestoreBaselineAsync(isDryRun: false);
        Assert.False(restore.BlockedAdminRequired);
        Assert.True(restore.UsedSavedBaseline);
        Assert.Equal(0, restore.ErrorsCount);
        Assert.True(restore.RebootRecommended);

        Assert.Equal(0, reg.GetValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiModeTweak.MsiSupportedValueName));
        Assert.Null(reg.GetValue(RegistryHiveKind.LocalMachine, affSubKey, MsiModeTweak.DevicePriorityValueName));
        Assert.Null(reg.GetValue(RegistryHiveKind.LocalMachine, MpoTweak.DwmRegistryPath, MpoTweak.OverlayTestModeValueName));
        Assert.Equal(1, reg.GetValue(RegistryHiveKind.LocalMachine, HagsTweak.GraphicsDriversPath, HagsTweak.HwSchModeValueName));
        Assert.Equal(1, reg.GetValue(RegistryHiveKind.LocalMachine, TelemetryTweak.NvCplClientPath, TelemetryTweak.OptInOrOutValueName));
        Assert.Equal(120u, drs.GetCurrentDword(NvApiDrsSettingIds.FrameRateLimiterV3));
        Assert.Null(drs.GetCurrentDword(NvApiDrsSettingIds.UltraLowLatencyCplState));
        Assert.Null(drs.GetCurrentDword(NvApiDrsSettingIds.PowerManagementMode));
        Assert.Null(drs.GetCurrentDword(NvApiDrsSettingIds.ShaderCacheMaxSize));
        Assert.Contains(TelemetryTweak.TelemetryServiceName, svc.StartedServices);
    }

    [Fact]
    public async Task LiveApply_WithoutAdministrator_IsBlockedWithZeroMutations()
    {
        var reg = new FakeRegistryOperator();
        var drs = new FakeNvApiDrsClient();
        var service = new SafeTweaksService(
            new FakePciDeviceEnumerator([]),
            reg,
            new FakeServiceOperator(),
            new FakeScheduledTaskOperator([]),
            drs,
            new WindowsFileSystemOperator(),
            _env,
            new FakePrivilegeChecker(isAdmin: false),
            new DiagnosticLogger());

        SafeTweaksApplyResult result = await service.ApplyTweaksAsync(
            SafeTweaksPresets.CompetitiveLowLatency(),
            isDryRun: false);

        Assert.True(result.BlockedAdminRequired);
        Assert.Empty(reg.WrittenDwords);
        Assert.Equal(0, drs.WriteCount);
    }

    [Fact]
    public void NativeNvApiDrsClient_ConstantsAndReadOnlyProbeAreSafe()
    {
        Assert.Equal(12320, NativeNvApiDrsClient.NvDrsSettingV1Size);
        Assert.Equal(0x00013020u, NativeNvApiDrsClient.NvDrsSettingVer1);

        // Strictly read-only availability and Base Profile read probe wrapped safely.
        using var client = new NativeNvApiDrsClient();
        NvApiDrsAvailability availability = client.ProbeAvailability();
        Assert.NotNull(availability);

        if (availability.IsAvailable)
        {
            IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> readResults =
                client.ReadBaseProfileDwordSettings(NvApiDrsSettingIds.AllTrackedIds);

            Assert.Equal(NvApiDrsSettingIds.AllTrackedIds.Count, readResults.Count);
            foreach ((uint settingId, NvApiDrsSettingReadResult res) in readResults)
            {
                Assert.NotEqual(-9, res.RawStatus);
                Assert.True(res.Succeeded, $"Setting 0x{settingId:X8} failed with RawStatus={res.RawStatus}: {res.ErrorMessage}");
            }
        }
    }
}

internal sealed class FakeNvApiDrsClient : INvApiDrsClient
{
    private readonly Dictionary<uint, uint> _baseProfile = new();
    public int WriteCount { get; private set; }

    public void SeedDword(uint settingId, uint value) => _baseProfile[settingId] = value;

    public uint? GetCurrentDword(uint settingId) =>
        _baseProfile.TryGetValue(settingId, out uint val) ? val : null;

    public NvApiDrsAvailability ProbeAvailability() =>
        new(true, "OK", "Mock NVAPI DRS ready.");

    public IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> ReadBaseProfileDwordSettings(IReadOnlyCollection<uint> settingIds)
    {
        var result = new Dictionary<uint, NvApiDrsSettingReadResult>(settingIds.Count);
        foreach (uint id in settingIds)
        {
            if (_baseProfile.TryGetValue(id, out uint val))
            {
                result[id] = new NvApiDrsSettingReadResult(true, false, val, val, 0, string.Empty);
            }
            else
            {
                result[id] = new NvApiDrsSettingReadResult(true, true, 0, 0, -160, string.Empty);
            }
        }

        return result;
    }

    public NvApiDrsOperationResult WriteBaseProfileDwordSettings(
        IReadOnlyDictionary<uint, uint> settingsToSet,
        IReadOnlyCollection<uint> settingsToRestoreDefault)
    {
        WriteCount++;
        foreach (uint id in settingsToRestoreDefault)
        {
            _baseProfile.Remove(id);
        }

        foreach ((uint id, uint val) in settingsToSet)
        {
            _baseProfile[id] = val;
        }

        return new NvApiDrsOperationResult(true, 0, "OK");
    }
}
