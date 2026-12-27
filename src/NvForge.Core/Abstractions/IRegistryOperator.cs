namespace NvForge.Core.Abstractions;

public enum RegistryHiveKind
{
    LocalMachine = 0,
    CurrentUser = 1
}

public interface IRegistryOperator
{
    bool KeyExists(RegistryHiveKind hive, string subKeyPath);
    object? GetValue(RegistryHiveKind hive, string subKeyPath, string valueName);
    IReadOnlyDictionary<string, object?> ExportKeyValues(RegistryHiveKind hive, string subKeyPath);
    void SetDwordValue(RegistryHiveKind hive, string subKeyPath, string valueName, int value);
    bool DeleteValue(RegistryHiveKind hive, string subKeyPath, string valueName);
    bool DeleteKeyTree(RegistryHiveKind hive, string subKeyPath);
}
