using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Tweaks.GameProfiles;
using Xunit;

namespace NvForge.Tests;

public sealed class GameDiscoveryServiceTests : IDisposable
{
    private readonly string _sandboxRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public GameDiscoveryServiceTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_GameDiscoveryTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
        _env = new SandboxEnvironmentPathProvider(_sandboxRoot);
        Directory.CreateDirectory(_env.ProgramData);
        Directory.CreateDirectory(_env.LocalAppData);
        Directory.CreateDirectory(_env.TempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxRoot))
        {
            Directory.Delete(_sandboxRoot, recursive: true);
        }
    }

    [Fact]
    public void DiscoverSteamGames_ParsesMultipleLibrariesAndFiltersHelperExecutables()
    {
        string steamRoot = Path.Combine(_sandboxRoot, "Steam");
        string lib1Apps = Path.Combine(steamRoot, "steamapps");
        string lib2Root = Path.Combine(_sandboxRoot, "SteamLibrary");
        string lib2Apps = Path.Combine(lib2Root, "steamapps");

        Directory.CreateDirectory(lib1Apps);
        Directory.CreateDirectory(lib2Apps);

        string escapedLib2 = lib2Root.Replace(@"\", @"\\");
        File.WriteAllText(Path.Combine(lib1Apps, "libraryfolders.vdf"), $$"""
            "libraryfolders"
            {
                "0"
                {
                    "path"      "{{steamRoot.Replace(@"\", @"\\")}}"
                }
                "1"
                {
                    "path"      "{{escapedLib2}}"
                }
            }
            """);

        // Game 1 in primary library: Cyberpunk 2077 with decoy helpers
        string cpDir = Path.Combine(lib1Apps, "common", "Cyberpunk 2077");
        string cpBin = Path.Combine(cpDir, "bin", "x64");
        Directory.CreateDirectory(cpBin);
        File.WriteAllText(Path.Combine(cpDir, "unins000.exe"), "");
        File.WriteAllText(Path.Combine(cpDir, "CrashReporter.exe"), "");
        File.WriteAllText(Path.Combine(cpDir, "vcredist_x64.exe"), "");
        File.WriteAllText(Path.Combine(cpDir, "dxsetup.exe"), "");
        File.WriteAllText(Path.Combine(cpBin, "Cyberpunk2077.exe"), "");
        File.WriteAllText(Path.Combine(lib1Apps, "appmanifest_1091500.acf"), """
            "AppState"
            {
                "appid"         "1091500"
                "name"          "Cyberpunk 2077"
                "installdir"    "Cyberpunk 2077"
            }
            """);

        // Game 2 in secondary library: Unreal Engine Shipping executable
        string ueDir = Path.Combine(lib2Apps, "common", "SampleGame");
        string ueBin = Path.Combine(ueDir, "SampleGame", "Binaries", "Win64");
        Directory.CreateDirectory(ueBin);
        File.WriteAllText(Path.Combine(ueDir, "UEPrereqSetup_x64.exe"), "");
        File.WriteAllText(Path.Combine(ueDir, "UnityCrashHandler64.exe"), "");
        File.WriteAllText(Path.Combine(ueBin, "SampleGame-Win64-Shipping.exe"), "");
        File.WriteAllText(Path.Combine(lib2Apps, "appmanifest_999999.acf"), """
            "AppState"
            {
                "appid"         "999999"
                "name"          "Sample Game"
                "installdir"    "SampleGame"
            }
            """);

        // Ignored redist entry
        File.WriteAllText(Path.Combine(lib1Apps, "appmanifest_228980.acf"), """
            "AppState"
            {
                "appid"         "228980"
                "name"          "Steamworks Common Redistributables"
                "installdir"    "Steamworks Shared"
            }
            """);

        var reg = new FakeRegistryOperator();
        reg.SeedValue(RegistryHiveKind.CurrentUser, @"Software\Valve\Steam", "SteamPath", steamRoot);

        var service = new GameDiscoveryService(reg, new WindowsFileSystemOperator(), _env, new DiagnosticLogger());
        IReadOnlyList<DiscoveredGame> games = service.DiscoverSteamGames();

        Assert.Equal(2, games.Count);
        Assert.Contains(games, g => g.Name == "Cyberpunk 2077" && g.ExecutableName == "cyberpunk2077.exe" && g.Source == GameSource.Steam);
        Assert.Contains(games, g => g.Name == "Sample Game" && g.ExecutableName == "samplegame-win64-shipping.exe" && g.Source == GameSource.Steam);
    }

    [Fact]
    public void DiscoverEpicGames_ParsesValidManifestsAndSkipsIncompleteOrUnsafeEntries()
    {
        string manifestsDir = Path.Combine(_env.ProgramData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
        Directory.CreateDirectory(manifestsDir);

        File.WriteAllText(Path.Combine(manifestsDir, "valid.item"), """
            {
                "DisplayName": "Alan Wake 2",
                "InstallLocation": "C:\\Games\\AlanWake2",
                "LaunchExecutable": "AlanWake2.exe",
                "AppName": "aw2",
                "bIsIncompleteInstall": false
            }
            """);

        File.WriteAllText(Path.Combine(manifestsDir, "incomplete.item"), """
            {
                "DisplayName": "Incomplete Title",
                "InstallLocation": "C:\\Games\\Incomplete",
                "LaunchExecutable": "Incomplete.exe",
                "bIsIncompleteInstall": true
            }
            """);

        File.WriteAllText(Path.Combine(manifestsDir, "traversal.item"), """
            {
                "DisplayName": "Unsafe Title",
                "InstallLocation": "C:\\Games\\Unsafe",
                "LaunchExecutable": "..\\..\\Windows\\System32\\cmd.exe",
                "bIsIncompleteInstall": false
            }
            """);

        File.WriteAllText(Path.Combine(manifestsDir, "corrupt.item"), "{ broken json");

        var service = new GameDiscoveryService(
            new FakeRegistryOperator(),
            new WindowsFileSystemOperator(),
            _env,
            new DiagnosticLogger());

        IReadOnlyList<DiscoveredGame> games = service.DiscoverEpicGames();
        Assert.Single(games);
        Assert.Equal("Alan Wake 2", games[0].Name);
        Assert.Equal("alanwake2.exe", games[0].ExecutableName);
        Assert.Equal(GameSource.Epic, games[0].Source);
    }

    [Fact]
    public void DiscoverAllGames_DeduplicatesByExecutableSortsAndPersistsCustomGames()
    {
        string steamRoot = Path.Combine(_sandboxRoot, "Steam");
        string steamApps = Path.Combine(steamRoot, "steamapps");
        string csDir = Path.Combine(steamApps, "common", "Counter-Strike 2");
        Directory.CreateDirectory(csDir);
        File.WriteAllText(Path.Combine(csDir, "cs2.exe"), "");
        File.WriteAllText(Path.Combine(steamApps, "appmanifest_730.acf"), """
            "AppState"
            {
                "appid"         "730"
                "name"          "Counter-Strike 2"
                "installdir"    "Counter-Strike 2"
            }
            """);

        var reg = new FakeRegistryOperator();
        reg.SeedValue(RegistryHiveKind.CurrentUser, @"Software\Valve\Steam", "SteamPath", steamRoot);

        var service = new GameDiscoveryService(reg, new WindowsFileSystemOperator(), _env, new DiagnosticLogger());

        // Reject invalid custom inputs
        Assert.False(service.AddCustomGame(@"C:\Games\readme.txt").Succeeded);
        Assert.False(service.AddCustomGame(@"C:\Games\..\bad\game.exe").Succeeded);

        // Add duplicate of Steam game + unique custom game
        Assert.True(service.AddCustomGame(@"D:\Games\CS2\cs2.exe", "CS2 Custom Copy").Succeeded);
        Assert.True(service.AddCustomGame(@"D:\Games\Alpha\AlphaGame.exe", "Alpha Game").Succeeded);

        IReadOnlyList<DiscoveredGame> all = service.DiscoverAllGames();
        Assert.Equal(2, all.Count);
        // Sorted alphabetically: Alpha Game then Counter-Strike 2 (Steam takes priority over Custom duplicate)
        Assert.Equal("Alpha Game", all[0].Name);
        Assert.Equal(GameSource.Custom, all[0].Source);
        Assert.Equal("Counter-Strike 2", all[1].Name);
        Assert.Equal(GameSource.Steam, all[1].Source);

        Assert.True(service.RemoveCustomGame("alphagame.exe"));
        Assert.Single(service.DiscoverAllGames());
    }

    [Fact]
    public void DiscoverAllGames_MissingRegistryAndDirectories_ReturnsEmptyWithoutThrowing()
    {
        var service = new GameDiscoveryService(
            new FakeRegistryOperator(),
            new WindowsFileSystemOperator(),
            _env,
            new DiagnosticLogger());

        IReadOnlyList<DiscoveredGame> all = service.DiscoverAllGames();
        Assert.Empty(all);
    }

    [Fact]
    public void DiscoverSteamGames_StaleRegistryPathWithoutSteamApps_ReturnsEmptyWithoutThrowing()
    {
        string staleDir = Path.Combine(_sandboxRoot, "HijackedOrStaleSteamPath");
        Directory.CreateDirectory(staleDir);
        File.WriteAllText(Path.Combine(staleDir, "unrelated.txt"), "stale");

        var reg = new FakeRegistryOperator();
        reg.SeedValue(RegistryHiveKind.CurrentUser, @"Software\Valve\Steam", "SteamPath", staleDir);

        var service = new GameDiscoveryService(
            reg,
            new WindowsFileSystemOperator(),
            _env,
            new DiagnosticLogger());

        IReadOnlyList<DiscoveredGame> games = service.DiscoverSteamGames();
        Assert.Empty(games);
    }

    [Fact]
    public void DiscoverAllGames_NestedSubfolderExeBeatsLauncherAndDeduplicatesCaseInsensitiveCustomEntry()
    {
        string steamRoot = Path.Combine(_sandboxRoot, "SteamNested");
        string steamApps = Path.Combine(steamRoot, "steamapps");
        string gameRoot = Path.Combine(steamApps, "common", "Stellar Odyssey");
        string redistDir = Path.Combine(gameRoot, "_CommonRedist", "vcredist");
        string binDir = Path.Combine(gameRoot, "StellarOdyssey", "Binaries", "Win64");

        Directory.CreateDirectory(steamApps);
        Directory.CreateDirectory(redistDir);
        Directory.CreateDirectory(binDir);

        File.WriteAllText(Path.Combine(gameRoot, "Launcher.exe"), "");
        File.WriteAllText(Path.Combine(redistDir, "HelperTool.exe"), "");
        File.WriteAllText(Path.Combine(binDir, "StellarOdyssey-Win64-Shipping.exe"), "");

        File.WriteAllText(Path.Combine(steamApps, "appmanifest_123456.acf"), """
            "AppState"
            {
                "appid"         "123456"
                "name"          "Stellar Odyssey"
                "installdir"    "Stellar Odyssey"
            }
            """);

        var reg = new FakeRegistryOperator();
        reg.SeedValue(RegistryHiveKind.CurrentUser, @"Software\Valve\Steam", "SteamPath", steamRoot);

        var service = new GameDiscoveryService(reg, new WindowsFileSystemOperator(), _env, new DiagnosticLogger());

        // Add custom entry with mixed casing matching the Steam executable.
        Assert.True(service.AddCustomGame(
            @"E:\Backups\StellarOdyssey\STELLARODYSSEY-WIN64-SHIPPING.EXE",
            "Stellar Odyssey Manual Copy").Succeeded);

        IReadOnlyList<DiscoveredGame> all = service.DiscoverAllGames();
        Assert.Single(all);
        Assert.Equal("Stellar Odyssey", all[0].Name);
        Assert.Equal("stellarodyssey-win64-shipping.exe", all[0].ExecutableName);
        Assert.Equal(GameSource.Steam, all[0].Source);
    }
}
