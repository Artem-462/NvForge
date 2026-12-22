using System.Globalization;
using System.Text.Json;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Tweaks;

public enum BaselineLoadStatus
{
    Loaded = 0,
    Missing = 1,
    Corrupted = 2
}

public sealed record BaselineLoadResult(
    BaselineLoadStatus Status,
    TweakBaselineSnapshot? Snapshot,
    string? ErrorMessage = null);

/// <summary>
/// Persists initial Safe Tweaks baseline snapshots, timestamped history snapshots, and NVIDIA DRS binary backups.
/// </summary>
public sealed class TweakSnapshotService
{
    public const string BaselineFileName = "tweaks_baseline.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly IFileSystemOperator _fileSystem;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;

    public TweakSnapshotService(
        IFileSystemOperator fileSystem,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger)
    {
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string BaselineFilePath => Path.Combine(_env.NvForgeBackupsDirectory, BaselineFileName);

    public bool HasBaseline() => _fileSystem.FileExists(BaselineFilePath);

    public TweakBaselineSnapshot? LoadBaseline() => LoadBaselineDetailed().Snapshot;

    public BaselineLoadResult LoadBaselineDetailed()
    {
        if (!HasBaseline())
        {
            return new BaselineLoadResult(BaselineLoadStatus.Missing, null);
        }

        try
        {
            string json = _fileSystem.ReadAllText(BaselineFilePath);
            TweakBaselineSnapshot? snapshot = JsonSerializer.Deserialize<TweakBaselineSnapshot>(json, JsonOptions);
            if (snapshot is null ||
                snapshot.SchemaVersion != 1 ||
                snapshot.MsiDevices is null ||
                snapshot.TelemetryTasks is null)
            {
                const string reason = "Baseline snapshot schema is invalid or incomplete.";
                _logger.LogWarning("SafeTweaks.Backup", $"Unable to use baseline snapshot '{BaselineFilePath}': {reason}");
                return new BaselineLoadResult(BaselineLoadStatus.Corrupted, null, reason);
            }

            return new BaselineLoadResult(BaselineLoadStatus.Loaded, snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("SafeTweaks.Backup", $"Unable to parse baseline snapshot '{BaselineFilePath}': {ex.Message}");
            return new BaselineLoadResult(BaselineLoadStatus.Corrupted, null, ex.Message);
        }
    }

    public (string BaselinePath, string SnapshotPath) SaveBaselineAndTimestampedSnapshot(
        SafeTweaksSystemState currentState,
        bool isDryRun)
    {
        ArgumentNullException.ThrowIfNull(currentState);

        string timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        string snapshotPath = Path.Combine(_env.NvForgeBackupsDirectory, $"tweaks_snapshot_{timestamp}.json");

        if (isDryRun)
        {
            if (!HasBaseline())
            {
                _logger.LogInfo("SafeTweaks.Backup", $"[DRY-RUN] Would create initial baseline snapshot at '{BaselineFilePath}'.");
            }

            _logger.LogInfo("SafeTweaks.Backup", $"[DRY-RUN] Would write timestamped tweak snapshot to '{snapshotPath}'.");
            return (BaselineFilePath, snapshotPath);
        }

        _fileSystem.CreateDirectory(_env.NvForgeBackupsDirectory);

        TweakBaselineSnapshot snapshot = CreateSnapshotFromState(currentState);
        string json = JsonSerializer.Serialize(snapshot, JsonOptions);

        // Initial baseline is created once and NEVER overwritten automatically.
        if (!HasBaseline())
        {
            _fileSystem.WriteAllText(BaselineFilePath, json);
            _logger.LogInfo("SafeTweaks.Backup", $"[OK] Created immutable initial baseline snapshot at '{BaselineFilePath}'.");
        }

        _fileSystem.WriteAllText(snapshotPath, json);
        _logger.LogInfo("SafeTweaks.Backup", $"[OK] Saved timestamped tweak snapshot to '{snapshotPath}'.");
        return (BaselineFilePath, snapshotPath);
    }

    public string? BackupNvidiaDrsBinaries(bool isDryRun)
    {
        string drsSourceDir = Path.Combine(_env.ProgramData, "NVIDIA Corporation", "Drs");
        string[] candidateFiles = ["nvdrsdb0.bin", "nvdrsdb1.bin"];

        string timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        string backupDir = Path.Combine(_env.NvForgeBackupsDirectory, $"drs_{timestamp}");

        if (isDryRun)
        {
            _logger.LogInfo("SafeTweaks.Backup", $"[DRY-RUN] Would back up nvdrsdb0.bin / nvdrsdb1.bin to '{backupDir}'.");
            return backupDir;
        }

        int copied = 0;
        foreach (string fileName in candidateFiles)
        {
            string sourcePath = Path.Combine(drsSourceDir, fileName);
            if (!_fileSystem.FileExists(sourcePath))
            {
                continue;
            }

            if (copied == 0)
            {
                _fileSystem.CreateDirectory(backupDir);
            }

            string destPath = Path.Combine(backupDir, fileName);
            _fileSystem.CopyFile(sourcePath, destPath, overwrite: true);
            copied++;
        }

        if (copied == 0)
        {
            _logger.LogInfo("SafeTweaks.Backup", $"No nvdrsdb*.bin files found under '{drsSourceDir}'; skipped binary DRS backup.");
            return null;
        }

        _logger.LogInfo("SafeTweaks.Backup", $"[OK] Backed up {copied} NVIDIA DRS database file(s) to '{backupDir}'.");
        return backupDir;
    }

    private static TweakBaselineSnapshot CreateSnapshotFromState(SafeTweaksSystemState state)
    {
        return new TweakBaselineSnapshot
        {
            SchemaVersion = 1,
            CapturedAtUtc = DateTime.UtcNow,
            MsiDevices = state.MsiMode.Devices
                .Select(d => new MsiDeviceBaselineEntry(d.DeviceInstanceId, d.RawMsiSupported, d.RawDevicePriority))
                .ToList(),
            OriginalOverlayTestMode = state.Mpo.RawOverlayTestMode,
            OriginalHwSchMode = state.Hags.RawHwSchMode,
            OriginalTelemetryOptInOrOut = state.Telemetry.RawOptInOrOutPreference,
            TelemetryServiceWasPresent = state.Telemetry.ServicePresent,
            TelemetryServiceOriginalStartMode = state.Telemetry.ServiceStartMode,
            TelemetryServiceOriginalState = state.Telemetry.ServiceState,
            TelemetryTasks = state.Telemetry.Tasks
                .Select(t => new TelemetryTaskBaselineEntry(t.TaskPath, t.IsDisabled))
                .ToList(),
            HasDriverProfileBaseline = state.DriverProfile.IsNvApiAvailable,
            DriverProfileRaw = state.DriverProfile.IsNvApiAvailable ? state.DriverProfile.RawBaseline : null
        };
    }
}
