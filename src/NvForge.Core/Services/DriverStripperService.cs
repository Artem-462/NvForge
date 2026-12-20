using System.Globalization;
using System.Xml.Linq;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;
using NvForge.Core.Models;

namespace NvForge.Core.Services;

/// <summary>
/// Inspects official NVIDIA driver installers via 7-Zip, strips bloat/telemetry modules,
/// and safely sanitizes setup.cfg XML so the signed setup.exe installs cleanly.
/// </summary>
public sealed class DriverStripperService
{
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
        "PPC",
        "NvApp",
        "FrameViewSDK"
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

    private static readonly HashSet<string> StrippedFileTokens =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "${{EulaHtmlFile}}",
            "${{FunctionalConsentFile}}",
            "${{PrivacyPolicyFile}}"
        };

    private readonly ISystemCommandRunner _commandRunner;
    private readonly IFileSystemOperator _fileSystem;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;

    public DriverStripperService(
        ISystemCommandRunner commandRunner,
        IFileSystemOperator fileSystem,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string? DetectSevenZipPath(string? savedPath = null)
    {
        if (!string.IsNullOrWhiteSpace(savedPath) && _fileSystem.FileExists(savedPath.Trim()))
        {
            return savedPath.Trim();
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
            if (_fileSystem.FileExists(candidate))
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
                    IsSelected = false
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

        var effectiveKept = new HashSet<string>(keptModuleNames, StringComparer.OrdinalIgnoreCase);
        foreach (string mandatory in MandatoryDirectories)
        {
            effectiveKept.Add(mandatory);
        }

        XDocument doc = XDocument.Parse(rawXml, LoadOptions.PreserveWhitespace);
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

        if (string.IsNullOrWhiteSpace(sevenZipPath) || !_fileSystem.FileExists(sevenZipPath))
        {
            return new DriverInstallerInspectionResult(
                false,
                installerExePath,
                sevenZipPath,
                Array.Empty<DriverStripperComponent>(),
                Array.Empty<string>(),
                null,
                "7-Zip executable (7z.exe / 7za.exe) was not found.");
        }

        _logger.LogInfo("DriverStripper", $"Inspecting installer archive '{installerExePath}' via '{sevenZipPath}' (read-only)...");

        CommandExecutionResult listResult = await _commandRunner.RunAsync(
            sevenZipPath,
            ["l", "-slt", installerExePath],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!listResult.IsSuccess)
        {
            string err = string.IsNullOrWhiteSpace(listResult.StandardError)
                ? listResult.StandardOutput
                : listResult.StandardError;

            _logger.LogError("DriverStripper", $"[ERROR] Failed to list installer contents: {err.Trim()}");
            return new DriverInstallerInspectionResult(
                false,
                installerExePath,
                sevenZipPath,
                Array.Empty<DriverStripperComponent>(),
                Array.Empty<string>(),
                null,
                $"7-Zip listing failed (exit {listResult.ExitCode}).");
        }

        (List<string> topDirs, List<string> rootFiles) = ParseSevenZipSltOutput(listResult.StandardOutput);
        IReadOnlyList<DriverStripperComponent> components = ClassifyComponents(topDirs, rootFiles);

        string? rawSetupCfgXml = null;
        if (rootFiles.Any(f => string.Equals(f, "setup.cfg", StringComparison.OrdinalIgnoreCase)))
        {
            CommandExecutionResult cfgResult = await _commandRunner.RunAsync(
                sevenZipPath,
                ["x", "-so", installerExePath, "setup.cfg"],
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (cfgResult.IsSuccess && !string.IsNullOrWhiteSpace(cfgResult.StandardOutput))
            {
                rawSetupCfgXml = cfgResult.StandardOutput;
            }
        }

        _logger.LogInfo(
            "DriverStripper",
            $"Inspection complete: {topDirs.Count} module folder(s), {rootFiles.Count} root file(s).");

        return new DriverInstallerInspectionResult(
            true,
            installerExePath,
            sevenZipPath,
            components,
            rootFiles,
            rawSetupCfgXml);
    }

    public async Task<DriverStripperBuildResult> BuildCleanInstallerAsync(
        DriverStripperBuildRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string outputDir = Path.Combine(_env.TempDirectory, $"NvForge_CleanInstall_{timestamp}");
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

        if (!_fileSystem.FileExists(request.InstallerExePath) || !_fileSystem.FileExists(request.SevenZipPath))
        {
            const string msg = "Installer executable or 7-Zip binary does not exist.";
            _logger.LogError("DriverStripper", $"[ERROR] {msg}");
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

        _fileSystem.CreateDirectory(outputDir);

        var extractArgs = new List<string>
        {
            "x",
            "-y",
            $"-o{outputDir}",
            request.InstallerExePath
        };
        extractArgs.AddRange(rootFilesToExtract);
        extractArgs.AddRange(keptModules.OrderBy(m => m, StringComparer.OrdinalIgnoreCase));

        _logger.LogInfo("DriverStripper", $"Extracting clean NVIDIA components to '{outputDir}'...");

        CommandExecutionResult extractResult = await _commandRunner.RunAsync(
            request.SevenZipPath,
            extractArgs,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!extractResult.IsSuccess)
        {
            string err = string.IsNullOrWhiteSpace(extractResult.StandardError)
                ? extractResult.StandardOutput
                : extractResult.StandardError;
            _logger.LogError("DriverStripper", $"[ERROR] 7-Zip extraction failed (exit {extractResult.ExitCode}): {err.Trim()}");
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
            string extractedCfg = _fileSystem.ReadAllText(setupCfgPath);
            SetupCfgSanitizationResult sanitized = SanitizeSetupCfgXml(extractedCfg, keptModules);
            sanitizedPreview = sanitized.SanitizedXml;
            removedCfgEntries = sanitized.RemovedEntries;
            _fileSystem.WriteAllText(setupCfgPath, sanitized.SanitizedXml);
            _logger.LogInfo("DriverStripper", $"[OK] Sanitized setup.cfg ({removedCfgEntries.Count} entry(ies) removed).");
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

    public static (List<string> TopLevelDirectories, List<string> RootFiles) ParseSevenZipSltOutput(string output)
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(output))
        {
            return (new List<string>(), new List<string>());
        }

        string? currentPath = null;
        bool currentIsDir = false;

        void CommitEntry()
        {
            if (string.IsNullOrWhiteSpace(currentPath))
            {
                return;
            }

            string normalized = currentPath.Trim().Replace('/', '\\').TrimStart('\\');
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

        foreach (string rawLine in output.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                CommitEntry();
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
            else if (rawLine.StartsWith("Attributes = ", StringComparison.Ordinal))
            {
                string attrs = rawLine["Attributes = ".Length..];
                if (attrs.Contains('D', StringComparison.Ordinal))
                {
                    currentIsDir = true;
                }
            }
        }

        CommitEntry();

        return (
            dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList(),
            rootFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList());
    }
}
