namespace NvForge.Core.Tweaks;

/// <summary>
/// Verified NVAPI Driver Settings (DRS) setting identifiers and DWORD/binary values.
/// </summary>
public static class NvApiDrsSettingIds
{
    // Global & shared settings
    public const uint UltraLowLatencyCplState = 0x0005F543u;
    public const uint UltraLowLatencyEnabled = 0x10835000u;
    public const uint MaxPreRenderedFrames = 0x007BA09Eu;
    public const uint FrameRateLimiterV3 = 0x10835002u;
    public const uint PowerManagementMode = 0x1057EB71u;
    public const uint ShaderCacheEnabled = 0x00198FFFu;
    public const uint ShaderCacheMaxSize = 0x00AC8497u;

    // Anisotropic Filtering
    public const uint AnisoModeSelector = 0x10D2BB16u;
    public const uint AnisoModeLevel = 0x101E61A9u;

    // Vertical Sync & Tear Control
    public const uint VSyncMode = 0x00A879CFu;
    public const uint VSyncTearControl = 0x005A375Cu;

    // Resizable BAR (per-game DRS flags)
    public const uint RbarFeature = 0x000F00BAu;
    public const uint RbarOptions = 0x000F00BBu;
    public const uint RbarSizeLimit = 0x000F00FFu;

    // Power Management values
    public const uint PowerModeOptimal = 0x00000005u;
    public const uint PowerModePreferMax = 0x00000001u;

    // Low Latency values
    public const uint PreRenderLimitAppControlled = 0x00000000u;

    // Shader Cache values
    public const uint ShaderCache1GbMb = 0x00000400u;
    public const uint ShaderCache5GbMb = 0x00001400u;
    public const uint ShaderCache10GbMb = 0x00002800u;
    public const uint ShaderCacheUnlimited = 0xFFFFFFFFu;

    // Anisotropic Filtering values
    public const uint AnisoSelectorApp = 0x00000000u;
    public const uint AnisoSelectorUser = 0x00000001u;
    public const uint AnisoLevelDefault = 0x00000001u;
    public const uint AnisoLevel2x = 0x00000002u;
    public const uint AnisoLevel4x = 0x00000004u;
    public const uint AnisoLevel8x = 0x00000008u;
    public const uint AnisoLevel16x = 0x00000010u;

    // Vertical Sync values
    public const uint VSyncModePassive = 0x60925292u;
    public const uint VSyncModeForceOff = 0x08416747u;
    public const uint VSyncModeForceOn = 0x47814940u;
    public const uint VSyncModeFastSync = 0x18888888u;
    public const uint VSyncTearControlDisable = 0x96861077u;
    public const uint VSyncTearControlEnable = 0x99941284u;

    // Resizable BAR values
    public const uint RbarDisabled = 0x00000000u;
    public const uint RbarEnabled = 0x00000001u;

    /// <summary>
    /// Standard 1 GiB 64-bit little-endian size limit used for per-game Resizable BAR profiles.
    /// </summary>
    public static byte[] RbarSizeLimitDefaultBytes => [0x00, 0x00, 0x00, 0x40, 0x00, 0x00, 0x00, 0x00];

    public static IReadOnlyList<uint> AuxiliaryLowLatencyIds { get; } =
    [
        UltraLowLatencyCplState,
        UltraLowLatencyEnabled
    ];

    public static bool IsAuxiliaryLowLatencySettingId(uint settingId) =>
        settingId == UltraLowLatencyCplState || settingId == UltraLowLatencyEnabled;

    public static IReadOnlyList<uint> AllTrackedIds { get; } =
    [
        UltraLowLatencyCplState,
        UltraLowLatencyEnabled,
        MaxPreRenderedFrames,
        FrameRateLimiterV3,
        PowerManagementMode,
        ShaderCacheEnabled,
        ShaderCacheMaxSize
    ];

    public static IReadOnlyList<uint> AllGameProfileTrackedIds { get; } =
    [
        PowerManagementMode,
        FrameRateLimiterV3,
        UltraLowLatencyCplState,
        UltraLowLatencyEnabled,
        MaxPreRenderedFrames,
        AnisoModeSelector,
        AnisoModeLevel,
        VSyncMode,
        VSyncTearControl,
        RbarFeature,
        RbarOptions,
        RbarSizeLimit
    ];

    public static string GetFriendlySettingName(uint settingId) => settingId switch
    {
        UltraLowLatencyCplState => "Ultra Low Latency - CPL State",
        UltraLowLatencyEnabled => "Ultra Low Latency - Enabled",
        MaxPreRenderedFrames => "Maximum pre-rendered frames",
        FrameRateLimiterV3 => "Frame Rate Limiter V3",
        PowerManagementMode => "Power management mode",
        ShaderCacheEnabled => "Shader Cache",
        ShaderCacheMaxSize => "Shader Cache - Cache Size",
        AnisoModeSelector => "Anisotropic filtering mode",
        AnisoModeLevel => "Anisotropic filtering setting",
        VSyncMode => "Vertical Sync",
        VSyncTearControl => "Vertical Sync Tear Control",
        RbarFeature => "rBAR - Feature",
        RbarOptions => "rBAR - Options",
        RbarSizeLimit => "rBAR - Size Limit",
        _ => $"0x{settingId:X8}"
    };
}
