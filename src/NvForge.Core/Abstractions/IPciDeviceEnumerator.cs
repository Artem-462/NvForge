namespace NvForge.Core.Abstractions;

/// <summary>
/// Read-only metadata for a PCI display device discovered on the system.
/// </summary>
public sealed record PciDisplayDeviceInfo(
    string DeviceInstanceId,
    string Name,
    string PnpClass,
    string Manufacturer,
    string Status);

/// <summary>
/// Enumerates display-class PnP devices in read-only mode.
/// </summary>
public interface IPciDeviceEnumerator
{
    Task<IReadOnlyList<PciDisplayDeviceInfo>> EnumerateDisplayDevicesAsync(CancellationToken cancellationToken = default);
}
