using System.Globalization;

namespace NvForge.Core.Services;

/// <summary>
/// Formats byte counts cleanly across B, KB, MB, and GB for cache and cleanup reporting.
/// </summary>
public static class ByteSizeFormatter
{
    public static string FormatDetailed(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;

        if (bytes >= gb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / gb:F2} GB");
        }

        if (bytes >= mb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / mb:F1} MB");
        }

        if (bytes >= kb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / kb:F1} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }
}
