namespace NvForge.Core.Abstractions;

/// <summary>
/// Availability result for native NVAPI Driver Settings (DRS) access.
/// </summary>
public sealed record NvApiDrsAvailability(
    bool IsAvailable,
    string StatusCode,
    string Message);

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
/// Result of mutating NVAPI DRS Base Profile settings.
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

    IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> ReadBaseProfileDwordSettings(
        IReadOnlyCollection<uint> settingIds);

    NvApiDrsOperationResult WriteBaseProfileDwordSettings(
        IReadOnlyDictionary<uint, uint> settingsToSet,
        IReadOnlyCollection<uint> settingsToRestoreDefault);
}
