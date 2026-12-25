using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Tweaks;

/// <summary>
/// Reads and applies global NVIDIA Base Profile settings via <see cref="INvApiDrsClient"/>.
/// </summary>
public sealed class DriverProfileTweakService
{
    public const int MinFpsCap = 30;
    public const int MaxFpsCap = 500;

    private readonly INvApiDrsClient _drsClient;
    private readonly IDiagnosticLogger _logger;

    public DriverProfileTweakService(INvApiDrsClient drsClient, IDiagnosticLogger logger)
    {
        _drsClient = drsClient ?? throw new ArgumentNullException(nameof(drsClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static bool IsValidFpsLimit(int fps) => fps == 0 || (fps >= MinFpsCap && fps <= MaxFpsCap);

    public DriverProfileState Inspect()
    {
        NvApiDrsAvailability availability = _drsClient.ProbeAvailability();
        if (!availability.IsAvailable)
        {
            return new DriverProfileState(
                IsNvApiAvailable: false,
                AvailabilityMessage: availability.Message,
                LowLatencyMode: LowLatencyModeOption.Off,
                FrameRateLimitFps: 0,
                PowerManagementMode: PowerManagementOption.Normal,
                ShaderCacheSize: ShaderCacheSizeOption.DriverDefault,
                RawBaseline: new DriverProfileRawBaseline(false, 0, false, 0, false, 0, false, 0, false, 0, false, 0, false, 0));
        }

        IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> values =
            _drsClient.ReadBaseProfileDwordSettings(NvApiDrsSettingIds.AllTrackedIds);

        DriverProfileRawBaseline raw = BuildRawBaseline(values);
        LowLatencyModeOption lowLatency = ParseLowLatency(values);
        int fpsLimit = ParseFrameRateLimit(values);
        PowerManagementOption powerMode = ParsePowerManagement(values);
        ShaderCacheSizeOption shaderCache = ParseShaderCache(values);

        return new DriverProfileState(
            IsNvApiAvailable: true,
            AvailabilityMessage: availability.Message,
            LowLatencyMode: lowLatency,
            FrameRateLimitFps: fpsLimit,
            PowerManagementMode: powerMode,
            ShaderCacheSize: shaderCache,
            RawBaseline: raw);
    }

    public (bool Changed, bool Succeeded, string ErrorMessage) Apply(
        SafeTweaksDesiredConfig desired,
        bool isDryRun,
        DriverProfileState? preScannedState = null)
    {
        ArgumentNullException.ThrowIfNull(desired);

        if (!IsValidFpsLimit(desired.FrameRateLimitFps))
        {
            return (false, false, $"Frame rate limit {desired.FrameRateLimitFps} FPS is out of valid range (0 or {MinFpsCap}..{MaxFpsCap}).");
        }

        DriverProfileState current = preScannedState ?? Inspect();
        if (!current.IsNvApiAvailable)
        {
            _logger.LogWarning("SafeTweaks.NVAPI", $"NVAPI DRS unavailable: {current.AvailabilityMessage}");
            return (false, true, current.AvailabilityMessage);
        }

        var toSet = new Dictionary<uint, uint>();
        var toRestore = new List<uint>();

        if (current.LowLatencyMode != desired.LowLatencyMode)
        {
            switch (desired.LowLatencyMode)
            {
                case LowLatencyModeOption.Off:
                    toRestore.Add(NvApiDrsSettingIds.UltraLowLatencyCplState);
                    toRestore.Add(NvApiDrsSettingIds.UltraLowLatencyEnabled);
                    toRestore.Add(NvApiDrsSettingIds.MaxPreRenderedFrames);
                    break;
                case LowLatencyModeOption.On:
                    AddAuxiliaryLowLatencySettingIfSupported(toSet, NvApiDrsSettingIds.UltraLowLatencyCplState, 1);
                    AddAuxiliaryLowLatencySettingIfSupported(toSet, NvApiDrsSettingIds.UltraLowLatencyEnabled, 0);
                    toSet[NvApiDrsSettingIds.MaxPreRenderedFrames] = 1;
                    break;
                case LowLatencyModeOption.Ultra:
                    AddAuxiliaryLowLatencySettingIfSupported(toSet, NvApiDrsSettingIds.UltraLowLatencyCplState, 2);
                    AddAuxiliaryLowLatencySettingIfSupported(toSet, NvApiDrsSettingIds.UltraLowLatencyEnabled, 1);
                    toSet[NvApiDrsSettingIds.MaxPreRenderedFrames] = 1;
                    break;
            }
        }

        bool hasExistingNonZeroFpsCap = current.RawBaseline.HasFrameRateLimiterV3 &&
                                        current.RawBaseline.FrameRateLimiterV3Value != 0;
        if (current.FrameRateLimitFps != desired.FrameRateLimitFps ||
            (desired.FrameRateLimitFps == 0 && hasExistingNonZeroFpsCap))
        {
            if (desired.FrameRateLimitFps == 0)
            {
                toRestore.Add(NvApiDrsSettingIds.FrameRateLimiterV3);
            }
            else
            {
                toSet[NvApiDrsSettingIds.FrameRateLimiterV3] = (uint)desired.FrameRateLimitFps;
            }
        }

        if (current.PowerManagementMode != desired.PowerManagementMode)
        {
            if (desired.PowerManagementMode == PowerManagementOption.Normal)
            {
                toRestore.Add(NvApiDrsSettingIds.PowerManagementMode);
            }
            else
            {
                toSet[NvApiDrsSettingIds.PowerManagementMode] = NvApiDrsSettingIds.PowerModePreferMax;
            }
        }

        if (current.ShaderCacheSize != desired.ShaderCacheSize)
        {
            switch (desired.ShaderCacheSize)
            {
                case ShaderCacheSizeOption.DriverDefault:
                    toRestore.Add(NvApiDrsSettingIds.ShaderCacheEnabled);
                    toRestore.Add(NvApiDrsSettingIds.ShaderCacheMaxSize);
                    break;
                case ShaderCacheSizeOption.Disabled:
                    toSet[NvApiDrsSettingIds.ShaderCacheEnabled] = 0;
                    toSet[NvApiDrsSettingIds.ShaderCacheMaxSize] = 0;
                    break;
                case ShaderCacheSizeOption.Size1Gb:
                    toSet[NvApiDrsSettingIds.ShaderCacheEnabled] = 1;
                    toSet[NvApiDrsSettingIds.ShaderCacheMaxSize] = NvApiDrsSettingIds.ShaderCache1GbMb;
                    break;
                case ShaderCacheSizeOption.Size5Gb:
                    toSet[NvApiDrsSettingIds.ShaderCacheEnabled] = 1;
                    toSet[NvApiDrsSettingIds.ShaderCacheMaxSize] = NvApiDrsSettingIds.ShaderCache5GbMb;
                    break;
                case ShaderCacheSizeOption.Size10Gb:
                    toSet[NvApiDrsSettingIds.ShaderCacheEnabled] = 1;
                    toSet[NvApiDrsSettingIds.ShaderCacheMaxSize] = NvApiDrsSettingIds.ShaderCache10GbMb;
                    break;
                case ShaderCacheSizeOption.Unlimited:
                    toSet[NvApiDrsSettingIds.ShaderCacheEnabled] = 1;
                    toSet[NvApiDrsSettingIds.ShaderCacheMaxSize] = NvApiDrsSettingIds.ShaderCacheUnlimited;
                    break;
            }
        }

        if (toSet.Count == 0 && toRestore.Count == 0)
        {
            return (false, true, string.Empty);
        }

        if (isDryRun)
        {
            _logger.LogInfo(
                "SafeTweaks.NVAPI",
                $"[DRY-RUN] Would update {toSet.Count} DRS setting(s) and restore {toRestore.Count} default(s) on Base Profile.");
            return (true, true, string.Empty);
        }

        NvApiDrsOperationResult opResult = WriteBaseProfileWithAuxiliaryFallback(toSet, toRestore);
        if (opResult.Succeeded)
        {
            _logger.LogInfo(
                "SafeTweaks.NVAPI",
                $"[OK] Applied NVAPI DRS Base Profile changes ({toSet.Count} set, {toRestore.Count} restored to default).");
            return (true, true, string.Empty);
        }

        _logger.LogError("SafeTweaks.NVAPI", $"NVAPI DRS write failed: {opResult.Message}");
        return (true, false, opResult.Message);
    }

    public (bool Changed, bool Succeeded, string ErrorMessage) RestoreFromRawBaseline(
        DriverProfileRawBaseline? rawBaseline,
        bool isDryRun)
    {
        NvApiDrsAvailability availability = _drsClient.ProbeAvailability();
        if (!availability.IsAvailable)
        {
            _logger.LogWarning("SafeTweaks.NVAPI", $"Skipping NVAPI DRS restore (unavailable): {availability.Message}");
            return (false, true, availability.Message);
        }

        var toSet = new Dictionary<uint, uint>();
        var toRestore = new List<uint>();

        if (rawBaseline is null)
        {
            toRestore.AddRange(NvApiDrsSettingIds.AllTrackedIds);
        }
        else
        {
            AddBaselineEntry(NvApiDrsSettingIds.UltraLowLatencyCplState, rawBaseline.HasUltraLowLatencyCpl, rawBaseline.UltraLowLatencyCplValue, toSet, toRestore);
            AddBaselineEntry(NvApiDrsSettingIds.UltraLowLatencyEnabled, rawBaseline.HasUltraLowLatencyEnabled, rawBaseline.UltraLowLatencyEnabledValue, toSet, toRestore);
            AddBaselineEntry(NvApiDrsSettingIds.MaxPreRenderedFrames, rawBaseline.HasMaxPreRenderedFrames, rawBaseline.MaxPreRenderedFramesValue, toSet, toRestore);
            AddBaselineEntry(NvApiDrsSettingIds.FrameRateLimiterV3, rawBaseline.HasFrameRateLimiterV3, rawBaseline.FrameRateLimiterV3Value, toSet, toRestore);
            AddBaselineEntry(NvApiDrsSettingIds.PowerManagementMode, rawBaseline.HasPowerManagement, rawBaseline.PowerManagementValue, toSet, toRestore);
            AddBaselineEntry(NvApiDrsSettingIds.ShaderCacheEnabled, rawBaseline.HasShaderCacheEnabled, rawBaseline.ShaderCacheEnabledValue, toSet, toRestore);
            AddBaselineEntry(NvApiDrsSettingIds.ShaderCacheMaxSize, rawBaseline.HasShaderCacheMaxSize, rawBaseline.ShaderCacheMaxSizeValue, toSet, toRestore);
        }

        if (isDryRun)
        {
            _logger.LogInfo(
                "SafeTweaks.NVAPI",
                $"[DRY-RUN] Would restore NVAPI DRS Base Profile ({toSet.Count} explicit values, {toRestore.Count} defaults).");
            return (true, true, string.Empty);
        }

        NvApiDrsOperationResult opResult = WriteBaseProfileWithAuxiliaryFallback(toSet, toRestore);
        if (opResult.Succeeded)
        {
            _logger.LogInfo("SafeTweaks.NVAPI", "[OK] Restored NVAPI DRS Base Profile baseline.");
            return (true, true, string.Empty);
        }

        _logger.LogError("SafeTweaks.NVAPI", $"NVAPI DRS restore failed: {opResult.Message}");
        return (true, false, opResult.Message);
    }

    private void AddAuxiliaryLowLatencySettingIfSupported(IDictionary<uint, uint> toSet, uint settingId, uint value)
    {
        if (_drsClient.IsSettingIdSupported(settingId))
        {
            toSet[settingId] = value;
        }
        else
        {
            _logger.LogInfo(
                "SafeTweaks.NVAPI",
                $"Skipped auxiliary DRS setting 0x{settingId:X8} ({NvApiDrsSettingIds.GetFriendlySettingName(settingId)}) because it is not exposed by this driver branch; using 0x{NvApiDrsSettingIds.MaxPreRenderedFrames:X8}.");
        }
    }

    private NvApiDrsOperationResult WriteBaseProfileWithAuxiliaryFallback(
        Dictionary<uint, uint> toSet,
        List<uint> toRestore)
    {
        NvApiDrsOperationResult opResult = _drsClient.WriteBaseProfileDwordSettings(toSet, toRestore);
        if (opResult.Succeeded || opResult.RawStatus != Services.ErrorGuidanceResolver.NvApiSettingNotFound)
        {
            return opResult;
        }

        List<uint> auxiliaryPresent = toSet.Keys
            .Where(NvApiDrsSettingIds.IsAuxiliaryLowLatencySettingId)
            .ToList();
        if (auxiliaryPresent.Count == 0)
        {
            return opResult;
        }

        foreach (uint auxId in auxiliaryPresent)
        {
            toSet.Remove(auxId);
        }

        _logger.LogWarning(
            "SafeTweaks.NVAPI",
            $"Driver returned NVAPI_SETTING_NOT_FOUND (-160) for auxiliary Low Latency ID(s) [{string.Join(", ", auxiliaryPresent.Select(id => $"0x{id:X8}"))}]. Retrying with driver-supported DRS settings only.");

        return toSet.Count == 0 && toRestore.Count == 0
            ? new NvApiDrsOperationResult(true, 0, "Auxiliary DRS setting skipped; no remaining changes.")
            : _drsClient.WriteBaseProfileDwordSettings(toSet, toRestore);
    }

    private void AddBaselineEntry(
        uint settingId,
        bool hadCustomValue,
        uint value,
        IDictionary<uint, uint> toSet,
        List<uint> toRestore)
    {
        if (hadCustomValue)
        {
            if (NvApiDrsSettingIds.IsAuxiliaryLowLatencySettingId(settingId) && !_drsClient.IsSettingIdSupported(settingId))
            {
                return;
            }

            toSet[settingId] = value;
        }
        else
        {
            toRestore.Add(settingId);
        }
    }

    private static DriverProfileRawBaseline BuildRawBaseline(IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> values)
    {
        (bool hasCpl, uint cplVal) = ReadCustom(values, NvApiDrsSettingIds.UltraLowLatencyCplState);
        (bool hasUll, uint ullVal) = ReadCustom(values, NvApiDrsSettingIds.UltraLowLatencyEnabled);
        (bool hasMprf, uint mprfVal) = ReadCustom(values, NvApiDrsSettingIds.MaxPreRenderedFrames);
        (bool hasFrl, uint frlVal) = ReadCustom(values, NvApiDrsSettingIds.FrameRateLimiterV3);
        (bool hasPwr, uint pwrVal) = ReadCustom(values, NvApiDrsSettingIds.PowerManagementMode);
        (bool hasScEn, uint scEnVal) = ReadCustom(values, NvApiDrsSettingIds.ShaderCacheEnabled);
        (bool hasScSz, uint scSzVal) = ReadCustom(values, NvApiDrsSettingIds.ShaderCacheMaxSize);

        return new DriverProfileRawBaseline(
            hasCpl, cplVal,
            hasUll, ullVal,
            hasMprf, mprfVal,
            hasFrl, frlVal,
            hasPwr, pwrVal,
            hasScEn, scEnVal,
            hasScSz, scSzVal);
    }

    private static (bool HasCustom, uint Value) ReadCustom(
        IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> values,
        uint id)
    {
        if (values.TryGetValue(id, out NvApiDrsSettingReadResult? res) && res.Succeeded && !res.IsDefaultOrUnset)
        {
            return (true, res.CurrentValue);
        }

        return (false, 0);
    }

    private static LowLatencyModeOption ParseLowLatency(IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> values)
    {
        (bool hasCpl, uint cplVal) = ReadCustom(values, NvApiDrsSettingIds.UltraLowLatencyCplState);
        if (hasCpl)
        {
            return cplVal switch
            {
                2 => LowLatencyModeOption.Ultra,
                1 => LowLatencyModeOption.On,
                _ => LowLatencyModeOption.Off
            };
        }

        (bool hasUll, uint ullVal) = ReadCustom(values, NvApiDrsSettingIds.UltraLowLatencyEnabled);
        if (hasUll && ullVal >= 1)
        {
            return LowLatencyModeOption.Ultra;
        }

        (bool hasMprf, uint mprfVal) = ReadCustom(values, NvApiDrsSettingIds.MaxPreRenderedFrames);
        if (hasMprf && mprfVal == 1)
        {
            return LowLatencyModeOption.On;
        }

        return LowLatencyModeOption.Off;
    }

    private static int ParseFrameRateLimit(IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> values)
    {
        (bool hasFrl, uint frlVal) = ReadCustom(values, NvApiDrsSettingIds.FrameRateLimiterV3);
        if (!hasFrl || frlVal == 0)
        {
            return 0;
        }

        return frlVal <= MaxFpsCap ? (int)frlVal : 0;
    }

    private static PowerManagementOption ParsePowerManagement(IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> values)
    {
        (bool hasPwr, uint pwrVal) = ReadCustom(values, NvApiDrsSettingIds.PowerManagementMode);
        return hasPwr && pwrVal == NvApiDrsSettingIds.PowerModePreferMax
            ? PowerManagementOption.PreferMaximumPerformance
            : PowerManagementOption.Normal;
    }

    private static ShaderCacheSizeOption ParseShaderCache(IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> values)
    {
        (bool hasScEn, uint scEnVal) = ReadCustom(values, NvApiDrsSettingIds.ShaderCacheEnabled);
        (bool hasScSz, uint scSzVal) = ReadCustom(values, NvApiDrsSettingIds.ShaderCacheMaxSize);

        if ((hasScEn && scEnVal == 0) || (hasScSz && scSzVal == 0))
        {
            return ShaderCacheSizeOption.Disabled;
        }

        if (!hasScSz)
        {
            return ShaderCacheSizeOption.DriverDefault;
        }

        return scSzVal switch
        {
            NvApiDrsSettingIds.ShaderCache1GbMb => ShaderCacheSizeOption.Size1Gb,
            NvApiDrsSettingIds.ShaderCache5GbMb => ShaderCacheSizeOption.Size5Gb,
            NvApiDrsSettingIds.ShaderCache10GbMb => ShaderCacheSizeOption.Size10Gb,
            NvApiDrsSettingIds.ShaderCacheUnlimited => ShaderCacheSizeOption.Unlimited,
            _ => ShaderCacheSizeOption.DriverDefault
        };
    }
}
