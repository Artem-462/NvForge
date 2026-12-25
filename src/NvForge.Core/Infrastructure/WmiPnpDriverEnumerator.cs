using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Queries WMI Win32_PnPSignedDriver safely (resilient when Winmgmt is stopped in Safe Mode)
/// and provides language-independent parsing for pnputil.exe /enum-drivers output.
/// </summary>
public sealed partial class WmiPnpDriverEnumerator : IPnpDriverEnumerator
{
    private static readonly Dictionary<string, string> ClassGuidToCanonicalName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{4d36e968-e325-11ce-bfc1-08002be10318}"] = "DISPLAY",
        ["{4d36e96c-e325-11ce-bfc1-08002be10318}"] = "MEDIA",
        ["{36fc9e60-c465-11cf-8056-444553540000}"] = "USB",
        ["{88bae032-5a81-49f0-bc3d-a4ff138216d6}"] = "USB",
        ["{975f44d9-0d08-43fd-8b3e-127ca8aafc9d}"] = "USBConnectorManagers",
        ["{4d36e97d-e325-11ce-bfc1-08002be10318}"] = "SYSTEM",
        ["{5c4c3332-344d-483c-8739-259e934c9cc8}"] = "SoftwareComponent",
        ["{62f9c741-b25a-46ce-b54c-9bccce08b6f2}"] = "SoftwareDevice",
        ["{e2f84ce7-8efa-411c-aa69-97454ca4cb57}"] = "Extension"
    };

    private static readonly Dictionary<string, string> EnglishClassNameToCanonical = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Display"] = "DISPLAY",
        ["Display adapters"] = "DISPLAY",
        ["Media"] = "MEDIA",
        ["Sound, video and game controllers"] = "MEDIA",
        ["USB"] = "USB",
        ["Universal Serial Bus controllers"] = "USB",
        ["Universal Serial Bus devices"] = "USB",
        ["USBConnectorManagers"] = "USBConnectorManagers",
        ["USB Connector Managers"] = "USBConnectorManagers",
        ["System"] = "SYSTEM",
        ["System devices"] = "SYSTEM",
        ["SoftwareComponent"] = "SoftwareComponent",
        ["Software components"] = "SoftwareComponent",
        ["SoftwareDevice"] = "SoftwareDevice",
        ["Software devices"] = "SoftwareDevice",
        ["Extension"] = "Extension"
    };

    private readonly IDiagnosticLogger? _logger;

    public WmiPnpDriverEnumerator(IDiagnosticLogger? logger = null)
    {
        _logger = logger;
    }

    public Task<IReadOnlyList<PnpDriverPackageInfo>> EnumerateSignedDriversAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => EnumerateInternal(cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Parses pnputil.exe /enum-drivers output across both English and localized Windows installations
    /// using invariant oem*.inf filenames, Class GUIDs, and structural field order.
    /// </summary>
    public static IReadOnlyList<PnpDriverPackageInfo> ParsePnpUtilEnumDriversOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return Array.Empty<PnpDriverPackageInfo>();
        }

        var results = new List<PnpDriverPackageInfo>();
        var currentLines = new List<(string Key, string Value)>(8);

        foreach (string rawLine in output.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            {
                TryFlushBlock(currentLines, results);
                currentLines.Clear();
                continue;
            }

            int colonIndex = line.IndexOf(':');
            if (colonIndex <= 0 || colonIndex >= line.Length - 1)
            {
                continue;
            }

            string key = line[..colonIndex].Trim();
            string value = line[(colonIndex + 1)..].Trim();

            // Start a new block if a second Published Name appears without an intervening blank line.
            if (OemInfValueRegex().IsMatch(value) &&
                currentLines.Any(kv => OemInfValueRegex().IsMatch(kv.Value)))
            {
                TryFlushBlock(currentLines, results);
                currentLines.Clear();
            }

            currentLines.Add((key, value));
        }

        TryFlushBlock(currentLines, results);
        return results;
    }

    private IReadOnlyList<PnpDriverPackageInfo> EnumerateInternal(CancellationToken cancellationToken)
    {
        var list = new List<PnpDriverPackageInfo>();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT InfName, Manufacturer, DeviceName, DeviceClass, DriverVersion, DriverProviderName, HardWareID FROM Win32_PnPSignedDriver");
            searcher.Options.Timeout = TimeSpan.FromSeconds(10);

            using ManagementObjectCollection collection = searcher.Get();
            foreach (ManagementBaseObject obj in collection)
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
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Winmgmt may be stopped in Safe Mode; callers merge pnputil /enum-drivers output.
            _logger?.LogWarning("NvPurge", $"WMI Win32_PnPSignedDriver query unavailable ({ex.GetType().Name}): {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("NvPurge", $"WMI Win32_PnPSignedDriver query failed: {ex.Message}");
        }

        return list;
    }

    private static void TryFlushBlock(
        List<(string Key, string Value)> lines,
        List<PnpDriverPackageInfo> results)
    {
        if (lines.Count == 0)
        {
            return;
        }

        int publishedIdx = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (OemInfValueRegex().IsMatch(lines[i].Value))
            {
                publishedIdx = i;
                break;
            }
        }

        if (publishedIdx < 0)
        {
            return;
        }

        string publishedName = lines[publishedIdx].Value;
        string originalName = string.Empty;
        string providerName = string.Empty;
        string rawClassName = string.Empty;
        string classGuid = string.Empty;
        string driverVersion = string.Empty;

        int originalIdx = -1;
        int classGuidIdx = -1;
        int versionIdx = -1;

        for (int i = publishedIdx + 1; i < lines.Count; i++)
        {
            (string key, string value) = lines[i];

            if (originalIdx < 0 && value.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
            {
                originalIdx = i;
                originalName = value;
                continue;
            }

            if (classGuidIdx < 0 && ClassGuidValueRegex().IsMatch(value))
            {
                classGuidIdx = i;
                classGuid = value;
                continue;
            }

            if (versionIdx < 0)
            {
                Match versionMatch = DriverVersionValueRegex().Match(value);
                if (versionMatch.Success)
                {
                    versionIdx = i;
                    driverVersion = versionMatch.Value;
                    continue;
                }
            }

            if (string.Equals(key, "Provider Name", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "Driver package provider", StringComparison.OrdinalIgnoreCase))
            {
                providerName = value;
            }
            else if (string.Equals(key, "Class Name", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "Class", StringComparison.OrdinalIgnoreCase))
            {
                rawClassName = value;
            }
        }

        // Fallback for localized Windows output: Provider Name sits directly after Original Name
        // and before Class Name / Class GUID / Driver Version (never after Driver Version, which is Signer Name).
        int upperBound = classGuidIdx >= 0
            ? classGuidIdx
            : (versionIdx >= 0 ? versionIdx : lines.Count);

        if (string.IsNullOrEmpty(providerName))
        {
            int expectedProviderIdx = originalIdx >= 0 ? originalIdx + 1 : publishedIdx + 1;
            if (expectedProviderIdx < upperBound)
            {
                providerName = lines[expectedProviderIdx].Value;
            }
        }

        if (string.IsNullOrEmpty(rawClassName))
        {
            int expectedClassIdx = originalIdx >= 0 ? originalIdx + 2 : publishedIdx + 2;
            if (expectedClassIdx < upperBound)
            {
                rawClassName = lines[expectedClassIdx].Value;
            }
        }

        string canonicalClass = ResolveCanonicalDriverClass(classGuid, rawClassName);
        string displayDeviceName = string.IsNullOrWhiteSpace(originalName)
            ? $"DriverStore ({publishedName})"
            : $"{originalName} (DriverStore)";

        results.Add(new PnpDriverPackageInfo(
            InfName: publishedName,
            Manufacturer: providerName,
            DeviceName: displayDeviceName,
            DeviceClass: canonicalClass,
            DriverVersion: driverVersion,
            DriverProviderName: providerName,
            HardwareId: string.Empty));
    }

    private static string ResolveCanonicalDriverClass(string classGuid, string rawClassName)
    {
        if (!string.IsNullOrWhiteSpace(classGuid) &&
            ClassGuidToCanonicalName.TryGetValue(classGuid.Trim(), out string? fromGuid))
        {
            return fromGuid;
        }

        if (!string.IsNullOrWhiteSpace(rawClassName) &&
            EnglishClassNameToCanonical.TryGetValue(rawClassName.Trim(), out string? fromName))
        {
            return fromName;
        }

        return rawClassName.Trim();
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

    [GeneratedRegex(@"\Aoem[0-9]{1,6}\.inf\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OemInfValueRegex();

    [GeneratedRegex(@"\A\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ClassGuidValueRegex();

    [GeneratedRegex(@"\b\d+\.\d+\.\d+\.\d+\b", RegexOptions.CultureInvariant)]
    private static partial Regex DriverVersionValueRegex();
}
