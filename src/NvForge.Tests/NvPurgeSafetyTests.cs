using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using NvForge.Tests.TestDoubles;
using Xunit;

namespace NvForge.Tests;

public sealed class NvPurgeSafetyTests : IDisposable
{
    private readonly string _sandboxRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public NvPurgeSafetyTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_PurgeTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
        _env = new SandboxEnvironmentPathProvider(_sandboxRoot);
        Directory.CreateDirectory(_env.ProgramFiles);
        Directory.CreateDirectory(_env.ProgramFilesX86);
        Directory.CreateDirectory(_env.ProgramData);
        Directory.CreateDirectory(_env.LocalAppData);
        Directory.CreateDirectory(_env.SystemDriveRoot);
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
    public async Task ScanPurgePlanAsync_RejectsNonNvidiaAndInboxDrivers_KeepsVerifiedNvidiaOemInf()
    {
        var pnp = new FakePnpDriverEnumerator(
        [
            new PnpDriverPackageInfo("oem1.inf", "Intel Corporation", "Intel(R) UHD Graphics 770", "DISPLAY", "31.0.101.5000", "Intel", "PCI\\VEN_8086"),
            new PnpDriverPackageInfo("oem2.inf", "Advanced Micro Devices, Inc.", "AMD Radeon Graphics", "DISPLAY", "31.0.22000.1", "AMD", "PCI\\VEN_1002"),
            new PnpDriverPackageInfo("oem3.inf", "Realtek", "Realtek High Definition Audio", "MEDIA", "6.0.9500.1", "Realtek", "HDAUDIO\\FUNC_01"),
            new PnpDriverPackageInfo("oem4.inf", "Microsoft", "Microsoft Basic Display Adapter", "DISPLAY", "10.0.26100.1", "Microsoft", "ROOT\\BASICDISPLAY"),
            new PnpDriverPackageInfo("display.inf", "NVIDIA", "NVIDIA GeForce RTX 4070", "DISPLAY", "32.0.15.6636", "NVIDIA", "PCI\\VEN_10DE"),
            new PnpDriverPackageInfo("nv_dispi.inf", "NVIDIA", "NVIDIA GeForce RTX 4070", "DISPLAY", "32.0.15.6636", "NVIDIA", "PCI\\VEN_10DE"),
            new PnpDriverPackageInfo("oem5.inf", "NVIDIA", "NVIDIA Virtual Network", "NET", "1.0.0.1", "NVIDIA", "ROOT\\NVNET"),
            new PnpDriverPackageInfo("oem10.inf", "NVIDIA", "NVIDIA GeForce RTX 4070", "DISPLAY", "32.0.15.6636", "NVIDIA", "PCI\\VEN_10DE&DEV_2786"),
            new PnpDriverPackageInfo("oem11.inf", "NVIDIA", "NVIDIA High Definition Audio", "MEDIA", "1.4.2.6", "NVIDIA", "HDAUDIO\\FUNC_01&VEN_10DE"),
            new PnpDriverPackageInfo("oem12.inf", "NVIDIA", "NVIDIA USB Type-C Port Policy Controller", "USB", "1.52.831.832", "NVIDIA", "PCI\\VEN_10DE&DEV_1AD9"),
            new PnpDriverPackageInfo("oem13.inf", "NVIDIA", "NVIDIA Platform Controllers and Framework", "SYSTEM", "32.0.15.6636", "NVIDIA", "ACPI\\NVDA0820")
        ]);

        var service = CreateService(pnpEnumerator: pnp);
        NvPurgePlan plan = await service.ScanPurgePlanAsync();

        string[] discoveredInfs = plan.DriverPackages.Select(d => d.InfName).ToArray();
        Assert.Equal(["oem10.inf", "oem11.inf", "oem12.inf", "oem13.inf"], discoveredInfs);
    }

    [Theory]
    [InlineData("oem10.inf & calc.exe")]
    [InlineData("oem10.inf|whoami")]
    [InlineData("oem10.inf;del C:\\test")]
    [InlineData("\"oem10.inf\"")]
    [InlineData("..\\oem10.inf")]
    [InlineData("oem10.inf\ncalc.exe")]
    [InlineData("display.inf")]
    public async Task ExecutePurgeAsync_RejectsCommandInjectionAndInboxInfNames(string maliciousInf)
    {
        var cmdRunner = new FakeCommandRunner();
        var service = CreateService(
            commandRunner: cmdRunner,
            bootMode: WindowsBootMode.SafeMode,
            isAdmin: true);

        var tamperedPlan = new NvPurgePlan(
            DateTime.UtcNow,
            WindowsBootMode.SafeMode,
            true,
            new WindowsUpdateDriverPolicyStatus(false, 1, null, false, string.Empty),
            [new PurgeDriverPackageItem(maliciousInf, "Injected", "DISPLAY", "1.0", "NVIDIA", "NVIDIA")],
            Array.Empty<PurgeServiceItem>(),
            Array.Empty<PurgeScheduledTaskItem>(),
            Array.Empty<PurgeDirectoryItem>(),
            Array.Empty<PurgeRegistryRootItem>());

        var options = new NvPurgeExecutionOptions
        {
            IsDryRun = false,
            CreateRestorePoint = false,
            ExportRegistrySnapshot = false,
            PauseWindowsUpdateDrivers = false
        };

        NvPurgeExecutionResult result = await service.ExecutePurgeAsync(tamperedPlan, options);

        Assert.Equal(1, result.RejectedUnsafeItems);
        Assert.Equal(0, result.DriverPackagesRemoved);
        Assert.Empty(cmdRunner.Invocations);
    }

    [Theory]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\NVIDIA\..\Windows")]
    [InlineData(@"\\server\share\NVIDIA")]
    public async Task ExecutePurgeAsync_RejectsNonAllowlistedAndTraversalDirectories(string unsafePath)
    {
        var spyFs = new SpyFileSystemOperator(new WindowsFileSystemOperator());
        var service = CreateService(
            fileSystem: spyFs,
            bootMode: WindowsBootMode.SafeMode,
            isAdmin: true);

        var tamperedPlan = new NvPurgePlan(
            DateTime.UtcNow,
            WindowsBootMode.SafeMode,
            true,
            new WindowsUpdateDriverPolicyStatus(false, 1, null, false, string.Empty),
            Array.Empty<PurgeDriverPackageItem>(),
            Array.Empty<PurgeServiceItem>(),
            Array.Empty<PurgeScheduledTaskItem>(),
            [new PurgeDirectoryItem(unsafePath, 10, 1024, "1.0 KB", true)],
            Array.Empty<PurgeRegistryRootItem>());

        var options = new NvPurgeExecutionOptions
        {
            IsDryRun = false,
            CreateRestorePoint = false,
            ExportRegistrySnapshot = false,
            PauseWindowsUpdateDrivers = false
        };

        NvPurgeExecutionResult result = await service.ExecutePurgeAsync(tamperedPlan, options);

        Assert.Equal(1, result.RejectedUnsafeItems);
        Assert.Equal(0, result.DirectoriesProcessed);
        Assert.Empty(spyFs.CleanedDirectories);
    }

    [Fact]
    public async Task ExecutePurgeAsync_RejectsNonAllowlistedServicesTasksAndRegistryRoots()
    {
        var svcOp = new FakeServiceOperator();
        var taskOp = new FakeScheduledTaskOperator([]);
        var regOp = new FakeRegistryOperator();
        var service = CreateService(
            serviceOperator: svcOp,
            taskOperator: taskOp,
            registryOperator: regOp,
            bootMode: WindowsBootMode.SafeMode,
            isAdmin: true);

        var tamperedPlan = new NvPurgePlan(
            DateTime.UtcNow,
            WindowsBootMode.SafeMode,
            true,
            new WindowsUpdateDriverPolicyStatus(false, 1, null, false, string.Empty),
            Array.Empty<PurgeDriverPackageItem>(),
            [
                new PurgeServiceItem("WinDefend", "Windows Defender", "Running", "Auto"),
                new PurgeServiceItem("Spooler", "Print Spooler", "Running", "Auto"),
                new PurgeServiceItem("RpcSs", "RPC", "Running", "Auto")
            ],
            [
                new PurgeScheduledTaskItem(@"\Microsoft\Windows\UpdateOrchestrator\Schedule Scan", "Schedule Scan", "Ready"),
                new PurgeScheduledTaskItem(@"\NVIDIA\..\Microsoft\Evil", "Evil", "Ready")
            ],
            Array.Empty<PurgeDirectoryItem>(),
            [
                new PurgeRegistryRootItem(RegistryHiveKind.LocalMachine, @"SYSTEM", @"HKLM\SYSTEM", true),
                new PurgeRegistryRootItem(RegistryHiveKind.LocalMachine, @"SOFTWARE\Microsoft", @"HKLM\SOFTWARE\Microsoft", true)
            ]);

        var options = new NvPurgeExecutionOptions
        {
            IsDryRun = false,
            CreateRestorePoint = false,
            ExportRegistrySnapshot = false,
            PauseWindowsUpdateDrivers = false
        };

        NvPurgeExecutionResult result = await service.ExecutePurgeAsync(tamperedPlan, options);

        Assert.Equal(7, result.RejectedUnsafeItems);
        Assert.Empty(svcOp.StoppedServices);
        Assert.Empty(svcOp.DeletedServices);
        Assert.Empty(taskOp.DeletedTasks);
        Assert.Empty(regOp.DeletedTrees);
    }

    [Fact]
    public async Task ExecutePurgeAsync_NormalBootWithoutOverride_IsBlockedWithZeroMutations()
    {
        var cmdRunner = new FakeCommandRunner();
        var svcOp = new FakeServiceOperator();
        var regOp = new FakeRegistryOperator();
        var rpProvider = new FakeRestorePointProvider();
        var service = CreateService(
            serviceOperator: svcOp,
            registryOperator: regOp,
            commandRunner: cmdRunner,
            restorePointProvider: rpProvider,
            bootMode: WindowsBootMode.Normal,
            isAdmin: true);

        NvPurgePlan plan = CreateValidSandboxPlan(regOp, svcOp);
        var options = new NvPurgeExecutionOptions
        {
            IsDryRun = false,
            UnlockNormalModeOverride = false
        };

        NvPurgeExecutionResult result = await service.ExecutePurgeAsync(plan, options);

        Assert.True(result.Blocked);
        Assert.Equal(PurgeBlockReason.NormalBootModeBlocked, result.BlockReason);
        Assert.Equal(0, rpProvider.CallCount);
        Assert.Empty(cmdRunner.Invocations);
        Assert.Empty(svcOp.DeletedServices);
        Assert.Empty(regOp.DeletedTrees);
    }

    [Fact]
    public async Task ExecutePurgeAsync_SafeModeWithoutAdmin_IsBlockedWithZeroMutations()
    {
        var cmdRunner = new FakeCommandRunner();
        var service = CreateService(
            commandRunner: cmdRunner,
            bootMode: WindowsBootMode.SafeMode,
            isAdmin: false);

        NvPurgePlan plan = CreateValidSandboxPlan(new FakeRegistryOperator(), new FakeServiceOperator());
        var options = new NvPurgeExecutionOptions { IsDryRun = false };

        NvPurgeExecutionResult result = await service.ExecutePurgeAsync(plan, options);

        Assert.True(result.Blocked);
        Assert.Equal(PurgeBlockReason.AdministratorRequired, result.BlockReason);
        Assert.Empty(cmdRunner.Invocations);
    }

    [Fact]
    public async Task ExecutePurgeAsync_DryRunInNormalBootNonAdmin_SucceedsWithZeroMutations()
    {
        var cmdRunner = new FakeCommandRunner();
        var svcOp = new FakeServiceOperator();
        var taskOp = new FakeScheduledTaskOperator([]);
        var regOp = new FakeRegistryOperator();
        var rpProvider = new FakeRestorePointProvider();
        var spyFs = new SpyFileSystemOperator(new WindowsFileSystemOperator());
        var logger = new DiagnosticLogger();

        var service = CreateService(
            serviceOperator: svcOp,
            taskOperator: taskOp,
            registryOperator: regOp,
            fileSystem: spyFs,
            commandRunner: cmdRunner,
            restorePointProvider: rpProvider,
            bootMode: WindowsBootMode.Normal,
            isAdmin: false,
            logger: logger);

        NvPurgePlan plan = CreateValidSandboxPlan(regOp, svcOp);
        var options = new NvPurgeExecutionOptions { IsDryRun = true };

        NvPurgeExecutionResult result = await service.ExecutePurgeAsync(plan, options);

        Assert.False(result.Blocked);
        Assert.True(result.WasDryRun);
        Assert.False(result.RebootRecommended);
        Assert.Equal(0, rpProvider.CallCount);
        Assert.Empty(cmdRunner.Invocations);
        Assert.Empty(svcOp.StoppedServices);
        Assert.Empty(svcOp.DeletedServices);
        Assert.Empty(taskOp.DeletedTasks);
        Assert.Empty(regOp.DeletedTrees);
        Assert.Empty(regOp.WrittenDwords);
        Assert.Empty(spyFs.CleanedDirectories);
        Assert.Empty(spyFs.WrittenFiles);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[DRY-RUN]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecutePurgeAsync_SafeModeWithAdmin_ExecutesAll7StepsInDeterministicOrder()
    {
        var trace = new List<string>();
        var rpProvider = new FakeRestorePointProvider(() => trace.Add("1:RestorePoint"));
        var spyFs = new SpyFileSystemOperator(new WindowsFileSystemOperator(), path =>
        {
            if (path.Contains("nvpurge_snapshot_", StringComparison.OrdinalIgnoreCase))
            {
                trace.Add("2:Snapshot");
            }
        }, cleanedPath => trace.Add($"6:DeleteDir:{Path.GetFileName(cleanedPath)}"));

        var regOp = new FakeRegistryOperator(
            onSetDword: (hive, key, val, data) => trace.Add($"3:PauseWU:{val}={data}"),
            onDeleteTree: (hive, key) => trace.Add($"7:DeleteReg:{hive}\\{key}"));

        var svcOp = new FakeServiceOperator(
            onStop: s => trace.Add($"4a:StopSvc:{s}"),
            onDelete: s => trace.Add($"4a:DeleteSvc:{s}"));

        var taskOp = new FakeScheduledTaskOperator(
            [new ScheduledTaskEntry(@"\NvTmRep_CrashReport", "NvTmRep_CrashReport", "Ready")],
            onDelete: t => trace.Add($"4b:DeleteTask:{t}"));

        var cmdRunner = new FakeCommandRunner(onRun: (exe, args) =>
            trace.Add($"5:Cmd:{exe} {string.Join(' ', args)}"));

        string nvLocalDir = Path.Combine(_env.LocalAppData, "NVIDIA");
        Directory.CreateDirectory(nvLocalDir);
        File.WriteAllText(Path.Combine(nvLocalDir, "cache.bin"), "abc");

        var service = CreateService(
            serviceOperator: svcOp,
            taskOperator: taskOp,
            registryOperator: regOp,
            fileSystem: spyFs,
            commandRunner: cmdRunner,
            restorePointProvider: rpProvider,
            bootMode: WindowsBootMode.SafeMode,
            isAdmin: true);

        NvPurgePlan plan = CreateValidSandboxPlan(regOp, svcOp, nvLocalDir);
        var options = new NvPurgeExecutionOptions { IsDryRun = false };

        NvPurgeExecutionResult result = await service.ExecutePurgeAsync(plan, options);

        Assert.False(result.Blocked);
        Assert.True(result.RebootRecommended);
        Assert.True(result.RestorePointCreated);
        Assert.True(result.WindowsUpdatePaused);
        Assert.Equal(1, result.ServicesDeleted);
        Assert.Equal(1, result.TasksDeleted);
        Assert.Equal(1, result.DriverPackagesRemoved);
        Assert.Equal(1, result.DirectoriesProcessed);
        Assert.Equal(1, result.RegistryKeysDeleted);

        Assert.Equal(
        [
            "1:RestorePoint",
            "2:Snapshot",
            "3:PauseWU:SearchOrderConfig=0",
            "4a:StopSvc:NVDisplay.ContainerLocalSystem",
            "4a:DeleteSvc:NVDisplay.ContainerLocalSystem",
            "4b:DeleteTask:\\NvTmRep_CrashReport",
            $"5:Cmd:{WindowsSystemPaths.PnpUtil} /delete-driver oem10.inf /uninstall /force",
            "6:DeleteDir:NVIDIA",
            "7:DeleteReg:LocalMachine\\SOFTWARE\\NVIDIA Corporation"
        ], trace);
    }

    [Fact]
    public async Task ExecutePurgeAsync_NormalBootWithOverrideAndAdmin_IsAllowed()
    {
        var cmdRunner = new FakeCommandRunner();
        var service = CreateService(
            commandRunner: cmdRunner,
            bootMode: WindowsBootMode.Normal,
            isAdmin: true);

        NvPurgePlan plan = CreateValidSandboxPlan(new FakeRegistryOperator(), new FakeServiceOperator());
        var options = new NvPurgeExecutionOptions
        {
            IsDryRun = false,
            UnlockNormalModeOverride = true,
            CreateRestorePoint = false,
            ExportRegistrySnapshot = false,
            PauseWindowsUpdateDrivers = false
        };

        NvPurgeExecutionResult result = await service.ExecutePurgeAsync(plan, options);

        Assert.False(result.Blocked);
        Assert.Equal(1, result.DriverPackagesRemoved);
        Assert.Single(cmdRunner.Invocations);
    }

    [Fact]
    public async Task WindowsUpdatePolicyBackupAndRestore_WorksForDryRunAndLive()
    {
        var regOp = new FakeRegistryOperator();
        regOp.SeedValue(RegistryHiveKind.LocalMachine, NvPurgeService.DriverSearchingRegistryPath, NvPurgeService.SearchOrderConfigValueName, 1);

        var service = CreateService(
            registryOperator: regOp,
            bootMode: WindowsBootMode.SafeMode,
            isAdmin: true);

        NvPurgePlan plan = new(
            DateTime.UtcNow,
            WindowsBootMode.SafeMode,
            true,
            service.GetWindowsUpdateDriverPolicyStatus(),
            Array.Empty<PurgeDriverPackageItem>(),
            Array.Empty<PurgeServiceItem>(),
            Array.Empty<PurgeScheduledTaskItem>(),
            Array.Empty<PurgeDirectoryItem>(),
            Array.Empty<PurgeRegistryRootItem>());

        await service.ExecutePurgeAsync(plan, new NvPurgeExecutionOptions
        {
            IsDryRun = false,
            CreateRestorePoint = false,
            ExportRegistrySnapshot = false,
            PauseWindowsUpdateDrivers = true,
            RemoveServices = false,
            RemoveScheduledTasks = false,
            RemoveDriverPackages = false,
            RemoveDirectories = false,
            RemoveRegistryKeys = false
        });

        Assert.Equal(0, regOp.GetValue(RegistryHiveKind.LocalMachine, NvPurgeService.DriverSearchingRegistryPath, NvPurgeService.SearchOrderConfigValueName));
        Assert.True(service.GetWindowsUpdateDriverPolicyStatus().IsPaused);

        // Dry-Run restore must not mutate registry.
        bool dryOk = await service.RestoreWindowsUpdateDriverPolicyAsync(isDryRun: true);
        Assert.True(dryOk);
        Assert.Equal(0, regOp.GetValue(RegistryHiveKind.LocalMachine, NvPurgeService.DriverSearchingRegistryPath, NvPurgeService.SearchOrderConfigValueName));

        // Live restore reverts to original value 1.
        bool liveOk = await service.RestoreWindowsUpdateDriverPolicyAsync(isDryRun: false);
        Assert.True(liveOk);
        Assert.Equal(1, regOp.GetValue(RegistryHiveKind.LocalMachine, NvPurgeService.DriverSearchingRegistryPath, NvPurgeService.SearchOrderConfigValueName));
        Assert.False(service.GetWindowsUpdateDriverPolicyStatus().IsPaused);
    }

    [Fact]
    public async Task ExecutePurgeAsync_PnpUtilExitCode3010_TreatedAsSuccessWithRebootRequired()
    {
        var logger = new DiagnosticLogger();
        var cmdRunner = new FakeCommandRunner(resultFactory: (exe, args) =>
        {
            if (string.Equals(exe, WindowsSystemPaths.PnpUtil, StringComparison.OrdinalIgnoreCase) &&
                args.Contains("/delete-driver"))
            {
                return new CommandExecutionResult(NvPurgeService.PnpUtilRebootRequiredExitCode, "Reboot required", string.Empty);
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        var service = CreateService(
            commandRunner: cmdRunner,
            bootMode: WindowsBootMode.SafeMode,
            isAdmin: true,
            logger: logger);

        NvPurgePlan plan = CreateValidSandboxPlan(new FakeRegistryOperator(), new FakeServiceOperator());
        var options = new NvPurgeExecutionOptions
        {
            IsDryRun = false,
            CreateRestorePoint = false,
            ExportRegistrySnapshot = false,
            PauseWindowsUpdateDrivers = false,
            RemoveServices = false,
            RemoveScheduledTasks = false,
            RemoveDriverPackages = true,
            RemoveDirectories = false,
            RemoveRegistryKeys = false
        };

        NvPurgeExecutionResult result = await service.ExecutePurgeAsync(plan, options);

        Assert.False(result.Blocked);
        Assert.Equal(0, result.ErrorsCount);
        Assert.Equal(1, result.DriverPackagesRemoved);
        Assert.Equal(1, result.DriverPackagesPendingReboot);
        Assert.True(result.RebootRecommended);
        Assert.Contains(logger.Entries, e => e.Message.Contains("3010", StringComparison.Ordinal));
    }

    [Fact]
    public void ParsePnpUtilEnumDriversOutput_ParsesEnglishAndLocalizedRussianDriverStoreEntries()
    {
        const string sampleOutput = """
            Microsoft PnP Utility

            Published Name:     oem14.inf
            Original Name:      nv_dispi.inf
            Provider Name:      NVIDIA
            Class Name:         Display adapters
            Class GUID:         {4d36e968-e325-11ce-bfc1-08002be10318}
            Driver Version:     12/03/2024 32.0.15.6636
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher

            Опубликованное имя: oem7.inf
            Исходное имя:       nvhda.inf
            Имя поставщика:     NVIDIA Corporation
            Имя класса:         Звуковые, игровые и видеоустройства
            GUID класса:        {4d36e96c-e325-11ce-bfc1-08002be10318}
            Версия драйвера:    12/01/2025 1.4.5.7
            Имя подписывающего: Microsoft Windows Hardware Compatibility Publisher

            Опубликованное имя: oem1.inf
            Исходное имя:       igdlh64.inf
            Имя поставщика:     Intel Corporation
            Имя класса:         Видеоадаптеры
            GUID класса:        {4d36e968-e325-11ce-bfc1-08002be10318}
            Версия драйвера:    05/01/2024 31.0.101.5000
            Имя подписывающего: Microsoft Windows Hardware Compatibility Publisher
            """;

        IReadOnlyList<PnpDriverPackageInfo> parsed = WmiPnpDriverEnumerator.ParsePnpUtilEnumDriversOutput(sampleOutput);

        Assert.Equal(3, parsed.Count);
        Assert.Equal("oem14.inf", parsed[0].InfName);
        Assert.Equal("DISPLAY", parsed[0].DeviceClass);
        Assert.Equal("NVIDIA", parsed[0].DriverProviderName);
        Assert.Equal("32.0.15.6636", parsed[0].DriverVersion);
        Assert.True(NvPurgeSafetyPolicy.IsAllowedDriverPackage(parsed[0]));

        Assert.Equal("oem7.inf", parsed[1].InfName);
        Assert.Equal("MEDIA", parsed[1].DeviceClass);
        Assert.Equal("NVIDIA Corporation", parsed[1].DriverProviderName);
        Assert.Equal("1.4.5.7", parsed[1].DriverVersion);
        Assert.True(NvPurgeSafetyPolicy.IsAllowedDriverPackage(parsed[1]));

        Assert.Equal("oem1.inf", parsed[2].InfName);
        Assert.False(NvPurgeSafetyPolicy.IsAllowedDriverPackage(parsed[2]));
    }

    [Fact]
    public async Task ScanPurgePlanAsync_SurvivesWmiFailureAndDiscoversOrphanedDriverStorePackagesViaPnpUtil()
    {
        const string pnpUtilOut = """
            Published Name:     oem21.inf
            Original Name:      nv_dispi.inf
            Provider Name:      NVIDIA
            Class Name:         Display adapters
            Class GUID:         {4d36e968-e325-11ce-bfc1-08002be10318}
            Driver Version:     12/03/2024 32.0.15.6636
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher

            Published Name:     oem22.inf
            Original Name:      rtkvhd.inf
            Provider Name:      Realtek
            Class Name:         Sound, video and game controllers
            Class GUID:         {4d36e96c-e325-11ce-bfc1-08002be10318}
            Driver Version:     01/01/2024 6.0.9500.1
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher
            """;

        var logger = new DiagnosticLogger();
        var cmdRunner = new FakeCommandRunner(resultFactory: (exe, args) =>
        {
            if (string.Equals(exe, WindowsSystemPaths.PnpUtil, StringComparison.OrdinalIgnoreCase) &&
                args.Contains("/enum-drivers"))
            {
                return new CommandExecutionResult(0, pnpUtilOut, string.Empty);
            }

            return new CommandExecutionResult(0, string.Empty, string.Empty);
        });

        var service = CreateService(
            pnpEnumerator: new ThrowingPnpDriverEnumerator(),
            commandRunner: cmdRunner,
            bootMode: WindowsBootMode.SafeMode,
            isAdmin: true,
            logger: logger);

        NvPurgePlan plan = await service.ScanPurgePlanAsync();

        Assert.Single(plan.DriverPackages);
        Assert.Equal("oem21.inf", plan.DriverPackages[0].InfName);
        Assert.Contains(logger.Entries, e => e.Message.Contains("WMI signed driver query failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CheckSystemDriveBitLockerStatusAsync_ParsesManageBdeStatusAndHandlesFailureSafely()
    {
        Assert.Equal(BitLockerProtectionState.On, NvPurgeService.ParseManageBdeStatusOutput("Protection Status: Protection On\nPercentage Encrypted: 100.0%"));
        Assert.Equal(BitLockerProtectionState.Off, NvPurgeService.ParseManageBdeStatusOutput("Protection Status: Protection Off\nPercentage Encrypted: 0.0%"));
        Assert.Equal(BitLockerProtectionState.On, NvPurgeService.ParseManageBdeStatusOutput("Состояние защиты: Защита включена\nПроцент шифрования: 100,0%"));
        Assert.Equal(BitLockerProtectionState.Off, NvPurgeService.ParseManageBdeStatusOutput("Стан захисту: Захист вимкнено\nВідсоток шифрування: 0,0%"));
        Assert.Equal(BitLockerProtectionState.Unknown, NvPurgeService.ParseManageBdeStatusOutput("Access is denied."));

        var onRunner = new FakeCommandRunner(resultFactory: (_, _) =>
            new CommandExecutionResult(0, "Protection Status: Protection On", string.Empty));
        var serviceOn = CreateService(commandRunner: onRunner, bitLockerFallback: _ => BitLockerProtectionState.Unknown);
        BitLockerStatusInfo statusOn = await serviceOn.CheckSystemDriveBitLockerStatusAsync();
        Assert.Equal(BitLockerProtectionState.On, statusOn.ProtectionState);

        var errRunner = new FakeCommandRunner(resultFactory: (_, _) =>
            new CommandExecutionResult(5, string.Empty, "Access is denied."));
        var serviceUnknown = CreateService(commandRunner: errRunner, bitLockerFallback: _ => BitLockerProtectionState.Unknown);
        BitLockerStatusInfo statusUnknown = await serviceUnknown.CheckSystemDriveBitLockerStatusAsync();
        Assert.Equal(BitLockerProtectionState.Unknown, statusUnknown.ProtectionState);
    }

    [Fact]
    public void NvPurgeSafetyPolicy_RejectsEmptyOrRelativeEnvironmentRoots()
    {
        var badEnv = new BadEnvironmentPathProvider();
        IReadOnlyList<(string DirectoryPath, bool RequiresAdmin)> dirs =
            NvPurgeSafetyPolicy.GetAllowedDirectories(badEnv);

        Assert.Empty(dirs);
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

    private NvPurgePlan CreateValidSandboxPlan(
        FakeRegistryOperator regOp,
        FakeServiceOperator svcOp,
        string? existingDir = null)
    {
        regOp.SeedKey(RegistryHiveKind.LocalMachine, @"SOFTWARE\NVIDIA Corporation");
        svcOp.SeedService("NVDisplay.ContainerLocalSystem");

        var dirs = existingDir is null
            ? Array.Empty<PurgeDirectoryItem>()
            : [new PurgeDirectoryItem(existingDir, 1, 3, "3 B", false)];

        return new NvPurgePlan(
            DateTime.UtcNow,
            WindowsBootMode.SafeMode,
            true,
            new WindowsUpdateDriverPolicyStatus(false, 1, null, false, string.Empty),
            [new PurgeDriverPackageItem("oem10.inf", "NVIDIA GeForce RTX 4070", "DISPLAY", "32.0.15.6636", "NVIDIA", "NVIDIA")],
            [new PurgeServiceItem("NVDisplay.ContainerLocalSystem", "NVIDIA Display Container LS", "Running", "Auto")],
            [new PurgeScheduledTaskItem(@"\NvTmRep_CrashReport", "NvTmRep_CrashReport", "Ready")],
            dirs,
            [new PurgeRegistryRootItem(RegistryHiveKind.LocalMachine, @"SOFTWARE\NVIDIA Corporation", @"HKLM\SOFTWARE\NVIDIA Corporation", true)]);
    }

    private NvPurgeService CreateService(
        IPnpDriverEnumerator? pnpEnumerator = null,
        IServiceOperator? serviceOperator = null,
        IScheduledTaskOperator? taskOperator = null,
        IRegistryOperator? registryOperator = null,
        IFileSystemOperator? fileSystem = null,
        ISystemCommandRunner? commandRunner = null,
        IRestorePointProvider? restorePointProvider = null,
        WindowsBootMode bootMode = WindowsBootMode.Normal,
        bool isAdmin = false,
        DiagnosticLogger? logger = null,
        Func<string, BitLockerProtectionState>? bitLockerFallback = null)
    {
        return new NvPurgeService(
            pnpEnumerator ?? new FakePnpDriverEnumerator([]),
            serviceOperator ?? new FakeServiceOperator(),
            taskOperator ?? new FakeScheduledTaskOperator([]),
            registryOperator ?? new FakeRegistryOperator(),
            fileSystem ?? new WindowsFileSystemOperator(),
            commandRunner ?? new FakeCommandRunner(),
            new FakeBootModeProvider(bootMode),
            restorePointProvider ?? new FakeRestorePointProvider(),
            new FakePrivilegeChecker(isAdmin),
            _env,
            logger ?? new DiagnosticLogger(),
            bitLockerFallback ?? (_ => BitLockerProtectionState.Unknown));
    }
}

internal sealed class ThrowingPnpDriverEnumerator : IPnpDriverEnumerator
{
    public Task<IReadOnlyList<PnpDriverPackageInfo>> EnumerateSignedDriversAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<IReadOnlyList<PnpDriverPackageInfo>>(new InvalidOperationException("Winmgmt service is stopped in Safe Mode."));
}

internal sealed class SandboxEnvironmentPathProvider : IEnvironmentPathProvider
{
    public SandboxEnvironmentPathProvider(string root)
    {
        ProgramFiles = Path.Combine(root, "ProgramFiles");
        ProgramFilesX86 = Path.Combine(root, "ProgramFilesX86");
        ProgramData = Path.Combine(root, "ProgramData");
        LocalAppData = Path.Combine(root, "LocalAppData");
        SystemDriveRoot = Path.Combine(root, "SystemDrive");
        TempDirectory = Path.Combine(root, "Temp");
        NvForgeBackupsDirectory = Path.Combine(LocalAppData, "NvForge", "Backups");
        SystemRoot = Path.Combine(root, "Windows");
        PathEnvironmentVariable = string.Empty;
    }

    public string ProgramFiles { get; }
    public string ProgramFilesX86 { get; }
    public string ProgramData { get; }
    public string LocalAppData { get; }
    public string SystemDriveRoot { get; }
    public string TempDirectory { get; }
    public string NvForgeBackupsDirectory { get; }
    public string SystemRoot { get; }
    public string PathEnvironmentVariable { get; set; }
}

internal sealed class FakeBootModeProvider(WindowsBootMode mode) : IBootModeProvider
{
    public WindowsBootMode GetBootMode() => mode;
}

internal sealed class FakePnpDriverEnumerator(IReadOnlyList<PnpDriverPackageInfo> items) : IPnpDriverEnumerator
{
    public Task<IReadOnlyList<PnpDriverPackageInfo>> EnumerateSignedDriversAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(items);
}

internal sealed class FakeServiceOperator(Action<string>? onStop = null, Action<string>? onDelete = null) : IServiceOperator
{
    private readonly Dictionary<string, (string State, string StartMode)> _seeded = new(StringComparer.OrdinalIgnoreCase);
    public List<string> StartedServices { get; } = [];
    public List<string> StoppedServices { get; } = [];
    public List<(string ServiceName, string StartMode)> ConfiguredStartModes { get; } = [];
    public List<string> DeletedServices { get; } = [];

    public void SeedService(string name, string state = "Running", string startMode = "Auto") =>
        _seeded[name] = (state, startMode);

    public WindowsServiceInfo? GetService(string serviceName) =>
        _seeded.TryGetValue(serviceName, out (string State, string StartMode) info)
            ? new WindowsServiceInfo(serviceName, serviceName, info.State, info.StartMode)
            : null;

    public Task<bool> StartServiceAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        StartedServices.Add(serviceName);
        if (_seeded.TryGetValue(serviceName, out var info))
        {
            _seeded[serviceName] = ("Running", info.StartMode);
        }

        return Task.FromResult(true);
    }

    public Task<bool> StopServiceAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        StoppedServices.Add(serviceName);
        if (_seeded.TryGetValue(serviceName, out var info))
        {
            _seeded[serviceName] = ("Stopped", info.StartMode);
        }

        onStop?.Invoke(serviceName);
        return Task.FromResult(true);
    }

    public Task<bool> SetServiceStartModeAsync(string serviceName, string startMode, CancellationToken cancellationToken = default)
    {
        ConfiguredStartModes.Add((serviceName, startMode));
        if (_seeded.TryGetValue(serviceName, out var info))
        {
            _seeded[serviceName] = (info.State, startMode);
        }

        return Task.FromResult(true);
    }

    public Task<bool> DeleteServiceAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        DeletedServices.Add(serviceName);
        _seeded.Remove(serviceName);
        onDelete?.Invoke(serviceName);
        return Task.FromResult(true);
    }
}

internal sealed class FakeScheduledTaskOperator(
    IReadOnlyList<ScheduledTaskEntry> entries,
    Action<string>? onDelete = null) : IScheduledTaskOperator
{
    private readonly List<ScheduledTaskEntry> _entries = [.. entries];
    public List<(string TaskPath, bool Enabled)> ToggledTasks { get; } = [];
    public List<string> DeletedTasks { get; } = [];

    public Task<IReadOnlyList<ScheduledTaskEntry>> EnumerateTasksAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ScheduledTaskEntry>>(_entries.ToList());

    public Task<bool> SetTaskEnabledAsync(string taskPath, bool enabled, CancellationToken cancellationToken = default)
    {
        ToggledTasks.Add((taskPath, enabled));
        for (int i = 0; i < _entries.Count; i++)
        {
            if (string.Equals(_entries[i].TaskPath, taskPath, StringComparison.OrdinalIgnoreCase))
            {
                _entries[i] = _entries[i] with { State = enabled ? "Ready" : "Disabled" };
            }
        }

        return Task.FromResult(true);
    }

    public Task<bool> DeleteTaskAsync(string taskPath, CancellationToken cancellationToken = default)
    {
        DeletedTasks.Add(taskPath);
        _entries.RemoveAll(e => string.Equals(e.TaskPath, taskPath, StringComparison.OrdinalIgnoreCase));
        onDelete?.Invoke(taskPath);
        return Task.FromResult(true);
    }
}

internal sealed class FakeRegistryOperator(
    Action<RegistryHiveKind, string, string, int>? onSetDword = null,
    Action<RegistryHiveKind, string>? onDeleteTree = null) : IRegistryOperator
{
    private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);

    public List<(RegistryHiveKind Hive, string SubKey, string ValueName, int Value)> WrittenDwords { get; } = [];
    public List<(RegistryHiveKind Hive, string SubKey, string ValueName)> DeletedValues { get; } = [];
    public List<(RegistryHiveKind Hive, string SubKey)> DeletedTrees { get; } = [];

    public void SeedKey(RegistryHiveKind hive, string subKey) => _keys.Add($"{hive}:{subKey}");

    public void SeedValue(RegistryHiveKind hive, string subKey, string valueName, object? value)
    {
        SeedKey(hive, subKey);
        _values[$"{hive}:{subKey}\\{valueName}"] = value;
    }

    public bool KeyExists(RegistryHiveKind hive, string subKeyPath) =>
        _keys.Contains($"{hive}:{subKeyPath}");

    public object? GetValue(RegistryHiveKind hive, string subKeyPath, string valueName) =>
        _values.TryGetValue($"{hive}:{subKeyPath}\\{valueName}", out object? val) ? val : null;

    public IReadOnlyDictionary<string, object?> ExportKeyValues(RegistryHiveKind hive, string subKeyPath) =>
        new Dictionary<string, object?> { ["Seeded"] = true };

    public void SetDwordValue(RegistryHiveKind hive, string subKeyPath, string valueName, int value)
    {
        SeedValue(hive, subKeyPath, valueName, value);
        WrittenDwords.Add((hive, subKeyPath, valueName, value));
        onSetDword?.Invoke(hive, subKeyPath, valueName, value);
    }

    public bool DeleteValue(RegistryHiveKind hive, string subKeyPath, string valueName)
    {
        DeletedValues.Add((hive, subKeyPath, valueName));
        return _values.Remove($"{hive}:{subKeyPath}\\{valueName}");
    }

    public bool DeleteKeyTree(RegistryHiveKind hive, string subKeyPath)
    {
        DeletedTrees.Add((hive, subKeyPath));
        onDeleteTree?.Invoke(hive, subKeyPath);
        return _keys.Remove($"{hive}:{subKeyPath}");
    }
}

internal sealed class FakeCommandRunner(
    Action<string, IReadOnlyList<string>>? onRun = null,
    Func<string, IReadOnlyList<string>, CommandExecutionResult>? resultFactory = null,
    Action<string, string>? onRunRaw = null,
    Func<string, string, CommandExecutionResult>? rawResultFactory = null) : ISystemCommandRunner
{
    public List<(string FileName, IReadOnlyList<string> Args)> Invocations { get; } = [];
    public List<(string FileName, string RawArgs)> RawInvocations { get; } = [];

    public Task<CommandExecutionResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        Invocations.Add((fileName, arguments));
        onRun?.Invoke(fileName, arguments);
        CommandExecutionResult res = resultFactory is not null
            ? resultFactory(fileName, arguments)
            : new CommandExecutionResult(0, string.Empty, string.Empty);
        return Task.FromResult(res);
    }

    public Task<CommandExecutionResult> RunWithRawArgumentsAsync(
        string fileName,
        string rawArguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        RawInvocations.Add((fileName, rawArguments));
        onRunRaw?.Invoke(fileName, rawArguments);
        CommandExecutionResult res = rawResultFactory is not null
            ? rawResultFactory(fileName, rawArguments)
            : new CommandExecutionResult(0, string.Empty, string.Empty);
        return Task.FromResult(res);
    }
}

internal sealed class FakeRestorePointProvider(Action? onCreate = null) : IRestorePointProvider
{
    public int CallCount { get; private set; }

    public Task<RestorePointResult> CreateRestorePointAsync(string description, CancellationToken cancellationToken = default)
    {
        CallCount++;
        onCreate?.Invoke();
        return Task.FromResult(new RestorePointResult(true, "Mock restore point created.", 0));
    }
}

internal sealed class SpyFileSystemOperator(
    IFileSystemOperator inner,
    Action<string>? onWrite = null,
    Action<string>? onClean = null) : IFileSystemOperator
{
    public List<string> WrittenFiles { get; } = [];
    public List<string> CleanedDirectories { get; } = [];

    public bool DirectoryExists(string path) => inner.DirectoryExists(path);
    public bool FileExists(string path) => inner.FileExists(path);
    public bool IsReparsePoint(string path) => inner.IsReparsePoint(path);
    public long? TryGetFileLength(string path) => inner.TryGetFileLength(path);
    public DirectoryScanStats ScanDirectory(string path) => inner.ScanDirectory(path);
    public IReadOnlyList<string> EnumerateFiles(string path, string searchPattern = "*", bool recursive = false) =>
        inner.EnumerateFiles(path, searchPattern, recursive);
    public IReadOnlyList<string> EnumerateDirectories(string path) => inner.EnumerateDirectories(path);
    public void CreateDirectory(string path) => inner.CreateDirectory(path);
    public string ReadAllText(string path) => inner.ReadAllText(path);

    public void WriteAllText(string path, string contents)
    {
        WrittenFiles.Add(path);
        onWrite?.Invoke(path);
        inner.WriteAllText(path, contents);
    }

    public void CopyFile(string sourcePath, string destinationPath, bool overwrite = true) =>
        inner.CopyFile(sourcePath, destinationPath, overwrite);

    public bool TryDeleteFile(string path, out string? errorReason, out bool isLocked) =>
        inner.TryDeleteFile(path, out errorReason, out isLocked);

    public DirectoryCleanupResult CleanDirectoryContents(string path, bool removeRootDirectory, CancellationToken cancellationToken = default)
    {
        CleanedDirectories.Add(path);
        onClean?.Invoke(path);
        return inner.CleanDirectoryContents(path, removeRootDirectory, cancellationToken);
    }
}
