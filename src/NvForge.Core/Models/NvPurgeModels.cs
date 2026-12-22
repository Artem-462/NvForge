using NvForge.Core.Abstractions;

namespace NvForge.Core.Models;

public sealed record PurgeDriverPackageItem(
    string InfName,
    string DeviceName,
    string DeviceClass,
    string DriverVersion,
    string Manufacturer,
    string DriverProviderName)
{
    public bool IsSelected { get; set; } = true;
}

public sealed record PurgeServiceItem(
    string ServiceName,
    string DisplayName,
    string State,
    string StartMode)
{
    public bool IsSelected { get; set; } = true;
}

public sealed record PurgeScheduledTaskItem(
    string TaskPath,
    string TaskName,
    string State)
{
    public bool IsSelected { get; set; } = true;
}

public sealed record PurgeDirectoryItem(
    string DirectoryPath,
    int FileCount,
    long TotalBytes,
    string SizeFormatted,
    bool RequiresAdmin)
{
    public bool IsSelected { get; set; } = true;
}

public sealed record PurgeRegistryRootItem(
    RegistryHiveKind Hive,
    string SubKeyPath,
    string DisplayPath,
    bool RequiresAdmin)
{
    public bool IsSelected { get; set; } = true;
}

public sealed record WindowsUpdateDriverPolicyStatus(
    bool IsPaused,
    int? CurrentSearchOrderConfig,
    int? SavedOriginalValue,
    bool HasSavedBackup,
    string BackupFilePath);

public sealed record NvPurgePlan(
    DateTime ScannedAtUtc,
    WindowsBootMode BootMode,
    bool IsAdministrator,
    WindowsUpdateDriverPolicyStatus WindowsUpdatePolicy,
    IReadOnlyList<PurgeDriverPackageItem> DriverPackages,
    IReadOnlyList<PurgeServiceItem> Services,
    IReadOnlyList<PurgeScheduledTaskItem> ScheduledTasks,
    IReadOnlyList<PurgeDirectoryItem> Directories,
    IReadOnlyList<PurgeRegistryRootItem> RegistryRoots)
{
    public int TotalDiscoveredItems =>
        DriverPackages.Count +
        Services.Count +
        ScheduledTasks.Count +
        Directories.Count +
        RegistryRoots.Count;
}

public sealed record NvPurgeExecutionOptions
{
    public bool IsDryRun { get; init; } = true;
    public bool UnlockNormalModeOverride { get; init; }
    public bool CreateRestorePoint { get; init; } = true;
    public bool ExportRegistrySnapshot { get; init; } = true;
    public bool PauseWindowsUpdateDrivers { get; init; } = true;
    public bool RemoveServices { get; init; } = true;
    public bool RemoveScheduledTasks { get; init; } = true;
    public bool RemoveDriverPackages { get; init; } = true;
    public bool RemoveDirectories { get; init; } = true;
    public bool RemoveRegistryKeys { get; init; } = true;
}

public enum PurgeBlockReason
{
    None = 0,
    NormalBootModeBlocked = 1,
    AdministratorRequired = 2
}

public enum BitLockerProtectionState
{
    Unknown = 0,
    Off = 1,
    On = 2
}

public sealed record BitLockerStatusInfo(
    BitLockerProtectionState ProtectionState,
    string SummaryDetail);

public sealed record PurgeStepProgress(
    int StepNumber,
    int TotalSteps,
    string StepName,
    string Detail);

public sealed record NvPurgeExecutionResult
{
    public bool WasDryRun { get; init; }
    public bool Blocked { get; init; }
    public PurgeBlockReason BlockReason { get; init; } = PurgeBlockReason.None;
    public string BlockMessage { get; init; } = string.Empty;
    public bool RestorePointCreated { get; init; }
    public string? SnapshotFilePath { get; init; }
    public bool WindowsUpdatePaused { get; init; }
    public int ServicesDeleted { get; init; }
    public int TasksDeleted { get; init; }
    public int DriverPackagesRemoved { get; init; }
    public int DriverPackagesPendingReboot { get; init; }
    public int DirectoriesProcessed { get; init; }
    public int FilesDeleted { get; init; }
    public int FilesSkipped { get; init; }
    public long FreedBytes { get; init; }
    public int RegistryKeysDeleted { get; init; }
    public int RejectedUnsafeItems { get; init; }
    public int ErrorsCount { get; init; }
    public bool RebootRecommended { get; init; }
}
