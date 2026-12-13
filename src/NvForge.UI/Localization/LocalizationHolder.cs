using System.IO;
using System.Reflection;
using NvForge.Core.Localization;

namespace NvForge.UI.Localization;

/// <summary>
/// Provides shared access to the application's live <see cref="ILocalizationService"/> for XAML markup bindings.
/// </summary>
public static class LocalizationHolder
{
    private static ILocalizationService? _instance;

    public static ILocalizationService Instance => _instance ??= CreateDefault();

    public static void Initialize(ILocalizationService localizationService)
    {
        _instance = localizationService ?? throw new ArgumentNullException(nameof(localizationService));
    }

    private static LocalizationService CreateDefault()
    {
        string localesDir = Path.Combine(AppContext.BaseDirectory, "Locales");
        Assembly assembly = typeof(LocalizationHolder).Assembly;

        return new LocalizationService(
            localesDir,
            lang => assembly.GetManifestResourceStream($"NvForge.UI.Locales.{lang}.json"));
    }
}
