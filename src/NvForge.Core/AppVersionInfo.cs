using System.Reflection;

namespace NvForge.Core;

public static class AppVersionInfo
{
    public const string FallbackVersion = "0.0.0";

    public static string Current => GetVersion(ResolvePreferredAssembly());

    public static string GetVersion(Assembly? assembly)
    {
        if (assembly is null)
        {
            return FallbackVersion;
        }

        string? informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        string? normalized = NormalizeVersionString(informational);
        if (!string.IsNullOrEmpty(normalized))
        {
            return normalized;
        }

        Version? assemblyVersion = assembly.GetName().Version;
        if (assemblyVersion is not null)
        {
            int build = Math.Max(0, assemblyVersion.Build);
            return assemblyVersion.Revision > 0
                ? $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{build}.{assemblyVersion.Revision}"
                : $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{build}";
        }

        return FallbackVersion;
    }

    public static string? NormalizeVersionString(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return null;
        }

        string trimmed = rawVersion.Trim();
        int plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
        {
            trimmed = trimmed[..plusIndex].Trim();
        }

        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..].Trim();
        }

        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static Assembly ResolvePreferredAssembly()
    {
        Assembly? entry = Assembly.GetEntryAssembly();
        string? entryName = entry?.GetName().Name;
        if (entry is not null &&
            !string.IsNullOrEmpty(entryName) &&
            entryName.StartsWith("NvForge", StringComparison.OrdinalIgnoreCase))
        {
            return entry;
        }

        return typeof(AppVersionInfo).Assembly;
    }
}
