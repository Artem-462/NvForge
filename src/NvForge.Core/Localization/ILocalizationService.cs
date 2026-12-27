using System.ComponentModel;

namespace NvForge.Core.Localization;

public interface ILocalizationService : INotifyPropertyChanged
{
    string CurrentLanguage { get; }
    IReadOnlyList<string> SupportedLanguages { get; }
    string this[string key] { get; }

    event EventHandler? LanguageChanged;

    string GetString(string key);
    string Format(string key, params object[] args);
    void SetLanguage(string languageCode);
}
