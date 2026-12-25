using System.Management;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Read-only WMI enumerator for PCI display devices.
/// </summary>
public sealed class WmiPciDeviceEnumerator : IPciDeviceEnumerator
{
    public Task<IReadOnlyList<PciDisplayDeviceInfo>> EnumerateDisplayDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => EnumerateInternal(cancellationToken), cancellationToken);
    }

    private static IReadOnlyList<PciDisplayDeviceInfo> EnumerateInternal(CancellationToken cancellationToken)
    {
        var results = new List<PciDisplayDeviceInfo>();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, Name, PNPClass, Manufacturer, Status FROM Win32_PnPEntity WHERE PNPClass = 'Display'");
            searcher.Options.Timeout = TimeSpan.FromSeconds(10);

            using ManagementObjectCollection collection = searcher.Get();
            foreach (ManagementBaseObject obj in collection)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (obj)
                {
                    string deviceId = obj["DeviceID"]?.ToString()?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(deviceId))
                    {
                        continue;
                    }

                    string name = obj["Name"]?.ToString()?.Trim() ?? "Display Adapter";
                    string pnpClass = obj["PNPClass"]?.ToString()?.Trim() ?? "Display";
                    string manufacturer = obj["Manufacturer"]?.ToString()?.Trim() ?? string.Empty;
                    string status = obj["Status"]?.ToString()?.Trim() ?? "Unknown";

                    results.Add(new PciDisplayDeviceInfo(deviceId, name, pnpClass, manufacturer, status));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall back to Win32_VideoController if Win32_PnPEntity query fails.
        }

        if (results.Count > 0)
        {
            return results;
        }

        try
        {
            using var fallbackSearcher = new ManagementObjectSearcher(
                "SELECT PNPDeviceID, Name, AdapterCompatibility, Status FROM Win32_VideoController");
            fallbackSearcher.Options.Timeout = TimeSpan.FromSeconds(10);

            using ManagementObjectCollection fallbackCollection = fallbackSearcher.Get();
            foreach (ManagementBaseObject obj in fallbackCollection)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (obj)
                {
                    string deviceId = obj["PNPDeviceID"]?.ToString()?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(deviceId))
                    {
                        continue;
                    }

                    string name = obj["Name"]?.ToString()?.Trim() ?? "Display Adapter";
                    string manufacturer = obj["AdapterCompatibility"]?.ToString()?.Trim() ?? string.Empty;
                    string status = obj["Status"]?.ToString()?.Trim() ?? "Unknown";

                    results.Add(new PciDisplayDeviceInfo(deviceId, name, "Display", manufacturer, status));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Return empty safely if WMI is unavailable.
        }

        return results;
    }
}
