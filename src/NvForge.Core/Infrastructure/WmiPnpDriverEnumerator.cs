using System.Management;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Queries WMI Win32_PnPSignedDriver for language-independent signed driver metadata.
/// </summary>
public sealed class WmiPnpDriverEnumerator : IPnpDriverEnumerator
{
    public Task<IReadOnlyList<PnpDriverPackageInfo>> EnumerateSignedDriversAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => EnumerateInternal(cancellationToken), cancellationToken);
    }

    private static IReadOnlyList<PnpDriverPackageInfo> EnumerateInternal(CancellationToken cancellationToken)
    {
        var list = new List<PnpDriverPackageInfo>();

        using var searcher = new ManagementObjectSearcher(
            "SELECT InfName, Manufacturer, DeviceName, DeviceClass, DriverVersion, DriverProviderName, HardWareID FROM Win32_PnPSignedDriver");

        foreach (ManagementBaseObject obj in searcher.Get())
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (obj)
            {
                string infName = ReadStringProperty(obj, "InfName");
                if (string.IsNullOrWhiteSpace(infName))
                {
                    continue;
                }

                string manufacturer = ReadStringProperty(obj, "Manufacturer");
                string deviceName = ReadStringProperty(obj, "DeviceName");
                string deviceClass = ReadStringProperty(obj, "DeviceClass");
                string driverVersion = ReadStringProperty(obj, "DriverVersion");
                string providerName = ReadStringProperty(obj, "DriverProviderName");
                string hardwareId = ReadHardwareId(obj);

                list.Add(new PnpDriverPackageInfo(
                    infName,
                    manufacturer,
                    deviceName,
                    deviceClass,
                    driverVersion,
                    providerName,
                    hardwareId));
            }
        }

        return list;
    }

    private static string ReadStringProperty(ManagementBaseObject obj, string propertyName)
    {
        try
        {
            return obj[propertyName]?.ToString()?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ReadHardwareId(ManagementBaseObject obj)
    {
        try
        {
            object? raw = obj["HardWareID"];
            if (raw is string[] array && array.Length > 0)
            {
                return array[0]?.Trim() ?? string.Empty;
            }

            return raw?.ToString()?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
