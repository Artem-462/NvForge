using Microsoft.Win32;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// 64-bit Windows Registry implementation for read, snapshot export, DWORD update, and key-tree deletion.
/// </summary>
public sealed class WindowsRegistryOperator : IRegistryOperator
{
    public bool KeyExists(RegistryHiveKind hive, string subKeyPath)
    {
        if (string.IsNullOrWhiteSpace(subKeyPath))
        {
            return false;
        }

        using RegistryKey root = OpenBase(hive);
        using RegistryKey? key = root.OpenSubKey(subKeyPath, writable: false);
        return key is not null;
    }

    public object? GetValue(RegistryHiveKind hive, string subKeyPath, string valueName)
    {
        if (string.IsNullOrWhiteSpace(subKeyPath))
        {
            return null;
        }

        using RegistryKey root = OpenBase(hive);
        using RegistryKey? key = root.OpenSubKey(subKeyPath, writable: false);
        return key?.GetValue(valueName);
    }

    public IReadOnlyDictionary<string, object?> ExportKeyValues(RegistryHiveKind hive, string subKeyPath)
    {
        var snapshot = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(subKeyPath))
        {
            return snapshot;
        }

        using RegistryKey root = OpenBase(hive);
        using RegistryKey? key = root.OpenSubKey(subKeyPath, writable: false);
        if (key is null)
        {
            return snapshot;
        }

        ExportRecursive(key, string.Empty, snapshot, depth: 0);
        return snapshot;
    }

    public void SetDwordValue(RegistryHiveKind hive, string subKeyPath, string valueName, int value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subKeyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(valueName);

        using RegistryKey root = OpenBase(hive);
        using RegistryKey key = root.CreateSubKey(subKeyPath, writable: true);
        key.SetValue(valueName, value, RegistryValueKind.DWord);
    }

    public bool DeleteValue(RegistryHiveKind hive, string subKeyPath, string valueName)
    {
        if (string.IsNullOrWhiteSpace(subKeyPath) || string.IsNullOrWhiteSpace(valueName))
        {
            return false;
        }

        using RegistryKey root = OpenBase(hive);
        using RegistryKey? key = root.OpenSubKey(subKeyPath, writable: true);
        if (key is null)
        {
            return false;
        }

        if (key.GetValue(valueName) is null)
        {
            return false;
        }

        key.DeleteValue(valueName, throwOnMissingValue: false);
        return true;
    }

    public bool DeleteKeyTree(RegistryHiveKind hive, string subKeyPath)
    {
        if (string.IsNullOrWhiteSpace(subKeyPath))
        {
            return false;
        }

        using RegistryKey root = OpenBase(hive);
        using RegistryKey? existing = root.OpenSubKey(subKeyPath, writable: false);
        if (existing is null)
        {
            return false;
        }

        root.DeleteSubKeyTree(subKeyPath, throwOnMissingSubKey: false);
        return true;
    }

    private static RegistryKey OpenBase(RegistryHiveKind hive) => hive switch
    {
        RegistryHiveKind.LocalMachine => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
        RegistryHiveKind.CurrentUser => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
        _ => throw new ArgumentOutOfRangeException(nameof(hive), hive, "Unsupported registry hive.")
    };

    private static void ExportRecursive(
        RegistryKey currentKey,
        string prefix,
        IDictionary<string, object?> target,
        int depth)
    {
        if (depth > 5 || target.Count >= 500)
        {
            return;
        }

        foreach (string valueName in currentKey.GetValueNames())
        {
            if (target.Count >= 500)
            {
                return;
            }

            string displayName = string.IsNullOrEmpty(valueName) ? "(Default)" : valueName;
            string fullKey = string.IsNullOrEmpty(prefix) ? displayName : $"{prefix}\\{displayName}";
            object? raw = currentKey.GetValue(valueName);
            target[fullKey] = SanitizeForJson(raw);
        }

        foreach (string subKeyName in currentKey.GetSubKeyNames())
        {
            if (target.Count >= 500)
            {
                return;
            }

            try
            {
                using RegistryKey? child = currentKey.OpenSubKey(subKeyName, writable: false);
                if (child is null)
                {
                    continue;
                }

                string nextPrefix = string.IsNullOrEmpty(prefix) ? subKeyName : $"{prefix}\\{subKeyName}";
                ExportRecursive(child, nextPrefix, target, depth + 1);
            }
            catch
            {
                // Skip unreadable subkeys gracefully during snapshot export.
            }
        }
    }

    private static object? SanitizeForJson(object? raw) => raw switch
    {
        null => null,
        string or int or long or uint or ulong or bool => raw,
        string[] arr => arr,
        byte[] bytes => Convert.ToHexString(bytes),
        _ => raw.ToString()
    };
}
