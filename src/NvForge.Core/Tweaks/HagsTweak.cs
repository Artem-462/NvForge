using System.Globalization;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Tweaks;

/// <summary>
/// Manages Hardware-Accelerated GPU Scheduling (HAGS) via HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode.
/// </summary>
public sealed class HagsTweak
{
    public const string GraphicsDriversPath = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    public const string HwSchModeValueName = "HwSchMode";
    public const int DisabledValue = 1;
    public const int EnabledValue = 2;
    public const int Windows11MinBuild = 22000;

    private readonly IRegistryOperator _registry;
    private readonly IDiagnosticLogger _logger;
    private readonly Func<int> _osBuildProvider;

    public HagsTweak(
        IRegistryOperator registry,
        IDiagnosticLogger logger,
        Func<int>? osBuildProvider = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _osBuildProvider = osBuildProvider ?? (() => Environment.OSVersion.Version.Build);
    }

    public HagsTweakState Inspect()
    {
        int? raw = ReadInt(_registry.GetValue(RegistryHiveKind.LocalMachine, GraphicsDriversPath, HwSchModeValueName));
        bool isEnabled = raw.HasValue
            ? raw.Value == EnabledValue
            : _osBuildProvider() >= Windows11MinBuild;
        return new HagsTweakState(IsEnabled: isEnabled, RawHwSchMode: raw);
    }

    public bool Apply(bool enableHags, bool isDryRun)
    {
        HagsTweakState current = Inspect();
        int desired = enableHags ? EnabledValue : DisabledValue;
        if (current.RawHwSchMode == desired || (current.RawHwSchMode is null && current.IsEnabled == enableHags))
        {
            return false;
        }

        if (isDryRun)
        {
            _logger.LogInfo(
                "SafeTweaks.HAGS",
                $"[DRY-RUN] Would set HKLM\\{GraphicsDriversPath}\\{HwSchModeValueName} = {desired} ({(enableHags ? "Enabled" : "Disabled")}).");
            return true;
        }

        _registry.SetDwordValue(RegistryHiveKind.LocalMachine, GraphicsDriversPath, HwSchModeValueName, desired);
        _logger.LogInfo("SafeTweaks.HAGS", $"[OK] Set {HwSchModeValueName} = {desired}.");
        return true;
    }

    public bool RestoreFromBaseline(int? originalHwSchMode, bool isDryRun)
    {
        HagsTweakState current = Inspect();
        if (current.RawHwSchMode == originalHwSchMode)
        {
            return false;
        }

        if (isDryRun)
        {
            _logger.LogInfo(
                "SafeTweaks.HAGS",
                originalHwSchMode.HasValue
                    ? $"[DRY-RUN] Would restore {HwSchModeValueName} = {originalHwSchMode.Value}."
                    : $"[DRY-RUN] Would delete {HwSchModeValueName} to match original baseline.");
            return true;
        }

        if (originalHwSchMode.HasValue)
        {
            _registry.SetDwordValue(RegistryHiveKind.LocalMachine, GraphicsDriversPath, HwSchModeValueName, originalHwSchMode.Value);
            _logger.LogInfo("SafeTweaks.HAGS", $"[OK] Restored {HwSchModeValueName} = {originalHwSchMode.Value}.");
        }
        else
        {
            _registry.DeleteValue(RegistryHiveKind.LocalMachine, GraphicsDriversPath, HwSchModeValueName);
            _logger.LogInfo("SafeTweaks.HAGS", $"[OK] Deleted {HwSchModeValueName} to restore baseline.");
        }

        return true;
    }

    private static int? ReadInt(object? raw)
    {
        if (raw is null)
        {
            return null;
        }

        try
        {
            return Convert.ToInt32(raw, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }
}
