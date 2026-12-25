using System.Net.Http;
using System.Text.RegularExpressions;
using NvForge.Core.Localization;

namespace NvForge.Core.Services;

public sealed record ErrorGuidance(
    string LocalizationKey,
    object[] FormatArgs);

/// <summary>
/// Translates low-level Win32, NVAPI, NVML, Authenticode, disk, and network errors into concise localized guidance.
/// </summary>
public static partial class ErrorGuidanceResolver
{
    public const int NvApiSettingNotFound = -160;
    public const int NvApiNotSupported = -157;
    public const int PnpUtilRebootRequired = 3010;
    public const int Win32AccessDenied = 5;

    public static ErrorGuidance Resolve(string? rawError, int? errorCode = null, Exception? exception = null)
    {
        string text = string.IsNullOrWhiteSpace(rawError)
            ? exception?.Message ?? string.Empty
            : rawError.Trim();

        int? detectedCode = errorCode ?? ExtractErrorCodeFromText(text);

        if (detectedCode == NvApiSettingNotFound ||
            text.Contains("NVAPI_SETTING_NOT_FOUND", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorGuidance("ErrGuide_NvApiSettingNotFound", []);
        }

        if (detectedCode == NvApiNotSupported ||
            text.Contains("NVAPI_NOT_SUPPORTED", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("NVML_ERROR_NOT_SUPPORTED", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorGuidance("ErrGuide_NvApiNotSupported", []);
        }

        if (text.Contains("nvapi64.dll", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("nvml.dll", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("NVAPI DRS unavailable", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("NVML is unavailable", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorGuidance("ErrGuide_MissingNvDriverLibs", []);
        }

        if (exception is UnauthorizedAccessException ||
            detectedCode == Win32AccessDenied ||
            text.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Administrator privileges", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("UnauthorizedAccess", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorGuidance("ErrGuide_AccessDenied", []);
        }

        if (text.Contains("WinVerifyTrust", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Authenticode", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Unexpected signer", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("untrusted setup.exe", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorGuidance("ErrGuide_AuthenticodeFailed", []);
        }

        if (detectedCode == PnpUtilRebootRequired ||
            (text.Contains("pnputil", StringComparison.OrdinalIgnoreCase) &&
             text.Contains("3010", StringComparison.Ordinal)))
        {
            return new ErrorGuidance("ErrGuide_PnpUtilRebootRequired", []);
        }

        if (text.Contains("InsufficientDiskSpace", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("free disk space", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("not enough space", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("insufficient disk", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorGuidance("ErrGuide_LowDiskSpace", []);
        }

        if (exception is HttpRequestException or TimeoutException ||
            text.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("No such host", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Unable to reach", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Offline", StringComparison.OrdinalIgnoreCase))
        {
            return new ErrorGuidance("ErrGuide_NetworkOffline", []);
        }

        return new ErrorGuidance(
            "ErrGuide_Generic",
            [string.IsNullOrWhiteSpace(text) ? "Unknown error" : text]);
    }

    public static string ResolveFormatted(
        ILocalizationService localization,
        string? rawError,
        int? errorCode = null,
        Exception? exception = null)
    {
        ArgumentNullException.ThrowIfNull(localization);
        ErrorGuidance guidance = Resolve(rawError, errorCode, exception);
        return guidance.FormatArgs.Length > 0
            ? localization.Format(guidance.LocalizationKey, guidance.FormatArgs)
            : localization.GetString(guidance.LocalizationKey);
    }

    private static int? ExtractErrorCodeFromText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        Match m = ParenthesizedSignedCodeRegex().Match(text);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int parsed))
        {
            return parsed;
        }

        if (text.Contains("-160", StringComparison.Ordinal))
        {
            return NvApiSettingNotFound;
        }

        if (text.Contains("-157", StringComparison.Ordinal))
        {
            return NvApiNotSupported;
        }

        return null;
    }

    [GeneratedRegex(@"\((-?\d{1,5})\)", RegexOptions.CultureInvariant)]
    private static partial Regex ParenthesizedSignedCodeRegex();
}
