using NvForge.Core.Localization;
using NvForge.Core.Services;
using Xunit;

namespace NvForge.Tests;

public sealed class ErrorGuidanceResolverTests
{
    [Fact]
    public void ErrorGuidanceResolver_TranslatesCommonTechnicalErrorsAcrossLocales()
    {
        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");

        Assert.Equal("ErrGuide_NvApiSettingNotFound", ErrorGuidanceResolver.Resolve("NvAPI_DRS_SetSetting(0x0005F543) failed (-160).").LocalizationKey);
        Assert.Equal("ErrGuide_NvApiNotSupported", ErrorGuidanceResolver.Resolve("NVAPI returned (-157)").LocalizationKey);
        Assert.Equal("ErrGuide_MissingNvDriverLibs", ErrorGuidanceResolver.Resolve("nvapi64.dll was not found in System32.").LocalizationKey);
        Assert.Equal("ErrGuide_AccessDenied", ErrorGuidanceResolver.Resolve("Access is denied.", exception: new UnauthorizedAccessException()).LocalizationKey);
        Assert.Equal("ErrGuide_AuthenticodeFailed", ErrorGuidanceResolver.Resolve("WinVerifyTrust failed with status 0x800B0100.").LocalizationKey);
        Assert.Equal("ErrGuide_PnpUtilRebootRequired", ErrorGuidanceResolver.Resolve("pnputil exited with 3010", errorCode: 3010).LocalizationKey);
        Assert.Equal("ErrGuide_LowDiskSpace", ErrorGuidanceResolver.Resolve("InsufficientDiskSpace: requires at least 3.0 GB").LocalizationKey);
        Assert.Equal("ErrGuide_NetworkOffline", ErrorGuidanceResolver.Resolve("Request timed out").LocalizationKey);

        string enMsg = ErrorGuidanceResolver.ResolveFormatted(loc, "failed (-160)");
        Assert.Contains("-160", enMsg, StringComparison.Ordinal);

        loc.SetLanguage("ru");
        Assert.Contains("-160", ErrorGuidanceResolver.ResolveFormatted(loc, "failed (-160)"), StringComparison.Ordinal);

        loc.SetLanguage("uk");
        Assert.Contains("-160", ErrorGuidanceResolver.ResolveFormatted(loc, "failed (-160)"), StringComparison.Ordinal);
    }

    private static LocalizationService CreateRepoLocalizationService()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NvForge.sln")))
            {
                return new LocalizationService(Path.Combine(dir.FullName, "src", "NvForge.UI", "Locales"));
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate NvForge.sln.");
    }
}
