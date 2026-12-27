namespace NvForge.Core.Abstractions;

public sealed record NvApiDrsAvailability(
    bool IsAvailable,
    string StatusCode,
    string Message);

public enum NvApiDrsSettingLocation
{
    NotFound = -1,
    CurrentProfile = 0,
    GlobalProfile = 1,
    BaseProfile = 2,
    DefaultProfile = 3
}

public enum NvApiDrsValueType
{
    Dword = 0,
    Binary = 1,
    UnicodeString = 2
}

public sealed record NvApiDrsSettingReadResult(
    bool Succeeded,
    bool IsDefaultOrUnset,
    uint CurrentValue,
    uint PredefinedValue,
    int RawStatus,
    string ErrorMessage);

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

public sealed record NvApiDrsProfileSnapshot(
    bool Found,
    string ProfileName,
    bool IsPredefined,
    IReadOnlyList<string> Applications,
    IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> Settings,
    int RawStatus,
    string ErrorMessage);

public sealed record NvApiDrsAppProfileSummary(
    string ExecutableName,
    bool HasProfile,
    string ProfileName,
    bool IsPredefined,
    bool HasActiveUserOverrides,
    int ActiveUserOverrideCount);

public sealed record NvApiDrsProfileWriteRequest(
    string? ProfileName,
    string ExecutableName,
    IReadOnlyList<string> AdditionalExecutables,
    bool CreateProfileIfMissing,
    IReadOnlyDictionary<uint, uint> DwordSettingsToSet,
    IReadOnlyDictionary<uint, byte[]> BinarySettingsToSet,
    IReadOnlyCollection<uint> SettingsToDelete,
    IReadOnlyDictionary<uint, string>? StringSettingsToSet = null);

public sealed record NvApiDrsOperationResult(
    bool Succeeded,
    int RawStatus,
    string Message);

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
