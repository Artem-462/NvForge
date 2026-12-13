namespace NvForge.Core.Abstractions;

/// <summary>
/// Supported Windows Registry root hives for NvForge operations.
/// </summary>
public enum RegistryHiveKind
{
    LocalMachine = 0,
    CurrentUser = 1
}

/// <summary>
/// Abstracts read, snapshot export, DWORD update, and key-tree deletion against the Windows Registry.
/// </summary>
public interface IRegistryOperator
{
    bool KeyExists(RegistryHiveKind hive, string subKeyPath);
    object? GetValue(RegistryHiveKind hive, string subKeyPath, string valueName);
    IReadOnlyDictionary<string, object?> ExportKeyValues(RegistryHiveKind hive, string subKeyPath);
    void SetDwordValue(RegistryHiveKind hive, string subKeyPath, string valueName, int value);
    bool DeleteValue(RegistryHiveKind hive, string subKeyPath, string valueName);
    bool DeleteKeyTree(RegistryHiveKind hive, string subKeyPath);
}
