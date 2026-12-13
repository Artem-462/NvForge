using System.Globalization;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Tweaks;

/// <summary>
/// Manages Windows Desktop Window Manager Multi-Plane Overlay (MPO) via HKLM\SOFTWARE\Microsoft\Windows\Dwm\OverlayTestMode.
/// </summary>
public sealed class MpoTweak
{
    public const string DwmRegistryPath = @"SOFTWARE\Microsoft\Windows\Dwm";
    public const string OverlayTestModeValueName = "OverlayTestMode";
    public const int DisabledValue = 5;

    private readonly IRegistryOperator _registry;
    private readonly IDiagnosticLogger _logger;

    public MpoTweak(IRegistryOperator registry, IDiagnosticLogger logger)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public MpoTweakState Inspect()
    {
        int? rawValue = ReadInt(_registry.GetValue(RegistryHiveKind.LocalMachine, DwmRegistryPath, OverlayTestModeValueName));
        bool isDisabled = rawValue == DisabledValue;
        return new MpoTweakState(isDisabled, rawValue);
    }

    public bool Apply(bool disableMpo, bool isDryRun)
    {
        MpoTweakState current = Inspect();
        if (current.IsDisabled == disableMpo && (!disableMpo ? current.RawOverlayTestMode is null : current.RawOverlayTestMode == DisabledValue))
        {
            return false;
        }

        if (isDryRun)
        {
            _logger.LogInfo(
                "SafeTweaks.MPO",
                disableMpo
                    ? $"[DRY-RUN] Would set HKLM\\{DwmRegistryPath}\\{OverlayTestModeValueName} = {DisabledValue} (Disable MPO)."
                    : $"[DRY-RUN] Would delete HKLM\\{DwmRegistryPath}\\{OverlayTestModeValueName} (Windows Default MPO).");
            return true;
        }

        if (disableMpo)
        {
            _registry.SetDwordValue(RegistryHiveKind.LocalMachine, DwmRegistryPath, OverlayTestModeValueName, DisabledValue);
            _logger.LogInfo("SafeTweaks.MPO", $"[OK] Disabled MPO ({OverlayTestModeValueName} = {DisabledValue}).");
        }
        else
        {
            _registry.DeleteValue(RegistryHiveKind.LocalMachine, DwmRegistryPath, OverlayTestModeValueName);
            _logger.LogInfo("SafeTweaks.MPO", $"[OK] Restored Windows Default MPO (removed {OverlayTestModeValueName}).");
        }

        return true;
    }

    public bool RestoreFromBaseline(int? originalOverlayTestMode, bool isDryRun)
    {
        MpoTweakState current = Inspect();
        if (current.RawOverlayTestMode == originalOverlayTestMode)
        {
            return false;
        }

        if (isDryRun)
        {
            _logger.LogInfo(
                "SafeTweaks.MPO",
                originalOverlayTestMode.HasValue
                    ? $"[DRY-RUN] Would restore {OverlayTestModeValueName} = {originalOverlayTestMode.Value}."
                    : $"[DRY-RUN] Would delete {OverlayTestModeValueName} to match original baseline.");
            return true;
        }

        if (originalOverlayTestMode.HasValue)
        {
            _registry.SetDwordValue(RegistryHiveKind.LocalMachine, DwmRegistryPath, OverlayTestModeValueName, originalOverlayTestMode.Value);
            _logger.LogInfo("SafeTweaks.MPO", $"[OK] Restored {OverlayTestModeValueName} = {originalOverlayTestMode.Value}.");
        }
        else
        {
            _registry.DeleteValue(RegistryHiveKind.LocalMachine, DwmRegistryPath, OverlayTestModeValueName);
            _logger.LogInfo("SafeTweaks.MPO", $"[OK] Deleted {OverlayTestModeValueName} to restore baseline.");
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
