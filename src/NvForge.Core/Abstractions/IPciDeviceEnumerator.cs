namespace NvForge.Core.Abstractions;

public sealed record PciDisplayDeviceInfo(
    string DeviceInstanceId,
    string Name,
    string PnpClass,
    string Manufacturer,
    string Status);

public interface IPciDeviceEnumerator
{
    Task<IReadOnlyList<PciDisplayDeviceInfo>> EnumerateDisplayDevicesAsync(CancellationToken cancellationToken = default);
}
