using System.Text.RegularExpressions;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Services;

/// <summary>
/// Strict NVIDIA-only allowlists and anti-injection validators enforced before both scanning and mutating operations.
/// </summary>
public static partial class NvPurgeSafetyPolicy
{
    private static readonly char[] DangerousTokenChars =
        ['&', '|', ';', '"', '\'', '<', '>', '\r', '\n', '\0', '`', '$'];

    private static readonly string[] ExcludedVendorTokens =
    [
        "Microsoft",
        "Intel",
        "AMD",
        "Advanced Micro Devices",
        "Realtek",
        "Basic Display"
    ];

    public static IReadOnlySet<string> AllowedDriverClasses { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "DISPLAY",
        "MEDIA",
        "USB",
        "USBConnectorManagers",
        "SYSTEM",
        "SoftwareComponent",
        "SoftwareDevice",
        "Extension"
    };

    public static IReadOnlyList<string> AllowedServices { get; } =
    [
        "NVDisplay.ContainerLocalSystem",
        "NVDisplay.ContainerNetworkService",
        "NvTelemetryContainer",
        "NvContainerLocalSystem",
        "NvContainerNetworkService",
        "NVWMI",
        "NvBroadcast.ContainerLocalSystem",
        "NvFrameViewSdkService"
    ];

    private static readonly HashSet<string> AllowedServiceSet =
        new(AllowedServices, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> AllowedTaskPrefixes { get; } =
    [
        "NvTmRep",
        "NvDriverUpdateCheckDaily",
        "NvNodeLauncher",
        "NvProfileUpdater"
    ];

    public static IReadOnlyList<(RegistryHiveKind Hive, string SubKeyPath, bool RequiresAdmin)> AllowedRegistryRoots { get; } =
    [
        (RegistryHiveKind.LocalMachine, @"SOFTWARE\NVIDIA Corporation", true),
        (RegistryHiveKind.CurrentUser, @"SOFTWARE\NVIDIA Corporation", false),
        (RegistryHiveKind.LocalMachine, @"SOFTWARE\WOW6432Node\NVIDIA Corporation", true)
    ];

    public static bool IsValidOemInfName(string? infName) =>
        !string.IsNullOrWhiteSpace(infName) && OemInfRegex().IsMatch(infName);

    public static bool IsAllowedDriverPackage(PnpDriverPackageInfo? package)
    {
        if (package is null || !IsValidOemInfName(package.InfName))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(package.DeviceClass) ||
            !AllowedDriverClasses.Contains(package.DeviceClass.Trim()))
        {
            return false;
        }

        bool hasNvidiaVendor =
            package.Manufacturer.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            package.DriverProviderName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);

        if (!hasNvidiaVendor)
        {
            return false;
        }

        foreach (string excluded in ExcludedVendorTokens)
        {
            if (package.Manufacturer.Contains(excluded, StringComparison.OrdinalIgnoreCase) ||
                package.DriverProviderName.Contains(excluded, StringComparison.OrdinalIgnoreCase) ||
                package.DeviceName.Contains(excluded, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsAllowedService(string? serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName) ||
            serviceName.IndexOfAny(DangerousTokenChars) >= 0)
        {
            return false;
        }

        return SafeServiceNameRegex().IsMatch(serviceName) &&
               AllowedServiceSet.Contains(serviceName);
    }

    public static bool IsAllowedScheduledTask(string? taskPath, string? taskName = null)
    {
        if (string.IsNullOrWhiteSpace(taskPath) ||
            taskPath.IndexOfAny(DangerousTokenChars) >= 0 ||
            taskPath.Contains("..", StringComparison.Ordinal) ||
            taskPath.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        string normalized = taskPath.Trim();
        if (!normalized.StartsWith('\\'))
        {
            normalized = "\\" + normalized;
        }

        int lastSlash = normalized.LastIndexOf('\\');
        string folder = lastSlash <= 0 ? "\\" : normalized[..lastSlash];
        string leaf = lastSlash < normalized.Length - 1 ? normalized[(lastSlash + 1)..] : string.Empty;

        if (string.IsNullOrWhiteSpace(leaf) ||
            !SafeTaskLeafRegex().IsMatch(leaf))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(taskName) &&
            !string.Equals(leaf, taskName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Only allow NVIDIA tasks in the task root or under \NVIDIA.
        if (!string.Equals(folder, "\\", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(folder, @"\NVIDIA", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return AllowedTaskPrefixes.Any(prefix =>
            leaf.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<(string DirectoryPath, bool RequiresAdmin)> GetAllowedDirectories(IEnvironmentPathProvider env)
    {
        ArgumentNullException.ThrowIfNull(env);

        var list = new List<(string DirectoryPath, bool RequiresAdmin)>(6);
        AddIfValid(list, env.ProgramFiles, "NVIDIA Corporation", requiresAdmin: true);
        AddIfValid(list, env.ProgramFilesX86, "NVIDIA Corporation", requiresAdmin: true);
        AddIfValid(list, env.ProgramData, "NVIDIA Corporation", requiresAdmin: true);
        AddIfValid(list, env.LocalAppData, "NVIDIA", requiresAdmin: false);
        AddIfValid(list, env.LocalAppData, "NVIDIA Corporation", requiresAdmin: false);
        AddIfValid(list, env.SystemDriveRoot, "NVIDIA", requiresAdmin: true);
        return list;
    }

    public static bool IsAllowedDirectory(string? candidatePath, IEnvironmentPathProvider env)
    {
        ArgumentNullException.ThrowIfNull(env);

        if (string.IsNullOrWhiteSpace(candidatePath) ||
            candidatePath.IndexOfAny(DangerousTokenChars) >= 0 ||
            candidatePath.Contains("..", StringComparison.Ordinal) ||
            candidatePath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        string normalizedCandidate;
        try
        {
            normalizedCandidate = NormalizePath(candidatePath);
        }
        catch
        {
            return false;
        }

        foreach ((string allowedPath, _) in GetAllowedDirectories(env))
        {
            if (string.Equals(normalizedCandidate, NormalizePath(allowedPath), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsAllowedRegistryRoot(RegistryHiveKind hive, string? subKeyPath)
    {
        if (string.IsNullOrWhiteSpace(subKeyPath) ||
            subKeyPath.Contains("..", StringComparison.Ordinal) ||
            subKeyPath.IndexOfAny(DangerousTokenChars) >= 0)
        {
            return false;
        }

        string normalized = subKeyPath.Trim('\\', '/');
        foreach ((RegistryHiveKind allowedHive, string allowedSubKey, _) in AllowedRegistryRoots)
        {
            if (hive == allowedHive &&
                string.Equals(normalized, allowedSubKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd('\\', '/');

    internal static bool IsValidEnvironmentRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        string trimmed = root.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(DangerousTokenChars) >= 0)
        {
            return false;
        }

        return Path.IsPathRooted(trimmed);
    }

    private static void AddIfValid(
        ICollection<(string DirectoryPath, bool RequiresAdmin)> list,
        string? envRoot,
        string subPath,
        bool requiresAdmin)
    {
        if (!IsValidEnvironmentRoot(envRoot))
        {
            return;
        }

        string normalized = NormalizePath(Path.Combine(envRoot!.Trim(), subPath));
        if (!list.Any(item => string.Equals(item.DirectoryPath, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add((normalized, requiresAdmin));
        }
    }

    [GeneratedRegex(@"\Aoem[0-9]{1,6}\.inf\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OemInfRegex();

    [GeneratedRegex(@"\A[A-Za-z0-9._-]+\z")]
    private static partial Regex SafeServiceNameRegex();

    [GeneratedRegex(@"\A[A-Za-z0-9._ -]+\z")]
    private static partial Regex SafeTaskLeafRegex();
}
