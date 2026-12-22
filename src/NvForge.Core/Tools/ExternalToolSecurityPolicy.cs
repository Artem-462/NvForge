using System.Net;
using NvForge.Core.Infrastructure;

namespace NvForge.Core.Tools;

public sealed record ToolSecurityValidationResult(
    bool IsValid,
    Uri? ValidatedUri = null,
    string? FailureReason = null);

public sealed record ToolFileNameValidationResult(
    bool IsValid,
    string? ValidatedFileName = null,
    string? FailureReason = null);

/// <summary>
/// Enforces strict HTTPS-only host allowlists, manual redirect boundary checks,
/// and path-traversal-safe filenames for optional third-party helper tools.
/// </summary>
public static class ExternalToolSecurityPolicy
{
    private const string PresentMonApiHost = "api.github.com";
    private const string PresentMonApiPathPrefix = "/repos/GameTechDev/PresentMon/";
    private const string PresentMonGitHubHost = "github.com";
    private const string PresentMonGitHubPathPrefix = "/GameTechDev/PresentMon/";

    private static readonly HashSet<string> AllowedSevenZipHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "www.7-zip.org",
        "7-zip.org"
    };

    private static readonly HashSet<string> AllowedPresentMonAssetCdnHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static ToolSecurityValidationResult ValidateSevenZipUrl(string? url) =>
        ValidateUrl(
            url,
            uri => AllowedSevenZipHosts.Contains(uri.Host) && AllowedSevenZipHosts.Contains(uri.IdnHost),
            "7-Zip download");

    public static ToolSecurityValidationResult ValidateSevenZipRedirect(Uri currentUri, Uri? locationHeader) =>
        ValidateRedirect(currentUri, locationHeader, ValidateSevenZipUrl);

    public static ToolSecurityValidationResult ValidatePresentMonApiUrl(string? url) =>
        ValidateUrl(
            url,
            uri => string.Equals(uri.Host, PresentMonApiHost, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(uri.IdnHost, PresentMonApiHost, StringComparison.OrdinalIgnoreCase) &&
                   uri.AbsolutePath.StartsWith(PresentMonApiPathPrefix, StringComparison.OrdinalIgnoreCase),
            "PresentMon metadata API");

    public static ToolSecurityValidationResult ValidatePresentMonApiRedirect(Uri currentUri, Uri? locationHeader) =>
        ValidateRedirect(currentUri, locationHeader, ValidatePresentMonApiUrl);

    public static ToolSecurityValidationResult ValidatePresentMonDownloadUrl(string? url) =>
        ValidateUrl(
            url,
            IsPresentMonGitHubUri,
            "PresentMon asset download");

    public static ToolSecurityValidationResult ValidatePresentMonRedirect(Uri currentUri, Uri? locationHeader)
    {
        ArgumentNullException.ThrowIfNull(currentUri);

        if (locationHeader is null)
        {
            return new ToolSecurityValidationResult(false, FailureReason: "Redirect Location header is missing.");
        }

        Uri resolved;
        try
        {
            resolved = locationHeader.IsAbsoluteUri
                ? locationHeader
                : new Uri(currentUri, locationHeader);
        }
        catch (UriFormatException ex)
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"Malformed redirect target: {ex.Message}");
        }

        // CDN asset hosts are only permitted on redirect hops originating from github.com/GameTechDev/PresentMon/.
        bool originIsGitHubRepo = ValidatePresentMonDownloadUrl(currentUri.AbsoluteUri).IsValid;
        return ValidateUrl(
            resolved.AbsoluteUri,
            uri =>
            {
                if (IsPresentMonGitHubUri(uri))
                {
                    return true;
                }

                return originIsGitHubRepo && IsPresentMonCdnUri(uri);
            },
            "PresentMon asset redirect");
    }

    public static ToolSecurityValidationResult ValidatePresentMonFinalUri(
        Uri initialUri,
        Uri effectiveUri,
        bool followedRedirect)
    {
        ArgumentNullException.ThrowIfNull(initialUri);
        ArgumentNullException.ThrowIfNull(effectiveUri);

        if (!followedRedirect)
        {
            return ValidatePresentMonDownloadUrl(effectiveUri.AbsoluteUri);
        }

        bool originIsGitHubRepo = ValidatePresentMonDownloadUrl(initialUri.AbsoluteUri).IsValid;
        return ValidateUrl(
            effectiveUri.AbsoluteUri,
            uri => IsPresentMonGitHubUri(uri) || (originIsGitHubRepo && IsPresentMonCdnUri(uri)),
            "PresentMon effective download");
    }

    private static bool IsPresentMonGitHubUri(Uri uri) =>
        string.Equals(uri.Host, PresentMonGitHubHost, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(uri.IdnHost, PresentMonGitHubHost, StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith(PresentMonGitHubPathPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool IsPresentMonCdnUri(Uri uri) =>
        AllowedPresentMonAssetCdnHosts.Contains(uri.Host) &&
        AllowedPresentMonAssetCdnHosts.Contains(uri.IdnHost);

    public static ToolFileNameValidationResult ValidateSafeFileName(string? fileName, string requiredExtension)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return new ToolFileNameValidationResult(false, FailureReason: "Filename is empty.");
        }

        if (fileName.Length != fileName.Trim().Length)
        {
            return new ToolFileNameValidationResult(false, FailureReason: "Filename contains leading or trailing whitespace.");
        }

        foreach (char c in fileName)
        {
            if (char.IsControl(c))
            {
                return new ToolFileNameValidationResult(false, FailureReason: "Filename contains control characters.");
            }
        }

        if (fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains('/', StringComparison.Ordinal) ||
            fileName.Contains('\\', StringComparison.Ordinal) ||
            fileName.Contains(':', StringComparison.Ordinal))
        {
            return new ToolFileNameValidationResult(false, FailureReason: "Filename contains path traversal or separator characters.");
        }

        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return new ToolFileNameValidationResult(false, FailureReason: "Filename contains invalid Windows filename characters.");
        }

        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            return new ToolFileNameValidationResult(false, FailureReason: "Filename must be a single path segment.");
        }

        if (!string.IsNullOrWhiteSpace(requiredExtension))
        {
            if (!fileName.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase) ||
                fileName.Length <= requiredExtension.Length)
            {
                return new ToolFileNameValidationResult(false, FailureReason: $"Filename must end with '{requiredExtension}'.");
            }
        }

        int firstDot = fileName.IndexOf('.');
        string firstSegment = (firstDot >= 0 ? fileName[..firstDot] : fileName).TrimEnd();
        string baseName = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(firstSegment) ||
            string.IsNullOrWhiteSpace(baseName) ||
            ReservedWindowsDeviceNames.Contains(firstSegment) ||
            ReservedWindowsDeviceNames.Contains(baseName))
        {
            return new ToolFileNameValidationResult(false, FailureReason: "Filename uses a reserved Windows device name.");
        }

        return new ToolFileNameValidationResult(true, fileName);
    }

    public static string ResolveSafeDestinationPath(string targetDirectory, string fileName, string requiredExtension)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new ArgumentException("Target directory cannot be empty.", nameof(targetDirectory));
        }

        ToolFileNameValidationResult fileCheck = ValidateSafeFileName(fileName, requiredExtension);
        if (!fileCheck.IsValid || string.IsNullOrEmpty(fileCheck.ValidatedFileName))
        {
            throw new InvalidOperationException(fileCheck.FailureReason ?? "Invalid filename.");
        }

        string fullDirectory = Path.GetFullPath(targetDirectory);
        string normalizedPrefix = fullDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string candidate = Path.GetFullPath(Path.Combine(fullDirectory, fileCheck.ValidatedFileName));

        if (!candidate.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Resolved destination path escapes the target directory.");
        }

        return candidate;
    }

    private static ToolSecurityValidationResult ValidateRedirect(
        Uri currentUri,
        Uri? locationHeader,
        Func<string?, ToolSecurityValidationResult> validator)
    {
        ArgumentNullException.ThrowIfNull(currentUri);

        if (locationHeader is null)
        {
            return new ToolSecurityValidationResult(false, FailureReason: "Redirect Location header is missing.");
        }

        Uri resolved;
        try
        {
            resolved = locationHeader.IsAbsoluteUri
                ? locationHeader
                : new Uri(currentUri, locationHeader);
        }
        catch (UriFormatException ex)
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"Malformed redirect target: {ex.Message}");
        }

        return validator(resolved.AbsoluteUri);
    }

    private static ToolSecurityValidationResult ValidateUrl(
        string? url,
        Func<Uri, bool> isAllowedTarget,
        string urlKind)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"Empty {urlKind} URL.");
        }

        foreach (char c in url)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return new ToolSecurityValidationResult(false, FailureReason: $"Invalid whitespace or control character in {urlKind} URL.");
            }
        }

        if (SafeHttpHelper.ContainsPathTraversal(url, forbidBackslash: true))
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"Path traversal rejected in {urlKind} URL.");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"Malformed {urlKind} URL.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"Non-HTTPS scheme '{uri.Scheme}' rejected for {urlKind} URL.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Authority.Contains('@', StringComparison.Ordinal))
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"Userinfo (@) is prohibited in {urlKind} URL.");
        }

        if (uri.HostNameType != UriHostNameType.Dns || IPAddress.TryParse(uri.Host, out _))
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"IP address or non-DNS host '{uri.Host}' rejected for {urlKind} URL.");
        }

        if (!uri.IsDefaultPort || uri.Port != 443)
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"Non-standard port {uri.Port} rejected for {urlKind} URL.");
        }

        if (SafeHttpHelper.ContainsPathTraversal(uri.AbsolutePath, forbidBackslash: true))
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"Path traversal rejected in {urlKind} URL.");
        }

        if (!isAllowedTarget(uri))
        {
            return new ToolSecurityValidationResult(false, FailureReason: $"URL '{uri.AbsoluteUri}' is not in the verified {urlKind} allowlist.");
        }

        return new ToolSecurityValidationResult(true, uri);
    }
}
