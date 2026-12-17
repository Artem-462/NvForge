using System.Text.Json;

namespace NvForge.Core.Tweaks;

/// <summary>
/// Exports and strictly validates shareable Safe Tweaks JSON configuration profiles.
/// </summary>
public static class SafeTweaksProfileSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string Serialize(
        SafeTweaksDesiredConfig config,
        string profileName = "Custom NvForge Profile",
        string? appVersion = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!DriverProfileTweakService.IsValidFpsLimit(config.FrameRateLimitFps))
        {
            throw new ArgumentOutOfRangeException(
                nameof(config),
                $"FrameRateLimitFps must be 0 or between {DriverProfileTweakService.MinFpsCap} and {DriverProfileTweakService.MaxFpsCap}.");
        }

        var doc = new SafeTweaksProfileDocument
        {
            SchemaVersion = 1,
            ProfileName = string.IsNullOrWhiteSpace(profileName) ? "Custom NvForge Profile" : profileName.Trim(),
            AppVersion = string.IsNullOrWhiteSpace(appVersion) ? AppVersionInfo.Current : appVersion.Trim(),
            ExportedAtUtc = DateTime.UtcNow,
            EnableMsiMode = config.EnableMsiMode,
            MsiPriority = config.MsiPriority.ToString(),
            DisableMpo = config.DisableMpo,
            EnableHags = config.EnableHags,
            DisableNvidiaTelemetry = config.DisableNvidiaTelemetry,
            LowLatencyMode = config.LowLatencyMode.ToString(),
            FrameRateLimitFps = config.FrameRateLimitFps,
            PowerManagementMode = config.PowerManagementMode.ToString(),
            ShaderCacheSize = config.ShaderCacheSize.ToString()
        };

        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static ProfileValidationResult DeserializeAndValidate(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ProfileValidationResult(false, null, string.Empty, "Profile JSON is empty.");
        }

        SafeTweaksProfileDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<SafeTweaksProfileDocument>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            return new ProfileValidationResult(false, null, string.Empty, $"Malformed profile JSON: {ex.Message}");
        }

        if (doc is null)
        {
            return new ProfileValidationResult(false, null, string.Empty, "Profile JSON could not be parsed.");
        }

        if (doc.SchemaVersion != 1)
        {
            return new ProfileValidationResult(false, null, string.Empty, $"Unsupported profile schema version: {doc.SchemaVersion}.");
        }

        if (!Enum.TryParse<MsiDevicePriority>(doc.MsiPriority, ignoreCase: true, out MsiDevicePriority msiPriority) ||
            !Enum.IsDefined(msiPriority))
        {
            return new ProfileValidationResult(false, null, string.Empty, $"Invalid MsiPriority value: '{doc.MsiPriority}'.");
        }

        if (!Enum.TryParse<LowLatencyModeOption>(doc.LowLatencyMode, ignoreCase: true, out LowLatencyModeOption lowLatency) ||
            !Enum.IsDefined(lowLatency))
        {
            return new ProfileValidationResult(false, null, string.Empty, $"Invalid LowLatencyMode value: '{doc.LowLatencyMode}'.");
        }

        if (!DriverProfileTweakService.IsValidFpsLimit(doc.FrameRateLimitFps))
        {
            return new ProfileValidationResult(
                false,
                null,
                string.Empty,
                $"FrameRateLimitFps ({doc.FrameRateLimitFps}) must be 0 or between {DriverProfileTweakService.MinFpsCap} and {DriverProfileTweakService.MaxFpsCap}.");
        }

        if (!Enum.TryParse<PowerManagementOption>(doc.PowerManagementMode, ignoreCase: true, out PowerManagementOption powerMode) ||
            !Enum.IsDefined(powerMode))
        {
            return new ProfileValidationResult(false, null, string.Empty, $"Invalid PowerManagementMode value: '{doc.PowerManagementMode}'.");
        }

        if (!Enum.TryParse<ShaderCacheSizeOption>(doc.ShaderCacheSize, ignoreCase: true, out ShaderCacheSizeOption shaderCache) ||
            !Enum.IsDefined(shaderCache))
        {
            return new ProfileValidationResult(false, null, string.Empty, $"Invalid ShaderCacheSize value: '{doc.ShaderCacheSize}'.");
        }

        var config = new SafeTweaksDesiredConfig
        {
            EnableMsiMode = doc.EnableMsiMode,
            MsiPriority = msiPriority,
            DisableMpo = doc.DisableMpo,
            EnableHags = doc.EnableHags,
            DisableNvidiaTelemetry = doc.DisableNvidiaTelemetry,
            LowLatencyMode = lowLatency,
            FrameRateLimitFps = doc.FrameRateLimitFps,
            PowerManagementMode = powerMode,
            ShaderCacheSize = shaderCache
        };

        string profileName = string.IsNullOrWhiteSpace(doc.ProfileName) ? "Imported Profile" : doc.ProfileName.Trim();
        return new ProfileValidationResult(true, config, profileName, string.Empty);
    }
}
