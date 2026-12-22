using System.Net;
using System.Text.RegularExpressions;
using NvForge.Core.Infrastructure;

namespace NvForge.Core.DriverCatalog;

public sealed record SecurityValidationResult(
    bool IsValid,
    Uri? ValidatedUri = null,
    string? FailureReason = null);

public sealed record FileNameValidationResult(
    bool IsValid,
    string? ValidatedFileName = null,
    string? FailureReason = null);

/// <summary>
/// Enforces strict HTTPS-only NVIDIA host allowlists, redirect boundary checks,
/// and path-traversal-safe installer filename validation.
/// </summary>
public static partial class NvidiaDownloadSecurityPolicy
{
    [GeneratedRegex(@"^[a-z]{2}\.download\.nvidia\.com$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex RegionalDownloadHostRegex();

    private static readonly HashSet<string> AllowedDownloadHostsSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "us.download.nvidia.com",
        "international.download.nvidia.com",
        "uk.download.nvidia.com",
        "download.nvidia.com"
    };

    private static readonly HashSet<string> AllowedReleaseNotesHostsSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "www.nvidia.com",
        "nvidia.com",
        "us.download.nvidia.com",
        "international.download.nvidia.com",
        "uk.download.nvidia.com",
        "download.nvidia.com"
    };

    private static readonly HashSet<string> AllowedCatalogHostsSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "www.nvidia.com",
        "gfwsl.geforce.com"
    };

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static IReadOnlySet<string> AllowedDownloadHosts => AllowedDownloadHostsSet;
    public static IReadOnlySet<string> AllowedReleaseNotesHosts => AllowedReleaseNotesHostsSet;

    public static bool IsAllowedDownloadHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        return AllowedDownloadHostsSet.Contains(host) || RegionalDownloadHostRegex().IsMatch(host);
    }

    public static bool IsAllowedReleaseNotesHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        return AllowedReleaseNotesHostsSet.Contains(host) || RegionalDownloadHostRegex().IsMatch(host);
    }

    public static SecurityValidationResult ValidateDownloadUrl(string? url) =>
        ValidateUrlAgainstAllowlist(url, IsAllowedDownloadHost, "download");

    public static SecurityValidationResult ValidateReleaseNotesUrl(string? url) =>
        ValidateUrlAgainstAllowlist(url, IsAllowedReleaseNotesHost, "release notes");

    public static SecurityValidationResult ValidateCatalogUrl(string? url)
    {
        SecurityValidationResult hostCheck = ValidateUrlAgainstAllowlist(
            url,
            host => AllowedCatalogHostsSet.Contains(host),
            "catalog");
        if (!hostCheck.IsValid || hostCheck.ValidatedUri is null)
        {
            return hostCheck;
        }

        Uri uri = hostCheck.ValidatedUri;
        bool allowedPath =
            (string.Equals(uri.Host, "www.nvidia.com", StringComparison.OrdinalIgnoreCase) &&
             uri.AbsolutePath.StartsWith("/Download/API/", StringComparison.OrdinalIgnoreCase)) ||
            (string.Equals(uri.Host, "gfwsl.geforce.com", StringComparison.OrdinalIgnoreCase) &&
             uri.AbsolutePath.StartsWith("/services_toolkit/services/com/nvidia/services/", StringComparison.OrdinalIgnoreCase));

        if (!allowedPath)
        {
            return new SecurityValidationResult(
                false,
                FailureReason: $"Path '{uri.AbsolutePath}' is outside the NVIDIA catalog API allowlist.");
        }

        return hostCheck;
    }

    public static SecurityValidationResult ValidateCatalogRedirect(Uri currentUri, Uri? locationHeader)
    {
        ArgumentNullException.ThrowIfNull(currentUri);

        if (locationHeader is null)
        {
            return new SecurityValidationResult(false, FailureReason: "Redirect target Location header is missing.");
        }

        Uri resolvedUri;
        try
        {
            resolvedUri = locationHeader.IsAbsoluteUri
                ? locationHeader
                : new Uri(currentUri, locationHeader);
        }
        catch (UriFormatException ex)
        {
            return new SecurityValidationResult(false, FailureReason: $"Malformed redirect target: {ex.Message}");
        }

        return ValidateCatalogUrl(resolvedUri.AbsoluteUri);
    }

    public static SecurityValidationResult ValidateRedirectTarget(Uri currentUri, Uri? locationHeader)
    {
        ArgumentNullException.ThrowIfNull(currentUri);

        if (locationHeader is null)
        {
            return new SecurityValidationResult(false, FailureReason: "Redirect target Location header is missing.");
        }

        Uri resolvedUri;
        try
        {
            resolvedUri = locationHeader.IsAbsoluteUri
                ? locationHeader
                : new Uri(currentUri, locationHeader);
        }
        catch (UriFormatException ex)
        {
            return new SecurityValidationResult(false, FailureReason: $"Malformed redirect target: {ex.Message}");
        }

        return ValidateDownloadUrl(resolvedUri.AbsoluteUri);
    }

    public static FileNameValidationResult ValidateInstallerFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return new FileNameValidationResult(false, FailureReason: "Installer filename is empty.");
        }

        if (fileName.Length != fileName.Trim().Length)
        {
            return new FileNameValidationResult(false, FailureReason: "Installer filename contains leading or trailing whitespace.");
        }

        foreach (char c in fileName)
        {
            if (char.IsControl(c))
            {
                return new FileNameValidationResult(false, FailureReason: "Installer filename contains control characters.");
            }
        }

        if (fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains('/', StringComparison.Ordinal) ||
            fileName.Contains('\\', StringComparison.Ordinal) ||
            fileName.Contains(':', StringComparison.Ordinal))
        {
            return new FileNameValidationResult(false, FailureReason: "Installer filename contains path traversal or separator characters.");
        }

        char[] invalidChars = Path.GetInvalidFileNameChars();
        if (fileName.IndexOfAny(invalidChars) >= 0)
        {
            return new FileNameValidationResult(false, FailureReason: "Installer filename contains invalid Windows filename characters.");
        }

        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            return new FileNameValidationResult(false, FailureReason: "Installer filename must be a single filename segment.");
        }

        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || fileName.Length <= 4)
        {
            return new FileNameValidationResult(false, FailureReason: "Installer filename must have a valid .exe extension.");
        }

        int firstDot = fileName.IndexOf('.');
        string firstSegment = (firstDot >= 0 ? fileName[..firstDot] : fileName).TrimEnd();
        string baseName = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(firstSegment) ||
            string.IsNullOrWhiteSpace(baseName) ||
            ReservedWindowsDeviceNames.Contains(firstSegment) ||
            ReservedWindowsDeviceNames.Contains(baseName))
        {
            return new FileNameValidationResult(false, FailureReason: "Installer filename uses a reserved Windows device name.");
        }

        return new FileNameValidationResult(true, fileName);
    }

    public static FileNameValidationResult ExtractAndValidateFileNameFromUrl(Uri validatedDownloadUri)
    {
        ArgumentNullException.ThrowIfNull(validatedDownloadUri);

        string[] segments = validatedDownloadUri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (segments.Length == 0)
        {
            return new FileNameValidationResult(false, FailureReason: "Download URL does not contain a filename segment.");
        }

        string rawSegment = Uri.UnescapeDataString(segments[^1]);
        return ValidateInstallerFileName(rawSegment);
    }

    public static string ResolveSafeDestinationPath(string targetDirectory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new ArgumentException("Target directory cannot be empty.", nameof(targetDirectory));
        }

        FileNameValidationResult fileCheck = ValidateInstallerFileName(fileName);
        if (!fileCheck.IsValid || string.IsNullOrEmpty(fileCheck.ValidatedFileName))
        {
            throw new InvalidOperationException(fileCheck.FailureReason ?? "Invalid installer filename.");
        }

        string fullDirectory = Path.GetFullPath(targetDirectory);
        string normalizedDirPrefix = fullDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string candidatePath = Path.GetFullPath(Path.Combine(fullDirectory, fileCheck.ValidatedFileName));

        if (!candidatePath.StartsWith(normalizedDirPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Resolved destination path escapes the target directory.");
        }

        return candidatePath;
    }

    private static SecurityValidationResult ValidateUrlAgainstAllowlist(
        string? url,
        Func<string, bool> isAllowedHost,
        string urlKind)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return new SecurityValidationResult(false, FailureReason: $"Empty {urlKind} URL.");
        }

        foreach (char c in url)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return new SecurityValidationResult(false, FailureReason: $"Invalid whitespace or control character in {urlKind} URL.");
            }
        }

        if (SafeHttpHelper.ContainsPathTraversal(url, forbidBackslash: true))
        {
            return new SecurityValidationResult(false, FailureReason: $"Path traversal rejected in {urlKind} URL.");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return new SecurityValidationResult(false, FailureReason: $"Malformed {urlKind} URL.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new SecurityValidationResult(false, FailureReason: $"Non-HTTPS scheme '{uri.Scheme}' rejected for {urlKind} URL.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Authority.Contains('@', StringComparison.Ordinal))
        {
            return new SecurityValidationResult(false, FailureReason: $"Userinfo (@) is prohibited in {urlKind} URL.");
        }

        if (uri.HostNameType != UriHostNameType.Dns || IPAddress.TryParse(uri.Host, out _))
        {
            return new SecurityValidationResult(false, FailureReason: $"IP address or non-DNS host '{uri.Host}' rejected for {urlKind} URL.");
        }

        if (!uri.IsDefaultPort || uri.Port != 443)
        {
            return new SecurityValidationResult(false, FailureReason: $"Non-standard port {uri.Port} rejected for {urlKind} URL.");
        }

        if (SafeHttpHelper.ContainsPathTraversal(uri.AbsolutePath, forbidBackslash: true))
        {
            return new SecurityValidationResult(false, FailureReason: $"Path traversal rejected in {urlKind} URL.");
        }

        if (!isAllowedHost(uri.Host) || !isAllowedHost(uri.IdnHost))
        {
            return new SecurityValidationResult(false, FailureReason: $"Host '{uri.Host}' is not in the verified NVIDIA {urlKind} allowlist.");
        }

        return new SecurityValidationResult(true, uri);
    }
}
