using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;

namespace NvForge.Core.Services;

/// <summary>
/// Inspects official NVIDIA driver installers via 7-Zip, strips bloat/telemetry modules,
/// and sanitizes setup.cfg XML before launching the signed setup.exe.
/// </summary>
public sealed partial class DriverStripperService
{
    public const long MaxSetupCfgBytes = 2 * 1024 * 1024;
    public const long MinExtractionFreeSpaceBytes = 3L * 1024 * 1024 * 1024;

    public static IReadOnlyList<string> MandatoryDirectories { get; } =
    [
        "Display.Driver",
        "NVI2"
    ];

    public static IReadOnlyList<string> MandatoryRootFiles { get; } =
    [
        "setup.exe",
        "setup.cfg",
        "EULA.txt",
        "ListDevices.txt"
    ];

    public static IReadOnlyList<string> KnownOptionalDirectories { get; } =
    [
        "PhysX",
        "HDAudio",
        "MSVCRT",
        "PPC",
        "NvApp",
        "FrameViewSDK"
    ];

    public static IReadOnlyList<string> DefaultSelectedOptionalDirectories { get; } =
    [
        "MSVCRT"
    ];

    public static IReadOnlyList<string> KnownAutoStrippedDirectories { get; } =
    [
        "NvTelemetry",
        "NvTelemetryContainer",
        "NvBackend",
        "NvCamera",
        "ShadowPlay",
        "GFExperience",
        "GFExperience.NvStreamSrv",
        "NvContainer",
        "NodeJS",
        "NvAbHub",
        "NvDLISR",
        "NvVAD",
        "ShieldWirelessController",
        "Update.Core",
        "Display.Update"
    ];

    private static readonly HashSet<string> MandatoryDirSet =
        new(MandatoryDirectories, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> MandatoryRootFileSet =
        new(MandatoryRootFiles, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> OptionalDirSet =
        new(KnownOptionalDirectories, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> DefaultSelectedOptionalDirSet =
        new(DefaultSelectedOptionalDirectories, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> StrippedFileTokens =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "${{EulaHtmlFile}}",
            "${{FunctionalConsentFile}}",
            "${{PrivacyPolicyFile}}"
        };

    private static readonly HashSet<string> AllowedSevenZipFileNames =
        new(StringComparer.OrdinalIgnoreCase) { "7z.exe", "7za.exe" };

    private static readonly char[] ForbiddenPathChars =
        ['&', '|', ';', '<', '>', '`', '$', '"', '\'', '\r', '\n', '\0'];

    private readonly ISystemCommandRunner _commandRunner;
    private readonly IFileSystemOperator _fileSystem;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;
    private readonly IAuthenticodeVerifier _authenticodeVerifier;
    private readonly Func<string, long?> _availableFreeSpaceProvider;

    public DriverStripperService(
        ISystemCommandRunner commandRunner,
        IFileSystemOperator fileSystem,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger,
        IAuthenticodeVerifier? authenticodeVerifier = null,
        Func<string, long?>? availableFreeSpaceProvider = null)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _authenticodeVerifier = authenticodeVerifier ?? new WindowsAuthenticodeVerifier();
        _availableFreeSpaceProvider = availableFreeSpaceProvider ?? TryGetAvailableFreeSpaceBytes;
    }

    public static (bool IsValid, string? ErrorMessage) ValidateSevenZipPath(
        string? sevenZipPath,
        Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrWhiteSpace(sevenZipPath))
        {
            return (false, "7-Zip executable path is empty.");
        }

        string trimmed = sevenZipPath.Trim();
        if (trimmed.IndexOfAny(ForbiddenPathChars) >= 0)
        {
            return (false, "7-Zip executable path contains forbidden characters.");
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return (false, "UNC paths are not allowed for 7-Zip executable.");
        }

        if (trimmed.Length < 3 ||
            !char.IsAsciiLetter(trimmed[0]) ||
            trimmed[1] != ':' ||
            (trimmed[2] != '\\' && trimmed[2] != '/'))
        {
            return (false, "7-Zip executable path must be a local absolute drive path.");
        }

        if (trimmed.Contains("..", StringComparison.Ordinal))
        {
            return (false, "7-Zip executable path cannot contain '..' segments.");
        }

        string fileName = Path.GetFileName(trimmed);
        if (!AllowedSevenZipFileNames.Contains(fileName))
        {
            return (false, $"Unexpected 7-Zip filename '{fileName}' (allowed: 7z.exe, 7za.exe).");
        }

        Func<string, bool> existsCheck = fileExists ?? File.Exists;
        if (!existsCheck(trimmed))
        {
            return (false, $"7-Zip executable not found at '{trimmed}'.");
        }

        return (true, null);
    }

    public static bool IsSafeModuleName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            name.Contains("..", StringComparison.Ordinal) ||
            name.Contains('\\', StringComparison.Ordinal) ||
            name.Contains('/', StringComparison.Ordinal) ||
            name.Contains(':', StringComparison.Ordinal) ||
            name.StartsWith('-') ||
            name.StartsWith('@'))
        {
            return false;
        }

        return SafeModuleNameRegex().IsMatch(name);
    }

    public AuthenticodeVerificationResult VerifySetupExecutableSignature(string setupExePath)
    {
        if (string.IsNullOrWhiteSpace(setupExePath) || !_fileSystem.FileExists(setupExePath))
        {
            return new AuthenticodeVerificationResult(false, string.Empty, -1, "setup.exe was not found.");
        }

        if (_fileSystem.IsReparsePoint(setupExePath))
        {
            return new AuthenticodeVerificationResult(false, string.Empty, -1, "setup.exe is a reparse point.");
        }

        return _authenticodeVerifier.VerifySignature(setupExePath, TrustedAuthenticodePublishers.NvidiaCorporation);
    }

    public string? DetectSevenZipPath(string? savedPath = null)
    {
        if (!string.IsNullOrWhiteSpace(savedPath))
        {
            (bool validSaved, _) = ValidateSevenZipPath(savedPath, _fileSystem.FileExists);
            if (validSaved)
            {
                return savedPath.Trim();
            }
        }

        var candidates = new List<string>
        {
            Path.Combine(_env.LocalAppData, "NvForge", "Tools", "7-Zip", "7z.exe"),
            Path.Combine(_env.ProgramFiles, "7-Zip", "7z.exe"),
            Path.Combine(_env.ProgramFiles, "7-Zip", "7za.exe"),
            Path.Combine(_env.ProgramFilesX86, "7-Zip", "7z.exe"),
            Path.Combine(_env.ProgramFilesX86, "7-Zip", "7za.exe")
        };

        if (!string.IsNullOrWhiteSpace(_env.PathEnvironmentVariable))
        {
            foreach (string entry in _env.PathEnvironmentVariable.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string trimmed = entry.Trim('"');
                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    continue;
                }

                candidates.Add(Path.Combine(trimmed, "7z.exe"));
                candidates.Add(Path.Combine(trimmed, "7za.exe"));
            }
        }

        foreach (string candidate in candidates)
        {
            (bool valid, _) = ValidateSevenZipPath(candidate, _fileSystem.FileExists);
            if (valid)
            {
                return candidate;
            }
        }

        return null;
    }

    public static IReadOnlyList<DriverStripperComponent> ClassifyComponents(
        IEnumerable<string> topLevelDirectories,
        IEnumerable<string> rootFiles)
    {
        var components = new List<DriverStripperComponent>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawDir in topLevelDirectories)
        {
            string dir = rawDir.Trim().TrimEnd('\\', '/');
            if (string.IsNullOrWhiteSpace(dir) || !seenDirs.Add(dir))
            {
                continue;
            }

            if (MandatoryDirSet.Contains(dir))
            {
                components.Add(new DriverStripperComponent(
                    dir,
                    StripperComponentCategory.Mandatory,
                    IsDirectory: true,
                    IsMandatory: true,
                    CanToggle: false)
                {
                    IsSelected = true
                });
            }
            else if (OptionalDirSet.Contains(dir))
            {
                components.Add(new DriverStripperComponent(
                    dir,
                    StripperComponentCategory.Optional,
                    IsDirectory: true,
                    IsMandatory: false,
                    CanToggle: true)
                {
                    IsSelected = DefaultSelectedOptionalDirSet.Contains(dir)
                });
            }
            else
            {
                components.Add(new DriverStripperComponent(
                    dir,
                    StripperComponentCategory.AutoStripped,
                    IsDirectory: true,
                    IsMandatory: false,
                    CanToggle: false)
                {
                    IsSelected = false
                });
            }
        }

        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawFile in rootFiles)
        {
            string file = rawFile.Trim();
            if (string.IsNullOrWhiteSpace(file) || !seenFiles.Add(file))
            {
                continue;
            }

            if (MandatoryRootFileSet.Contains(file))
            {
                components.Add(new DriverStripperComponent(
                    file,
                    StripperComponentCategory.Mandatory,
                    IsDirectory: false,
                    IsMandatory: true,
                    CanToggle: false)
                {
                    IsSelected = true
                });
            }
        }

        return components
            .OrderBy(c => c.Category)
            .ThenByDescending(c => c.IsDirectory)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static SetupCfgSanitizationResult SanitizeSetupCfgXml(
        string rawXml,
        IReadOnlySet<string> keptModuleNames)
    {
        ArgumentNullException.ThrowIfNull(rawXml);
        ArgumentNullException.ThrowIfNull(keptModuleNames);

        if (rawXml.Length > MaxSetupCfgBytes)
        {
            throw new InvalidDataException($"setup.cfg exceeds maximum allowed size ({MaxSetupCfgBytes} bytes).");
        }

        var effectiveKept = new HashSet<string>(keptModuleNames, StringComparer.OrdinalIgnoreCase);
        foreach (string mandatory in MandatoryDirectories)
        {
            effectiveKept.Add(mandatory);
        }

        var xmlSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = MaxSetupCfgBytes
        };
        using var stringReader = new StringReader(rawXml);
        using var xmlReader = XmlReader.Create(stringReader, xmlSettings);
        XDocument doc = XDocument.Load(xmlReader, LoadOptions.PreserveWhitespace);
        var removedEntries = new List<string>();

        List<XElement> fileElements = doc.Descendants("file").ToList();
        foreach (XElement fileElement in fileElements)
        {
            string? nameAttr = fileElement.Attribute("name")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(nameAttr))
            {
                continue;
            }

            if (StrippedFileTokens.Contains(nameAttr))
            {
                removedEntries.Add($"<file name=\"{nameAttr}\" />");
                fileElement.Remove();
                continue;
            }

            int slashIdx = nameAttr.IndexOfAny(['\\', '/']);
            if (slashIdx > 0)
            {
                string firstSegment = nameAttr[..slashIdx];
                if (!firstSegment.StartsWith("${{", StringComparison.Ordinal) &&
                    !effectiveKept.Contains(firstSegment))
                {
                    removedEntries.Add($"<file name=\"{nameAttr}\" />");
                    fileElement.Remove();
                }
            }
        }

        List<XElement> packageElements = doc.Descendants()
            .Where(el => string.Equals(el.Name.LocalName, "package", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(el.Name.LocalName, "sub-package", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (XElement pkgElement in packageElements)
        {
            string? pkgName = pkgElement.Attribute("name")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(pkgName))
            {
                continue;
            }

            if (!effectiveKept.Contains(pkgName))
            {
                removedEntries.Add($"<{pkgElement.Name.LocalName} name=\"{pkgName}\" />");
                pkgElement.Remove();
            }
        }

        string sanitized = doc.Declaration is not null
            ? $"{doc.Declaration}{Environment.NewLine}{doc.Root}"
            : doc.ToString();

        return new SetupCfgSanitizationResult(sanitized, removedEntries);
    }

    public async Task<DriverInstallerInspectionResult> InspectInstallerAsync(
        string installerExePath,
        string sevenZipPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(installerExePath) || !_fileSystem.FileExists(installerExePath))
        {
            return new DriverInstallerInspectionResult(
                false,
                installerExePath,
                sevenZipPath,
                Array.Empty<DriverStripperComponent>(),
                Array.Empty<string>(),
                null,
                "NVIDIA installer executable was not found.");
        }

        (bool sevenZipValid, string? sevenZipError) = ValidateSevenZipPath(sevenZipPath, _fileSystem.FileExists);
        if (!sevenZipValid)
        {
            _logger.LogError("DriverStripper", $"[SECURITY] Rejected 7-Zip executable path '{sevenZipPath}': {sevenZipError}");
            return new DriverInstallerInspectionResult(
                false,
                installerExePath,
                sevenZipPath,
                Array.Empty<DriverStripperComponent>(),
                Array.Empty<string>(),
                null,
                sevenZipError ?? "Invalid 7-Zip executable path.");
        }

        string normalizedSevenZipPath = sevenZipPath.Trim();
        _logger.LogInfo("DriverStripper", $"Inspecting installer archive '{installerExePath}' via '{normalizedSevenZipPath}' (read-only)...");

        CommandExecutionResult listResult = await _commandRunner.RunAsync(
            normalizedSevenZipPath,
            ["l", "-slt", "--", installerExePath],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!listResult.IsSuccess)
        {
            string err = string.IsNullOrWhiteSpace(listResult.StandardError)
                ? listResult.StandardOutput
                : listResult.StandardError;

            _logger.LogError("DriverStripper", $"Failed to list installer contents: {err.Trim()}");
            return new DriverInstallerInspectionResult(
                false,
                installerExePath,
                normalizedSevenZipPath,
                Array.Empty<DriverStripperComponent>(),
                Array.Empty<string>(),
                null,
                $"7-Zip listing failed (exit {listResult.ExitCode}).");
        }

        SevenZipSltParseResult parsed = ParseSevenZipSltOutput(listResult.StandardOutput);
        if (!parsed.IsValid)
        {
            _logger.LogError("DriverStripper", $"[SECURITY] Aborted archive inspection: {parsed.SecurityViolation}");
            return new DriverInstallerInspectionResult(
                false,
                installerExePath,
                normalizedSevenZipPath,
                Array.Empty<DriverStripperComponent>(),
                Array.Empty<string>(),
                null,
                parsed.SecurityViolation ?? "Archive failed security validation.");
        }

        IReadOnlyList<DriverStripperComponent> components = ClassifyComponents(parsed.TopLevelDirectories, parsed.RootFiles);

        string? rawSetupCfgXml = null;
        if (parsed.RootFiles.Any(f => string.Equals(f, "setup.cfg", StringComparison.OrdinalIgnoreCase)))
        {
            // Extract setup.cfg to an isolated temp directory instead of piping via `-so`
            // so UTF-8 XML bytes are never mangled by the Windows console OEM/ANSI codepage.
            string cfgTempDir = Path.Combine(_env.TempDirectory, $"NvForge_InspectCfg_{Guid.NewGuid():N}");
            string extractedCfgPath = Path.Combine(cfgTempDir, "setup.cfg");
            try
            {
                _fileSystem.CreateDirectory(cfgTempDir);
                CommandExecutionResult cfgResult = await _commandRunner.RunAsync(
                    normalizedSevenZipPath,
                    ["x", "-y", $"-o{cfgTempDir}", "--", installerExePath, "setup.cfg"],
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (cfgResult.IsSuccess && _fileSystem.FileExists(extractedCfgPath))
                {
                    if (_fileSystem.IsReparsePoint(extractedCfgPath))
                    {
                        const string linkMsg = "Extracted setup.cfg is a reparse point; aborting inspection.";
                        _logger.LogError("DriverStripper", $"[SECURITY] {linkMsg}");
                        return new DriverInstallerInspectionResult(
                            false,
                            installerExePath,
                            normalizedSevenZipPath,
                            Array.Empty<DriverStripperComponent>(),
                            Array.Empty<string>(),
                            null,
                            linkMsg);
                    }

                    long? cfgLen = _fileSystem.TryGetFileLength(extractedCfgPath);
                    if (!cfgLen.HasValue || cfgLen.Value > MaxSetupCfgBytes)
                    {
                        string sizeMsg = $"Archive setup.cfg exceeds maximum allowed size ({MaxSetupCfgBytes} bytes).";
                        _logger.LogError("DriverStripper", $"[SECURITY] {sizeMsg}");
                        return new DriverInstallerInspectionResult(
                            false,
                            installerExePath,
                            normalizedSevenZipPath,
                            Array.Empty<DriverStripperComponent>(),
                            Array.Empty<string>(),
                            null,
                            sizeMsg);
                    }

                    rawSetupCfgXml = _fileSystem.ReadAllText(extractedCfgPath);
                }
            }
            finally
            {
                try
                {
                    if (_fileSystem.DirectoryExists(cfgTempDir))
                    {
                        _ = _fileSystem.CleanDirectoryContents(cfgTempDir, removeRootDirectory: true, CancellationToken.None);
                    }
                }
                catch
                {
                    // Best-effort cleanup of temp inspection directory.
                }
            }
        }

        _logger.LogInfo(
            "DriverStripper",
            $"Inspection complete: {parsed.TopLevelDirectories.Count} module folder(s), {parsed.RootFiles.Count} root file(s).");

        return new DriverInstallerInspectionResult(
            true,
            installerExePath,
            normalizedSevenZipPath,
            components,
            parsed.RootFiles,
            rawSetupCfgXml);
    }

    public async Task<DriverStripperBuildResult> BuildCleanInstallerAsync(
        DriverStripperBuildRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string randomSuffix = Guid.NewGuid().ToString("N")[..12];
        string outputDir = Path.Combine(_env.TempDirectory, $"NvForge_CleanInstall_{timestamp}_{randomSuffix}");
        string setupExePath = Path.Combine(outputDir, "setup.exe");

        var keptModules = new HashSet<string>(MandatoryDirectories, StringComparer.OrdinalIgnoreCase);
        var strippedModules = new List<string>();

        foreach (DriverStripperComponent comp in request.Components.Where(c => c.IsDirectory))
        {
            if (comp.IsMandatory || comp.IsSelected)
            {
                keptModules.Add(comp.Name);
            }
            else
            {
                strippedModules.Add(comp.Name);
            }
        }

        List<string> rootFilesToExtract = request.RootFiles.Count > 0
            ? request.RootFiles.Where(f => MandatoryRootFileSet.Contains(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : MandatoryRootFiles.ToList();

        string sanitizedPreview = string.Empty;
        IReadOnlyList<string> removedCfgEntries = Array.Empty<string>();

        if (!string.IsNullOrWhiteSpace(request.RawSetupCfgXml))
        {
            SetupCfgSanitizationResult sanitized = SanitizeSetupCfgXml(request.RawSetupCfgXml, keptModules);
            sanitizedPreview = sanitized.SanitizedXml;
            removedCfgEntries = sanitized.RemovedEntries;
        }

        if (request.IsDryRun)
        {
            _logger.LogInfo("DriverStripper", $"[DRY-RUN] Would extract clean installer to '{outputDir}'.");
            _logger.LogInfo("DriverStripper", $"[DRY-RUN] Kept modules: {string.Join(", ", keptModules)}.");
            _logger.LogInfo("DriverStripper", $"[DRY-RUN] Auto-stripped modules: {(strippedModules.Count > 0 ? string.Join(", ", strippedModules) : "None")}.");
            _logger.LogInfo("DriverStripper", $"[DRY-RUN] Would sanitize setup.cfg ({removedCfgEntries.Count} telemetry/EULA/optional node(s) removed).");

            return new DriverStripperBuildResult(
                true,
                WasDryRun: true,
                outputDir,
                setupExePath,
                keptModules.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList(),
                strippedModules,
                sanitizedPreview,
                removedCfgEntries);
        }

        if (!_fileSystem.FileExists(request.InstallerExePath))
        {
            const string msg = "Installer executable does not exist.";
            _logger.LogError("DriverStripper", msg);
            return new DriverStripperBuildResult(
                false,
                WasDryRun: false,
                outputDir,
                setupExePath,
                keptModules.ToList(),
                strippedModules,
                sanitizedPreview,
                removedCfgEntries,
                msg);
        }

        (bool sevenZipValid, string? sevenZipError) = ValidateSevenZipPath(request.SevenZipPath, _fileSystem.FileExists);
        if (!sevenZipValid)
        {
            _logger.LogError("DriverStripper", $"[SECURITY] Rejected 7-Zip executable path '{request.SevenZipPath}': {sevenZipError}");
            return new DriverStripperBuildResult(
                false,
                WasDryRun: false,
                outputDir,
                setupExePath,
                keptModules.ToList(),
                strippedModules,
                sanitizedPreview,
                removedCfgEntries,
                sevenZipError ?? "Invalid 7-Zip executable path.");
        }

        foreach (string moduleName in keptModules)
        {
            if (!IsSafeModuleName(moduleName))
            {
                string msg = $"Unsafe module name rejected: '{moduleName}'.";
                _logger.LogError("DriverStripper", $"[SECURITY] {msg}");
                return new DriverStripperBuildResult(
                    false,
                    WasDryRun: false,
                    outputDir,
                    setupExePath,
                    keptModules.ToList(),
                    strippedModules,
                    sanitizedPreview,
                    removedCfgEntries,
                    msg);
            }
        }

        foreach (string rootFile in rootFilesToExtract)
        {
            if (!IsSafeModuleName(rootFile))
            {
                string msg = $"Unsafe root file name rejected: '{rootFile}'.";
                _logger.LogError("DriverStripper", $"[SECURITY] {msg}");
                return new DriverStripperBuildResult(
                    false,
                    WasDryRun: false,
                    outputDir,
                    setupExePath,
                    keptModules.ToList(),
                    strippedModules,
                    sanitizedPreview,
                    removedCfgEntries,
                    msg);
            }
        }

        string normalizedSevenZipPath = request.SevenZipPath.Trim();

        long? availableFreeBytes = _availableFreeSpaceProvider(_env.TempDirectory);
        if (availableFreeBytes.HasValue && availableFreeBytes.Value < MinExtractionFreeSpaceBytes)
        {
            string msg = $"InsufficientDiskSpace: Extracting the clean driver installer requires at least {ByteSizeFormatter.FormatDetailed(MinExtractionFreeSpaceBytes)} free disk space ({ByteSizeFormatter.FormatDetailed(availableFreeBytes.Value)} available).";
            _logger.LogError("DriverStripper", msg);
            return new DriverStripperBuildResult(
                false,
                WasDryRun: false,
                outputDir,
                setupExePath,
                keptModules.ToList(),
                strippedModules,
                sanitizedPreview,
                removedCfgEntries,
                msg);
        }

        // Re-verify archive entries before extraction so Zip Slip or symlinks cannot be extracted.
        CommandExecutionResult preListResult = await _commandRunner.RunAsync(
            normalizedSevenZipPath,
            ["l", "-slt", "--", request.InstallerExePath],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!preListResult.IsSuccess)
        {
            _logger.LogError("DriverStripper", $"Pre-extraction 7-Zip listing failed (exit {preListResult.ExitCode}).");
            return new DriverStripperBuildResult(
                false,
                WasDryRun: false,
                outputDir,
                setupExePath,
                keptModules.ToList(),
                strippedModules,
                sanitizedPreview,
                removedCfgEntries,
                $"7-Zip pre-extraction listing failed (exit {preListResult.ExitCode}).");
        }

        SevenZipSltParseResult preListParsed = ParseSevenZipSltOutput(preListResult.StandardOutput);
        if (!preListParsed.IsValid)
        {
            _logger.LogError("DriverStripper", $"[SECURITY] Aborted extraction: {preListParsed.SecurityViolation}");
            return new DriverStripperBuildResult(
                false,
                WasDryRun: false,
                outputDir,
                setupExePath,
                keptModules.ToList(),
                strippedModules,
                sanitizedPreview,
                removedCfgEntries,
                preListParsed.SecurityViolation ?? "Archive failed security validation.");
        }

        _fileSystem.CreateDirectory(outputDir);
        if (_fileSystem.IsReparsePoint(outputDir))
        {
            const string msg = "Output directory is a reparse point; aborting extraction.";
            _logger.LogError("DriverStripper", $"[SECURITY] {msg}");
            return new DriverStripperBuildResult(
                false,
                WasDryRun: false,
                outputDir,
                setupExePath,
                keptModules.ToList(),
                strippedModules,
                sanitizedPreview,
                removedCfgEntries,
                msg);
        }

        var extractArgs = new List<string>
        {
            "x",
            "-y",
            $"-o{outputDir}",
            "--",
            request.InstallerExePath
        };
        extractArgs.AddRange(rootFilesToExtract);
        extractArgs.AddRange(keptModules.OrderBy(m => m, StringComparer.OrdinalIgnoreCase));

        _logger.LogInfo("DriverStripper", $"Extracting clean NVIDIA components to '{outputDir}'...");

        CommandExecutionResult extractResult = await _commandRunner.RunAsync(
            normalizedSevenZipPath,
            extractArgs,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!extractResult.IsSuccess)
        {
            string err = string.IsNullOrWhiteSpace(extractResult.StandardError)
                ? extractResult.StandardOutput
                : extractResult.StandardError;
            _logger.LogError("DriverStripper", $"7-Zip extraction failed (exit {extractResult.ExitCode}): {err.Trim()}");
            return new DriverStripperBuildResult(
                false,
                WasDryRun: false,
                outputDir,
                setupExePath,
                keptModules.ToList(),
                strippedModules,
                sanitizedPreview,
                removedCfgEntries,
                $"7-Zip extraction failed (exit {extractResult.ExitCode}).");
        }

        string setupCfgPath = Path.Combine(outputDir, "setup.cfg");
        if (_fileSystem.FileExists(setupCfgPath))
        {
            if (_fileSystem.IsReparsePoint(setupCfgPath))
            {
                const string msg = "Extracted setup.cfg is a reparse point; aborting XML read/write.";
                _logger.LogError("DriverStripper", $"[SECURITY] {msg}");
                return new DriverStripperBuildResult(
                    false,
                    WasDryRun: false,
                    outputDir,
                    setupExePath,
                    keptModules.ToList(),
                    strippedModules,
                    sanitizedPreview,
                    removedCfgEntries,
                    msg);
            }

            long? cfgLength = _fileSystem.TryGetFileLength(setupCfgPath);
            if (!cfgLength.HasValue || cfgLength.Value > MaxSetupCfgBytes)
            {
                string msg = cfgLength.HasValue
                    ? $"Extracted setup.cfg size ({cfgLength.Value} bytes) exceeds maximum allowed ({MaxSetupCfgBytes} bytes)."
                    : "Unable to verify extracted setup.cfg size.";
                _logger.LogError("DriverStripper", $"[SECURITY] {msg}");
                return new DriverStripperBuildResult(
                    false,
                    WasDryRun: false,
                    outputDir,
                    setupExePath,
                    keptModules.ToList(),
                    strippedModules,
                    sanitizedPreview,
                    removedCfgEntries,
                    msg);
            }

            string extractedCfg = _fileSystem.ReadAllText(setupCfgPath);
            SetupCfgSanitizationResult sanitized = SanitizeSetupCfgXml(extractedCfg, keptModules);
            sanitizedPreview = sanitized.SanitizedXml;
            removedCfgEntries = sanitized.RemovedEntries;

            if (_fileSystem.IsReparsePoint(setupCfgPath))
            {
                const string msg = "Extracted setup.cfg became a reparse point before XML write.";
                _logger.LogError("DriverStripper", $"[SECURITY] {msg}");
                return new DriverStripperBuildResult(
                    false,
                    WasDryRun: false,
                    outputDir,
                    setupExePath,
                    keptModules.ToList(),
                    strippedModules,
                    sanitizedPreview,
                    removedCfgEntries,
                    msg);
            }

            _fileSystem.WriteAllText(setupCfgPath, sanitized.SanitizedXml);
            _logger.LogInfo("DriverStripper", $"[OK] Sanitized setup.cfg ({removedCfgEntries.Count} entry(ies) removed).");
        }

        if (_fileSystem.FileExists(setupExePath))
        {
            AuthenticodeVerificationResult sigCheck = VerifySetupExecutableSignature(setupExePath);
            if (!sigCheck.IsValid)
            {
                _ = _fileSystem.TryDeleteFile(setupExePath, out _, out _);
                string msg = $"Extracted setup.exe failed Authenticode verification: {sigCheck.FailureReason}";
                _logger.LogError("DriverStripper", $"[SECURITY] {msg}");
                return new DriverStripperBuildResult(
                    false,
                    WasDryRun: false,
                    outputDir,
                    setupExePath,
                    keptModules.ToList(),
                    strippedModules,
                    sanitizedPreview,
                    removedCfgEntries,
                    msg);
            }
        }

        _logger.LogInfo("DriverStripper", $"[OK] Clean driver package ready at '{outputDir}'.");

        return new DriverStripperBuildResult(
            true,
            WasDryRun: false,
            outputDir,
            setupExePath,
            keptModules.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList(),
            strippedModules,
            sanitizedPreview,
            removedCfgEntries);
    }

    public sealed record SevenZipSltParseResult(
        bool IsValid,
        List<string> TopLevelDirectories,
        List<string> RootFiles,
        string? SecurityViolation = null);

    public static SevenZipSltParseResult ParseSevenZipSltOutput(string output)
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(output))
        {
            return new SevenZipSltParseResult(true, new List<string>(), new List<string>());
        }

        string[] lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);
        // Real `7z l -slt` prints archive header metadata (including Path = C:\...\installer.exe)
        // before a "----------" separator line; skip header lines when that separator is present.
        int startIndex = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "----------")
            {
                startIndex = i + 1;
                break;
            }
        }

        string? currentPath = null;
        bool currentIsDir = false;
        string? violation = null;

        void CommitEntry()
        {
            if (violation is not null || string.IsNullOrWhiteSpace(currentPath))
            {
                return;
            }

            string rawPath = currentPath.Trim();
            foreach (char c in rawPath)
            {
                if (char.IsControl(c))
                {
                    violation = $"Archive entry contains control character: '{rawPath}'.";
                    return;
                }
            }

            if (rawPath.StartsWith('\\') || rawPath.StartsWith('/'))
            {
                violation = $"Archive entry uses a rooted path: '{rawPath}'.";
                return;
            }

            if (rawPath.Contains(':'))
            {
                violation = $"Archive entry contains a drive prefix or alternate stream separator: '{rawPath}'.";
                return;
            }

            string normalized = rawPath.Replace('/', '\\');
            string[] segments = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (rawPath.Contains("..", StringComparison.Ordinal) ||
                segments.Any(s => s.Trim() == ".."))
            {
                violation = $"Archive entry contains path traversal ('..'): '{rawPath}'.";
                return;
            }

            int slashIndex = normalized.IndexOf('\\');
            if (slashIndex > 0)
            {
                dirs.Add(normalized[..slashIndex]);
            }
            else if (currentIsDir)
            {
                dirs.Add(normalized);
            }
            else if (!string.IsNullOrWhiteSpace(normalized))
            {
                rootFiles.Add(normalized);
            }
        }

        for (int i = startIndex; i < lines.Length; i++)
        {
            string rawLine = lines[i];
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                CommitEntry();
                if (violation is not null)
                {
                    return new SevenZipSltParseResult(false, new List<string>(), new List<string>(), violation);
                }

                currentPath = null;
                currentIsDir = false;
                continue;
            }

            if (rawLine.StartsWith("Path = ", StringComparison.Ordinal))
            {
                currentPath = rawLine["Path = ".Length..];
            }
            else if (rawLine.StartsWith("Folder = +", StringComparison.Ordinal))
            {
                currentIsDir = true;
            }
            else if (rawLine.StartsWith("Symbolic Link = ", StringComparison.Ordinal))
            {
                string target = rawLine["Symbolic Link = ".Length..].Trim();
                if (!string.IsNullOrEmpty(target))
                {
                    return new SevenZipSltParseResult(
                        false,
                        new List<string>(),
                        new List<string>(),
                        $"Archive entry contains symbolic link target '{target}'.");
                }
            }
            else if (rawLine.StartsWith("Hard Link = ", StringComparison.Ordinal))
            {
                string target = rawLine["Hard Link = ".Length..].Trim();
                if (!string.IsNullOrEmpty(target))
                {
                    return new SevenZipSltParseResult(
                        false,
                        new List<string>(),
                        new List<string>(),
                        $"Archive entry contains hard link target '{target}'.");
                }
            }
            else if (rawLine.StartsWith("Attributes = ", StringComparison.Ordinal))
            {
                string attrs = rawLine["Attributes = ".Length..].Trim();
                if (HasReparseOrSymlinkAttribute(attrs))
                {
                    return new SevenZipSltParseResult(
                        false,
                        new List<string>(),
                        new List<string>(),
                        $"Archive entry has symlink/reparse attributes: '{attrs}'.");
                }

                if (attrs.Contains('D', StringComparison.Ordinal))
                {
                    currentIsDir = true;
                }
            }
            else if (rawLine.StartsWith("Characteristics = ", StringComparison.Ordinal) ||
                     rawLine.StartsWith("Type = ", StringComparison.Ordinal))
            {
                if (rawLine.Contains("Symbolic Link", StringComparison.OrdinalIgnoreCase) ||
                    rawLine.Contains("Reparse", StringComparison.OrdinalIgnoreCase))
                {
                    return new SevenZipSltParseResult(
                        false,
                        new List<string>(),
                        new List<string>(),
                        $"Archive entry has unsafe metadata: '{rawLine}'.");
                }
            }
        }

        CommitEntry();
        if (violation is not null)
        {
            return new SevenZipSltParseResult(false, new List<string>(), new List<string>(), violation);
        }

        return new SevenZipSltParseResult(
            true,
            dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList(),
            rootFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static bool HasReparseOrSymlinkAttribute(string attrs)
    {
        if (string.IsNullOrEmpty(attrs))
        {
            return false;
        }

        if (attrs.Contains("Symbolic Link", StringComparison.OrdinalIgnoreCase) ||
            attrs.Contains("Reparse", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 7-Zip formats Windows+POSIX attributes as e.g. "DA _ drwxr-xr-x" or "L" / "DL".
        string[] tokens = attrs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            if (token == "_")
            {
                continue;
            }

            // POSIX mode token (10 chars starting with file type indicator).
            if (token.Length == 10 && token[0] == 'l')
            {
                return true;
            }

            // Windows attribute flags token (supports both compact "DL" and dotted "D...L" forms).
            if (token.Length <= 10 &&
                token.All(c => char.IsAsciiLetterUpper(c) || c == '.') &&
                token.Contains('L', StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static long? TryGetAvailableFreeSpaceBytes(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            string fullPath = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._ -]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeModuleNameRegex();
}
