using NvForge.Core.Abstractions;
using NvForge.Core.Experimental.Tuning;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Tests.TestDoubles;
using Xunit;

namespace NvForge.Tests;

public sealed class StartupSafetyGuardTests : IDisposable
{
    private const string GpuPciId = "10DE:1C03:371A1458";
    private readonly string _tempRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public StartupSafetyGuardTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_StartupGuardTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _env = new SandboxEnvironmentPathProvider(_tempRoot);
        Directory.CreateDirectory(_env.LocalAppData);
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
    public async Task PendingCanaryLock_TripsSafetyFuse_ZeroHardwareWrites_DisablesTask()
    {
        var store = new StartupTuningStore(new WindowsFileSystemOperator(), _env, new DiagnosticLogger());
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        store.Save(CreateEnabledProfile(now.AddHours(-1)));
        store.WriteCanaryLock(now.AddMinutes(-5), GpuPciId);

        using var nvml = new GuardTestNvmlClient(GpuPciId, manualPolicy: true);
        var taskMgr = new FakeStartupTaskManager();
        var guard = CreateGuard(store, nvml, taskMgr, new FakeCrashEventReader([]), bypassPressed: false, isAdmin: true);

        StartupGuardResult result = await guard.ExecuteStartupAsync();

        Assert.Equal(StartupGuardOutcome.TrippedSafetyFuse, result.Outcome);
        Assert.Equal(StartupAutoResetReasons.PendingLockFound, result.ResetReason);
        Assert.Equal(0, nvml.PowerWriteCount);
        Assert.Equal(0, nvml.FanSpeedWriteCount);
        Assert.True(nvml.RestoreAutoCount > 0);
        Assert.False(store.HasCanaryLock());
        Assert.Equal(1, taskMgr.UnregisterCount);

        StartupTuningProfile reloaded = store.Load();
        Assert.False(reloaded.IsEnabled);
        Assert.Equal(StartupAutoResetReasons.PendingLockFound, reloaded.AutoResetReason);
    }

    [Theory]
    [InlineData(SystemCrashEventKind.BsodBugCheck, 1001, "Microsoft-Windows-WER-SystemErrorReporting", StartupAutoResetReasons.BsodDetected)]
    [InlineData(SystemCrashEventKind.UnexpectedShutdownKernelPower, 41, "Microsoft-Windows-Kernel-Power", StartupAutoResetReasons.DirtyShutdownDetected)]
    [InlineData(SystemCrashEventKind.GpuDriverTdr, 4101, "Display", StartupAutoResetReasons.GpuTdrDetected)]
    public async Task CrashEventAfterLastApplied_TripsSafetyFuseAndResetsToAuto(
        SystemCrashEventKind kind,
        int eventId,
        string provider,
        string expectedReason)
    {
        var lastApplied = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
        var store = new StartupTuningStore(new WindowsFileSystemOperator(), _env, new DiagnosticLogger());
        store.Save(CreateEnabledProfile(lastApplied));

        var crashEvent = new SystemCrashEventRecord(kind, eventId, provider, lastApplied.AddMinutes(30));
        using var nvml = new GuardTestNvmlClient(GpuPciId, manualPolicy: true);
        var taskMgr = new FakeStartupTaskManager();
        var guard = CreateGuard(store, nvml, taskMgr, new FakeCrashEventReader([crashEvent]), bypassPressed: false, isAdmin: true);

        StartupGuardResult result = await guard.ExecuteStartupAsync();

        Assert.Equal(StartupGuardOutcome.TrippedSafetyFuse, result.Outcome);
        Assert.Equal(expectedReason, result.ResetReason);
        Assert.Equal(0, nvml.PowerWriteCount);
        Assert.Equal(0, nvml.FanSpeedWriteCount);
        Assert.True(nvml.RestoreAutoCount > 0);
        Assert.Equal(1, taskMgr.UnregisterCount);
        Assert.False(store.Load().IsEnabled);
        Assert.Equal(expectedReason, store.Load().AutoResetReason);
    }

    [Fact]
    public async Task OldCrashEventBeforeLastApplied_DoesNotFalseTrip()
    {
        var lastApplied = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
        var store = new StartupTuningStore(new WindowsFileSystemOperator(), _env, new DiagnosticLogger());
        store.Save(CreateEnabledProfile(lastApplied, applyFanCurve: false));

        var oldBsod = new SystemCrashEventRecord(
            SystemCrashEventKind.BsodBugCheck,
            1001,
            "Microsoft-Windows-WER-SystemErrorReporting",
            lastApplied.AddDays(-2));

        using var nvml = new GuardTestNvmlClient(GpuPciId);
        var taskMgr = new FakeStartupTaskManager();
        var guard = CreateGuard(
            store, nvml, taskMgr, new FakeCrashEventReader([oldBsod]),
            bypassPressed: false, isAdmin: true,
            powerWindow: TimeSpan.Zero, fanWindow: TimeSpan.Zero);

        StartupGuardResult result = await guard.ExecuteStartupAsync();

        Assert.Equal(StartupGuardOutcome.AppliedPowerLimitOnlyReadyToExit, result.Outcome);
        Assert.Equal(1, nvml.PowerWriteCount);
        Assert.Equal(0, taskMgr.UnregisterCount);
        Assert.False(store.HasCanaryLock());
        Assert.True(store.Load().IsEnabled);
    }

    [Fact]
    public async Task GpuPciIdMismatch_TripsSafetyFuse()
    {
        var store = new StartupTuningStore(new WindowsFileSystemOperator(), _env, new DiagnosticLogger());
        store.Save(CreateEnabledProfile(DateTimeOffset.UtcNow.AddHours(-1), expectedPciId: "10DE:2786:00000000"));

        using var nvml = new GuardTestNvmlClient(GpuPciId);
        var taskMgr = new FakeStartupTaskManager();
        var guard = CreateGuard(store, nvml, taskMgr, new FakeCrashEventReader([]), bypassPressed: false, isAdmin: true);

        StartupGuardResult result = await guard.ExecuteStartupAsync();

        Assert.Equal(StartupGuardOutcome.TrippedSafetyFuse, result.Outcome);
        Assert.Equal(StartupAutoResetReasons.GpuChanged, result.ResetReason);
        Assert.Equal(0, nvml.PowerWriteCount);
        Assert.Equal(0, nvml.FanSpeedWriteCount);
        Assert.Equal(1, taskMgr.UnregisterCount);
    }

    [Fact]
    public async Task PowerLimitOutsideVbiosBounds_TripsSafetyFuse()
    {
        var store = new StartupTuningStore(new WindowsFileSystemOperator(), _env, new DiagnosticLogger());
        store.Save(CreateEnabledProfile(DateTimeOffset.UtcNow.AddHours(-1), targetWatts: 350));

        using var nvml = new GuardTestNvmlClient(GpuPciId); // max = 140 W
        var taskMgr = new FakeStartupTaskManager();
        var guard = CreateGuard(store, nvml, taskMgr, new FakeCrashEventReader([]), bypassPressed: false, isAdmin: true);

        StartupGuardResult result = await guard.ExecuteStartupAsync();

        Assert.Equal(StartupGuardOutcome.TrippedSafetyFuse, result.Outcome);
        Assert.Equal(StartupAutoResetReasons.PowerLimitOutOfBounds, result.ResetReason);
        Assert.Equal(0, nvml.PowerWriteCount);
    }

    [Fact]
    public async Task EmergencyKeyboardBypass_SkipsApplyAndKeepsProfileEnabled()
    {
        var store = new StartupTuningStore(new WindowsFileSystemOperator(), _env, new DiagnosticLogger());
        store.Save(CreateEnabledProfile(DateTimeOffset.UtcNow.AddHours(-1)));

        using var nvml = new GuardTestNvmlClient(GpuPciId);
        var taskMgr = new FakeStartupTaskManager();
        var guard = CreateGuard(store, nvml, taskMgr, new FakeCrashEventReader([]), bypassPressed: true, isAdmin: true);

        StartupGuardResult result = await guard.ExecuteStartupAsync();

        Assert.Equal(StartupGuardOutcome.SkippedByKeyboardBypass, result.Outcome);
        Assert.Equal(0, nvml.PowerWriteCount);
        Assert.Equal(0, nvml.FanSpeedWriteCount);
        Assert.Equal(0, taskMgr.UnregisterCount);
        Assert.True(store.Load().IsEnabled);
    }

    [Fact]
    public async Task CleanBoot_WithFanCurve_WritesCanaryAppliesAndClearsAfterStabilityWindow()
    {
        var store = new StartupTuningStore(new WindowsFileSystemOperator(), _env, new DiagnosticLogger());
        store.Save(CreateEnabledProfile(DateTimeOffset.UtcNow.AddHours(-1), targetWatts: 100, applyFanCurve: true));

        using var nvml = new GuardTestNvmlClient(GpuPciId);
        var taskMgr = new FakeStartupTaskManager();
        bool sawCanaryDuringPowerWrite = false;
        nvml.OnPowerWrite = () => sawCanaryDuringPowerWrite = store.HasCanaryLock();

        var guard = CreateGuard(
            store, nvml, taskMgr, new FakeCrashEventReader([]),
            bypassPressed: false, isAdmin: true,
            powerWindow: TimeSpan.FromMilliseconds(10),
            fanWindow: TimeSpan.FromMilliseconds(20));

        StartupGuardResult result = await guard.ExecuteStartupAsync();

        Assert.Equal(StartupGuardOutcome.AppliedAndRunningFanCurve, result.Outcome);
        Assert.True(sawCanaryDuringPowerWrite);
        Assert.Equal(1, nvml.PowerWriteCount);
        Assert.Equal(100_000u, nvml.LastPowerMw);
        Assert.True(nvml.FanSpeedWriteCount > 0);
        Assert.False(store.HasCanaryLock());
    }

    [Fact]
    public void SystemCrashEventReader_ParseWevtUtilXml_HandlesRealWindows10EventsAndFiltersOldOnes()
    {
        const string sampleXml = """
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Microsoft-Windows-WER-SystemErrorReporting' EventSourceName='BugCheck'/><EventID Qualifiers='16384'>1001</EventID><TimeCreated SystemTime='2026-12-25T10:05:00.0000000Z'/></System></Event>
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Microsoft-Windows-Kernel-Power'/><EventID>41</EventID><TimeCreated SystemTime='2026-12-25T10:04:00.0000000Z'/></System></Event>
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Display'/><EventID>4101</EventID><TimeCreated SystemTime='2026-12-25T10:03:00.0000000Z'/></System></Event>
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Microsoft-Windows-WER-SystemErrorReporting' EventSourceName='BugCheck'/><EventID>1001</EventID><TimeCreated SystemTime='2026-12-20T11:56:10.8073753Z'/></System></Event>
            """;

        var since = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        IReadOnlyList<SystemCrashEventRecord> parsed = SystemCrashEventReader.ParseWevtUtilXml(sampleXml, since);

        Assert.Equal(3, parsed.Count);
        Assert.Contains(parsed, e => e.Kind == SystemCrashEventKind.BsodBugCheck);
        Assert.Contains(parsed, e => e.Kind == SystemCrashEventKind.UnexpectedShutdownKernelPower);
        Assert.Contains(parsed, e => e.Kind == SystemCrashEventKind.GpuDriverTdr);

        Assert.Empty(SystemCrashEventReader.ParseWevtUtilXml("<broken", since));
    }

    private StartupSafetyGuard CreateGuard(
        StartupTuningStore store,
        GuardTestNvmlClient nvml,
        FakeStartupTaskManager taskMgr,
        ISystemCrashEventReader crashReader,
        bool bypassPressed,
        bool isAdmin,
        TimeSpan? powerWindow = null,
        TimeSpan? fanWindow = null)
    {
        var priv = new FakePrivilegeChecker(isAdmin);
        var logger = new DiagnosticLogger();
        var tuning = new GpuTuningService(nvml, priv, logger, pollInterval: TimeSpan.FromSeconds(30), env: _env);
        return new StartupSafetyGuard(
            store,
            tuning,
            taskMgr,
            crashReader,
            new FakeBypassChecker(bypassPressed),
            priv,
            logger,
            powerOnlyStabilityWindow: powerWindow ?? TimeSpan.Zero,
            fanCurveStabilityWindow: fanWindow ?? TimeSpan.Zero);
    }

    private static StartupTuningProfile CreateEnabledProfile(
        DateTimeOffset lastAppliedUtc,
        int targetWatts = 100,
        bool applyFanCurve = true,
        string expectedPciId = GpuPciId) =>
        new()
        {
            SchemaVersion = 1,
            IsEnabled = true,
            ApplyPowerLimit = true,
            TargetPowerLimitWatts = targetWatts,
            ApplyFanCurve = applyFanCurve,
            FanCurvePoints = FanCurveSafetyPolicy.GetDefaultCurvePoints(),
            HysteresisCelsius = 3,
            ExpectedGpuPciId = expectedPciId,
            LastAppliedUtc = lastAppliedUtc,
            AutoResetReason = null
        };

    private sealed class FakeBypassChecker(bool pressed) : IStartupKeyBypassChecker
    {
        public bool IsBypassKeyPressed() => pressed;
    }

    private sealed class FakeCrashEventReader(IReadOnlyList<SystemCrashEventRecord> events) : ISystemCrashEventReader
    {
        public Task<IReadOnlyList<SystemCrashEventRecord>> ReadCrashEventsSinceAsync(DateTimeOffset sinceUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult(events);
    }

    private sealed class FakeStartupTaskManager : IStartupTaskManager
    {
        public int UnregisterCount { get; private set; }
        public Task<StartupTaskOperationResult> RegisterStartupTaskAsync(string executablePath, bool isDryRun, CancellationToken cancellationToken = default) =>
            Task.FromResult(new StartupTaskOperationResult(true, isDryRun, false, string.Empty));
        public Task<StartupTaskOperationResult> UnregisterStartupTaskAsync(bool isDryRun, CancellationToken cancellationToken = default)
        {
            UnregisterCount++;
            return Task.FromResult(new StartupTaskOperationResult(true, isDryRun, false, string.Empty));
        }
        public Task<bool> IsTaskRegisteredAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class GuardTestNvmlClient(string pciId, bool manualPolicy = false) : INvmlClient
    {
        public int PowerWriteCount { get; private set; }
        public int FanSpeedWriteCount { get; private set; }
        public int RestoreAutoCount { get; private set; }
        public uint LastPowerMw { get; private set; }
        public Action? OnPowerWrite { get; set; }

        public NvmlAvailability ProbeAvailability() => new(true, "nvml.dll", string.Empty);

        public NvmlRawGpuSample ReadPrimaryGpuSample(uint deviceIndex = 0) =>
            new(true, string.Empty, 55, 25, 10, 1500, 4000, 40_000, 120_000, 35, 3, 16, 3, 16, 0);

        public NvmlRawTuningCapabilities ReadTuningCapabilities(uint deviceIndex = 0) =>
            new(
                Succeeded: true,
                ErrorMessage: string.Empty,
                CurrentPowerLimitMilliwatts: 120_000,
                DefaultPowerLimitMilliwatts: 120_000,
                MinPowerLimitMilliwatts: 60_000,
                MaxPowerLimitMilliwatts: 140_000,
                FanCount: 2,
                CurrentTemperatureC: 55,
                CurrentFanSpeedPercent: 35,
                FanControlPolicy: manualPolicy ? NvmlFanControlPolicy.Manual : NvmlFanControlPolicy.Auto,
                SlowdownTemperatureThresholdC: 83,
                ShutdownTemperatureThresholdC: 94,
                HasSetPowerLimitExport: true,
                HasSetFanSpeedExport: true,
                HasSetDefaultFanSpeedExport: true,
                PciDeviceId: pciId);

        public NvmlWriteResult SetPowerManagementLimit(uint limitMilliwatts, uint deviceIndex = 0)
        {
            OnPowerWrite?.Invoke();
            PowerWriteCount++;
            LastPowerMw = limitMilliwatts;
            return new(true, 0, false, false, string.Empty);
        }

        public NvmlWriteResult SetFanSpeedPercent(uint fanIndex, uint speedPercent, uint deviceIndex = 0)
        {
            FanSpeedWriteCount++;
            return new(true, 0, false, false, string.Empty);
        }

        public NvmlWriteResult SetDefaultFanSpeed(uint fanIndex, uint deviceIndex = 0)
        {
            RestoreAutoCount++;
            return new(true, 0, false, false, string.Empty);
        }

        public void Dispose() { }
    }
}
