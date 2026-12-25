using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

namespace NvForge.Core.Localization;

/// <summary>
/// Runtime JSON-backed localization engine with automatic fallback to English (<c>en.json</c>).
/// </summary>
public sealed class LocalizationService : ILocalizationService
{
    private static readonly string[] DefaultSupportedLanguages = ["en", "ru", "uk"];
    private static readonly JsonSerializerOptions LocaleJsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly string _localesDirectory;
    private readonly string _defaultLanguage;
    private readonly Func<string, Stream?>? _fallbackStreamResolver;
    private readonly Dictionary<string, string> _fallbackStrings;
    private Dictionary<string, string> _activeStrings;
    private string _currentLanguage;

    public LocalizationService(
        string localesDirectory,
        Func<string, Stream?>? fallbackStreamResolver = null,
        string defaultLanguage = "en")
    {
        _localesDirectory = localesDirectory ?? throw new ArgumentNullException(nameof(localesDirectory));
        _fallbackStreamResolver = fallbackStreamResolver;
        _defaultLanguage = NormalizeLanguageCode(defaultLanguage);

        _fallbackStrings = LoadLanguageDictionary(_defaultLanguage);
        _activeStrings = new Dictionary<string, string>(_fallbackStrings, StringComparer.OrdinalIgnoreCase);
        _currentLanguage = _defaultLanguage;
    }

    public string CurrentLanguage => _currentLanguage;

    public IReadOnlyList<string> SupportedLanguages => DefaultSupportedLanguages;

    public string this[string key] => GetString(key);

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? LanguageChanged;

    public string GetString(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        if (_activeStrings.TryGetValue(key, out string? localized) && !string.IsNullOrEmpty(localized))
        {
            return localized;
        }

        if (_fallbackStrings.TryGetValue(key, out string? fallback) && !string.IsNullOrEmpty(fallback))
        {
            return fallback;
        }

        return $"[{key}]";
    }

    public string Format(string key, params object[] args)
    {
        string template = GetString(key);
        if (args.Length == 0)
        {
            return template;
        }

        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    public void SetLanguage(string languageCode)
    {
        string normalized = NormalizeLanguageCode(languageCode);

        Dictionary<string, string> loaded = normalized == _defaultLanguage
            ? new Dictionary<string, string>(_fallbackStrings, StringComparer.OrdinalIgnoreCase)
            : LoadLanguageDictionary(normalized);

        if (loaded.Count == 0 && normalized != _defaultLanguage)
        {
            // Keep English fallback active without throwing if the requested locale is missing or invalid.
            _activeStrings = new Dictionary<string, string>(_fallbackStrings, StringComparer.OrdinalIgnoreCase);
            _currentLanguage = _defaultLanguage;
        }
        else
        {
            _activeStrings = loaded;
            _currentLanguage = normalized;
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    private Dictionary<string, string> LoadLanguageDictionary(string languageCode)
    {
        string filePath = Path.Combine(_localesDirectory, $"{languageCode}.json");
        if (File.Exists(filePath))
        {
            try
            {
                using FileStream stream = File.OpenRead(filePath);
                Dictionary<string, string>? parsed = ParseJsonDictionary(stream);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
            catch
            {
                // Fall through to embedded resource fallback.
            }
        }

        if (_fallbackStreamResolver is not null)
        {
            try
            {
                using Stream? fallbackStream = _fallbackStreamResolver(languageCode);
                if (fallbackStream is not null)
                {
                    Dictionary<string, string>? parsed = ParseJsonDictionary(fallbackStream);
                    if (parsed is not null)
                    {
                        return parsed;
                    }
                }
            }
            catch
            {
                // Gracefully return an empty dictionary so the caller falls back cleanly.
            }
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string>? ParseJsonDictionary(Stream stream)
    {
        Dictionary<string, string>? raw = JsonSerializer.Deserialize<Dictionary<string, string>>(
            stream,
            LocaleJsonOptions);

        if (raw is null)
        {
            return null;
        }

        return new Dictionary<string, string>(raw, StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizeLanguageCode(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return "en";
        }

        string trimmed = languageCode.Trim().ToLowerInvariant();
        int dashIndex = trimmed.IndexOf('-');
        return dashIndex > 0 ? trimmed[..dashIndex] : trimmed;
    }
}
