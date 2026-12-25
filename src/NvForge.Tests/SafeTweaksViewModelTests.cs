using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Tweaks;
using NvForge.Core.Tweaks.GameProfiles;
using NvForge.Tests.TestDoubles;
using NvForge.UI.ViewModels;
using Xunit;

namespace NvForge.Tests;

public sealed class SafeTweaksViewModelTests : IDisposable
{
    private const string NvidiaInstanceId = @"PCI\VEN_10DE&DEV_2786&SUBSYS_51111462&REV_A1\4&1A2B3C4D&0&0008";
    private readonly string _sandboxRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public SafeTweaksViewModelTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_SafeTweaksVmTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
        _env = new SandboxEnvironmentPathProvider(_sandboxRoot);
        Directory.CreateDirectory(_env.LocalAppData);
        Directory.CreateDirectory(_env.ProgramData);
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
    public async Task RefreshStateAndPresets_UpdatesDisplaysAndArchitectureAwareHagsHint()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");

        var pci = new FakePciDeviceEnumerator([new PciDisplayDeviceInfo(NvidiaInstanceId, "NVIDIA GeForce RTX 4070", "Display", "NVIDIA", "OK")]);
        var reg = new FakeRegistryOperator();
        var drs = new FakeNvApiDrsClient();
        SafeTweaksViewModel vm = CreateViewModel(pci, reg, new FakeServiceOperator(), new FakeScheduledTaskOperator([]), drs, loc, isAdmin: true);

        vm.UpdateGpuContext(new GpuInfo { IsDetected = true, IsNvidia = true, Name = "NVIDIA GeForce RTX 4070", Architecture = GpuArchitecture.AdaLovelace });
        Assert.True(vm.HasHagsArchitectureHint);
        Assert.Contains("Frame Generation", vm.HagsArchitectureHint, StringComparison.OrdinalIgnoreCase);

        vm.UpdateGpuContext(new GpuInfo { IsDetected = true, IsNvidia = true, Name = "NVIDIA GeForce RTX 3070", Architecture = GpuArchitecture.Ampere });
        Assert.Contains("Reflex", vm.HagsArchitectureHint, StringComparison.OrdinalIgnoreCase);

        vm.UpdateGpuContext(new GpuInfo { IsDetected = true, IsNvidia = true, Name = "NVIDIA GeForce GTX 1060 6GB", Architecture = GpuArchitecture.Pascal });
        Assert.Contains("582.xx", vm.HagsArchitectureHint, StringComparison.OrdinalIgnoreCase);

        vm.UpdateGpuContext(null);
        Assert.False(vm.HasHagsArchitectureHint);

        await vm.RefreshStateCommand.ExecuteAsync(null);
        Assert.True(vm.IsNvApiAvailable);
        Assert.True(vm.HasNvidiaMsiDevices);

        vm.LoadQuietLegacyPresetCommand.Execute(null);
        Assert.Contains("Quiet & Cool (Daily Driver)", vm.StatusMessage, StringComparison.Ordinal);
        Assert.False(vm.TargetEnableHags);
        Assert.Equal(ShaderCacheSizeOption.Size10Gb, vm.SelectedShaderCacheSize);

        vm.SetFpsChipCommand.Execute("141");
        Assert.Equal("141", vm.TargetFpsLimitText);
        Assert.True(vm.IsFpsChip141);
    }

    [Fact]
    public async Task ApplyTweaks_IsolatedFailureSurfacesLocalizedErrorGuidanceAndReLocalizes()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");

        var pci = new FakePciDeviceEnumerator([new PciDisplayDeviceInfo(NvidiaInstanceId, "NVIDIA GeForce RTX 4070", "Display", "NVIDIA", "OK")]);
        var reg = new FakeRegistryOperator();
        var failingDrs = new FailingWriteDrsClient(rawStatus: -160, message: "NvAPI_DRS_SetSetting(0x1057EB71 = 0x00000001) failed (-160).");
        SafeTweaksViewModel vm = CreateViewModel(pci, reg, new FakeServiceOperator(), new FakeScheduledTaskOperator([]), failingDrs, loc, isAdmin: true);

        await vm.RefreshStateCommand.ExecuteAsync(null);
        vm.IsDryRunMode = false;
        vm.TargetDisableMpo = true;
        vm.SelectedPowerManagement = PowerManagementOption.PreferMaximumPerformance;

        await vm.ApplyTweaksCommand.ExecuteAsync(null);

        Assert.True(vm.HasStatusMessage);
        Assert.True(vm.IsStatusError);
        // MPO still succeeded even though NVAPI DRS failed.
        Assert.Equal(5, reg.GetValue(RegistryHiveKind.LocalMachine, MpoTweak.DwmRegistryPath, MpoTweak.OverlayTestModeValueName));
        Assert.Contains("NVIDIA Global Driver Profile", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("-160", vm.StatusMessage, StringComparison.Ordinal);

        loc.SetLanguage("ru");
        vm.RefreshLocalizedTexts();
        Assert.Contains("Глобальный профиль драйвера NVIDIA", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("Драйвер NVIDIA отклонил", vm.StatusMessage, StringComparison.Ordinal);

        loc.SetLanguage("uk");
        vm.RefreshLocalizedTexts();
        Assert.Contains("Глобальний профіль драйвера NVIDIA", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("Драйвер NVIDIA відхилив", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyTweaks_InvalidFpsShowsValidationErrorWithoutCallingService()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");
        var drs = new FakeNvApiDrsClient();
        SafeTweaksViewModel vm = CreateViewModel(
            new FakePciDeviceEnumerator([]),
            new FakeRegistryOperator(),
            new FakeServiceOperator(),
            new FakeScheduledTaskOperator([]),
            drs,
            loc,
            isAdmin: true);

        vm.TargetFpsLimitText = "9999";
        await vm.ApplyTweaksCommand.ExecuteAsync(null);

        Assert.True(vm.HasStatusMessage);
        Assert.True(vm.IsStatusError);
        Assert.Equal(0, drs.WriteCount);
    }

    [Fact]
    public async Task DuplicateOverlappingScans_RunOnlyOnceWhileBusy()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        var tcs = new TaskCompletionSource<IReadOnlyList<PciDisplayDeviceInfo>>();
        var gatedPci = new GatedPciEnumerator(tcs.Task);
        SafeTweaksViewModel vm = CreateViewModel(
            gatedPci,
            new FakeRegistryOperator(),
            new FakeServiceOperator(),
            new FakeScheduledTaskOperator([]),
            new FakeNvApiDrsClient(),
            loc,
            isAdmin: true);

        Task first = vm.InitializeReadOnlyIfNeededCommand.ExecuteAsync(null);
        Task second = vm.RefreshStateCommand.ExecuteAsync(null);
        Task third = vm.InitializeReadOnlyIfNeededCommand.ExecuteAsync(null);

        tcs.SetResult([new PciDisplayDeviceInfo(NvidiaInstanceId, "NVIDIA GeForce RTX 4070", "Display", "NVIDIA", "OK")]);
        await Task.WhenAll(first, second, third);

        Assert.Equal(1, gatedPci.CallCount);
    }

    private sealed class GatedPciEnumerator(Task<IReadOnlyList<PciDisplayDeviceInfo>> pending) : IPciDeviceEnumerator
    {
        public int CallCount { get; private set; }
        public Task<IReadOnlyList<PciDisplayDeviceInfo>> EnumerateDisplayDevicesAsync(CancellationToken cancellationToken = default)
        {
            CallCount++;
            return pending;
        }
    }

    private SafeTweaksViewModel CreateViewModel(
        IPciDeviceEnumerator pci,
        IRegistryOperator reg,
        IServiceOperator svc,
        IScheduledTaskOperator tasks,
        INvApiDrsClient drs,
        ILocalizationService loc,
        bool isAdmin)
    {
        var fs = new WindowsFileSystemOperator();
        var logger = new DiagnosticLogger();
        var tweaksService = new SafeTweaksService(pci, reg, svc, tasks, drs, fs, _env, new FakePrivilegeChecker(isAdmin), logger);
        var snapshotService = new TweakSnapshotService(fs, _env, logger);
        var discoveryService = new GameDiscoveryService(reg, fs, _env, logger);
        var profileService = new GameProfileService(drs, snapshotService, logger);
        var gameProfilesVm = new GameProfilesViewModel(discoveryService, profileService, fs, loc, logger);
        return new SafeTweaksViewModel(tweaksService, gameProfilesVm, loc, logger);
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

    private sealed class FailingWriteDrsClient(int rawStatus, string message) : INvApiDrsClient
    {
        public NvApiDrsAvailability ProbeAvailability() => new(true, "OK", "Ready");
        public IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> ReadBaseProfileDwordSettings(IReadOnlyCollection<uint> settingIds) =>
            settingIds.ToDictionary(id => id, _ => new NvApiDrsSettingReadResult(true, true, 0, 0, -160, string.Empty));
        public NvApiDrsOperationResult WriteBaseProfileDwordSettings(IReadOnlyDictionary<uint, uint> settingsToSet, IReadOnlyCollection<uint> settingsToRestoreDefault) =>
            new(false, rawStatus, message);
        public NvApiDrsProfileSnapshot ReadProfileByApplication(string executableName, IReadOnlyCollection<uint> settingIdsToQuery) =>
            new(false, string.Empty, false, [], new Dictionary<uint, NvApiDrsProfileSettingValue>(), -166, string.Empty);
        public NvApiDrsProfileSnapshot ReadProfileByName(string profileName, IReadOnlyCollection<uint> settingIdsToQuery) =>
            new(false, string.Empty, false, [], new Dictionary<uint, NvApiDrsProfileSettingValue>(), -163, string.Empty);
        public IReadOnlyDictionary<string, NvApiDrsAppProfileSummary> QueryApplicationProfileSummaries(IReadOnlyCollection<string> executableNames, IReadOnlyCollection<uint> trackedSettingIds) =>
            new Dictionary<string, NvApiDrsAppProfileSummary>();
        public IReadOnlyList<string> EnumerateProfileNames(int maxCount = 5000) => [];
        public NvApiDrsOperationResult WriteProfileSettings(NvApiDrsProfileWriteRequest request) => new(false, rawStatus, message);
        public NvApiDrsOperationResult ResetProfileToGlobal(string executableName, string? profileName, IReadOnlyCollection<uint> settingIdsToDelete) => new(true, 0, "OK");
    }
}
