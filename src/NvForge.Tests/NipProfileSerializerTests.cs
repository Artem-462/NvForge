using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Tweaks;
using NvForge.Core.Tweaks.GameProfiles;
using Xunit;

namespace NvForge.Tests;

public sealed class NipProfileSerializerTests : IDisposable
{
    private readonly string _sandboxRoot;

    public NipProfileSerializerTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_NipTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxRoot))
        {
            Directory.Delete(_sandboxRoot, recursive: true);
        }
    }

    [Fact]
    public void SerializeAndParse_RoundTripsDwordAndBinarySettingsInNvidiaProfileInspectorSchema()
    {
        var doc = new NipProfileDocument(
            ProfileName: "Cyberpunk 2077",
            Executables: ["cyberpunk2077.exe"],
            Settings:
            [
                new NipProfileSettingEntry("Power management mode", NvApiDrsSettingIds.PowerManagementMode, NvApiDrsSettingIds.PowerModePreferMax, null, NvApiDrsValueType.Dword),
                new NipProfileSettingEntry("Frame Rate Limiter V3", NvApiDrsSettingIds.FrameRateLimiterV3, 144u, null, NvApiDrsValueType.Dword),
                new NipProfileSettingEntry("rBAR - Size Limit", NvApiDrsSettingIds.RbarSizeLimit, 0u, NvApiDrsSettingIds.RbarSizeLimitDefaultBytes, NvApiDrsValueType.Binary)
            ]);

        string xml = NipProfileSerializer.Serialize(doc);
        Assert.Contains("<ArrayOfProfile>", xml);
        Assert.Contains("<Executeables>", xml);
        Assert.Contains("<ProfileSetting>", xml);
        Assert.Contains("<ValueType>Dword</ValueType>", xml);
        Assert.Contains("<ValueType>Binary</ValueType>", xml);

        NipParseResult parsed = NipProfileSerializer.Parse(xml);
        Assert.True(parsed.IsValid, parsed.ErrorMessage);
        Assert.Single(parsed.Profiles);

        NipProfileDocument roundTrip = parsed.Profiles[0];
        Assert.Equal("Cyberpunk 2077", roundTrip.ProfileName);
        Assert.Equal(["cyberpunk2077.exe"], roundTrip.Executables);
        Assert.Equal(3, roundTrip.Settings.Count);
        Assert.Equal(NvApiDrsSettingIds.PowerManagementMode, roundTrip.Settings[0].SettingId);
        Assert.Equal(NvApiDrsSettingIds.PowerModePreferMax, roundTrip.Settings[0].DwordValue);
        Assert.Equal(144u, roundTrip.Settings[1].DwordValue);
        Assert.Equal(NvApiDrsValueType.Binary, roundTrip.Settings[2].ValueType);
        Assert.Equal(NvApiDrsSettingIds.RbarSizeLimitDefaultBytes, roundTrip.Settings[2].BinaryValue);
    }

    [Fact]
    public void Parse_AcceptsHexSettingIdAndValues()
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <ArrayOfProfile>
              <Profile>
                <ProfileName>Hex Sample</ProfileName>
                <Executeables>
                  <string>Game.EXE</string>
                </Executeables>
                <Settings>
                  <ProfileSetting>
                    <SettingNameInfo>rBAR - Feature</SettingNameInfo>
                    <SettingID>0x000F00BA</SettingID>
                    <SettingValue>0x00000001</SettingValue>
                    <ValueType>Dword</ValueType>
                  </ProfileSetting>
                </Settings>
              </Profile>
            </ArrayOfProfile>
            """;

        NipParseResult parsed = NipProfileSerializer.Parse(xml);
        Assert.True(parsed.IsValid, parsed.ErrorMessage);
        Assert.Equal("game.exe", parsed.Profiles[0].Executables[0]);
        Assert.Equal(NvApiDrsSettingIds.RbarFeature, parsed.Profiles[0].Settings[0].SettingId);
        Assert.Equal(1u, parsed.Profiles[0].Settings[0].DwordValue);
    }

    [Fact]
    public void Parse_XxeAndEntityExpansionPayloads_AreRejected()
    {
        string secretFile = Path.Combine(_sandboxRoot, "secret.txt");
        File.WriteAllText(secretFile, "SENSITIVE_DATA");
        string fileUri = new Uri(secretFile).AbsoluteUri;

        string xxeXml = $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE ArrayOfProfile [
              <!ENTITY xxe SYSTEM "{{fileUri}}">
            ]>
            <ArrayOfProfile>
              <Profile>
                <ProfileName>&xxe;</ProfileName>
                <Executeables>
                  <string>game.exe</string>
                </Executeables>
                <Settings />
              </Profile>
            </ArrayOfProfile>
            """;

        NipParseResult xxeResult = NipProfileSerializer.Parse(xxeXml);
        Assert.False(xxeResult.IsValid);
        Assert.Empty(xxeResult.Profiles);
        Assert.DoesNotContain("SENSITIVE_DATA", xxeResult.ErrorMessage);

        const string bombXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE lolz [
              <!ENTITY lol "lol">
              <!ENTITY lol2 "&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;">
            ]>
            <ArrayOfProfile>
              <Profile>
                <ProfileName>&lol2;</ProfileName>
                <Executeables><string>game.exe</string></Executeables>
                <Settings />
              </Profile>
            </ArrayOfProfile>
            """;

        NipParseResult bombResult = NipProfileSerializer.Parse(bombXml);
        Assert.False(bombResult.IsValid);
        Assert.Empty(bombResult.Profiles);
    }

    [Fact]
    public void Parse_MalformedXmlInvalidSchemaAndPathTraversal_AreRejected()
    {
        Assert.False(NipProfileSerializer.Parse("<broken").IsValid);
        Assert.False(NipProfileSerializer.Parse("<WrongRoot />").IsValid);

        const string badExeXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <ArrayOfProfile>
              <Profile>
                <ProfileName>Bad Exe</ProfileName>
                <Executeables><string>..\\evil.exe</string></Executeables>
                <Settings />
              </Profile>
            </ArrayOfProfile>
            """;
        Assert.False(NipProfileSerializer.Parse(badExeXml).IsValid);

        const string rootedExeXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <ArrayOfProfile>
              <Profile>
                <ProfileName>Rooted Exe</ProfileName>
                <Executeables><string>C:\Windows\System32\cmd.exe</string></Executeables>
                <Settings />
              </Profile>
            </ArrayOfProfile>
            """;
        Assert.False(NipProfileSerializer.Parse(rootedExeXml).IsValid);
    }

    [Fact]
    public void ParseFromFile_OversizedNipFile_IsRejectedBeforeParsing()
    {
        string bigPath = Path.Combine(_sandboxRoot, "oversized.nip");
        string payload = new string('A', NipProfileSerializer.MaxNipFileBytes + 128);
        File.WriteAllText(bigPath, payload);

        NipParseResult result = NipProfileSerializer.ParseFromFile(bigPath, new WindowsFileSystemOperator());
        Assert.False(result.IsValid);
        Assert.Contains("maximum allowed size", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MultiSettingExportAndRoundTripImport_PreservesPowerFpsLimitAndAnisotropicFiltering()
    {
        var env = new SandboxEnvironmentPathProvider(_sandboxRoot);
        Directory.CreateDirectory(env.ProgramData);
        Directory.CreateDirectory(env.LocalAppData);
        Directory.CreateDirectory(env.TempDirectory);

        string drsDir = Path.Combine(env.ProgramData, "NVIDIA Corporation", "Drs");
        Directory.CreateDirectory(drsDir);
        File.WriteAllBytes(Path.Combine(drsDir, "nvdrsdb0.bin"), [0x01, 0x02]);

        var sourceDrs = new FakeNvApiDrsClient();
        var snapshots = new TweakSnapshotService(new WindowsFileSystemOperator(), env, new DiagnosticLogger());
        var exporter = new GameProfileService(sourceDrs, snapshots, new DiagnosticLogger());

        var game = new DiscoveredGame
        {
            Name = "Witcher 3",
            ExecutableName = "witcher3.exe",
            Source = GameSource.Steam
        };

        var desired = new GameProfileDesiredSettings
        {
            PowerManagement = GamePowerManagementOption.PreferMaximumPerformance,
            FrameRateLimitFps = 120,
            AnisotropicFiltering = GameAnisotropicFilteringOption.X16
        };

        NipProfileDocument exportedDoc = exporter.BuildExportDocument(game, currentState: null, desired);
        string xml = NipProfileSerializer.Serialize(exportedDoc);

        NipParseResult parsed = NipProfileSerializer.Parse(xml);
        Assert.True(parsed.IsValid, parsed.ErrorMessage);
        Assert.Single(parsed.Profiles);

        var targetDrs = new FakeNvApiDrsClient();
        var importer = new GameProfileService(targetDrs, snapshots, new DiagnosticLogger());
        NipImportResult importResult = importer.ImportNipProfiles(parsed.Profiles, isDryRun: false);

        Assert.True(importResult.Succeeded, importResult.SummaryMessage);
        Assert.Equal(1, importResult.ProfilesApplied);
        Assert.Equal(NvApiDrsSettingIds.PowerModePreferMax, targetDrs.GetProfileSetting("witcher3.exe", NvApiDrsSettingIds.PowerManagementMode)?.DwordValue);
        Assert.Equal(120u, targetDrs.GetProfileSetting("witcher3.exe", NvApiDrsSettingIds.FrameRateLimiterV3)?.DwordValue);
        Assert.Equal(NvApiDrsSettingIds.AnisoSelectorUser, targetDrs.GetProfileSetting("witcher3.exe", NvApiDrsSettingIds.AnisoModeSelector)?.DwordValue);
        Assert.Equal(NvApiDrsSettingIds.AnisoLevel16x, targetDrs.GetProfileSetting("witcher3.exe", NvApiDrsSettingIds.AnisoModeLevel)?.DwordValue);
    }

    [Fact]
    public void SerializeAndParse_SupportsUppercaseHexBinaryStringValueTypeAndGlobalBaseProfile()
    {
        var baseProfileDoc = new NipProfileDocument(
            ProfileName: "Base Profile",
            Executables: [],
            Settings:
            [
                new NipProfileSettingEntry("rBAR - Size Limit", NvApiDrsSettingIds.RbarSizeLimit, 0u, NvApiDrsSettingIds.RbarSizeLimitDefaultBytes, NvApiDrsValueType.Binary),
                new NipProfileSettingEntry("Custom Tag", 0x000F00BFu, 0u, null, NvApiDrsValueType.UnicodeString, "0x00001234")
            ]);

        string xml = NipProfileSerializer.Serialize(baseProfileDoc);
        Assert.Contains("<SettingValue>0000004000000000</SettingValue>", xml, StringComparison.Ordinal);
        Assert.Contains("<ValueType>String</ValueType>", xml, StringComparison.Ordinal);

        NipParseResult parsed = NipProfileSerializer.Parse(xml);
        Assert.True(parsed.IsValid, parsed.ErrorMessage);
        Assert.Single(parsed.Profiles);
        Assert.Empty(parsed.Profiles[0].Executables);
        Assert.Equal(NvApiDrsSettingIds.RbarSizeLimitDefaultBytes, parsed.Profiles[0].Settings[0].BinaryValue);
        Assert.Equal(NvApiDrsValueType.UnicodeString, parsed.Profiles[0].Settings[1].ValueType);
        Assert.Equal("0x00001234", parsed.Profiles[0].Settings[1].StringValue);

        string legacyBase64Xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <ArrayOfProfile>
              <Profile>
                <ProfileName>Legacy Base64</ProfileName>
                <Executeables><string>legacy.exe</string></Executeables>
                <Settings>
                  <ProfileSetting>
                    <SettingNameInfo>rBAR - Size Limit</SettingNameInfo>
                    <SettingID>983295</SettingID>
                    <SettingValue>AAAAQAAAAAA=</SettingValue>
                    <ValueType>Binary</ValueType>
                  </ProfileSetting>
                </Settings>
              </Profile>
            </ArrayOfProfile>
            """;
        NipParseResult legacyParsed = NipProfileSerializer.Parse(legacyBase64Xml);
        Assert.True(legacyParsed.IsValid, legacyParsed.ErrorMessage);
        Assert.Equal(NvApiDrsSettingIds.RbarSizeLimitDefaultBytes, legacyParsed.Profiles[0].Settings[0].BinaryValue);
    }
}
