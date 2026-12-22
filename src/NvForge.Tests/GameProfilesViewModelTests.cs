using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Tweaks;
using NvForge.Core.Tweaks.GameProfiles;
using NvForge.UI.ViewModels;
using Xunit;

namespace NvForge.Tests;

public sealed class GameProfilesViewModelTests : IDisposable
{
    private readonly string _tempRoot;

    public GameProfilesViewModelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_GameProfVmTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RapidSelectionSwitch_SlowStaleDrsResponseNeverOverwritesNewerGameControls()
    {
        var slowStarted = new ManualResetEventSlim(false);
        var releaseSlow = new ManualResetEventSlim(false);
        var slowFinished = new ManualResetEventSlim(false);

        var drs = new DelayedGameProfileDrsClient(
            slowExe: "slow_game.exe",
            slowStarted: slowStarted,
            releaseSlow: releaseSlow,
            slowFinished: slowFinished);

        drs.SeedGameProfile(
            "Slow Game",
            ["slow_game.exe"],
            isPredefined: false,
            [
                new NvApiDrsProfileSettingValue(NvApiDrsSettingIds.PowerManagementMode, NvApiDrsValueType.Dword, NvApiDrsSettingLocation.CurrentProfile, false, NvApiDrsSettingIds.PowerModeOptimal, null, string.Empty),
                new NvApiDrsProfileSettingValue(NvApiDrsSettingIds.FrameRateLimiterV3, NvApiDrsValueType.Dword, NvApiDrsSettingLocation.CurrentProfile, false, 60u, null, string.Empty),
                new NvApiDrsProfileSettingValue(NvApiDrsSettingIds.VSyncMode, NvApiDrsValueType.Dword, NvApiDrsSettingLocation.CurrentProfile, false, NvApiDrsSettingIds.VSyncModeForceOn, null, string.Empty)
            ]);

        drs.SeedGameProfile(
            "Fast Game",
            ["fast_game.exe"],
            isPredefined: false,
            [
                new NvApiDrsProfileSettingValue(NvApiDrsSettingIds.PowerManagementMode, NvApiDrsValueType.Dword, NvApiDrsSettingLocation.CurrentProfile, false, NvApiDrsSettingIds.PowerModePreferMax, null, string.Empty),
                new NvApiDrsProfileSettingValue(NvApiDrsSettingIds.FrameRateLimiterV3, NvApiDrsValueType.Dword, NvApiDrsSettingLocation.CurrentProfile, false, 144u, null, string.Empty),
                new NvApiDrsProfileSettingValue(NvApiDrsSettingIds.VSyncMode, NvApiDrsValueType.Dword, NvApiDrsSettingLocation.CurrentProfile, false, NvApiDrsSettingIds.VSyncModeForceOff, null, string.Empty)
            ]);

        var env = new SandboxEnvironmentPathProvider(_tempRoot);
        var fs = new WindowsFileSystemOperator();
        var logger = new DiagnosticLogger();
        var discovery = new GameDiscoveryService(new FakeRegistryOperator(), fs, env, logger);
        var snapshot = new TweakSnapshotService(fs, env, logger);
        var profileService = new GameProfileService(drs, snapshot, logger);
        var localization = CreateRepoLocalizationService();

        using var vm = new GameProfilesViewModel(discovery, profileService, fs, localization, logger);

        var gameA = new GameListItemViewModel(
            new DiscoveredGame { Name = "Slow Game", ExecutableName = "slow_game.exe", Source = GameSource.Custom },
            localization);
        var gameB = new GameListItemViewModel(
            new DiscoveredGame { Name = "Fast Game", ExecutableName = "fast_game.exe", Source = GameSource.Custom },
            localization);

        // Select slow game first and wait until its DRS read is actively in flight on the worker thread.
        vm.SelectedGame = gameA;
        Assert.True(slowStarted.Wait(TimeSpan.FromSeconds(5)), "Slow game DRS inspection did not start in time.");

        // Rapidly switch to fast game while slow game's DRS query is still blocked.
        vm.SelectedGame = gameB;

        // Wait for fast game's inspection to finish populating controls.
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline &&
               (vm.SelectedPowerManagement != GamePowerManagementOption.PreferMaximumPerformance ||
                vm.TargetFpsLimitText != "144" ||
                vm.IsBusy))
        {
            await Task.Delay(15);
        }

        Assert.Equal(GamePowerManagementOption.PreferMaximumPerformance, vm.SelectedPowerManagement);
        Assert.Equal(GameFrameRateLimitMode.CustomCap, vm.SelectedFrameRateMode);
        Assert.Equal("144", vm.TargetFpsLimitText);
        Assert.Equal(GameVSyncOption.ForceOff, vm.SelectedVSync);

        // Now release slow game's delayed DRS call and allow any continuations to run.
        releaseSlow.Set();
        Assert.True(slowFinished.Wait(TimeSpan.FromSeconds(5)));
        await Task.Delay(100);

        // Game B's settings must remain completely intact (no cross-game overwrite from Game A).
        Assert.Same(gameB, vm.SelectedGame);
        Assert.Equal(GamePowerManagementOption.PreferMaximumPerformance, vm.SelectedPowerManagement);
        Assert.Equal(GameFrameRateLimitMode.CustomCap, vm.SelectedFrameRateMode);
        Assert.Equal("144", vm.TargetFpsLimitText);
        Assert.Equal(GameVSyncOption.ForceOff, vm.SelectedVSync);
        Assert.False(vm.IsBusy);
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

        throw new DirectoryNotFoundException("Unable to locate repository root containing NvForge.sln.");
    }

    private sealed class DelayedGameProfileDrsClient(
        string slowExe,
        ManualResetEventSlim slowStarted,
        ManualResetEventSlim releaseSlow,
        ManualResetEventSlim slowFinished) : INvApiDrsClient
    {
        private readonly FakeNvApiDrsClient _inner = new();

        public void SeedGameProfile(
            string profileName,
            IReadOnlyCollection<string> executables,
            bool isPredefined,
            IReadOnlyCollection<NvApiDrsProfileSettingValue> settings) =>
            _inner.SeedGameProfile(profileName, executables, isPredefined, settings);

        public NvApiDrsAvailability ProbeAvailability() => _inner.ProbeAvailability();

        public IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> ReadBaseProfileDwordSettings(IReadOnlyCollection<uint> settingIds) =>
            _inner.ReadBaseProfileDwordSettings(settingIds);

        public NvApiDrsOperationResult WriteBaseProfileDwordSettings(
            IReadOnlyDictionary<uint, uint> settingsToSet,
            IReadOnlyCollection<uint> settingsToRestoreDefault) =>
            _inner.WriteBaseProfileDwordSettings(settingsToSet, settingsToRestoreDefault);

        public NvApiDrsProfileSnapshot ReadProfileByApplication(string executableName, IReadOnlyCollection<uint> settingIdsToQuery)
        {
            if (string.Equals(executableName, slowExe, StringComparison.OrdinalIgnoreCase))
            {
                slowStarted.Set();
                releaseSlow.Wait(TimeSpan.FromSeconds(5));
                try
                {
                    return _inner.ReadProfileByApplication(executableName, settingIdsToQuery);
                }
                finally
                {
                    slowFinished.Set();
                }
            }

            return _inner.ReadProfileByApplication(executableName, settingIdsToQuery);
        }

        public NvApiDrsProfileSnapshot ReadProfileByName(string profileName, IReadOnlyCollection<uint> settingIdsToQuery) =>
            _inner.ReadProfileByName(profileName, settingIdsToQuery);

        public IReadOnlyDictionary<string, NvApiDrsAppProfileSummary> QueryApplicationProfileSummaries(
            IReadOnlyCollection<string> executableNames,
            IReadOnlyCollection<uint> trackedSettingIds) =>
            _inner.QueryApplicationProfileSummaries(executableNames, trackedSettingIds);

        public IReadOnlyList<string> EnumerateProfileNames(int maxCount = 5000) =>
            _inner.EnumerateProfileNames(maxCount);

        public NvApiDrsOperationResult WriteProfileSettings(NvApiDrsProfileWriteRequest request) =>
            _inner.WriteProfileSettings(request);

        public NvApiDrsOperationResult ResetProfileToGlobal(
            string executableName,
            string? profileName,
            IReadOnlyCollection<uint> settingIdsToDelete) =>
            _inner.ResetProfileToGlobal(executableName, profileName, settingIdsToDelete);
    }
}
