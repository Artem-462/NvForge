namespace NvForge.Core.Experimental;

/// <summary>
/// Decodes NVML 64-bit clock throttle bitmasks into localized status pills.
/// </summary>
public static class NvmlThrottleReasonDecoder
{
    public const ulong NoneMask = 0x0000000000000000UL;
    public const ulong GpuIdleMask = 0x0000000000000001UL;
    public const ulong ApplicationsClocksMask = 0x0000000000000002UL;
    public const ulong SwPowerCapMask = 0x0000000000000004UL;
    public const ulong HwSlowdownMask = 0x0000000000000008UL;
    public const ulong SyncBoostMask = 0x0000000000000010UL;
    public const ulong SwThermalSlowdownMask = 0x0000000000000020UL;
    public const ulong HwThermalSlowdownMask = 0x0000000000000040UL;
    public const ulong HwPowerBrakeSlowdownMask = 0x0000000000000080UL;
    public const ulong DisplayClockSettingMask = 0x0000000000000100UL;
    public const ulong UnknownMask = 0x8000000000000000UL;

    public static IReadOnlyList<ThrottleReasonPill> Decode(ulong? bitmask)
    {
        if (!bitmask.HasValue)
        {
            return [new ThrottleReasonPill("Unavailable", "Lab_Throttle_Unavailable", ThrottlePillSeverity.Info)];
        }

        ulong value = bitmask.Value;
        if (value == NoneMask)
        {
            return [new ThrottleReasonPill("NoThrottling", "Lab_Throttle_NoThrottling", ThrottlePillSeverity.Optimal)];
        }

        var pills = new List<ThrottleReasonPill>();

        if ((value & GpuIdleMask) != 0)
        {
            pills.Add(new ThrottleReasonPill("Idle", "Lab_Throttle_Idle", ThrottlePillSeverity.Info));
        }

        if ((value & SwPowerCapMask) != 0)
        {
            pills.Add(new ThrottleReasonPill("PowerCap", "Lab_Throttle_PowerCap", ThrottlePillSeverity.Warning));
        }

        if ((value & SwThermalSlowdownMask) != 0)
        {
            pills.Add(new ThrottleReasonPill("SwThermal", "Lab_Throttle_SwThermal", ThrottlePillSeverity.Warning));
        }

        if ((value & HwThermalSlowdownMask) != 0)
        {
            pills.Add(new ThrottleReasonPill("ThermalSlowdown", "Lab_Throttle_ThermalSlowdown", ThrottlePillSeverity.Critical));
        }

        if ((value & HwSlowdownMask) != 0)
        {
            pills.Add(new ThrottleReasonPill("HwSlowdown", "Lab_Throttle_HwSlowdown", ThrottlePillSeverity.Critical));
        }

        if ((value & HwPowerBrakeSlowdownMask) != 0)
        {
            pills.Add(new ThrottleReasonPill("PowerBrake", "Lab_Throttle_PowerBrake", ThrottlePillSeverity.Critical));
        }

        if ((value & SyncBoostMask) != 0)
        {
            pills.Add(new ThrottleReasonPill("SyncBoost", "Lab_Throttle_SyncBoost", ThrottlePillSeverity.Info));
        }

        if ((value & ApplicationsClocksMask) != 0)
        {
            pills.Add(new ThrottleReasonPill("AppClocks", "Lab_Throttle_AppClocks", ThrottlePillSeverity.Info));
        }

        if ((value & DisplayClockSettingMask) != 0)
        {
            pills.Add(new ThrottleReasonPill("DisplayClock", "Lab_Throttle_DisplayClock", ThrottlePillSeverity.Info));
        }

        if ((value & UnknownMask) != 0 || pills.Count == 0)
        {
            pills.Add(new ThrottleReasonPill("Unknown", "Lab_Throttle_Unknown", ThrottlePillSeverity.Info));
        }

        return pills;
    }
}
