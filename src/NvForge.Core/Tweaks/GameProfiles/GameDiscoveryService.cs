using System.Text.Json;
using System.Text.RegularExpressions;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Tweaks.GameProfiles;

/// <summary>
/// Strictly read-only discovery of installed Steam, Epic Games, and user-added custom games.
/// Performs zero network requests and handles missing launchers or corrupt manifests gracefully.
/// </summary>
public sealed class GameDiscoveryService
{
    private const int MaxExeScanDepth = 4;
    private const int MaxExeCandidatesPerGame = 64;

    private static readonly char[] PathSeparators = ['\\', '/'];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly Regex KeyValuePairRegex = new(
        "\"(?<key>[^\"]+)\"\\s+\"(?<val>[^\"]*)\"",
        RegexOptions.Compiled);

    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "_CommonRedist",
        "Redist",
        "Redistributables",
        "DirectX",
        "Installers",
        "__Installer",
        "EasyAntiCheat",
        "BattlEye",
        "CrashReportClient",
        "CrashReporter",
        "Support",
        "Prerequisites",
        "vc_redist",
        "dotnet"
    };

    private static readonly string[] IgnoredExePrefixes =
    [
        "unins",
        "uninstall",
        "unitycrashhandler",
        "vcredist",
        "vc_redist",
        "ueprereqsetup",
        "ue4prereqsetup",
        "ue5prereqsetup",
        "directx",
        "dxsetup",
        "dotnet",
        "ndp",
        "physx",
        "openal",
        "oalinst",
        "easyanticheat",
        "battleye",
        "beservice",
        "beclient",
        "redist",
        "setup",
        "updater",
        "patcher",
        "cefprocess",
        "qtwebengineprocess",
        "reportbug",
        "bugsplat",
        "senddmp",
        "createdump",
        "steamerrorreporter",
        "crashreport"
    ];

    private static readonly string[] IgnoredExeContains =
    [
        "crashreporter",
        "crashhandler",
        "prereqsetup",
        "unitycrashhandler",
        "errorreporter",
        "bugreport",
        "uninstall"
    ];

    private static readonly string[] DeprioritizedExeTokens =
    [
        "launcher",
        "config",
        "settings",
        "server",
        "dedicated",
        "editor",
        "tool",
        "helper",
        "benchmark"
    ];

    private readonly IRegistryOperator _registry;
    private readonly IFileSystemOperator _fileSystem;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;

    public GameDiscoveryService(
        IRegistryOperator registry,
        IFileSystemOperator fileSystem,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string CustomGamesFilePath => Path.Combine(_env.LocalAppData, "NvForge", "custom_games.json");

    public IReadOnlyList<DiscoveredGame> DiscoverAllGames()
    {
        var byExe = new Dictionary<string, DiscoveredGame>(StringComparer.OrdinalIgnoreCase);

        foreach (DiscoveredGame steamGame in DiscoverSteamGames())
        {
            TryAddWithPriority(byExe, steamGame);
        }

        foreach (DiscoveredGame epicGame in DiscoverEpicGames())
        {
            TryAddWithPriority(byExe, epicGame);
        }

        foreach (DiscoveredGame customGame in LoadCustomGames())
        {
            TryAddWithPriority(byExe, customGame);
        }

        List<DiscoveredGame> result = byExe.Values
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.ExecutableName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _logger.LogInfo("GameDiscovery", $"Discovered {result.Count} game(s) (read-only local scan).");
        return result;
    }

    public IReadOnlyList<DiscoveredGame> DiscoverSteamGames()
    {
        var results = new List<DiscoveredGame>();
        try
        {
            string? steamRoot = LocateSteamRoot();
            if (string.IsNullOrWhiteSpace(steamRoot) || !_fileSystem.DirectoryExists(steamRoot))
            {
                return results;
            }

            var steamAppsDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string primarySteamApps = Path.Combine(steamRoot, "steamapps");
            if (_fileSystem.DirectoryExists(primarySteamApps))
            {
                steamAppsDirs.Add(primarySteamApps);
            }

            string libraryVdfPath = Path.Combine(primarySteamApps, "libraryfolders.vdf");
            if (_fileSystem.FileExists(libraryVdfPath))
            {
                string vdfText = _fileSystem.ReadAllText(libraryVdfPath);
                foreach (string libraryRoot in ParseSteamLibraryFolders(vdfText))
                {
                    string candidate = Path.Combine(libraryRoot, "steamapps");
                    if (_fileSystem.DirectoryExists(candidate))
                    {
                        steamAppsDirs.Add(candidate);
                    }
                }
            }

            foreach (string steamAppsDir in steamAppsDirs)
            {
                IReadOnlyList<string> manifests;
                try
                {
                    manifests = _fileSystem.EnumerateFiles(steamAppsDir, "appmanifest_*.acf", recursive: false);
                }
                catch
                {
                    continue;
                }

                foreach (string manifestPath in manifests)
                {
                    try
                    {
                        string acfText = _fileSystem.ReadAllText(manifestPath);
                        if (!TryParseSteamAppManifest(acfText, out string appId, out string name, out string installDir))
                        {
                            continue;
                        }

                        if (IsIgnoredSteamTitle(name))
                        {
                            continue;
                        }

                        string gameFolder = Path.Combine(steamAppsDir, "common", installDir);
                        if (!_fileSystem.DirectoryExists(gameFolder))
                        {
                            continue;
                        }

                        string? primaryExePath = FindPrimaryExecutable(gameFolder, name, installDir);
                        if (string.IsNullOrWhiteSpace(primaryExePath))
                        {
                            continue;
                        }

                        string exeName = Path.GetFileName(primaryExePath).ToLowerInvariant();
                        results.Add(new DiscoveredGame
                        {
                            Name = name,
                            ExecutableName = exeName,
                            FullExecutablePath = primaryExePath,
                            Source = GameSource.Steam,
                            ExternalId = appId
                        });
                    }
                    catch
                    {
                        // Skip unreadable or malformed Steam manifest safely.
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("GameDiscovery", $"Steam scan skipped: {ex.Message}");
        }

        return results;
    }

    public IReadOnlyList<DiscoveredGame> DiscoverEpicGames()
    {
        var results = new List<DiscoveredGame>();
        try
        {
            string manifestsDir = Path.Combine(_env.ProgramData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
            if (!_fileSystem.DirectoryExists(manifestsDir))
            {
                return results;
            }

            IReadOnlyList<string> itemFiles = _fileSystem.EnumerateFiles(manifestsDir, "*.item", recursive: false);
            foreach (string itemPath in itemFiles)
            {
                try
                {
                    string json = _fileSystem.ReadAllText(itemPath);
                    using JsonDocument doc = JsonDocument.Parse(json);
                    JsonElement root = doc.RootElement;

                    if (root.TryGetProperty("bIsIncompleteInstall", out JsonElement incompleteProp) &&
                        incompleteProp.ValueKind == JsonValueKind.True)
                    {
                        continue;
                    }

                    string displayName = GetJsonString(root, "DisplayName");
                    string installLocation = GetJsonString(root, "InstallLocation");
                    string launchExe = GetJsonString(root, "LaunchExecutable");
                    string appNameId = GetJsonString(root, "AppName");

                    if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(installLocation))
                    {
                        continue;
                    }

                    string fullExePath = string.Empty;
                    string exeName = string.Empty;

                    if (!string.IsNullOrWhiteSpace(launchExe))
                    {
                        if (ContainsPathTraversal(launchExe) ||
                            !launchExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string candidateFull = Path.Combine(installLocation, launchExe.Replace('/', Path.DirectorySeparatorChar));
                        exeName = Path.GetFileName(launchExe).ToLowerInvariant();
                        fullExePath = candidateFull;
                    }
                    else if (_fileSystem.DirectoryExists(installLocation))
                    {
                        string? discoveredExe = FindPrimaryExecutable(installLocation, displayName, Path.GetFileName(installLocation));
                        if (string.IsNullOrWhiteSpace(discoveredExe))
                        {
                            continue;
                        }

                        fullExePath = discoveredExe;
                        exeName = Path.GetFileName(discoveredExe).ToLowerInvariant();
                    }
                    else
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(exeName) || IsIgnoredHelperExecutable(exeName))
                    {
                        continue;
                    }

                    results.Add(new DiscoveredGame
                    {
                        Name = displayName.Trim(),
                        ExecutableName = exeName,
                        FullExecutablePath = fullExePath,
                        Source = GameSource.Epic,
                        ExternalId = appNameId
                    });
                }
                catch
                {
                    // Skip malformed Epic manifest safely.
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("GameDiscovery", $"Epic Games scan skipped: {ex.Message}");
        }

        return results;
    }

    public IReadOnlyList<DiscoveredGame> LoadCustomGames()
    {
        try
        {
            if (!_fileSystem.FileExists(CustomGamesFilePath))
            {
                return Array.Empty<DiscoveredGame>();
            }

            string json = _fileSystem.ReadAllText(CustomGamesFilePath);
            List<CustomGameEntry>? entries = JsonSerializer.Deserialize<List<CustomGameEntry>>(json, JsonOptions);
            if (entries is null || entries.Count == 0)
            {
                return Array.Empty<DiscoveredGame>();
            }

            var results = new List<DiscoveredGame>(entries.Count);
            foreach (CustomGameEntry entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.ExecutableName) ||
                    ContainsPathTraversal(entry.ExecutableName) ||
                    !entry.ExecutableName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string exeName = Path.GetFileName(entry.ExecutableName).ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(exeName))
                {
                    continue;
                }

                string name = string.IsNullOrWhiteSpace(entry.Name)
                    ? Path.GetFileNameWithoutExtension(exeName)
                    : entry.Name.Trim();

                results.Add(new DiscoveredGame
                {
                    Name = name,
                    ExecutableName = exeName,
                    FullExecutablePath = entry.FullExecutablePath ?? string.Empty,
                    Source = GameSource.Custom
                });
            }

            return results;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("GameDiscovery", $"Unable to read custom games list: {ex.Message}");
            return Array.Empty<DiscoveredGame>();
        }
    }

    public (bool Succeeded, DiscoveredGame? Game, string ErrorMessage) AddCustomGame(
        string executablePath,
        string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return (false, null, "Executable path cannot be empty.");
        }

        string trimmed = executablePath.Trim();
        if (ContainsPathTraversal(trimmed))
        {
            return (false, null, "Executable path must not contain path traversal segments ('..').");
        }

        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return (false, null, "Executable path contains invalid characters.");
        }

        if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, "Only .exe files can be added as game profiles.");
        }

        string fileName = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            fileName.Length <= 4)
        {
            return (false, null, "Invalid executable file name.");
        }

        string normalizedExe = fileName.ToLowerInvariant();
        string resolvedName = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileNameWithoutExtension(fileName)
            : displayName.Trim();

        try
        {
            var entries = LoadCustomEntriesRaw();
            entries.RemoveAll(e => string.Equals(e.ExecutableName, normalizedExe, StringComparison.OrdinalIgnoreCase));
            entries.Add(new CustomGameEntry
            {
                Name = resolvedName,
                ExecutableName = normalizedExe,
                FullExecutablePath = trimmed
            });

            SaveCustomEntriesRaw(entries);

            var game = new DiscoveredGame
            {
                Name = resolvedName,
                ExecutableName = normalizedExe,
                FullExecutablePath = trimmed,
                Source = GameSource.Custom
            };

            _logger.LogInfo("GameDiscovery", $"Added custom game '{resolvedName}' ({normalizedExe}).");
            return (true, game, string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError("GameDiscovery", $"Failed to save custom game '{normalizedExe}': {ex.Message}");
            return (false, null, ex.Message);
        }
    }

    public bool RemoveCustomGame(string executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName))
        {
            return false;
        }

        string normalizedExe = Path.GetFileName(executableName.Trim()).ToLowerInvariant();
        try
        {
            var entries = LoadCustomEntriesRaw();
            int removed = entries.RemoveAll(e => string.Equals(e.ExecutableName, normalizedExe, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveCustomEntriesRaw(entries);
                _logger.LogInfo("GameDiscovery", $"Removed custom game '{normalizedExe}'.");
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("GameDiscovery", $"Failed to remove custom game '{normalizedExe}': {ex.Message}");
            return false;
        }
    }

    internal static IReadOnlyList<string> ParseSteamLibraryFolders(string vdfContent)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(vdfContent))
        {
            return Array.Empty<string>();
        }

        foreach (Match match in KeyValuePairRegex.Matches(vdfContent))
        {
            string key = match.Groups["key"].Value.Trim();
            string val = match.Groups["val"].Value.Trim();

            if (string.IsNullOrWhiteSpace(val))
            {
                continue;
            }

            // Modern format uses "path" "D:\\SteamLibrary"; legacy format uses numeric keys "1" "D:\\SteamLibrary".
            bool isPathKey = string.Equals(key, "path", StringComparison.OrdinalIgnoreCase);
            bool isLegacyNumericPath = key.Length > 0 && key.All(char.IsDigit) && val.Contains(':');
            if (!isPathKey && !isLegacyNumericPath)
            {
                continue;
            }

            string unescaped = UnescapeVdfString(val);
            if (!string.IsNullOrWhiteSpace(unescaped) && !ContainsPathTraversal(unescaped))
            {
                paths.Add(unescaped);
            }
        }

        return paths.ToList();
    }

    internal static bool TryParseSteamAppManifest(
        string acfContent,
        out string appId,
        out string name,
        out string installDir)
    {
        appId = string.Empty;
        name = string.Empty;
        installDir = string.Empty;

        if (string.IsNullOrWhiteSpace(acfContent))
        {
            return false;
        }

        foreach (Match match in KeyValuePairRegex.Matches(acfContent))
        {
            string key = match.Groups["key"].Value.Trim();
            string val = UnescapeVdfString(match.Groups["val"].Value.Trim());

            if (string.Equals(key, "appid", StringComparison.OrdinalIgnoreCase))
            {
                appId = val;
            }
            else if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
            {
                name = val;
            }
            else if (string.Equals(key, "installdir", StringComparison.OrdinalIgnoreCase))
            {
                installDir = val;
            }
        }

        if (string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(installDir) ||
            ContainsPathTraversal(installDir))
        {
            return false;
        }

        return true;
    }

    internal static bool IsIgnoredHelperExecutable(string executableFileName)
    {
        string lower = Path.GetFileName(executableFileName).ToLowerInvariant();
        if (!lower.EndsWith(".exe", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (string prefix in IgnoredExePrefixes)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (string token in IgnoredExeContains)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private string? LocateSteamRoot()
    {
        object? hkcuPath = _registry.GetValue(RegistryHiveKind.CurrentUser, @"Software\Valve\Steam", "SteamPath");
        if (hkcuPath is string s1 && !string.IsNullOrWhiteSpace(s1))
        {
            return s1.Replace('/', Path.DirectorySeparatorChar);
        }

        object? hklmWow = _registry.GetValue(RegistryHiveKind.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
        if (hklmWow is string s2 && !string.IsNullOrWhiteSpace(s2))
        {
            return s2.Replace('/', Path.DirectorySeparatorChar);
        }

        object? hklmNative = _registry.GetValue(RegistryHiveKind.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath");
        if (hklmNative is string s3 && !string.IsNullOrWhiteSpace(s3))
        {
            return s3.Replace('/', Path.DirectorySeparatorChar);
        }

        return null;
    }

    private string? FindPrimaryExecutable(string gameFolder, string gameName, string installDirName)
    {
        var candidates = new List<(string FullPath, int Depth)>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((gameFolder, 0));

        while (queue.Count > 0 && candidates.Count < MaxExeCandidatesPerGame)
        {
            (string currentDir, int depth) = queue.Dequeue();

            try
            {
                foreach (string file in _fileSystem.EnumerateFiles(currentDir, "*.exe", recursive: false))
                {
                    string fileName = Path.GetFileName(file);
                    if (!IsIgnoredHelperExecutable(fileName))
                    {
                        candidates.Add((file, depth));
                        if (candidates.Count >= MaxExeCandidatesPerGame)
                        {
                            break;
                        }
                    }
                }
            }
            catch
            {
                continue;
            }

            if (depth >= MaxExeScanDepth)
            {
                continue;
            }

            try
            {
                foreach (string subDir in _fileSystem.EnumerateDirectories(currentDir))
                {
                    string dirName = Path.GetFileName(subDir);
                    if (string.IsNullOrWhiteSpace(dirName) || SkippedDirectoryNames.Contains(dirName))
                    {
                        continue;
                    }

                    queue.Enqueue((subDir, depth + 1));
                }
            }
            catch
            {
                // Ignore inaccessible subdirectories during read-only scan.
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        string normName = NormalizeAlphaNumeric(gameName);
        string normDir = NormalizeAlphaNumeric(installDirName);

        return candidates
            .OrderByDescending(c => ScoreCandidate(c.FullPath, c.Depth, normName, normDir))
            .ThenBy(c => c.Depth)
            .ThenBy(c => Path.GetFileName(c.FullPath).Length)
            .First()
            .FullPath;
    }

    private static int ScoreCandidate(string fullPath, int depth, string normGameName, string normInstallDir)
    {
        string fileNameNoExt = Path.GetFileNameWithoutExtension(fullPath);
        string lowerFile = fileNameNoExt.ToLowerInvariant();
        string normFile = NormalizeAlphaNumeric(fileNameNoExt);
        string lowerPath = fullPath.Replace('\\', '/').ToLowerInvariant();

        int score = 0;

        if (!string.IsNullOrEmpty(normGameName) && normFile == normGameName)
        {
            score += 120;
        }
        else if (!string.IsNullOrEmpty(normInstallDir) && normFile == normInstallDir)
        {
            score += 100;
        }
        else if (!string.IsNullOrEmpty(normGameName) && normGameName.Length >= 4 &&
                 (normFile.Contains(normGameName, StringComparison.Ordinal) || normGameName.Contains(normFile, StringComparison.Ordinal)))
        {
            score += 55;
        }
        else if (!string.IsNullOrEmpty(normInstallDir) && normInstallDir.Length >= 4 &&
                 (normFile.Contains(normInstallDir, StringComparison.Ordinal) || normInstallDir.Contains(normFile, StringComparison.Ordinal)))
        {
            score += 45;
        }

        if (lowerFile.EndsWith("-win64-shipping", StringComparison.Ordinal) ||
            lowerFile.EndsWith("_win64_shipping", StringComparison.Ordinal))
        {
            score += 95;
        }

        if (lowerPath.Contains("/bin/x64/", StringComparison.Ordinal) ||
            lowerPath.Contains("/binaries/win64/", StringComparison.Ordinal) ||
            lowerPath.Contains("/win64/", StringComparison.Ordinal))
        {
            score += 35;
        }

        if (depth == 0)
        {
            score += 20;
        }
        else
        {
            score -= depth * 4;
        }

        foreach (string token in DeprioritizedExeTokens)
        {
            if (lowerFile.Contains(token, StringComparison.Ordinal))
            {
                score -= 50;
            }
        }

        return score;
    }

    private List<CustomGameEntry> LoadCustomEntriesRaw()
    {
        if (!_fileSystem.FileExists(CustomGamesFilePath))
        {
            return [];
        }

        string json = _fileSystem.ReadAllText(CustomGamesFilePath);
        return JsonSerializer.Deserialize<List<CustomGameEntry>>(json, JsonOptions) ?? [];
    }

    private void SaveCustomEntriesRaw(List<CustomGameEntry> entries)
    {
        string? parent = Path.GetDirectoryName(CustomGamesFilePath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            _fileSystem.CreateDirectory(parent);
        }

        string json = JsonSerializer.Serialize(entries, JsonOptions);
        _fileSystem.WriteAllText(CustomGamesFilePath, json);
    }

    private static void TryAddWithPriority(IDictionary<string, DiscoveredGame> map, DiscoveredGame game)
    {
        if (string.IsNullOrWhiteSpace(game.ExecutableName))
        {
            return;
        }

        if (!map.TryGetValue(game.ExecutableName, out DiscoveredGame? existing))
        {
            map[game.ExecutableName] = game;
            return;
        }

        // Steam / Epic entries take priority over Custom entries for the same executable.
        if (existing.Source == GameSource.Custom && game.Source != GameSource.Custom)
        {
            map[game.ExecutableName] = game;
        }
    }

    private static bool IsIgnoredSteamTitle(string name)
    {
        return name.StartsWith("Steamworks Common Redistributables", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("Proton ", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetJsonString(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    private static bool ContainsPathTraversal(string value)
    {
        string[] segments = value.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(seg => seg == "..");
    }

    private static string UnescapeVdfString(string raw) =>
        raw.Replace(@"\\", @"\").Replace("\\\"", "\"");

    private static string NormalizeAlphaNumeric(string input)
    {
        Span<char> buffer = input.Length <= 256 ? stackalloc char[input.Length] : new char[input.Length];
        int len = 0;
        foreach (char ch in input)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[len++] = char.ToLowerInvariant(ch);
            }
        }

        return new string(buffer[..len]);
    }

    private sealed class CustomGameEntry
    {
        public string Name { get; set; } = string.Empty;
        public string ExecutableName { get; set; } = string.Empty;
        public string FullExecutablePath { get; set; } = string.Empty;
    }
}
