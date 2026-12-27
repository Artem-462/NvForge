namespace NvForge.Core.Abstractions;

public sealed record PnpDriverPackageInfo(
    string InfName,
    string Manufacturer,
    string DeviceName,
    string DeviceClass,
    string DriverVersion,
    string DriverProviderName,
    string HardwareId);

public interface IPnpDriverEnumerator
{
    Task<IReadOnlyList<PnpDriverPackageInfo>> EnumerateSignedDriversAsync(CancellationToken cancellationToken = default);
}
