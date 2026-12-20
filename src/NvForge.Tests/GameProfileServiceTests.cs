using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Tweaks;
using NvForge.Core.Tweaks.GameProfiles;
using Xunit;

namespace NvForge.Tests;

public sealed class GameProfileServiceTests : IDisposable
{
    private readonly string _sandboxRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public GameProfileServiceTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_GameProfileTests_{Guid.NewGuid():N}");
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

    private void SeedFakeDrsBinaries()
    {
        string drsDir = Path.Combine(_env.ProgramData, "NVIDIA Corporation", "Drs");
        Directory.CreateDirectory(drsDir);
        File.WriteAllBytes(Path.Combine(drsDir, "nvdrsdb0.bin"), [0xAA, 0xBB]);
        File.WriteAllBytes(Path.Combine(drsDir, "nvdrsdb1.bin"), [0xCC, 0xDD]);
    }

    [Fact]
    public void DryRunMode_ApplyResetAndImportNip_MakeZeroDrsMutationsAndZeroBackupWrites()
    {
        SeedFakeDrsBinaries();
        var drs = new FakeNvApiDrsClient();
        drs.SeedGameProfile(
            "Cyberpunk 2077",
            ["cyberpunk2077.exe"],
            isPredefined: true,
            [
                new NvApiDrsProfileSettingValue(
                    NvApiDrsSettingIds.PowerManagementMode,
                    NvApiDrsValueType.Dword,
                    NvApiDrsSettingLocation.CurrentProfile,
                    IsPredefined: false,
                    NvApiDrsSettingIds.PowerModePreferMax,
                    null,
                    string.Empty)
            ]);

        var spyFs = new SpyFileSystemOperator(new WindowsFileSystemOperator());
        var snapshots = new TweakSnapshotService(spyFs, _env, new DiagnosticLogger());
        var logger = new DiagnosticLogger();
        var service = new GameProfileService(drs, snapshots, logger);
        var game = new DiscoveredGame { Name = "Cyberpunk 2077", ExecutableName = "cyberpunk2077.exe", Source = GameSource.Steam };

        var desired = new GameProfileDesiredSettings
        {
            PowerManagement = GamePowerManagementOption.InheritGlobal,
            FrameRateLimitFps = 144,
            LowLatency = GameLowLatencyOption.Ultra,
            AnisotropicFiltering = GameAnisotropicFilteringOption.X16,
            VSync = GameVSyncOption.FastSync,
            ResizableBar = GameResizableBarOption.Enabled
        };

        GameProfileApplyResult applyResult = service.ApplyGameProfile(game, desired, isDryRun: true);
        Assert.True(applyResult.WasDryRun);
        Assert.True(applyResult.Succeeded);
        Assert.Equal(0, drs.ProfileWriteCount);
        Assert.Empty(spyFs.WrittenFiles);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[DRY-RUN]", StringComparison.Ordinal));

        GameProfileResetResult resetResult = service.ResetGameProfile(game, isDryRun: true);
        Assert.True(resetResult.WasDryRun);
        Assert.Equal(0, drs.ProfileResetCount);

        var nipDoc = new NipProfileDocument(
            "Custom Game",
            ["customgame.exe"],
            [new NipProfileSettingEntry("Frame Rate Limiter V3", NvApiDrsSettingIds.FrameRateLimiterV3, 120u, null, NvApiDrsValueType.Dword)]);

        NipImportResult importResult = service.ImportNipProfiles([nipDoc], isDryRun: true);
        Assert.True(importResult.WasDryRun);
        Assert.True(importResult.Succeeded);
        Assert.Equal(0, drs.ProfileWriteCount);
        Assert.False(Directory.Exists(_env.NvForgeBackupsDirectory));
    }

    [Fact]
    public void LiveApply_BacksUpDrsFirstAndWritesExactSettingIdsIncludingAnisoVSyncAndReBar()
    {
        SeedFakeDrsBinaries();
        string? backupDirSeenBeforeMutate = null;
        var drs = new FakeNvApiDrsClient
        {
            OnBeforeProfileMutate = () =>
            {
                if (Directory.Exists(_env.NvForgeBackupsDirectory))
                {
                    backupDirSeenBeforeMutate = Directory.GetDirectories(_env.NvForgeBackupsDirectory, "drs_*").FirstOrDefault();
                }
            }
        };

        var snapshots = new TweakSnapshotService(new WindowsFileSystemOperator(), _env, new DiagnosticLogger());
        var service = new GameProfileService(drs, snapshots, new DiagnosticLogger());
        var game = new DiscoveredGame { Name = "My Game", ExecutableName = "mygame.exe", Source = GameSource.Custom };

        var desired = new GameProfileDesiredSettings
        {
            PowerManagement = GamePowerManagementOption.PreferMaximumPerformance,
            FrameRateLimitFps = 141,
            LowLatency = GameLowLatencyOption.Ultra,
            AnisotropicFiltering = GameAnisotropicFilteringOption.X16,
            VSync = GameVSyncOption.FastSync,
            ResizableBar = GameResizableBarOption.Enabled
        };

        GameProfileApplyResult result = service.ApplyGameProfile(game, desired, isDryRun: false);
        Assert.False(result.WasDryRun);
        Assert.True(result.Succeeded);
        Assert.Equal(1, drs.ProfileWriteCount);
        Assert.NotNull(result.DrsBackupDirectory);
        Assert.NotNull(backupDirSeenBeforeMutate);
        Assert.True(File.Exists(Path.Combine(backupDirSeenBeforeMutate!, "nvdrsdb0.bin")));
        Assert.True(File.Exists(Path.Combine(backupDirSeenBeforeMutate!, "nvdrsdb1.bin")));

        Assert.Equal(NvApiDrsSettingIds.PowerModePreferMax, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.PowerManagementMode)?.DwordValue);
        Assert.Equal(141u, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.FrameRateLimiterV3)?.DwordValue);
        Assert.Equal(2u, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.UltraLowLatencyCplState)?.DwordValue);
        Assert.Equal(1u, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.UltraLowLatencyEnabled)?.DwordValue);
        Assert.Equal(1u, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.MaxPreRenderedFrames)?.DwordValue);
        Assert.Equal(NvApiDrsSettingIds.AnisoSelectorUser, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.AnisoModeSelector)?.DwordValue);
        Assert.Equal(NvApiDrsSettingIds.AnisoLevel16x, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.AnisoModeLevel)?.DwordValue);
        Assert.Equal(NvApiDrsSettingIds.VSyncModeFastSync, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.VSyncMode)?.DwordValue);
        Assert.Equal(NvApiDrsSettingIds.VSyncTearControlDisable, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.VSyncTearControl)?.DwordValue);
        Assert.Equal(NvApiDrsSettingIds.RbarEnabled, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.RbarFeature)?.DwordValue);
        Assert.Equal(NvApiDrsSettingIds.RbarEnabled, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.RbarOptions)?.DwordValue);
        Assert.Equal(NvApiDrsSettingIds.RbarSizeLimitDefaultBytes, drs.GetProfileSetting("mygame.exe", NvApiDrsSettingIds.RbarSizeLimit)?.BinaryValue);
    }

    [Fact]
    public void InheritGlobal_DeletesUserOverridesWithoutTouchingPredefinedDefaults()
    {
        SeedFakeDrsBinaries();
        var drs = new FakeNvApiDrsClient();
        drs.SeedGameProfile(
            "Predefined Title",
            ["predef.exe"],
            isPredefined: true,
            [
                // User override on Power -> must be deleted when set to InheritGlobal
                new NvApiDrsProfileSettingValue(
                    NvApiDrsSettingIds.PowerManagementMode,
                    NvApiDrsValueType.Dword,
                    NvApiDrsSettingLocation.CurrentProfile,
                    IsPredefined: false,
                    NvApiDrsSettingIds.PowerModePreferMax,
                    null,
                    string.Empty),
                // Predefined driver default on rBAR -> must NOT be deleted when left as InheritGlobal
                new NvApiDrsProfileSettingValue(
                    NvApiDrsSettingIds.RbarFeature,
                    NvApiDrsValueType.Dword,
                    NvApiDrsSettingLocation.CurrentProfile,
                    IsPredefined: true,
                    NvApiDrsSettingIds.RbarEnabled,
                    null,
                    string.Empty)
            ]);

        var snapshots = new TweakSnapshotService(new WindowsFileSystemOperator(), _env, new DiagnosticLogger());
        var service = new GameProfileService(drs, snapshots, new DiagnosticLogger());
        var game = new DiscoveredGame { Name = "Predefined Title", ExecutableName = "predef.exe", Source = GameSource.Steam };

        GameProfileApplyResult res = service.ApplyGameProfile(game, new GameProfileDesiredSettings(), isDryRun: false);
        Assert.True(res.Succeeded);
        Assert.Equal(0, res.SettingsSetCount);
        Assert.Equal(1, res.SettingsDeletedCount);
        Assert.Null(drs.GetProfileSetting("predef.exe", NvApiDrsSettingIds.PowerManagementMode));
        Assert.NotNull(drs.GetProfileSetting("predef.exe", NvApiDrsSettingIds.RbarFeature));
    }

    [Fact]
    public void ReadOnlyNativeNvApiSmokeCheck_ProfileLookupAndEnumerateAreSafe()
    {
        // Strictly read-only smoke probe wrapped defensively.
        using var client = new NativeNvApiDrsClient();
        NvApiDrsAvailability availability = client.ProbeAvailability();
        Assert.NotNull(availability);

        if (!availability.IsAvailable)
        {
            return;
        }

        NvApiDrsProfileSnapshot cp = client.ReadProfileByApplication("cyberpunk2077.exe", NvApiDrsSettingIds.AllGameProfileTrackedIds);
        Assert.NotEqual(-9, cp.RawStatus);

        NvApiDrsProfileSnapshot missing = client.ReadProfileByApplication("nvforge_nonexistent_probe_999.exe", NvApiDrsSettingIds.AllGameProfileTrackedIds);
        Assert.False(missing.Found);
        Assert.NotEqual(-9, missing.RawStatus);

        IReadOnlyDictionary<string, NvApiDrsAppProfileSummary> summaries =
            client.QueryApplicationProfileSummaries(["cyberpunk2077.exe", "nvforge_nonexistent_probe_999.exe"], NvApiDrsSettingIds.AllGameProfileTrackedIds);
        Assert.Equal(2, summaries.Count);

        IReadOnlyList<string> profileNames = client.EnumerateProfileNames(maxCount: 5);
        Assert.NotNull(profileNames);
    }
}
