using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Tweaks.GameProfiles;

/// <summary>
/// Secure XML serializer and parser for NVIDIA Profile Inspector (.nip) files.
/// Blocks DTDs, XXE external entities, XML bombs, oversized files, and invalid executable paths.
/// </summary>
public static class NipProfileSerializer
{
    public const int MaxNipFileBytes = 2 * 1024 * 1024;
    public const int MaxProfilesPerFile = 64;
    public const int MaxSettingsPerProfile = 4096;
    public const int MaxExecutablesPerProfile = 256;
    public const int MaxBinarySettingBytes = 4096;
    public const int MaxStringSettingChars = 2048;
    public const int MaxProfileNameLength = 256;

    private static readonly char[] PathSeparators = ['\\', '/'];

    public static string Serialize(NipProfileDocument profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Serialize([profile]);
    }

    public static string Serialize(IReadOnlyList<NipProfileDocument> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        var writerSettings = new XmlWriterSettings
        {
            Encoding = Encoding.UTF8,
            Indent = true,
            IndentChars = "  ",
            OmitXmlDeclaration = false
        };

        using var stringWriter = new Utf8StringWriter();
        using (var writer = XmlWriter.Create(stringWriter, writerSettings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("ArrayOfProfile");

            foreach (NipProfileDocument profile in profiles)
            {
                writer.WriteStartElement("Profile");
                writer.WriteElementString("ProfileName", profile.ProfileName ?? string.Empty);

                writer.WriteStartElement("Executeables");
                foreach (string exe in profile.Executables)
                {
                    if (!string.IsNullOrWhiteSpace(exe))
                    {
                        writer.WriteElementString("string", exe.Trim().ToLowerInvariant());
                    }
                }
                writer.WriteEndElement(); // Executeables

                writer.WriteStartElement("Settings");
                foreach (NipProfileSettingEntry setting in profile.Settings)
                {
                    writer.WriteStartElement("ProfileSetting");
                    writer.WriteElementString("SettingNameInfo", setting.SettingNameInfo ?? string.Empty);
                    writer.WriteElementString("SettingID", setting.SettingId.ToString(CultureInfo.InvariantCulture));

                    if (setting.ValueType == NvApiDrsValueType.Binary)
                    {
                        string hex = setting.BinaryValue is { Length: > 0 }
                            ? Convert.ToHexString(setting.BinaryValue)
                            : string.Empty;
                        writer.WriteElementString("SettingValue", hex);
                        writer.WriteElementString("ValueType", "Binary");
                    }
                    else if (setting.ValueType == NvApiDrsValueType.UnicodeString)
                    {
                        writer.WriteElementString("SettingValue", setting.StringValue ?? string.Empty);
                        writer.WriteElementString("ValueType", "String");
                    }
                    else
                    {
                        writer.WriteElementString("SettingValue", setting.DwordValue.ToString(CultureInfo.InvariantCulture));
                        writer.WriteElementString("ValueType", "Dword");
                    }

                    writer.WriteEndElement(); // ProfileSetting
                }
                writer.WriteEndElement(); // Settings

                writer.WriteEndElement(); // Profile
            }

            writer.WriteEndElement(); // ArrayOfProfile
            writer.WriteEndDocument();
        }

        return stringWriter.ToString();
    }

    public static NipParseResult ParseFromFile(string filePath, IFileSystemOperator fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        if (string.IsNullOrWhiteSpace(filePath) || !fileSystem.FileExists(filePath))
        {
            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), "Selected .nip file does not exist.");
        }

        try
        {
            if (File.Exists(filePath))
            {
                long byteLength = new FileInfo(filePath).Length;
                if (byteLength > MaxNipFileBytes)
                {
                    return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"File exceeds maximum allowed size ({MaxNipFileBytes / (1024 * 1024)} MB).");
                }
            }

            string content = fileSystem.ReadAllText(filePath);
            return Parse(content);
        }
        catch (Exception ex)
        {
            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Unable to read .nip file: {ex.Message}");
        }
    }

    public static NipParseResult Parse(string xmlContent)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), "The .nip file is empty.");
        }

        if (Encoding.UTF8.GetByteCount(xmlContent) > MaxNipFileBytes)
        {
            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"XML payload exceeds maximum allowed size ({MaxNipFileBytes / (1024 * 1024)} MB).");
        }

        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxNipFileBytes,
                MaxCharactersFromEntities = 0,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true
            };

            using var stringReader = new StringReader(xmlContent);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            doc = XDocument.Load(xmlReader, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Invalid or unsafe XML: {ex.Message}");
        }

        if (doc.Root is null || !string.Equals(doc.Root.Name.LocalName, "ArrayOfProfile", StringComparison.Ordinal))
        {
            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), "Root XML element must be <ArrayOfProfile>.");
        }

        List<XElement> profileElements = doc.Root.Elements("Profile").ToList();
        if (profileElements.Count == 0)
        {
            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), "No <Profile> entries found in .nip file.");
        }

        if (profileElements.Count > MaxProfilesPerFile)
        {
            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Too many profiles ({profileElements.Count}). Maximum supported is {MaxProfilesPerFile}.");
        }

        var profiles = new List<NipProfileDocument>(profileElements.Count);
        foreach (XElement profileEl in profileElements)
        {
            string profileName = (profileEl.Element("ProfileName")?.Value ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(profileName) ||
                profileName.Length > MaxProfileNameLength ||
                ContainsControlCharacters(profileName))
            {
                return new NipParseResult(false, Array.Empty<NipProfileDocument>(), "Profile contains an empty or invalid <ProfileName>.");
            }

            XElement? execContainer = profileEl.Element("Executeables");
            var executables = new List<string>();
            if (execContainer is not null)
            {
                foreach (XElement exeEl in execContainer.Elements("string"))
                {
                    if (executables.Count >= MaxExecutablesPerProfile)
                    {
                        return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Profile '{profileName}' exceeds maximum executable count ({MaxExecutablesPerProfile}).");
                    }

                    string rawExe = (exeEl.Value ?? string.Empty).Trim();
                    if (!TryValidateExecutableEntry(rawExe, out string normalizedExe, out string exeError))
                    {
                        return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Profile '{profileName}' has invalid executable '{rawExe}': {exeError}");
                    }

                    if (!executables.Contains(normalizedExe, StringComparer.OrdinalIgnoreCase))
                    {
                        executables.Add(normalizedExe);
                    }
                }
            }

            // Empty <Executeables /> is valid in NVIDIA Profile Inspector for the Global Base Profile.
            var parsedSettings = new List<NipProfileSettingEntry>();
            XElement? settingsContainer = profileEl.Element("Settings");
            if (settingsContainer is not null)
            {
                foreach (XElement settingEl in settingsContainer.Elements("ProfileSetting"))
                {
                    if (parsedSettings.Count >= MaxSettingsPerProfile)
                    {
                        return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Profile '{profileName}' exceeds maximum settings count ({MaxSettingsPerProfile}).");
                    }

                    string nameInfo = (settingEl.Element("SettingNameInfo")?.Value ?? string.Empty).Trim();
                    string idText = (settingEl.Element("SettingID")?.Value ?? string.Empty).Trim();
                    string valueText = (settingEl.Element("SettingValue")?.Value ?? string.Empty).Trim();
                    string typeText = (settingEl.Element("ValueType")?.Value ?? "Dword").Trim();

                    if (!TryParseUInt(idText, out uint settingId) || settingId == 0)
                    {
                        return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Profile '{profileName}' contains an invalid SettingID '{idText}'.");
                    }

                    if (string.Equals(typeText, "Binary", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TryParseBinaryValue(valueText, out byte[] binaryBytes))
                        {
                            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Profile '{profileName}' contains an invalid Binary SettingValue for 0x{settingId:X8}.");
                        }

                        parsedSettings.Add(new NipProfileSettingEntry(nameInfo, settingId, 0, binaryBytes, NvApiDrsValueType.Binary));
                    }
                    else if (string.Equals(typeText, "String", StringComparison.OrdinalIgnoreCase))
                    {
                        if (valueText.Length > MaxStringSettingChars || ContainsControlCharacters(valueText))
                        {
                            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Profile '{profileName}' contains an invalid String SettingValue for 0x{settingId:X8}.");
                        }

                        parsedSettings.Add(new NipProfileSettingEntry(nameInfo, settingId, 0, null, NvApiDrsValueType.UnicodeString, valueText));
                    }
                    else if (string.IsNullOrEmpty(typeText) || string.Equals(typeText, "Dword", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TryParseUInt(valueText, out uint dwordVal))
                        {
                            return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Profile '{profileName}' contains an invalid Dword SettingValue '{valueText}' for 0x{settingId:X8}.");
                        }

                        parsedSettings.Add(new NipProfileSettingEntry(nameInfo, settingId, dwordVal, null, NvApiDrsValueType.Dword));
                    }
                    else
                    {
                        return new NipParseResult(false, Array.Empty<NipProfileDocument>(), $"Profile '{profileName}' uses unsupported ValueType '{typeText}' for 0x{settingId:X8}.");
                    }
                }
            }

            profiles.Add(new NipProfileDocument(profileName, executables, parsedSettings));
        }

        return new NipParseResult(true, profiles, string.Empty);
    }

    private static bool TryValidateExecutableEntry(string rawExe, out string normalizedExe, out string errorMessage)
    {
        normalizedExe = string.Empty;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(rawExe) || rawExe.Length > 260)
        {
            errorMessage = "Empty or overly long entry.";
            return false;
        }

        if (ContainsControlCharacters(rawExe))
        {
            errorMessage = "Contains control characters.";
            return false;
        }

        if (rawExe.StartsWith(@"\\", StringComparison.Ordinal) ||
            rawExe.StartsWith("//", StringComparison.Ordinal) ||
            (rawExe.Length >= 2 && rawExe[1] == ':'))
        {
            errorMessage = "Must be a relative executable name, not a rooted drive or UNC path.";
            return false;
        }

        string[] segments = rawExe.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".."))
        {
            errorMessage = "Contains path traversal segment ('..').";
            return false;
        }

        if (!rawExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "Must end with '.exe'.";
            return false;
        }

        string fileName = Path.GetFileName(rawExe);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length <= 4 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            errorMessage = "Invalid executable file name.";
            return false;
        }

        normalizedExe = rawExe.Replace('\\', '/').ToLowerInvariant();
        return true;
    }

    private static bool TryParseUInt(string text, out uint value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        return uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseBinaryValue(string text, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            string hexBody = text[2..];
            if (hexBody.Length <= 16 &&
                ulong.TryParse(hexBody, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong qword))
            {
                bytes = BitConverter.GetBytes(qword);
                return true;
            }

            if (TryDecodeHexBytes(hexBody, out byte[] prefixedBytes))
            {
                bytes = prefixedBytes;
                return true;
            }

            return false;
        }

        // Parse uppercase/lowercase hex first to match NVIDIA Profile Inspector's native .nip format.
        if (TryDecodeHexBytes(text, out byte[] hexBytes))
        {
            bytes = hexBytes;
            return true;
        }

        // Legacy fallback for Base64-encoded binary values from earlier NvForge exports.
        try
        {
            byte[] decoded = Convert.FromBase64String(text);
            if (decoded.Length > MaxBinarySettingBytes)
            {
                return false;
            }

            bytes = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryDecodeHexBytes(string candidate, out byte[] bytes)
    {
        bytes = [];
        if (candidate.Length == 0 ||
            (candidate.Length % 2) != 0 ||
            candidate.Length > MaxBinarySettingBytes * 2)
        {
            return false;
        }

        foreach (char c in candidate)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        bytes = Convert.FromHexString(candidate);
        return true;
    }

    private static bool ContainsControlCharacters(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
    }
}
