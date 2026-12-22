using NvForge.Core.Abstractions;
using NvForge.Core.Logging;
using NvForge.Core.Models;

namespace NvForge.Core.Services;

/// <summary>
/// Scans and safely cleans allowlisted NVIDIA and DirectX shader/installer caches without touching active driver binaries.
/// </summary>
public sealed class CacheCleanerService
{
    private readonly IFileSystemOperator _fileSystem;
    private readonly IPrivilegeChecker _privilegeChecker;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;

    public CacheCleanerService(
        IFileSystemOperator fileSystem,
        IPrivilegeChecker privilegeChecker,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger)
    {
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _privilegeChecker = privilegeChecker ?? throw new ArgumentNullException(nameof(privilegeChecker));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IReadOnlyList<CacheTargetInfo>> ScanCachesAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ScanInternal(cancellationToken), cancellationToken);
    }

    public Task<CacheCleanupSummary> CleanSelectedCachesAsync(
        IReadOnlyList<CacheTargetInfo> targets,
        bool isDryRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        return Task.Run(() => CleanInternal(targets, isDryRun, cancellationToken), cancellationToken);
    }

    private IReadOnlyList<CacheTargetInfo> ScanInternal(CancellationToken cancellationToken)
    {
        _logger.LogInfo("CacheCleaner", "Scanning allowlisted shader and installer cache directories (read-only)...");

        IReadOnlyList<CacheTargetDefinition> definitions = GetDefinitions();
        var results = new List<CacheTargetInfo>(definitions.Count);

        foreach (CacheTargetDefinition def in definitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DirectoryScanStats stats = _fileSystem.ScanDirectory(def.Path);

            results.Add(new CacheTargetInfo
            {
                Kind = def.Kind,
                NameKey = def.NameKey,
                Path = def.Path,
                RequiresAdmin = def.RequiresAdmin,
                Exists = stats.Exists,
                FileCount = stats.FileCount,
                TotalBytes = stats.TotalBytes,
                SizeFormatted = ByteSizeFormatter.FormatDetailed(stats.TotalBytes),
                IsSelected = def.DefaultSelected
            });
        }

        int totalFiles = results.Sum(r => r.FileCount);
        long totalBytes = results.Sum(r => r.TotalBytes);
        _logger.LogInfo(
            "CacheCleaner",
            $"Cache scan complete: {totalFiles} file(s), {ByteSizeFormatter.FormatDetailed(totalBytes)} total across {results.Count} location(s).");

        return results;
    }

    private CacheCleanupSummary CleanInternal(
        IReadOnlyList<CacheTargetInfo> targets,
        bool isDryRun,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CacheTargetDefinition> allowedDefinitions = GetDefinitions();
        bool isAdmin = _privilegeChecker.IsAdministrator();

        int totalDeleted = 0;
        int totalSkipped = 0;
        int totalFailed = 0;
        long totalFreed = 0;
        int adminSkipped = 0;
        int rejected = 0;
        var outcomes = new List<CacheTargetCleanupOutcome>();

        foreach (CacheTargetInfo target in targets.Where(t => t.IsSelected))
        {
            cancellationToken.ThrowIfCancellationRequested();

            CacheTargetDefinition? matchedDef = FindMatchingAllowedDefinition(target.Path, target.Kind, allowedDefinitions);
            if (matchedDef is null)
            {
                rejected++;
                _logger.LogError("CacheCleaner", $"[ERROR] Blocked non-allowlisted cache path '{target.Path}'.");
                outcomes.Add(new CacheTargetCleanupOutcome(
                    target.Kind,
                    target.Path,
                    isDryRun,
                    SkippedAdminRequired: false,
                    RejectedUnsafe: true,
                    0,
                    0,
                    0,
                    0));
                continue;
            }

            if (isDryRun)
            {
                _logger.LogInfo(
                    "CacheCleaner",
                    $"[DRY-RUN] Would clean '{matchedDef.Path}' ({target.FileCount} file(s), {target.SizeFormatted}).");
                outcomes.Add(new CacheTargetCleanupOutcome(
                    matchedDef.Kind,
                    matchedDef.Path,
                    WasDryRun: true,
                    SkippedAdminRequired: false,
                    RejectedUnsafe: false,
                    0,
                    0,
                    0,
                    0));
                continue;
            }

            if (matchedDef.RequiresAdmin && !isAdmin)
            {
                adminSkipped++;
                _logger.LogWarning(
                    "CacheCleaner",
                    $"[SKIP] Administrator privileges required to clean '{matchedDef.Path}'.");
                outcomes.Add(new CacheTargetCleanupOutcome(
                    matchedDef.Kind,
                    matchedDef.Path,
                    WasDryRun: false,
                    SkippedAdminRequired: true,
                    RejectedUnsafe: false,
                    0,
                    0,
                    0,
                    0));
                continue;
            }

            if (!_fileSystem.DirectoryExists(matchedDef.Path))
            {
                _logger.LogInfo("CacheCleaner", $"[SKIP] Cache directory '{matchedDef.Path}' does not exist.");
                outcomes.Add(new CacheTargetCleanupOutcome(
                    matchedDef.Kind,
                    matchedDef.Path,
                    WasDryRun: false,
                    SkippedAdminRequired: false,
                    RejectedUnsafe: false,
                    0,
                    0,
                    0,
                    0));
                continue;
            }

            DirectoryCleanupResult cleanup = _fileSystem.CleanDirectoryContents(
                matchedDef.Path,
                removeRootDirectory: false,
                cancellationToken);

            totalDeleted += cleanup.DeletedFiles;
            totalSkipped += cleanup.SkippedFiles;
            totalFailed += cleanup.FailedFiles;
            totalFreed += cleanup.FreedBytes;

            foreach (string skippedPath in cleanup.SkippedPaths)
            {
                _logger.LogWarning("CacheCleaner", $"[SKIP] Locked file skipped in cache: '{skippedPath}'.");
            }

            foreach (string err in cleanup.ErrorMessages)
            {
                _logger.LogError("CacheCleaner", $"[ERROR] {err}");
            }

            _logger.LogInfo(
                "CacheCleaner",
                $"[OK] Cleaned '{matchedDef.Path}': deleted {cleanup.DeletedFiles} file(s) ({ByteSizeFormatter.FormatDetailed(cleanup.FreedBytes)}), skipped {cleanup.SkippedFiles}.");

            outcomes.Add(new CacheTargetCleanupOutcome(
                matchedDef.Kind,
                matchedDef.Path,
                WasDryRun: false,
                SkippedAdminRequired: false,
                RejectedUnsafe: false,
                cleanup.DeletedFiles,
                cleanup.SkippedFiles,
                cleanup.FailedFiles,
                cleanup.FreedBytes));
        }

        return new CacheCleanupSummary(
            isDryRun,
            totalDeleted,
            totalSkipped,
            totalFailed,
            totalFreed,
            ByteSizeFormatter.FormatDetailed(totalFreed),
            adminSkipped,
            rejected,
            outcomes);
    }

    private IReadOnlyList<CacheTargetDefinition> GetDefinitions()
    {
        var list = new List<CacheTargetDefinition>(5);
        AddIfValid(list, CacheTargetKind.DxCache, "Cache_Target_DxCache", _env.LocalAppData, Path.Combine("NVIDIA", "DXCache"), defaultSelected: true, requiresAdmin: false);
        AddIfValid(list, CacheTargetKind.GlCache, "Cache_Target_GlCache", _env.LocalAppData, Path.Combine("NVIDIA", "GLCache"), defaultSelected: true, requiresAdmin: false);
        AddIfValid(list, CacheTargetKind.NvCache, "Cache_Target_NvCache", _env.LocalAppData, Path.Combine("NVIDIA Corporation", "NV_Cache"), defaultSelected: true, requiresAdmin: false);
        AddIfValid(list, CacheTargetKind.D3dsCache, "Cache_Target_D3dsCache", _env.LocalAppData, "D3DSCache", defaultSelected: false, requiresAdmin: false);
        AddIfValid(list, CacheTargetKind.NvidiaInstallerCache, "Cache_Target_InstallerCache", _env.SystemDriveRoot, "NVIDIA", defaultSelected: false, requiresAdmin: true);
        return list;
    }

    private static void AddIfValid(
        ICollection<CacheTargetDefinition> list,
        CacheTargetKind kind,
        string nameKey,
        string? envRoot,
        string relativePath,
        bool defaultSelected,
        bool requiresAdmin)
    {
        if (!NvPurgeSafetyPolicy.IsValidEnvironmentRoot(envRoot))
        {
            return;
        }

        string normalized = NvPurgeSafetyPolicy.NormalizePath(Path.Combine(envRoot!.Trim(), relativePath));
        list.Add(new CacheTargetDefinition(kind, nameKey, normalized, defaultSelected, requiresAdmin));
    }

    private static CacheTargetDefinition? FindMatchingAllowedDefinition(
        string? candidatePath,
        CacheTargetKind kind,
        IReadOnlyList<CacheTargetDefinition> definitions)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) ||
            candidatePath.Contains("..", StringComparison.Ordinal) ||
            candidatePath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        string normalized;
        try
        {
            normalized = NvPurgeSafetyPolicy.NormalizePath(candidatePath);
        }
        catch
        {
            return null;
        }

        return definitions.FirstOrDefault(d =>
            d.Kind == kind &&
            string.Equals(d.Path, normalized, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record CacheTargetDefinition(
        CacheTargetKind Kind,
        string NameKey,
        string Path,
        bool DefaultSelected,
        bool RequiresAdmin);
}
