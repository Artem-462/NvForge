using System.Globalization;
using System.Text.RegularExpressions;

namespace NvForge.Core.Services;

/// <summary>
/// Formats raw Windows WMI/Registry NVIDIA driver metadata into user-friendly strings.
/// </summary>
public static partial class NvidiaDriverVersionFormatter
{
    [GeneratedRegex(@"^\d{3}\.\d{2}$")]
    private static partial Regex ShortVersionRegex();

    /// <summary>
    /// Converts a Windows WMI driver version (e.g., <c>32.0.15.6636</c>) to standard NVIDIA format (<c>566.36</c>).
    /// </summary>
    public static string FormatDriverVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return "Unknown";
        }

        string trimmed = rawVersion.Trim();
        if (ShortVersionRegex().IsMatch(trimmed))
        {
            return trimmed;
        }

        string[] parts = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 4)
        {
            return "Unknown";
        }

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int firstPart) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int secondPart) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int thirdPart) ||
            !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int fourthPart))
        {
            return "Unknown";
        }

        // Reject Windows inbox / Microsoft Basic Display Adapter versions (e.g., 10.0.19041.3636, 10.0.22621.1).
        // NVIDIA WDDM 4-part versions encode the branch leading digit in a 2-digit third segment (11..19).
        if ((firstPart == 10 && secondPart == 0) ||
            thirdPart < 11 ||
            thirdPart > 19 ||
            fourthPart > 9999)
        {
            return "Unknown";
        }

        int leadingBranchDigit = thirdPart % 10;
        string fourDigitTail = (fourthPart % 10000).ToString("D4", CultureInfo.InvariantCulture);
        string combinedFiveDigits = $"{leadingBranchDigit}{fourDigitTail}";

        return $"{combinedFiveDigits[..3]}.{combinedFiveDigits[3..]}";
    }

    public static bool IsMicrosoftBasicDisplayVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return false;
        }

        string[] parts = rawVersion.Trim().Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 4)
        {
            return false;
        }

        return int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int firstPart) &&
               int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int secondPart) &&
               int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int thirdPart) &&
               firstPart == 10 &&
               secondPart == 0 &&
               thirdPart >= 10000;
    }

    /// <summary>
    /// Converts a WMI DMTF date string (e.g., <c>20241203000000.000000-000</c>) into <c>yyyy-MM-dd</c>.
    /// </summary>
    public static string FormatWmiDriverDate(string? wmiDriverDate)
    {
        if (string.IsNullOrWhiteSpace(wmiDriverDate))
        {
            return "Unknown";
        }

        string trimmed = wmiDriverDate.Trim();
        if (trimmed.Length >= 8 &&
            DateOnly.TryParseExact(trimmed[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsedDate))
        {
            return parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (DateOnly.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly isoDate))
        {
            return isoDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return "Unknown";
    }

    /// <summary>
    /// Formats a byte count into a readable GiB/MiB string for GPU VRAM display.
    /// </summary>
    public static string FormatBytes(ulong bytes)
    {
        if (bytes == 0)
        {
            return "Unknown";
        }

        const double oneMiB = 1024.0 * 1024.0;
        const double oneGiB = oneMiB * 1024.0;

        if (bytes >= (ulong)oneGiB)
        {
            double gb = bytes / oneGiB;
            double rounded = Math.Round(gb);
            return Math.Abs(gb - rounded) < 0.08
                ? string.Create(CultureInfo.InvariantCulture, $"{rounded:F0} GB")
                : string.Create(CultureInfo.InvariantCulture, $"{gb:F1} GB");
        }

        double mb = bytes / oneMiB;
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(mb):F0} MB");
    }
}
