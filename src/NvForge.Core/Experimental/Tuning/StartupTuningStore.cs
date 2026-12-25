using System.Text.Json;
using NvForge.Core.Abstractions;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;

namespace NvForge.Core.Experimental.Tuning;

/// <summary>
/// Atomically persists the opt-in startup tuning profile and crash-detection canary lock.
/// </summary>
public sealed class StartupTuningStore
{
    public const string ProfileFileName = "startup_tuning.json";
    public const string CanaryLockFileName = "startup_apply_pending.lock";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly IFileSystemOperator _fileSystem;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;

    public StartupTuningStore(
        IFileSystemOperator fileSystem,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger)
    {
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string ProfileFilePath => Path.Combine(_env.LocalAppData, "NvForge", ProfileFileName);
    public string CanaryLockFilePath => Path.Combine(_env.LocalAppData, "NvForge", CanaryLockFileName);

    public StartupTuningProfile Load()
    {
        if (!_fileSystem.FileExists(ProfileFilePath))
        {
            return new StartupTuningProfile();
        }

        if (_fileSystem.IsReparsePoint(ProfileFilePath))
        {
            _logger.LogWarning("Tuning.StartupGuard", "Ignored startup tuning profile because path is a reparse point.");
            return new StartupTuningProfile();
        }

        try
        {
            string json = _fileSystem.ReadAllText(ProfileFilePath);
            StartupTuningProfile? parsed = JsonSerializer.Deserialize<StartupTuningProfile>(json, JsonOptions);
            return parsed ?? new StartupTuningProfile();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tuning.StartupGuard", $"Failed to read startup tuning profile; using disabled default ({ex.Message}).");
            return new StartupTuningProfile();
        }
    }

    public bool Save(StartupTuningProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        try
        {
            if (_fileSystem.FileExists(ProfileFilePath) && _fileSystem.IsReparsePoint(ProfileFilePath))
            {
                _logger.LogWarning("Tuning.StartupGuard", "Refused to write startup tuning profile because path is a reparse point.");
                return false;
            }

            string? dir = Path.GetDirectoryName(ProfileFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                _fileSystem.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(profile, JsonOptions);
            _fileSystem.WriteAllText(ProfileFilePath, json);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tuning.StartupGuard", $"Failed to save startup tuning profile: {ex.Message}");
            return false;
        }
    }

    public bool HasCanaryLock()
    {
        if (!_fileSystem.FileExists(CanaryLockFilePath))
        {
            return false;
        }

        if (_fileSystem.IsReparsePoint(CanaryLockFilePath))
        {
            _logger.LogWarning("Tuning.StartupGuard", "Ignored startup canary lock because path is a reparse point.");
            return false;
        }

        return true;
    }

    public bool WriteCanaryLock(DateTimeOffset utcNow, string gpuPciId)
    {
        try
        {
            if (_fileSystem.FileExists(CanaryLockFilePath) && _fileSystem.IsReparsePoint(CanaryLockFilePath))
            {
                _logger.LogWarning("Tuning.StartupGuard", "Refused to write startup canary lock because path is a reparse point.");
                return false;
            }

            string? dir = Path.GetDirectoryName(CanaryLockFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                _fileSystem.CreateDirectory(dir);
            }

            var payload = new CanaryLockPayload(utcNow, gpuPciId, Environment.ProcessId);
            string json = JsonSerializer.Serialize(payload, JsonOptions);
            _fileSystem.WriteAllText(CanaryLockFilePath, json);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tuning.StartupGuard", $"Failed to write startup canary lock: {ex.Message}");
            return false;
        }
    }

    public bool ClearCanaryLock()
    {
        try
        {
            if (!_fileSystem.FileExists(CanaryLockFilePath))
            {
                return true;
            }

            if (_fileSystem.IsReparsePoint(CanaryLockFilePath))
            {
                _logger.LogWarning("Tuning.StartupGuard", "Refused to delete startup canary lock because path is a reparse point.");
                return false;
            }

            return _fileSystem.TryDeleteFile(CanaryLockFilePath, out _, out _);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tuning.StartupGuard", $"Failed to clear startup canary lock: {ex.Message}");
            return false;
        }
    }

    private sealed record CanaryLockPayload(DateTimeOffset StartedAtUtc, string GpuPciId, int ProcessId);
}
