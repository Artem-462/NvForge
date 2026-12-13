using System.Text.Json;
using NvForge.Core.Abstractions;
using NvForge.Core.Logging;
using NvForge.Core.Models;

namespace NvForge.Core.Services;

/// <summary>
/// Loads and saves lightweight NvForge user preferences in %LOCALAPPDATA%\NvForge\settings.json.
/// </summary>
public sealed class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly IFileSystemOperator _fileSystem;
    private readonly IEnvironmentPathProvider _env;
    private readonly IDiagnosticLogger _logger;

    public AppSettingsService(
        IFileSystemOperator fileSystem,
        IEnvironmentPathProvider env,
        IDiagnosticLogger logger)
    {
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string SettingsFilePath => Path.Combine(_env.LocalAppData, "NvForge", "settings.json");

    public AppSettings Load()
    {
        if (!_fileSystem.FileExists(SettingsFilePath))
        {
            return new AppSettings();
        }

        try
        {
            string json = _fileSystem.ReadAllText(SettingsFilePath);
            AppSettings? parsed = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return parsed ?? new AppSettings();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Settings", $"Unable to read '{SettingsFilePath}'; using defaults ({ex.Message}).");
            return new AppSettings();
        }
    }

    public bool Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            string? dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                _fileSystem.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(settings, JsonOptions);
            _fileSystem.WriteAllText(SettingsFilePath, json);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Settings", $"Unable to save '{SettingsFilePath}': {ex.Message}");
            return false;
        }
    }
}
