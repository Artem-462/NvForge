using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Tweaks;
using NvForge.Core.Tweaks.GameProfiles;
using NvForge.Tests.TestDoubles;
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
    public async Task LiveApplyAndRestoreBaseline_CreatesBaselineDrsBackupsAndRestoresExactPriorState()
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
    public async Task RestoreBaseline_WhenBaselineMissing_PreservesMsiModeAndResetsOnlyCustomPriority()
    {
        var pci = new FakePciDeviceEnumerator(
        [
            new PciDisplayDeviceInfo(NvidiaInstanceId, "NVIDIA GeForce RTX 4070", "Display", "NVIDIA", "OK")
        ]);
        var reg = new FakeRegistryOperator();
        Assert.True(MsiModeSafetyPolicy.TryBuildValidatedRegistryPaths(NvidiaInstanceId, out string msiSubKey, out string affSubKey));
        reg.SeedValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiModeTweak.MsiSupportedValueName, 1);
        reg.SeedValue(RegistryHiveKind.LocalMachine, affSubKey, MsiModeTweak.DevicePriorityValueName, (int)MsiDevicePriority.High);

        var logger = new DiagnosticLogger();
        var service = new SafeTweaksService(
            pci,
            reg,
            new FakeServiceOperator(),
            new FakeScheduledTaskOperator([]),
            new FakeNvApiDrsClient(),
            new WindowsFileSystemOperator(),
            _env,
            new FakePrivilegeChecker(isAdmin: true),
            logger);

        SafeTweaksRestoreResult restore = await service.RestoreBaselineAsync(isDryRun: false);

        Assert.False(restore.UsedSavedBaseline);
        Assert.Equal(0, restore.ErrorsCount);
        Assert.Equal(1, reg.GetValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiModeTweak.MsiSupportedValueName));
        Assert.DoesNotContain(
            reg.WrittenDwords,
            w => w.ValueName == MsiModeTweak.MsiSupportedValueName && w.Value == 0);
        Assert.Null(reg.GetValue(RegistryHiveKind.LocalMachine, affSubKey, MsiModeTweak.DevicePriorityValueName));
        Assert.Contains(logger.Entries, e => e.Message.Contains("preserving current GPU MSI Mode", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("{ not valid json")]
    [InlineData("""{"SchemaVersion": 0}""")]
    public async Task RestoreBaseline_WhenBaselineCorrupted_PreservesMsiModeInsteadOfDisablingIt(string badBaselineJson)
    {
        Directory.CreateDirectory(_env.NvForgeBackupsDirectory);
        File.WriteAllText(Path.Combine(_env.NvForgeBackupsDirectory, TweakSnapshotService.BaselineFileName), badBaselineJson);

        var pci = new FakePciDeviceEnumerator(
        [
            new PciDisplayDeviceInfo(NvidiaInstanceId, "NVIDIA GeForce RTX 5080", "Display", "NVIDIA", "OK")
        ]);
        var reg = new FakeRegistryOperator();
        Assert.True(MsiModeSafetyPolicy.TryBuildValidatedRegistryPaths(NvidiaInstanceId, out string msiSubKey, out _));
        reg.SeedValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiModeTweak.MsiSupportedValueName, 1);

        var logger = new DiagnosticLogger();
        var service = new SafeTweaksService(
            pci,
            reg,
            new FakeServiceOperator(),
            new FakeScheduledTaskOperator([]),
            new FakeNvApiDrsClient(),
            new WindowsFileSystemOperator(),
            _env,
            new FakePrivilegeChecker(isAdmin: true),
            logger);

        SafeTweaksRestoreResult restore = await service.RestoreBaselineAsync(isDryRun: false);

        Assert.False(restore.UsedSavedBaseline);
        Assert.Equal(0, restore.ErrorsCount);
        Assert.Equal(1, reg.GetValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiModeTweak.MsiSupportedValueName));
        Assert.DoesNotContain(
            reg.WrittenDwords,
            w => w.ValueName == MsiModeTweak.MsiSupportedValueName && w.Value == 0);
        Assert.Contains(logger.Entries, e => e.Message.Contains("corrupted or unreadable", StringComparison.OrdinalIgnoreCase));

        SafeTweaksDesiredConfig preset = SafeTweaksPresets.WindowsAndNvidiaDefaultsForState(null, GpuArchitecture.AdaLovelace);
        Assert.True(preset.EnableMsiMode);
    }

    [Fact]
    public void NativeNvApiDrsClient_ConstantsAndReadOnlyProbeAreSafe()
    {
        Assert.Equal(12320, NativeNvApiDrsClient.NvDrsSettingV1Size);
        Assert.Equal(0x00013020u, NativeNvApiDrsClient.NvDrsSettingVer1);
        Assert.Equal(4116, NativeNvApiDrsClient.NvDrsProfileV1Size);
        Assert.Equal(0x00011014u, NativeNvApiDrsClient.NvDrsProfileVer1);
        Assert.Equal(16396, NativeNvApiDrsClient.NvDrsApplicationV3Size);
        Assert.Equal(0x0003400Cu, NativeNvApiDrsClient.NvDrsApplicationVer3);

        // Live read probe against nvapi64.dll if present on the machine.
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

    [Fact]
    public void DriverProfileAndGameProfile_LowLatencyGracefullyDegradesOnDriverReturningMinus160()
    {
        var logger = new DiagnosticLogger();

        // Driver reports auxiliary IDs 0x0005F543 / 0x10835000 unsupported (like driver 582.78).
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

        // Driver advertises supported, then returns -160 on write; retry fallback drops auxiliary IDs.
        var drsRetry = new AuxiliaryRejectingDrsClient(advertiseUnsupported: false);
        var globalServiceRetry = new DriverProfileTweakService(drsRetry, logger);
        (_, bool retryOk, string retryErr) = globalServiceRetry.Apply(
            new SafeTweaksDesiredConfig { LowLatencyMode = LowLatencyModeOption.Ultra, FrameRateLimitFps = 144 },
            isDryRun: false);

        Assert.True(retryOk, retryErr);
        Assert.Equal(1u, drsRetry.BaseWritten[NvApiDrsSettingIds.MaxPreRenderedFrames]);
        Assert.Equal(144u, drsRetry.BaseWritten[NvApiDrsSettingIds.FrameRateLimiterV3]);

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
    public async Task TelemetryTweak_TreatsAbsentServiceAndTasksAsNoOpAndReportsFailuresOnInstalledService()
    {
        var reg = new FakeRegistryOperator();
        var absentSvc = new FakeServiceOperator();
        var emptyTasks = new FakeScheduledTaskOperator([]);
        var tweak = new TelemetryTweak(reg, absentSvc, emptyTasks, new DiagnosticLogger());

        bool changed = await tweak.ApplyAsync(disableTelemetry: true, isDryRun: false);
        Assert.True(changed);
        Assert.Equal(0, reg.GetValue(RegistryHiveKind.LocalMachine, TelemetryTweak.NvCplClientPath, TelemetryTweak.OptInOrOutValueName));

        var failingSvc = new FailingTelemetryServiceOperator();
        var failingTweak = new TelemetryTweak(new FakeRegistryOperator(), failingSvc, emptyTasks, new DiagnosticLogger());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failingTweak.ApplyAsync(disableTelemetry: true, isDryRun: false));
    }

    [Fact]
    public void HagsTweak_DefaultsToEnabledOnWin11AndDisabledOnWin10WhenValueAbsent()
    {
        var emptyReg = new FakeRegistryOperator();
        var hagsWin11 = new HagsTweak(emptyReg, new DiagnosticLogger(), osBuildProvider: () => 22631);
        var hagsWin10 = new HagsTweak(emptyReg, new DiagnosticLogger(), osBuildProvider: () => 19045);
        Assert.True(hagsWin11.Inspect().IsEnabled);
        Assert.False(hagsWin10.Inspect().IsEnabled);
        Assert.False(hagsWin11.Apply(enableHags: true, isDryRun: false));
    }

    [Fact]
    public void NativeNvApiDrsClient_DoubleDisposeAndPostDisposeCallsReturnCleanly()
    {
        var drs = new NativeNvApiDrsClient();
        drs.Dispose();
        drs.Dispose();

        NvApiDrsAvailability drsAvail = drs.ProbeAvailability();
        Assert.False(drsAvail.IsAvailable);
        Assert.Equal("Disposed", drsAvail.StatusCode);
        Assert.False(drs.IsSettingIdSupported(0x1057EB71u));
        Assert.False(drs.WriteBaseProfileDwordSettings(new Dictionary<uint, uint>(), []).Succeeded);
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
}

internal sealed class FakeNvApiDrsClient : INvApiDrsClient
{
    private readonly Dictionary<uint, uint> _baseProfile = new();
    private readonly Dictionary<string, FakeGameProfile> _profilesByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _appToProfileName = new(StringComparer.OrdinalIgnoreCase);

    public int WriteCount { get; private set; }
    public int ProfileWriteCount { get; private set; }
    public int ProfileResetCount { get; private set; }
    public NvApiDrsProfileWriteRequest? LastWriteRequest { get; private set; }
    public Action? OnBeforeProfileMutate { get; set; }

    public void SeedDword(uint settingId, uint value) => _baseProfile[settingId] = value;

    public uint? GetCurrentDword(uint settingId) =>
        _baseProfile.TryGetValue(settingId, out uint val) ? val : null;

    public void SeedGameProfile(
        string profileName,
        IReadOnlyCollection<string> executables,
        bool isPredefined,
        IReadOnlyCollection<NvApiDrsProfileSettingValue> settings)
    {
        var profile = new FakeGameProfile(profileName, isPredefined);
        foreach (string exe in executables)
        {
            string norm = exe.ToLowerInvariant();
            profile.Applications.Add(norm);
            _appToProfileName[norm] = profileName;
        }

        foreach (NvApiDrsProfileSettingValue setting in settings)
        {
            profile.Settings[setting.SettingId] = setting;
        }

        _profilesByName[profileName] = profile;
    }

    public NvApiDrsProfileSettingValue? GetProfileSetting(string executableName, uint settingId)
    {
        string norm = executableName.ToLowerInvariant();
        if (!_appToProfileName.TryGetValue(norm, out string? profileName) ||
            !_profilesByName.TryGetValue(profileName, out FakeGameProfile? profile))
        {
            return null;
        }

        return profile.Settings.TryGetValue(settingId, out NvApiDrsProfileSettingValue? val) ? val : null;
    }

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

    public NvApiDrsProfileSnapshot ReadProfileByApplication(string executableName, IReadOnlyCollection<uint> settingIdsToQuery)
    {
        string norm = executableName.ToLowerInvariant();
        if (!_appToProfileName.TryGetValue(norm, out string? profileName) ||
            !_profilesByName.TryGetValue(profileName, out FakeGameProfile? profile))
        {
            return new NvApiDrsProfileSnapshot(
                false, string.Empty, false, Array.Empty<string>(),
                new Dictionary<uint, NvApiDrsProfileSettingValue>(), -166, string.Empty);
        }

        return BuildSnapshot(profile);
    }

    public NvApiDrsProfileSnapshot ReadProfileByName(string profileName, IReadOnlyCollection<uint> settingIdsToQuery)
    {
        if (!_profilesByName.TryGetValue(profileName, out FakeGameProfile? profile))
        {
            return new NvApiDrsProfileSnapshot(
                false, string.Empty, false, Array.Empty<string>(),
                new Dictionary<uint, NvApiDrsProfileSettingValue>(), -163, string.Empty);
        }

        return BuildSnapshot(profile);
    }

    public IReadOnlyDictionary<string, NvApiDrsAppProfileSummary> QueryApplicationProfileSummaries(
        IReadOnlyCollection<string> executableNames,
        IReadOnlyCollection<uint> trackedSettingIds)
    {
        var trackedSet = trackedSettingIds.Count > 0 ? new HashSet<uint>(trackedSettingIds) : null;
        var map = new Dictionary<string, NvApiDrsAppProfileSummary>(StringComparer.OrdinalIgnoreCase);

        foreach (string exe in executableNames)
        {
            string norm = exe.ToLowerInvariant();
            if (!_appToProfileName.TryGetValue(norm, out string? profileName) ||
                !_profilesByName.TryGetValue(profileName, out FakeGameProfile? profile))
            {
                map[norm] = new NvApiDrsAppProfileSummary(norm, false, string.Empty, false, false, 0);
                continue;
            }

            int overrideCount = profile.Settings.Values.Count(s => s.IsUserOverride && (trackedSet is null || trackedSet.Contains(s.SettingId)));
            map[norm] = new NvApiDrsAppProfileSummary(norm, true, profile.Name, profile.IsPredefined, overrideCount > 0, overrideCount);
        }

        return map;
    }

    public IReadOnlyList<string> EnumerateProfileNames(int maxCount = 5000) =>
        _profilesByName.Keys.Take(maxCount).ToList();

    public NvApiDrsOperationResult WriteProfileSettings(NvApiDrsProfileWriteRequest request)
    {
        OnBeforeProfileMutate?.Invoke();
        ProfileWriteCount++;
        LastWriteRequest = request;

        string normExe = request.ExecutableName.ToLowerInvariant();
        FakeGameProfile? profile = null;

        if (_appToProfileName.TryGetValue(normExe, out string? existingName))
        {
            _profilesByName.TryGetValue(existingName, out profile);
        }

        if (profile is null && !string.IsNullOrWhiteSpace(request.ProfileName))
        {
            _profilesByName.TryGetValue(request.ProfileName, out profile);
        }

        if (profile is null)
        {
            if (!request.CreateProfileIfMissing)
            {
                return new NvApiDrsOperationResult(false, -163, "Profile not found.");
            }

            string newName = string.IsNullOrWhiteSpace(request.ProfileName)
                ? Path.GetFileNameWithoutExtension(normExe)
                : request.ProfileName;
            profile = new FakeGameProfile(newName, isPredefined: false);
            _profilesByName[newName] = profile;
        }

        if (!profile.Applications.Contains(normExe))
        {
            profile.Applications.Add(normExe);
            _appToProfileName[normExe] = profile.Name;
        }

        foreach (string extra in request.AdditionalExecutables)
        {
            string normExtra = extra.ToLowerInvariant();
            if (!profile.Applications.Contains(normExtra))
            {
                profile.Applications.Add(normExtra);
                _appToProfileName[normExtra] = profile.Name;
            }
        }

        foreach (uint delId in request.SettingsToDelete)
        {
            profile.Settings.Remove(delId);
        }

        foreach ((uint id, uint val) in request.DwordSettingsToSet)
        {
            profile.Settings[id] = new NvApiDrsProfileSettingValue(
                id,
                NvApiDrsValueType.Dword,
                NvApiDrsSettingLocation.CurrentProfile,
                IsPredefined: false,
                val,
                BinaryValue: null,
                string.Empty);
        }

        foreach ((uint id, byte[] bytes) in request.BinarySettingsToSet)
        {
            profile.Settings[id] = new NvApiDrsProfileSettingValue(
                id,
                NvApiDrsValueType.Binary,
                NvApiDrsSettingLocation.CurrentProfile,
                IsPredefined: false,
                0,
                bytes.ToArray(),
                string.Empty);
        }

        return new NvApiDrsOperationResult(true, 0, "OK");
    }

    public NvApiDrsOperationResult ResetProfileToGlobal(
        string executableName,
        string? profileName,
        IReadOnlyCollection<uint> settingIdsToDelete)
    {
        OnBeforeProfileMutate?.Invoke();
        ProfileResetCount++;

        string normExe = executableName.ToLowerInvariant();
        FakeGameProfile? profile = null;
        if (_appToProfileName.TryGetValue(normExe, out string? mapped))
        {
            _profilesByName.TryGetValue(mapped, out profile);
        }
        else if (!string.IsNullOrWhiteSpace(profileName))
        {
            _profilesByName.TryGetValue(profileName, out profile);
        }

        if (profile is null)
        {
            return new NvApiDrsOperationResult(true, 0, "No profile found.");
        }

        if (profile.IsPredefined)
        {
            foreach (uint key in profile.Settings.Where(kv => !kv.Value.IsPredefined).Select(kv => kv.Key).ToList())
            {
                profile.Settings.Remove(key);
            }
        }
        else
        {
            profile.Settings.Clear();
        }

        return new NvApiDrsOperationResult(true, 0, "Reset OK");
    }

    private static NvApiDrsProfileSnapshot BuildSnapshot(FakeGameProfile profile) =>
        new(
            Found: true,
            ProfileName: profile.Name,
            IsPredefined: profile.IsPredefined,
            Applications: profile.Applications.ToList(),
            Settings: new Dictionary<uint, NvApiDrsProfileSettingValue>(profile.Settings),
            RawStatus: 0,
            ErrorMessage: string.Empty);

    private sealed class FakeGameProfile(string name, bool isPredefined)
    {
        public string Name { get; } = name;
        public bool IsPredefined { get; } = isPredefined;
        public List<string> Applications { get; } = [];
        public Dictionary<uint, NvApiDrsProfileSettingValue> Settings { get; } = new();
    }
}
