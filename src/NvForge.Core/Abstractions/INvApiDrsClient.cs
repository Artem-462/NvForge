namespace NvForge.Core.Abstractions;

/// <summary>
/// Availability result for native NVAPI Driver Settings (DRS) access.
/// </summary>
public sealed record NvApiDrsAvailability(
    bool IsAvailable,
    string StatusCode,
    string Message);

/// <summary>
/// Source location of a setting value within the NVAPI DRS hierarchy.
/// </summary>
public enum NvApiDrsSettingLocation
{
    NotFound = -1,
    CurrentProfile = 0,
    GlobalProfile = 1,
    BaseProfile = 2,
    DefaultProfile = 3
}

/// <summary>
/// Supported value types for NVAPI DRS profile settings.
/// </summary>
public enum NvApiDrsValueType
{
    Dword = 0,
    Binary = 1,
    UnicodeString = 2
}

/// <summary>
/// Result of reading a single DWORD setting from the NVAPI DRS Base Profile.
/// </summary>
public sealed record NvApiDrsSettingReadResult(
    bool Succeeded,
    bool IsDefaultOrUnset,
    uint CurrentValue,
    uint PredefinedValue,
    int RawStatus,
    string ErrorMessage);

/// <summary>
/// Detailed setting entry read from an application-specific NVAPI DRS profile.
/// </summary>
public sealed record NvApiDrsProfileSettingValue(
    uint SettingId,
    NvApiDrsValueType ValueType,
    NvApiDrsSettingLocation Location,
    bool IsPredefined,
    uint DwordValue,
    byte[]? BinaryValue,
    string SettingName,
    string? StringValue = null)
{
    public bool IsDefinedInCurrentProfile => Location == NvApiDrsSettingLocation.CurrentProfile;
    public bool IsUserOverride => IsDefinedInCurrentProfile && !IsPredefined;
}

/// <summary>
/// Snapshot of an NVAPI DRS application profile and its tracked settings.
/// </summary>
public sealed record NvApiDrsProfileSnapshot(
    bool Found,
    string ProfileName,
    bool IsPredefined,
    IReadOnlyList<string> Applications,
    IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> Settings,
    int RawStatus,
    string ErrorMessage);

/// <summary>
/// Lightweight summary describing whether an executable maps to an NVAPI DRS profile with user overrides.
/// </summary>
public sealed record NvApiDrsAppProfileSummary(
    string ExecutableName,
    bool HasProfile,
    string ProfileName,
    bool IsPredefined,
    bool HasActiveUserOverrides,
    int ActiveUserOverrideCount);

/// <summary>
/// Write request for creating or updating an application-specific NVAPI DRS profile.
/// </summary>
public sealed record NvApiDrsProfileWriteRequest(
    string? ProfileName,
    string ExecutableName,
    IReadOnlyList<string> AdditionalExecutables,
    bool CreateProfileIfMissing,
    IReadOnlyDictionary<uint, uint> DwordSettingsToSet,
    IReadOnlyDictionary<uint, byte[]> BinarySettingsToSet,
    IReadOnlyCollection<uint> SettingsToDelete,
    IReadOnlyDictionary<uint, string>? StringSettingsToSet = null);

/// <summary>
/// Result of mutating NVAPI DRS settings.
/// </summary>
public sealed record NvApiDrsOperationResult(
    bool Succeeded,
    int RawStatus,
    string Message);

/// <summary>
/// Abstracts native NVIDIA Driver Settings (DRS) read and write operations via nvapi64.dll.
/// </summary>
public interface INvApiDrsClient
{
    NvApiDrsAvailability ProbeAvailability();

    bool IsSettingIdSupported(uint settingId) => true;

    IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> ReadBaseProfileDwordSettings(
        IReadOnlyCollection<uint> settingIds);

    NvApiDrsOperationResult WriteBaseProfileDwordSettings(
        IReadOnlyDictionary<uint, uint> settingsToSet,
        IReadOnlyCollection<uint> settingsToRestoreDefault);

    NvApiDrsOperationResult WriteBaseProfileSettings(
        IReadOnlyDictionary<uint, uint> dwordSettingsToSet,
        IReadOnlyDictionary<uint, byte[]> binarySettingsToSet,
        IReadOnlyDictionary<uint, string> stringSettingsToSet,
        IReadOnlyCollection<uint> settingsToRestoreDefault) =>
        WriteBaseProfileDwordSettings(dwordSettingsToSet, settingsToRestoreDefault);

    NvApiDrsProfileSnapshot ReadProfileByApplication(
        string executableName,
        IReadOnlyCollection<uint> settingIdsToQuery);

    NvApiDrsProfileSnapshot ReadProfileByName(
        string profileName,
        IReadOnlyCollection<uint> settingIdsToQuery);

    IReadOnlyDictionary<string, NvApiDrsAppProfileSummary> QueryApplicationProfileSummaries(
        IReadOnlyCollection<string> executableNames,
        IReadOnlyCollection<uint> trackedSettingIds);

    IReadOnlyList<string> EnumerateProfileNames(int maxCount = 5000);

    NvApiDrsOperationResult WriteProfileSettings(NvApiDrsProfileWriteRequest request);

    NvApiDrsOperationResult ResetProfileToGlobal(
        string executableName,
        string? profileName,
        IReadOnlyCollection<uint> settingIdsToDelete);
}
