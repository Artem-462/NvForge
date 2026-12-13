using System.Text.RegularExpressions;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Tweaks;

/// <summary>
/// Strict NVIDIA-only allowlist guard for PCIe MSI Mode registry mutations.
/// </summary>
public static partial class MsiModeSafetyPolicy
{
    private const string EnumPrefix = @"SYSTEM\CurrentControlSet\Enum\";
    private const string MsiSuffix = @"\Device Parameters\Interrupt Management\MessageSignaledInterruptProperties";
    private const string AffinitySuffix = @"\Device Parameters\Interrupt Management\Affinity Policy";

    private static readonly string[] ForbiddenVendorIds =
    [
        "VEN_8086", // Intel
        "VEN_1002", // AMD
        "VEN_1022", // AMD
        "VEN_10EC", // Realtek
        "VEN_144D", // Samsung NVMe
        "VEN_15B7", // Sandisk/WD NVMe
        "VEN_1B21", // ASMedia
        "VEN_1912"  // Renesas
    ];

    private static readonly string[] ForbiddenNameTokens =
    [
        "Intel",
        "AMD",
        "Advanced Micro Devices",
        "Realtek",
        "Microsoft Basic Display"
    ];

    public static bool IsValidNvidiaPciInstanceId(string? deviceInstanceId)
    {
        if (string.IsNullOrWhiteSpace(deviceInstanceId))
        {
            return false;
        }

        string trimmed = deviceInstanceId.Trim();
        if (!trimmed.StartsWith(@"PCI\VEN_10DE&", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(['/', '"', '\'', '<', '>', '|', ';', '`', '$', '\r', '\n', '\0']) >= 0 ||
            trimmed.Any(char.IsWhiteSpace))
        {
            return false;
        }

        foreach (string forbiddenVendor in ForbiddenVendorIds)
        {
            if (trimmed.Contains(forbiddenVendor, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return NvidiaPciInstanceRegex().IsMatch(trimmed);
    }

    public static bool IsAllowedNvidiaDisplayDevice(PciDisplayDeviceInfo? device)
    {
        if (device is null)
        {
            return false;
        }

        if (!string.Equals(device.PnpClass?.Trim(), "Display", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IsValidNvidiaPciInstanceId(device.DeviceInstanceId))
        {
            return false;
        }

        foreach (string token in ForbiddenNameTokens)
        {
            if (device.Name.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                device.Manufacturer.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryBuildValidatedRegistryPaths(
        string? deviceInstanceId,
        out string msiPropertiesSubKey,
        out string affinityPolicySubKey)
    {
        msiPropertiesSubKey = string.Empty;
        affinityPolicySubKey = string.Empty;

        if (!IsValidNvidiaPciInstanceId(deviceInstanceId))
        {
            return false;
        }

        string normalizedId = deviceInstanceId!.Trim();
        msiPropertiesSubKey = EnumPrefix + normalizedId + MsiSuffix;
        affinityPolicySubKey = EnumPrefix + normalizedId + AffinitySuffix;
        return true;
    }

    [GeneratedRegex(
        @"\APCI\\VEN_10DE&DEV_[0-9A-F]{4}(?:&SUBSYS_[0-9A-F]{8})?(?:&REV_[0-9A-F]{2})?\\[A-Za-z0-9&_-]+\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)]
    private static partial Regex NvidiaPciInstanceRegex();
}
