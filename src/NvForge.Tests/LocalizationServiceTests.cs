using System.Text.Json;
using System.Text.RegularExpressions;
using NvForge.Core.Localization;
using Xunit;

namespace NvForge.Tests;

public sealed class LocalizationServiceTests : IDisposable
{
    private readonly string _tempDir;

    public LocalizationServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"NvForge_LocTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void GetString_FallsBackToEnglishWhenKeyMissingInActiveLocale()
    {
        File.WriteAllText(Path.Combine(_tempDir, "en.json"), """
            {
              "Greeting": "Hello",
              "FallbackOnly": "English Fallback Value"
            }
            """);

        File.WriteAllText(Path.Combine(_tempDir, "ru.json"), """
            {
              "Greeting": "Привет"
            }
            """);

        var service = new LocalizationService(_tempDir);
        service.SetLanguage("ru");

        Assert.Equal("ru", service.CurrentLanguage);
        Assert.Equal("Привет", service["Greeting"]);
        Assert.Equal("English Fallback Value", service["FallbackOnly"]);
        Assert.Equal("[MissingKey]", service["MissingKey"]);
    }

    [Fact]
    public void SetLanguage_MissingLocaleFileFallsBackToEnglishWithoutThrowing()
    {
        File.WriteAllText(Path.Combine(_tempDir, "en.json"), """{ "App_Title": "NvForge" }""");

        var service = new LocalizationService(_tempDir);
        service.SetLanguage("de");

        Assert.Equal("en", service.CurrentLanguage);
        Assert.Equal("NvForge", service["App_Title"]);
    }

    [Fact]
    public void SetLanguage_RaisesPropertyChangedAndLanguageChangedEvents()
    {
        File.WriteAllText(Path.Combine(_tempDir, "en.json"), """{ "Title": "English" }""");
        File.WriteAllText(Path.Combine(_tempDir, "uk.json"), """{ "Title": "Українська" }""");

        var service = new LocalizationService(_tempDir);
        var changedProperties = new List<string?>();
        bool eventFired = false;

        service.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);
        service.LanguageChanged += (_, _) => eventFired = true;

        service.SetLanguage("uk");

        Assert.True(eventFired);
        Assert.Contains("Item[]", changedProperties);
        Assert.Contains(nameof(ILocalizationService.CurrentLanguage), changedProperties);
        Assert.Equal("Українська", service["Title"]);
    }

    [Fact]
    public void RepositoryLocales_HaveSymmetricKeyParityAndMatchingFormatPlaceholders()
    {
        string? repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        string localesDir = Path.Combine(repoRoot!, "src", "NvForge.UI", "Locales");
        Dictionary<string, string> en = ReadLocale(Path.Combine(localesDir, "en.json"));
        Dictionary<string, string> ru = ReadLocale(Path.Combine(localesDir, "ru.json"));
        Dictionary<string, string> uk = ReadLocale(Path.Combine(localesDir, "uk.json"));

        Assert.NotEmpty(en);
        Assert.Equal(en.Count, ru.Count);
        Assert.Equal(en.Count, uk.Count);

        foreach (string key in en.Keys)
        {
            Assert.True(ru.ContainsKey(key), $"ru.json is missing key '{key}'.");
            Assert.True(uk.ContainsKey(key), $"uk.json is missing key '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(en[key]), $"en.json has blank value for '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(ru[key]), $"ru.json has blank value for '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(uk[key]), $"uk.json has blank value for '{key}'.");
            Assert.DoesNotContain('\u2014', en[key]);
            Assert.DoesNotContain('\u2013', en[key]);
            Assert.DoesNotContain('\u2014', ru[key]);
            Assert.DoesNotContain('\u2013', ru[key]);
            Assert.DoesNotContain('\u2014', uk[key]);
            Assert.DoesNotContain('\u2013', uk[key]);

            string[] enPlaceholders = ExtractFormatPlaceholderIndices(en[key]);
            string[] ruPlaceholders = ExtractFormatPlaceholderIndices(ru[key]);
            string[] ukPlaceholders = ExtractFormatPlaceholderIndices(uk[key]);

            Assert.True(
                enPlaceholders.SequenceEqual(ruPlaceholders),
                $"Format placeholder mismatch in ru.json for key '{key}': en=[{string.Join(",", enPlaceholders)}] vs ru=[{string.Join(",", ruPlaceholders)}].");
            Assert.True(
                enPlaceholders.SequenceEqual(ukPlaceholders),
                $"Format placeholder mismatch in uk.json for key '{key}': en=[{string.Join(",", enPlaceholders)}] vs uk=[{string.Join(",", ukPlaceholders)}].");
        }

        foreach (string key in ru.Keys)
        {
            Assert.True(en.ContainsKey(key), $"ru.json contains orphan key '{key}' missing from en.json.");
        }

        foreach (string key in uk.Keys)
        {
            Assert.True(en.ContainsKey(key), $"uk.json contains orphan key '{key}' missing from en.json.");
        }
    }

    [Fact]
    public void RepositoryXamlAndLocales_AllLocKeysResolveAndZeroUnusedOrphanedKeysExist()
    {
        string? repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        string localesDir = Path.Combine(repoRoot!, "src", "NvForge.UI", "Locales");
        Dictionary<string, string> en = ReadLocale(Path.Combine(localesDir, "en.json"));

        string uiDir = Path.Combine(repoRoot!, "src", "NvForge.UI");
        string coreDir = Path.Combine(repoRoot!, "src", "NvForge.Core");
        var locRegex = new Regex(@"\{loc:Loc\s+([A-Za-z0-9_]+)\}");

        foreach (string xamlFile in EnumerateProjectFiles(uiDir, "*.xaml"))
        {
            string content = File.ReadAllText(xamlFile);
            foreach (Match match in locRegex.Matches(content))
            {
                string key = match.Groups[1].Value;
                Assert.True(en.ContainsKey(key), $"XAML file '{Path.GetFileName(xamlFile)}' references missing localization key '{key}'.");
            }
        }

        var sourceTexts = new List<string>();
        foreach (string file in EnumerateProjectFiles(uiDir, "*.xaml")
            .Concat(EnumerateProjectFiles(uiDir, "*.cs"))
            .Concat(EnumerateProjectFiles(coreDir, "*.cs")))
        {
            sourceTexts.Add(File.ReadAllText(file));
        }

        string combinedCorpus = string.Join('\n', sourceTexts);
        var unusedKeys = new List<string>();
        foreach (string key in en.Keys)
        {
            if (!combinedCorpus.Contains(key, StringComparison.Ordinal))
            {
                unusedKeys.Add(key);
            }
        }

        Assert.True(
            unusedKeys.Count == 0,
            $"Found unused localization key(s) in en.json: {string.Join(", ", unusedKeys)}");
    }

    private static string[] ExtractFormatPlaceholderIndices(string template)
    {
        // Strip escaped double braces before extracting {0}, {1:F0}, etc.
        string unescaped = template.Replace("{{", string.Empty, StringComparison.Ordinal)
                                   .Replace("}}", string.Empty, StringComparison.Ordinal);

        return Regex.Matches(unescaped, @"\{(\d+)(?:[,:][^}]*)?\}")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(int.Parse)
            .ToArray();
    }

    private static IEnumerable<string> EnumerateProjectFiles(string rootDir, string searchPattern) =>
        Directory.EnumerateFiles(rootDir, searchPattern, SearchOption.AllDirectories)
            .Where(path =>
                !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, string> ReadLocale(string path)
    {
        Assert.True(File.Exists(path), $"Locale file not found: {path}");
        using FileStream stream = File.OpenRead(path);
        Dictionary<string, string>? parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        Assert.NotNull(parsed);
        return parsed!;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NvForge.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
