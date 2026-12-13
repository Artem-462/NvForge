namespace NvForge.Core.Tweaks;

/// <summary>
/// Verified NVAPI Driver Settings (DRS) setting identifiers and DWORD values.
/// </summary>
public static class NvApiDrsSettingIds
{
    public const uint UltraLowLatencyCplState = 0x0005F543u;
    public const uint UltraLowLatencyEnabled = 0x10835000u;
    public const uint MaxPreRenderedFrames = 0x007BA09Eu;
    public const uint FrameRateLimiterV3 = 0x10835002u;
    public const uint PowerManagementMode = 0x1057EB71u;
    public const uint ShaderCacheEnabled = 0x00198FFFu;
    public const uint ShaderCacheMaxSize = 0x00AC8497u;

    public const uint PowerModeOptimal = 0x00000005u;
    public const uint PowerModePreferMax = 0x00000001u;

    public const uint ShaderCache1GbMb = 0x00000400u;
    public const uint ShaderCache5GbMb = 0x00001400u;
    public const uint ShaderCache10GbMb = 0x00002800u;
    public const uint ShaderCacheUnlimited = 0xFFFFFFFFu;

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
}
