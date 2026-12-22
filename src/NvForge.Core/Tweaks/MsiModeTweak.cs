using System.Globalization;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Tweaks;

/// <summary>
/// Reads and safely toggles PCIe Message Signaled Interrupts (MSI Mode) strictly for NVIDIA display GPUs.
/// </summary>
public sealed class MsiModeTweak
{
    public const string MsiSupportedValueName = "MSISupported";
    public const string DevicePriorityValueName = "DevicePriority";

    private readonly IPciDeviceEnumerator _pciEnumerator;
    private readonly IRegistryOperator _registry;
    private readonly IDiagnosticLogger _logger;

    public MsiModeTweak(
        IPciDeviceEnumerator pciEnumerator,
        IRegistryOperator registry,
        IDiagnosticLogger logger)
    {
        _pciEnumerator = pciEnumerator ?? throw new ArgumentNullException(nameof(pciEnumerator));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<MsiModeTweakState> InspectAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<PciDisplayDeviceInfo> devices =
            await _pciEnumerator.EnumerateDisplayDevicesAsync(cancellationToken).ConfigureAwait(false);

        var nvidiaDevices = new List<MsiModeDeviceState>();
        int rejectedCount = 0;

        foreach (PciDisplayDeviceInfo device in devices)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!MsiModeSafetyPolicy.IsAllowedNvidiaDisplayDevice(device))
            {
                rejectedCount++;
                continue;
            }

            if (!MsiModeSafetyPolicy.TryBuildValidatedRegistryPaths(
                    device.DeviceInstanceId,
                    out string msiSubKey,
                    out string affinitySubKey))
            {
                rejectedCount++;
                continue;
            }

            int? rawMsi = ReadIntValue(_registry.GetValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiSupportedValueName));
            int? rawPriority = ReadIntValue(_registry.GetValue(RegistryHiveKind.LocalMachine, affinitySubKey, DevicePriorityValueName));

            MsiDevicePriority priority = rawPriority switch
            {
                2 => MsiDevicePriority.Normal,
                3 => MsiDevicePriority.High,
                _ => MsiDevicePriority.Undefined
            };

            nvidiaDevices.Add(new MsiModeDeviceState(
                device.DeviceInstanceId.Trim(),
                device.Name,
                device.Manufacturer,
                IsMsiEnabled: rawMsi == 1,
                RawMsiSupported: rawMsi,
                Priority: priority,
                RawDevicePriority: rawPriority));
        }

        bool anyEnabled = nvidiaDevices.Any(d => d.IsMsiEnabled);
        MsiDevicePriority effectivePriority = nvidiaDevices.FirstOrDefault()?.Priority ?? MsiDevicePriority.Undefined;

        return new MsiModeTweakState(nvidiaDevices, rejectedCount, anyEnabled, effectivePriority);
    }

    public (int Applied, int Rejected, bool Changed) Apply(
        IReadOnlyList<MsiModeDeviceState> targetDevices,
        bool enableMsiMode,
        MsiDevicePriority priority,
        bool isDryRun)
    {
        ArgumentNullException.ThrowIfNull(targetDevices);

        int applied = 0;
        int rejected = 0;
        bool changed = false;

        foreach (MsiModeDeviceState device in targetDevices)
        {
            if (!MsiModeSafetyPolicy.TryBuildValidatedRegistryPaths(
                    device.DeviceInstanceId,
                    out string msiSubKey,
                    out string affinitySubKey))
            {
                rejected++;
                _logger.LogError("SafeTweaks.MSI", $"[BLOCKED] Rejected non-NVIDIA or unsafe PCI device path '{device.DeviceInstanceId}'.");
                continue;
            }

            int desiredMsi = enableMsiMode ? 1 : 0;
            bool msiDiffers = device.RawMsiSupported != desiredMsi;
            bool priorityDiffers = device.Priority != priority;

            if (!msiDiffers && !priorityDiffers)
            {
                continue;
            }

            if (isDryRun)
            {
                _logger.LogInfo(
                    "SafeTweaks.MSI",
                    $"[DRY-RUN] Would set {MsiSupportedValueName}={desiredMsi} and {DevicePriorityValueName}={priority} on '{device.DeviceInstanceId}'.");
                applied++;
                changed = true;
                continue;
            }

            _registry.SetDwordValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiSupportedValueName, desiredMsi);
            if (priority == MsiDevicePriority.Undefined)
            {
                _registry.DeleteValue(RegistryHiveKind.LocalMachine, affinitySubKey, DevicePriorityValueName);
            }
            else
            {
                _registry.SetDwordValue(RegistryHiveKind.LocalMachine, affinitySubKey, DevicePriorityValueName, (int)priority);
            }

            _logger.LogInfo(
                "SafeTweaks.MSI",
                $"[OK] Set {MsiSupportedValueName}={desiredMsi}, {DevicePriorityValueName}={priority} on '{device.DeviceInstanceId}'.");
            applied++;
            changed = true;
        }

        return (applied, rejected, changed);
    }

    public (int Restored, int Rejected, bool Changed) RestoreWithoutBaseline(
        IReadOnlyList<MsiModeDeviceState> targetDevices,
        bool isDryRun)
    {
        ArgumentNullException.ThrowIfNull(targetDevices);

        int restored = 0;
        int rejected = 0;
        bool changed = false;

        foreach (MsiModeDeviceState device in targetDevices)
        {
            if (!MsiModeSafetyPolicy.TryBuildValidatedRegistryPaths(
                    device.DeviceInstanceId,
                    out _,
                    out string affinitySubKey))
            {
                rejected++;
                _logger.LogError("SafeTweaks.MSI", $"[BLOCKED] Rejected non-NVIDIA or unsafe PCI device path '{device.DeviceInstanceId}'.");
                continue;
            }

            bool modernInfDefault = SafeTweaksPresets.IsDriverDefaultMsiEnabledForDeviceName(device.DeviceName);
            string currentMsiDesc = device.RawMsiSupported.HasValue
                ? device.RawMsiSupported.Value.ToString(CultureInfo.InvariantCulture)
                : "<unset>";

            _logger.LogInfo(
                "SafeTweaks.MSI",
                $"Preserving current MSISupported={currentMsiDesc} on '{device.DeviceInstanceId}' ({device.DeviceName}, driverInfDefaultMsi={modernInfDefault}) because no valid baseline snapshot is available.");

            if (device.Priority == MsiDevicePriority.Undefined)
            {
                continue;
            }

            if (isDryRun)
            {
                _logger.LogInfo(
                    "SafeTweaks.MSI",
                    $"[DRY-RUN] Would reset {DevicePriorityValueName} to Undefined on '{device.DeviceInstanceId}' while preserving {MsiSupportedValueName}.");
                restored++;
                changed = true;
                continue;
            }

            _registry.DeleteValue(RegistryHiveKind.LocalMachine, affinitySubKey, DevicePriorityValueName);
            _logger.LogInfo(
                "SafeTweaks.MSI",
                $"[OK] Reset {DevicePriorityValueName} to Undefined on '{device.DeviceInstanceId}' while preserving {MsiSupportedValueName}.");
            restored++;
            changed = true;
        }

        return (restored, rejected, changed);
    }

    public (int Restored, int Rejected, bool Changed) RestoreFromBaseline(
        IReadOnlyList<MsiDeviceBaselineEntry> entries,
        bool isDryRun)
    {
        ArgumentNullException.ThrowIfNull(entries);

        int restored = 0;
        int rejected = 0;
        bool changed = false;

        foreach (MsiDeviceBaselineEntry entry in entries)
        {
            if (!MsiModeSafetyPolicy.TryBuildValidatedRegistryPaths(
                    entry.DeviceInstanceId,
                    out string msiSubKey,
                    out string affinitySubKey))
            {
                rejected++;
                _logger.LogError("SafeTweaks.MSI", $"[BLOCKED] Rejected unsafe PCI device path in baseline '{entry.DeviceInstanceId}'.");
                continue;
            }

            if (isDryRun)
            {
                _logger.LogInfo(
                    "SafeTweaks.MSI",
                    $"[DRY-RUN] Would restore '{entry.DeviceInstanceId}' MSISupported={entry.OriginalMsiSupported?.ToString(CultureInfo.InvariantCulture) ?? "<delete>"}, DevicePriority={entry.OriginalDevicePriority?.ToString(CultureInfo.InvariantCulture) ?? "<delete>"}.");
                restored++;
                changed = true;
                continue;
            }

            if (entry.OriginalMsiSupported.HasValue)
            {
                _registry.SetDwordValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiSupportedValueName, entry.OriginalMsiSupported.Value);
            }
            else
            {
                _registry.DeleteValue(RegistryHiveKind.LocalMachine, msiSubKey, MsiSupportedValueName);
            }

            if (entry.OriginalDevicePriority.HasValue)
            {
                _registry.SetDwordValue(RegistryHiveKind.LocalMachine, affinitySubKey, DevicePriorityValueName, entry.OriginalDevicePriority.Value);
            }
            else
            {
                _registry.DeleteValue(RegistryHiveKind.LocalMachine, affinitySubKey, DevicePriorityValueName);
            }

            _logger.LogInfo("SafeTweaks.MSI", $"[OK] Restored MSI baseline for '{entry.DeviceInstanceId}'.");
            restored++;
            changed = true;
        }

        return (restored, rejected, changed);
    }

    private static int? ReadIntValue(object? raw)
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
