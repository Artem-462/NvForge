namespace NvForge.Core.Abstractions;

/// <summary>
/// Language-independent PnP signed driver record retrieved from WMI.
/// </summary>
public sealed record PnpDriverPackageInfo(
    string InfName,
    string Manufacturer,
    string DeviceName,
    string DeviceClass,
    string DriverVersion,
    string DriverProviderName,
    string HardwareId);

/// <summary>
/// Enumerates installed signed PnP driver packages without parsing localized console output.
/// </summary>
public interface IPnpDriverEnumerator
{
    Task<IReadOnlyList<PnpDriverPackageInfo>> EnumerateSignedDriversAsync(CancellationToken cancellationToken = default);
}
