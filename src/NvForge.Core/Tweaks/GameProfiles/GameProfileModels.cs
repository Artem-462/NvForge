using NvForge.Core.Abstractions;

namespace NvForge.Core.Tweaks.GameProfiles;

public enum GameSource
{
    Steam = 0,
    Epic = 1,
    Custom = 2
}

public enum GamePowerManagementOption
{
    InheritGlobal = 0,
    Normal = 1,
    PreferMaximumPerformance = 2
}

public enum GameFrameRateLimitMode
{
    InheritGlobal = 0,
    Off = 1,
    CustomCap = 2
}

public enum GameLowLatencyOption
{
    InheritGlobal = 0,
    Off = 1,
    On = 2,
    Ultra = 3
}

public enum GameAnisotropicFilteringOption
{
    InheritGlobal = 0,
    ApplicationControlled = 1,
    X2 = 2,
    X4 = 3,
    X8 = 4,
    X16 = 5
}

public enum GameVSyncOption
{
    InheritGlobal = 0,
    ApplicationControlled = 1,
    ForceOff = 2,
    ForceOn = 3,
    FastSync = 4
}

public enum GameResizableBarOption
{
    InheritGlobal = 0,
    Disabled = 1,
    Enabled = 2
}

public sealed record DiscoveredGame
{
    public string Name { get; init; } = string.Empty;
    public string ExecutableName { get; init; } = string.Empty;
    public string FullExecutablePath { get; init; } = string.Empty;
    public GameSource Source { get; init; } = GameSource.Custom;
    public string ExternalId { get; init; } = string.Empty;
    public bool HasDrsProfile { get; init; }
    public string DrsProfileName { get; init; } = string.Empty;
    public bool HasActiveDrsOverrides { get; init; }
    public int ActiveOverrideCount { get; init; }
}

public sealed record GameProfileDesiredSettings
{
    public GamePowerManagementOption PowerManagement { get; init; } = GamePowerManagementOption.InheritGlobal;

    public int? FrameRateLimitFps { get; init; }

    public GameLowLatencyOption LowLatency { get; init; } = GameLowLatencyOption.InheritGlobal;
    public GameAnisotropicFilteringOption AnisotropicFiltering { get; init; } = GameAnisotropicFilteringOption.InheritGlobal;
    public GameVSyncOption VSync { get; init; } = GameVSyncOption.InheritGlobal;
    public GameResizableBarOption ResizableBar { get; init; } = GameResizableBarOption.InheritGlobal;
}

public sealed record GameProfileInspectionState
{
    public bool IsNvApiAvailable { get; init; }
    public string AvailabilityMessage { get; init; } = string.Empty;
    public bool HasProfile { get; init; }
    public string ProfileName { get; init; } = string.Empty;
    public bool IsPredefinedProfile { get; init; }
    public IReadOnlyList<string> LinkedExecutables { get; init; } = Array.Empty<string>();

    public GamePowerManagementOption PowerManagement { get; init; } = GamePowerManagementOption.InheritGlobal;
    public bool IsPowerPredefinedDefault { get; init; }

    public int? FrameRateLimitFps { get; init; }
    public bool IsFpsPredefinedDefault { get; init; }

    public GameLowLatencyOption LowLatency { get; init; } = GameLowLatencyOption.InheritGlobal;
    public bool IsLowLatencyPredefinedDefault { get; init; }

    public GameAnisotropicFilteringOption AnisotropicFiltering { get; init; } = GameAnisotropicFilteringOption.InheritGlobal;
    public bool IsAnisoPredefinedDefault { get; init; }

    public GameVSyncOption VSync { get; init; } = GameVSyncOption.InheritGlobal;
    public bool IsVSyncPredefinedDefault { get; init; }

    public GameResizableBarOption ResizableBar { get; init; } = GameResizableBarOption.InheritGlobal;
    public bool IsReBarPredefinedDefault { get; init; }

    public IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> RawProfileSettings { get; init; } =
        new Dictionary<uint, NvApiDrsProfileSettingValue>();
}

public sealed record GameProfileApplyResult
{
    public bool WasDryRun { get; init; }
    public bool Succeeded { get; init; }
    public bool NvApiUnavailable { get; init; }
    public string? DrsBackupDirectory { get; init; }
    public int SettingsSetCount { get; init; }
    public int SettingsDeletedCount { get; init; }
    public string SummaryMessage { get; init; } = string.Empty;
}

public sealed record GameProfileResetResult
{
    public bool WasDryRun { get; init; }
    public bool Succeeded { get; init; }
    public bool NvApiUnavailable { get; init; }
    public string? DrsBackupDirectory { get; init; }
    public string SummaryMessage { get; init; } = string.Empty;
}

public sealed record NipProfileSettingEntry(
    string SettingNameInfo,
    uint SettingId,
    uint DwordValue,
    byte[]? BinaryValue,
    NvApiDrsValueType ValueType,
    string? StringValue = null);

public sealed record NipProfileDocument(
    string ProfileName,
    IReadOnlyList<string> Executables,
    IReadOnlyList<NipProfileSettingEntry> Settings);

public sealed record NipParseResult(
    bool IsValid,
    IReadOnlyList<NipProfileDocument> Profiles,
    string ErrorMessage);

public sealed record NipImportResult
{
    public bool WasDryRun { get; init; }
    public bool Succeeded { get; init; }
    public bool NvApiUnavailable { get; init; }
    public string? DrsBackupDirectory { get; init; }
    public int ProfilesApplied { get; init; }
    public int SettingsApplied { get; init; }
    public string SummaryMessage { get; init; } = string.Empty;
}
