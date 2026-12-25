using NvForge.Core.Abstractions;
using NvForge.Core.Logging;

namespace NvForge.Core.Tweaks.GameProfiles;

/// <summary>
/// Manages per-game NVAPI DRS profiles, automatic DRS binary backups, Dry-Run safety, and .nip import/export.
/// </summary>
public sealed class GameProfileService
{
    public const int MinFpsCap = DriverProfileTweakService.MinFpsCap;
    public const int MaxFpsCap = DriverProfileTweakService.MaxFpsCap;

    private readonly INvApiDrsClient _drsClient;
    private readonly TweakSnapshotService _snapshotService;
    private readonly IDiagnosticLogger _logger;

    public GameProfileService(
        INvApiDrsClient drsClient,
        TweakSnapshotService snapshotService,
        IDiagnosticLogger logger)
    {
        _drsClient = drsClient ?? throw new ArgumentNullException(nameof(drsClient));
        _snapshotService = snapshotService ?? throw new ArgumentNullException(nameof(snapshotService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static bool IsValidGameFpsLimit(int? fps) =>
        fps is null || fps == 0 || (fps >= MinFpsCap && fps <= MaxFpsCap);

    public IReadOnlyList<DiscoveredGame> EnrichWithDrsStatus(IReadOnlyList<DiscoveredGame> games)
    {
        ArgumentNullException.ThrowIfNull(games);
        if (games.Count == 0)
        {
            return games;
        }

        NvApiDrsAvailability availability = _drsClient.ProbeAvailability();
        if (!availability.IsAvailable)
        {
            return games;
        }

        string[] exeNames = games.Select(g => g.ExecutableName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        IReadOnlyDictionary<string, NvApiDrsAppProfileSummary> summaries =
            _drsClient.QueryApplicationProfileSummaries(exeNames, NvApiDrsSettingIds.AllGameProfileTrackedIds);

        var enriched = new List<DiscoveredGame>(games.Count);
        foreach (DiscoveredGame game in games)
        {
            if (summaries.TryGetValue(game.ExecutableName, out NvApiDrsAppProfileSummary? summary))
            {
                enriched.Add(game with
                {
                    HasDrsProfile = summary.HasProfile,
                    DrsProfileName = summary.ProfileName,
                    HasActiveDrsOverrides = summary.HasActiveUserOverrides,
                    ActiveOverrideCount = summary.ActiveUserOverrideCount
                });
            }
            else
            {
                enriched.Add(game);
            }
        }

        return enriched;
    }

    public GameProfileInspectionState InspectGameProfile(DiscoveredGame game)
    {
        ArgumentNullException.ThrowIfNull(game);

        NvApiDrsAvailability availability = _drsClient.ProbeAvailability();
        if (!availability.IsAvailable)
        {
            return new GameProfileInspectionState
            {
                IsNvApiAvailable = false,
                AvailabilityMessage = availability.Message
            };
        }

        NvApiDrsProfileSnapshot snapshot = _drsClient.ReadProfileByApplication(
            game.ExecutableName,
            NvApiDrsSettingIds.AllGameProfileTrackedIds);

        if (!snapshot.Found)
        {
            return new GameProfileInspectionState
            {
                IsNvApiAvailable = true,
                AvailabilityMessage = availability.Message,
                HasProfile = false,
                ProfileName = string.Empty,
                IsPredefinedProfile = false,
                LinkedExecutables = [game.ExecutableName]
            };
        }

        (GamePowerManagementOption power, bool powerPre) = ParsePower(snapshot.Settings);
        (int? fps, bool fpsPre) = ParseFrameRateLimit(snapshot.Settings);
        (GameLowLatencyOption lowLatency, bool llPre) = ParseLowLatency(snapshot.Settings);
        (GameAnisotropicFilteringOption aniso, bool anisoPre) = ParseAniso(snapshot.Settings);
        (GameVSyncOption vsync, bool vsyncPre) = ParseVSync(snapshot.Settings);
        (GameResizableBarOption rebar, bool rebarPre) = ParseReBar(snapshot.Settings);

        return new GameProfileInspectionState
        {
            IsNvApiAvailable = true,
            AvailabilityMessage = availability.Message,
            HasProfile = true,
            ProfileName = snapshot.ProfileName,
            IsPredefinedProfile = snapshot.IsPredefined,
            LinkedExecutables = snapshot.Applications.Count > 0 ? snapshot.Applications : [game.ExecutableName],
            PowerManagement = power,
            IsPowerPredefinedDefault = powerPre,
            FrameRateLimitFps = fps,
            IsFpsPredefinedDefault = fpsPre,
            LowLatency = lowLatency,
            IsLowLatencyPredefinedDefault = llPre,
            AnisotropicFiltering = aniso,
            IsAnisoPredefinedDefault = anisoPre,
            VSync = vsync,
            IsVSyncPredefinedDefault = vsyncPre,
            ResizableBar = rebar,
            IsReBarPredefinedDefault = rebarPre,
            RawProfileSettings = snapshot.Settings
        };
    }

    public GameProfileApplyResult ApplyGameProfile(
        DiscoveredGame game,
        GameProfileDesiredSettings desired,
        bool isDryRun)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(desired);

        if (!IsValidGameFpsLimit(desired.FrameRateLimitFps))
        {
            return new GameProfileApplyResult
            {
                WasDryRun = isDryRun,
                Succeeded = false,
                SummaryMessage = $"Frame rate limit {desired.FrameRateLimitFps} FPS is out of valid range (0 or {MinFpsCap}..{MaxFpsCap})."
            };
        }

        NvApiDrsAvailability availability = _drsClient.ProbeAvailability();
        if (!availability.IsAvailable)
        {
            _logger.LogWarning("GameProfiles.NVAPI", $"NVAPI DRS unavailable: {availability.Message}");
            return new GameProfileApplyResult
            {
                WasDryRun = isDryRun,
                Succeeded = false,
                NvApiUnavailable = true,
                SummaryMessage = availability.Message
            };
        }

        NvApiDrsProfileSnapshot existing = _drsClient.ReadProfileByApplication(
            game.ExecutableName,
            NvApiDrsSettingIds.AllGameProfileTrackedIds);

        var dwordToSet = new Dictionary<uint, uint>();
        var binaryToSet = new Dictionary<uint, byte[]>();
        var idsToDelete = new HashSet<uint>();

        BuildPowerChanges(desired.PowerManagement, existing.Settings, dwordToSet, idsToDelete);
        BuildFrameRateLimitChanges(desired.FrameRateLimitFps, existing.Settings, dwordToSet, idsToDelete);
        BuildLowLatencyChanges(desired.LowLatency, existing.Settings, dwordToSet, idsToDelete, checkDriverSupport: true);
        BuildAnisoChanges(desired.AnisotropicFiltering, existing.Settings, dwordToSet, idsToDelete);
        BuildVSyncChanges(desired.VSync, existing.Settings, dwordToSet, idsToDelete);
        BuildReBarChanges(desired.ResizableBar, existing.Settings, dwordToSet, binaryToSet, idsToDelete);

        int totalSet = dwordToSet.Count + binaryToSet.Count;
        int totalDelete = idsToDelete.Count;

        if (totalSet == 0 && totalDelete == 0)
        {
            return new GameProfileApplyResult
            {
                WasDryRun = isDryRun,
                Succeeded = true,
                SummaryMessage = $"No per-game DRS changes required for '{game.ExecutableName}'."
            };
        }

        string targetProfileName = existing.Found && !string.IsNullOrWhiteSpace(existing.ProfileName)
            ? existing.ProfileName
            : game.Name;

        string? backupDir = _snapshotService.BackupNvidiaDrsBinaries(isDryRun);

        if (isDryRun)
        {
            string actionVerb = existing.Found ? "Update" : "Create and configure";
            _logger.LogInfo(
                "GameProfiles.NVAPI",
                $"[DRY-RUN] {actionVerb} DRS profile '{targetProfileName}' ({game.ExecutableName}): {totalSet} set, {totalDelete} delete.");

            foreach ((uint id, uint val) in dwordToSet)
            {
                _logger.LogInfo(
                    "GameProfiles.NVAPI",
                    $"[DRY-RUN]   SET 0x{id:X8} ({NvApiDrsSettingIds.GetFriendlySettingName(id)}) = 0x{val:X8}");
            }

            foreach ((uint id, byte[] bytes) in binaryToSet)
            {
                _logger.LogInfo(
                    "GameProfiles.NVAPI",
                    $"[DRY-RUN]   SET 0x{id:X8} ({NvApiDrsSettingIds.GetFriendlySettingName(id)}) = [{bytes.Length} bytes]");
            }

            foreach (uint id in idsToDelete)
            {
                _logger.LogInfo(
                    "GameProfiles.NVAPI",
                    $"[DRY-RUN]   DELETE 0x{id:X8} ({NvApiDrsSettingIds.GetFriendlySettingName(id)}) -> inherit global");
            }

            return new GameProfileApplyResult
            {
                WasDryRun = true,
                Succeeded = true,
                DrsBackupDirectory = backupDir,
                SettingsSetCount = totalSet,
                SettingsDeletedCount = totalDelete,
                SummaryMessage = $"[DRY-RUN] Would apply {totalSet} setting(s) and remove {totalDelete} override(s) for '{game.Name}'."
            };
        }

        var writeRequest = new NvApiDrsProfileWriteRequest(
            ProfileName: targetProfileName,
            ExecutableName: game.ExecutableName,
            AdditionalExecutables: Array.Empty<string>(),
            CreateProfileIfMissing: totalSet > 0,
            DwordSettingsToSet: dwordToSet,
            BinarySettingsToSet: binaryToSet,
            SettingsToDelete: idsToDelete.ToList());

        NvApiDrsOperationResult opResult = _drsClient.WriteProfileSettings(writeRequest);
        if (!opResult.Succeeded && opResult.RawStatus == Services.ErrorGuidanceResolver.NvApiSettingNotFound)
        {
            List<uint> auxiliaryIds = dwordToSet.Keys
                .Where(NvApiDrsSettingIds.IsAuxiliaryLowLatencySettingId)
                .ToList();
            if (auxiliaryIds.Count > 0)
            {
                foreach (uint auxId in auxiliaryIds)
                {
                    dwordToSet.Remove(auxId);
                }

                totalSet = dwordToSet.Count + binaryToSet.Count;
                _logger.LogWarning(
                    "GameProfiles.NVAPI",
                    $"Driver returned -160 for auxiliary Low Latency ID(s) on '{targetProfileName}'. Retrying with driver-supported DRS settings only.");

                var fallbackRequest = writeRequest with
                {
                    CreateProfileIfMissing = totalSet > 0,
                    DwordSettingsToSet = dwordToSet
                };
                opResult = totalSet == 0 && totalDelete == 0
                    ? new NvApiDrsOperationResult(true, 0, "Auxiliary DRS settings skipped.")
                    : _drsClient.WriteProfileSettings(fallbackRequest);
            }
        }

        if (opResult.Succeeded)
        {
            _logger.LogInfo(
                "GameProfiles.NVAPI",
                $"[OK] Saved DRS profile '{targetProfileName}' ({game.ExecutableName}): {totalSet} set, {totalDelete} deleted.");
            return new GameProfileApplyResult
            {
                WasDryRun = false,
                Succeeded = true,
                DrsBackupDirectory = backupDir,
                SettingsSetCount = totalSet,
                SettingsDeletedCount = totalDelete,
                SummaryMessage = $"Applied {totalSet} setting(s) and removed {totalDelete} override(s) for '{game.Name}'."
            };
        }

        _logger.LogError("GameProfiles.NVAPI", $"Failed to write DRS profile '{targetProfileName}': {opResult.Message}");
        return new GameProfileApplyResult
        {
            WasDryRun = false,
            Succeeded = false,
            DrsBackupDirectory = backupDir,
            SummaryMessage = opResult.Message
        };
    }

    public GameProfileResetResult ResetGameProfile(DiscoveredGame game, bool isDryRun)
    {
        ArgumentNullException.ThrowIfNull(game);

        NvApiDrsAvailability availability = _drsClient.ProbeAvailability();
        if (!availability.IsAvailable)
        {
            _logger.LogWarning("GameProfiles.NVAPI", $"NVAPI DRS unavailable: {availability.Message}");
            return new GameProfileResetResult
            {
                WasDryRun = isDryRun,
                Succeeded = false,
                NvApiUnavailable = true,
                SummaryMessage = availability.Message
            };
        }

        string? backupDir = _snapshotService.BackupNvidiaDrsBinaries(isDryRun);

        if (isDryRun)
        {
            _logger.LogInfo(
                "GameProfiles.NVAPI",
                $"[DRY-RUN] Would reset DRS profile for '{game.Name}' ({game.ExecutableName}) back to global/driver defaults.");
            return new GameProfileResetResult
            {
                WasDryRun = true,
                Succeeded = true,
                DrsBackupDirectory = backupDir,
                SummaryMessage = $"[DRY-RUN] Would reset '{game.Name}' to global defaults."
            };
        }

        NvApiDrsOperationResult opResult = _drsClient.ResetProfileToGlobal(
            game.ExecutableName,
            string.IsNullOrWhiteSpace(game.DrsProfileName) ? game.Name : game.DrsProfileName,
            NvApiDrsSettingIds.AllGameProfileTrackedIds);

        if (opResult.Succeeded)
        {
            _logger.LogInfo("GameProfiles.NVAPI", $"[OK] Reset DRS profile for '{game.Name}' ({game.ExecutableName}).");
            return new GameProfileResetResult
            {
                WasDryRun = false,
                Succeeded = true,
                DrsBackupDirectory = backupDir,
                SummaryMessage = opResult.Message
            };
        }

        _logger.LogError("GameProfiles.NVAPI", $"Failed to reset DRS profile for '{game.Name}': {opResult.Message}");
        return new GameProfileResetResult
        {
            WasDryRun = false,
            Succeeded = false,
            DrsBackupDirectory = backupDir,
            SummaryMessage = opResult.Message
        };
    }

    public NipProfileDocument BuildExportDocument(
        DiscoveredGame game,
        GameProfileInspectionState? currentState,
        GameProfileDesiredSettings desired)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(desired);

        string profileName = !string.IsNullOrWhiteSpace(currentState?.ProfileName)
            ? currentState.ProfileName
            : (!string.IsNullOrWhiteSpace(game.DrsProfileName) ? game.DrsProfileName : game.Name);

        var executables = new List<string>();
        if (currentState?.LinkedExecutables.Count > 0)
        {
            foreach (string exe in currentState.LinkedExecutables)
            {
                if (!string.IsNullOrWhiteSpace(exe) && !executables.Contains(exe, StringComparer.OrdinalIgnoreCase))
                {
                    executables.Add(exe.ToLowerInvariant());
                }
            }
        }

        if (!executables.Contains(game.ExecutableName, StringComparer.OrdinalIgnoreCase))
        {
            executables.Add(game.ExecutableName.ToLowerInvariant());
        }

        var merged = new Dictionary<uint, NipProfileSettingEntry>();

        // Preserve any non-inherited user overrides already present on the profile.
        if (currentState?.RawProfileSettings is not null)
        {
            foreach ((uint id, NvApiDrsProfileSettingValue val) in currentState.RawProfileSettings)
            {
                if (!val.IsUserOverride)
                {
                    continue;
                }

                string friendly = string.IsNullOrWhiteSpace(val.SettingName)
                    ? NvApiDrsSettingIds.GetFriendlySettingName(id)
                    : val.SettingName;

                merged[id] = new NipProfileSettingEntry(
                    friendly,
                    id,
                    val.DwordValue,
                    val.BinaryValue,
                    val.ValueType,
                    val.StringValue);
            }
        }

        // Overlay current desired non-inherited settings from the editor.
        var emptySettings = new Dictionary<uint, NvApiDrsProfileSettingValue>();
        var dwordToSet = new Dictionary<uint, uint>();
        var binaryToSet = new Dictionary<uint, byte[]>();
        var idsToDelete = new HashSet<uint>();

        BuildPowerChanges(desired.PowerManagement, emptySettings, dwordToSet, idsToDelete);
        BuildFrameRateLimitChanges(desired.FrameRateLimitFps, emptySettings, dwordToSet, idsToDelete);
        BuildLowLatencyChanges(desired.LowLatency, emptySettings, dwordToSet, idsToDelete, checkDriverSupport: false);
        BuildAnisoChanges(desired.AnisotropicFiltering, emptySettings, dwordToSet, idsToDelete);
        BuildVSyncChanges(desired.VSync, emptySettings, dwordToSet, idsToDelete);
        BuildReBarChanges(desired.ResizableBar, emptySettings, dwordToSet, binaryToSet, idsToDelete);

        // If user explicitly chose InheritGlobal for a tracked setting, remove it from export.
        RemoveInheritedSettingFromExport(desired, merged);

        foreach ((uint id, uint val) in dwordToSet)
        {
            merged[id] = new NipProfileSettingEntry(
                NvApiDrsSettingIds.GetFriendlySettingName(id),
                id,
                val,
                BinaryValue: null,
                NvApiDrsValueType.Dword);
        }

        foreach ((uint id, byte[] bytes) in binaryToSet)
        {
            merged[id] = new NipProfileSettingEntry(
                NvApiDrsSettingIds.GetFriendlySettingName(id),
                id,
                DwordValue: 0,
                bytes,
                NvApiDrsValueType.Binary);
        }

        List<NipProfileSettingEntry> ordered = merged.Values.OrderBy(s => s.SettingId).ToList();
        return new NipProfileDocument(profileName, executables, ordered);
    }

    public NipImportResult ImportNipProfiles(
        IReadOnlyList<NipProfileDocument> profiles,
        bool isDryRun)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        if (profiles.Count == 0)
        {
            return new NipImportResult
            {
                WasDryRun = isDryRun,
                Succeeded = false,
                SummaryMessage = "No profiles to import."
            };
        }

        NvApiDrsAvailability availability = _drsClient.ProbeAvailability();
        if (!availability.IsAvailable)
        {
            _logger.LogWarning("GameProfiles.NIP", $"NVAPI DRS unavailable: {availability.Message}");
            return new NipImportResult
            {
                WasDryRun = isDryRun,
                Succeeded = false,
                NvApiUnavailable = true,
                SummaryMessage = availability.Message
            };
        }

        string? backupDir = _snapshotService.BackupNvidiaDrsBinaries(isDryRun);

        int totalSettings = profiles.Sum(p => p.Settings.Count);
        if (isDryRun)
        {
            _logger.LogInfo(
                "GameProfiles.NIP",
                $"[DRY-RUN] Would import {profiles.Count} .nip profile(s) ({totalSettings} setting(s)).");
            foreach (NipProfileDocument profile in profiles)
            {
                _logger.LogInfo(
                    "GameProfiles.NIP",
                    $"[DRY-RUN]   Profile '{profile.ProfileName}' [{string.Join(", ", profile.Executables)}] - {profile.Settings.Count} setting(s).");
                foreach (NipProfileSettingEntry entry in profile.Settings)
                {
                    string valText = entry.ValueType switch
                    {
                        NvApiDrsValueType.Binary => $"[{entry.BinaryValue?.Length ?? 0} bytes]",
                        NvApiDrsValueType.UnicodeString => $"\"{entry.StringValue ?? string.Empty}\"",
                        _ => $"0x{entry.DwordValue:X8}"
                    };
                    _logger.LogInfo(
                        "GameProfiles.NIP",
                        $"[DRY-RUN]     SET 0x{entry.SettingId:X8} ({entry.SettingNameInfo}) = {valText}");
                }
            }

            return new NipImportResult
            {
                WasDryRun = true,
                Succeeded = true,
                DrsBackupDirectory = backupDir,
                ProfilesApplied = profiles.Count,
                SettingsApplied = totalSettings,
                SummaryMessage = $"[DRY-RUN] Would import {profiles.Count} profile(s) ({totalSettings} setting(s))."
            };
        }

        int appliedProfiles = 0;
        int appliedSettings = 0;

        foreach (NipProfileDocument profile in profiles)
        {
            var dwordToSet = new Dictionary<uint, uint>();
            var binaryToSet = new Dictionary<uint, byte[]>();
            var stringToSet = new Dictionary<uint, string>();

            foreach (NipProfileSettingEntry entry in profile.Settings)
            {
                if (entry.ValueType == NvApiDrsValueType.Binary)
                {
                    binaryToSet[entry.SettingId] = entry.BinaryValue ?? [];
                }
                else if (entry.ValueType == NvApiDrsValueType.UnicodeString)
                {
                    stringToSet[entry.SettingId] = entry.StringValue ?? string.Empty;
                }
                else
                {
                    dwordToSet[entry.SettingId] = entry.DwordValue;
                }
            }

            NvApiDrsOperationResult opResult;
            if (profile.Executables.Count == 0)
            {
                opResult = _drsClient.WriteBaseProfileSettings(
                    dwordToSet,
                    binaryToSet,
                    stringToSet,
                    Array.Empty<uint>());
            }
            else
            {
                var request = new NvApiDrsProfileWriteRequest(
                    ProfileName: profile.ProfileName,
                    ExecutableName: profile.Executables[0],
                    AdditionalExecutables: profile.Executables.Skip(1).ToList(),
                    CreateProfileIfMissing: true,
                    DwordSettingsToSet: dwordToSet,
                    BinarySettingsToSet: binaryToSet,
                    SettingsToDelete: Array.Empty<uint>(),
                    StringSettingsToSet: stringToSet);

                opResult = _drsClient.WriteProfileSettings(request);
            }

            if (!opResult.Succeeded)
            {
                _logger.LogError("GameProfiles.NIP", $"Failed to import profile '{profile.ProfileName}': {opResult.Message}");
                return new NipImportResult
                {
                    WasDryRun = false,
                    Succeeded = false,
                    DrsBackupDirectory = backupDir,
                    ProfilesApplied = appliedProfiles,
                    SettingsApplied = appliedSettings,
                    SummaryMessage = opResult.Message
                };
            }

            appliedProfiles++;
            appliedSettings += dwordToSet.Count + binaryToSet.Count + stringToSet.Count;
        }

        _logger.LogInfo(
            "GameProfiles.NIP",
            $"[OK] Imported {appliedProfiles} .nip profile(s) ({appliedSettings} setting(s)).");

        return new NipImportResult
        {
            WasDryRun = false,
            Succeeded = true,
            DrsBackupDirectory = backupDir,
            ProfilesApplied = appliedProfiles,
            SettingsApplied = appliedSettings,
            SummaryMessage = $"Imported {appliedProfiles} profile(s) ({appliedSettings} setting(s))."
        };
    }

    private static void BuildPowerChanges(
        GamePowerManagementOption desired,
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> existing,
        IDictionary<uint, uint> dwordToSet,
        ISet<uint> idsToDelete)
    {
        switch (desired)
        {
            case GamePowerManagementOption.InheritGlobal:
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.PowerManagementMode, idsToDelete);
                break;
            case GamePowerManagementOption.Normal:
                dwordToSet[NvApiDrsSettingIds.PowerManagementMode] = NvApiDrsSettingIds.PowerModeOptimal;
                break;
            case GamePowerManagementOption.PreferMaximumPerformance:
                dwordToSet[NvApiDrsSettingIds.PowerManagementMode] = NvApiDrsSettingIds.PowerModePreferMax;
                break;
        }
    }

    private static void BuildFrameRateLimitChanges(
        int? desiredFps,
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> existing,
        IDictionary<uint, uint> dwordToSet,
        ISet<uint> idsToDelete)
    {
        if (desiredFps is null)
        {
            DeleteIfUserOverride(existing, NvApiDrsSettingIds.FrameRateLimiterV3, idsToDelete);
        }
        else if (desiredFps.Value == 0)
        {
            dwordToSet[NvApiDrsSettingIds.FrameRateLimiterV3] = 0u;
        }
        else
        {
            dwordToSet[NvApiDrsSettingIds.FrameRateLimiterV3] = (uint)desiredFps.Value;
        }
    }

    private void BuildLowLatencyChanges(
        GameLowLatencyOption desired,
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> existing,
        IDictionary<uint, uint> dwordToSet,
        ISet<uint> idsToDelete,
        bool checkDriverSupport)
    {
        bool supportsCpl = !checkDriverSupport || _drsClient.IsSettingIdSupported(NvApiDrsSettingIds.UltraLowLatencyCplState);
        bool supportsUll = !checkDriverSupport || _drsClient.IsSettingIdSupported(NvApiDrsSettingIds.UltraLowLatencyEnabled);

        switch (desired)
        {
            case GameLowLatencyOption.InheritGlobal:
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.UltraLowLatencyCplState, idsToDelete);
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.UltraLowLatencyEnabled, idsToDelete);
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.MaxPreRenderedFrames, idsToDelete);
                break;
            case GameLowLatencyOption.Off:
                if (supportsCpl) dwordToSet[NvApiDrsSettingIds.UltraLowLatencyCplState] = 0u;
                if (supportsUll) dwordToSet[NvApiDrsSettingIds.UltraLowLatencyEnabled] = 0u;
                dwordToSet[NvApiDrsSettingIds.MaxPreRenderedFrames] = NvApiDrsSettingIds.PreRenderLimitAppControlled;
                break;
            case GameLowLatencyOption.On:
                if (supportsCpl) dwordToSet[NvApiDrsSettingIds.UltraLowLatencyCplState] = 1u;
                if (supportsUll) dwordToSet[NvApiDrsSettingIds.UltraLowLatencyEnabled] = 0u;
                dwordToSet[NvApiDrsSettingIds.MaxPreRenderedFrames] = 1u;
                break;
            case GameLowLatencyOption.Ultra:
                if (supportsCpl) dwordToSet[NvApiDrsSettingIds.UltraLowLatencyCplState] = 2u;
                if (supportsUll) dwordToSet[NvApiDrsSettingIds.UltraLowLatencyEnabled] = 1u;
                dwordToSet[NvApiDrsSettingIds.MaxPreRenderedFrames] = 1u;
                break;
        }
    }

    private static void BuildAnisoChanges(
        GameAnisotropicFilteringOption desired,
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> existing,
        IDictionary<uint, uint> dwordToSet,
        ISet<uint> idsToDelete)
    {
        switch (desired)
        {
            case GameAnisotropicFilteringOption.InheritGlobal:
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.AnisoModeSelector, idsToDelete);
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.AnisoModeLevel, idsToDelete);
                break;
            case GameAnisotropicFilteringOption.ApplicationControlled:
                dwordToSet[NvApiDrsSettingIds.AnisoModeSelector] = NvApiDrsSettingIds.AnisoSelectorApp;
                dwordToSet[NvApiDrsSettingIds.AnisoModeLevel] = NvApiDrsSettingIds.AnisoLevelDefault;
                break;
            case GameAnisotropicFilteringOption.X2:
                dwordToSet[NvApiDrsSettingIds.AnisoModeSelector] = NvApiDrsSettingIds.AnisoSelectorUser;
                dwordToSet[NvApiDrsSettingIds.AnisoModeLevel] = NvApiDrsSettingIds.AnisoLevel2x;
                break;
            case GameAnisotropicFilteringOption.X4:
                dwordToSet[NvApiDrsSettingIds.AnisoModeSelector] = NvApiDrsSettingIds.AnisoSelectorUser;
                dwordToSet[NvApiDrsSettingIds.AnisoModeLevel] = NvApiDrsSettingIds.AnisoLevel4x;
                break;
            case GameAnisotropicFilteringOption.X8:
                dwordToSet[NvApiDrsSettingIds.AnisoModeSelector] = NvApiDrsSettingIds.AnisoSelectorUser;
                dwordToSet[NvApiDrsSettingIds.AnisoModeLevel] = NvApiDrsSettingIds.AnisoLevel8x;
                break;
            case GameAnisotropicFilteringOption.X16:
                dwordToSet[NvApiDrsSettingIds.AnisoModeSelector] = NvApiDrsSettingIds.AnisoSelectorUser;
                dwordToSet[NvApiDrsSettingIds.AnisoModeLevel] = NvApiDrsSettingIds.AnisoLevel16x;
                break;
        }
    }

    private static void BuildVSyncChanges(
        GameVSyncOption desired,
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> existing,
        IDictionary<uint, uint> dwordToSet,
        ISet<uint> idsToDelete)
    {
        switch (desired)
        {
            case GameVSyncOption.InheritGlobal:
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.VSyncMode, idsToDelete);
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.VSyncTearControl, idsToDelete);
                break;
            case GameVSyncOption.ApplicationControlled:
                dwordToSet[NvApiDrsSettingIds.VSyncMode] = NvApiDrsSettingIds.VSyncModePassive;
                dwordToSet[NvApiDrsSettingIds.VSyncTearControl] = NvApiDrsSettingIds.VSyncTearControlDisable;
                break;
            case GameVSyncOption.ForceOff:
                dwordToSet[NvApiDrsSettingIds.VSyncMode] = NvApiDrsSettingIds.VSyncModeForceOff;
                dwordToSet[NvApiDrsSettingIds.VSyncTearControl] = NvApiDrsSettingIds.VSyncTearControlDisable;
                break;
            case GameVSyncOption.ForceOn:
                dwordToSet[NvApiDrsSettingIds.VSyncMode] = NvApiDrsSettingIds.VSyncModeForceOn;
                dwordToSet[NvApiDrsSettingIds.VSyncTearControl] = NvApiDrsSettingIds.VSyncTearControlDisable;
                break;
            case GameVSyncOption.FastSync:
                dwordToSet[NvApiDrsSettingIds.VSyncMode] = NvApiDrsSettingIds.VSyncModeFastSync;
                dwordToSet[NvApiDrsSettingIds.VSyncTearControl] = NvApiDrsSettingIds.VSyncTearControlDisable;
                break;
        }
    }

    private static void BuildReBarChanges(
        GameResizableBarOption desired,
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> existing,
        IDictionary<uint, uint> dwordToSet,
        IDictionary<uint, byte[]> binaryToSet,
        ISet<uint> idsToDelete)
    {
        switch (desired)
        {
            case GameResizableBarOption.InheritGlobal:
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.RbarFeature, idsToDelete);
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.RbarOptions, idsToDelete);
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.RbarSizeLimit, idsToDelete);
                break;
            case GameResizableBarOption.Disabled:
                dwordToSet[NvApiDrsSettingIds.RbarFeature] = NvApiDrsSettingIds.RbarDisabled;
                dwordToSet[NvApiDrsSettingIds.RbarOptions] = NvApiDrsSettingIds.RbarDisabled;
                DeleteIfUserOverride(existing, NvApiDrsSettingIds.RbarSizeLimit, idsToDelete);
                break;
            case GameResizableBarOption.Enabled:
                dwordToSet[NvApiDrsSettingIds.RbarFeature] = NvApiDrsSettingIds.RbarEnabled;
                dwordToSet[NvApiDrsSettingIds.RbarOptions] = NvApiDrsSettingIds.RbarEnabled;
                binaryToSet[NvApiDrsSettingIds.RbarSizeLimit] = NvApiDrsSettingIds.RbarSizeLimitDefaultBytes;
                break;
        }
    }

    private static void RemoveInheritedSettingFromExport(
        GameProfileDesiredSettings desired,
        IDictionary<uint, NipProfileSettingEntry> merged)
    {
        if (desired.PowerManagement == GamePowerManagementOption.InheritGlobal)
        {
            merged.Remove(NvApiDrsSettingIds.PowerManagementMode);
        }

        if (desired.FrameRateLimitFps is null)
        {
            merged.Remove(NvApiDrsSettingIds.FrameRateLimiterV3);
        }

        if (desired.LowLatency == GameLowLatencyOption.InheritGlobal)
        {
            merged.Remove(NvApiDrsSettingIds.UltraLowLatencyCplState);
            merged.Remove(NvApiDrsSettingIds.UltraLowLatencyEnabled);
            merged.Remove(NvApiDrsSettingIds.MaxPreRenderedFrames);
        }

        if (desired.AnisotropicFiltering == GameAnisotropicFilteringOption.InheritGlobal)
        {
            merged.Remove(NvApiDrsSettingIds.AnisoModeSelector);
            merged.Remove(NvApiDrsSettingIds.AnisoModeLevel);
        }

        if (desired.VSync == GameVSyncOption.InheritGlobal)
        {
            merged.Remove(NvApiDrsSettingIds.VSyncMode);
            merged.Remove(NvApiDrsSettingIds.VSyncTearControl);
        }

        if (desired.ResizableBar == GameResizableBarOption.InheritGlobal)
        {
            merged.Remove(NvApiDrsSettingIds.RbarFeature);
            merged.Remove(NvApiDrsSettingIds.RbarOptions);
            merged.Remove(NvApiDrsSettingIds.RbarSizeLimit);
        }
    }

    private static void DeleteIfUserOverride(
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> existing,
        uint settingId,
        ISet<uint> idsToDelete)
    {
        if (existing.TryGetValue(settingId, out NvApiDrsProfileSettingValue? val) && val.IsUserOverride)
        {
            idsToDelete.Add(settingId);
        }
    }

    private static (GamePowerManagementOption Value, bool IsPredefined) ParsePower(
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> settings)
    {
        if (!TryGetProfileDefined(settings, NvApiDrsSettingIds.PowerManagementMode, out NvApiDrsProfileSettingValue? entry))
        {
            return (GamePowerManagementOption.InheritGlobal, false);
        }

        GamePowerManagementOption val = entry.DwordValue == NvApiDrsSettingIds.PowerModePreferMax
            ? GamePowerManagementOption.PreferMaximumPerformance
            : GamePowerManagementOption.Normal;
        return (val, entry.IsPredefined);
    }

    private static (int? Value, bool IsPredefined) ParseFrameRateLimit(
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> settings)
    {
        if (!TryGetProfileDefined(settings, NvApiDrsSettingIds.FrameRateLimiterV3, out NvApiDrsProfileSettingValue? entry))
        {
            return (null, false);
        }

        if (entry.DwordValue == 0)
        {
            return (0, entry.IsPredefined);
        }

        return entry.DwordValue <= MaxFpsCap
            ? ((int)entry.DwordValue, entry.IsPredefined)
            : (null, false);
    }

    private static (GameLowLatencyOption Value, bool IsPredefined) ParseLowLatency(
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> settings)
    {
        if (TryGetProfileDefined(settings, NvApiDrsSettingIds.UltraLowLatencyCplState, out NvApiDrsProfileSettingValue? cpl))
        {
            GameLowLatencyOption mode = cpl.DwordValue switch
            {
                2 => GameLowLatencyOption.Ultra,
                1 => GameLowLatencyOption.On,
                _ => GameLowLatencyOption.Off
            };
            return (mode, cpl.IsPredefined);
        }

        if (TryGetProfileDefined(settings, NvApiDrsSettingIds.UltraLowLatencyEnabled, out NvApiDrsProfileSettingValue? ull))
        {
            return (ull.DwordValue >= 1 ? GameLowLatencyOption.Ultra : GameLowLatencyOption.Off, ull.IsPredefined);
        }

        if (TryGetProfileDefined(settings, NvApiDrsSettingIds.MaxPreRenderedFrames, out NvApiDrsProfileSettingValue? mprf))
        {
            return (mprf.DwordValue == 1 ? GameLowLatencyOption.On : GameLowLatencyOption.Off, mprf.IsPredefined);
        }

        return (GameLowLatencyOption.InheritGlobal, false);
    }

    private static (GameAnisotropicFilteringOption Value, bool IsPredefined) ParseAniso(
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> settings)
    {
        bool hasSelector = TryGetProfileDefined(settings, NvApiDrsSettingIds.AnisoModeSelector, out NvApiDrsProfileSettingValue? selector);
        bool hasLevel = TryGetProfileDefined(settings, NvApiDrsSettingIds.AnisoModeLevel, out NvApiDrsProfileSettingValue? level);

        if (!hasSelector && !hasLevel)
        {
            return (GameAnisotropicFilteringOption.InheritGlobal, false);
        }

        bool isPredefined = (!hasSelector || selector!.IsPredefined) && (!hasLevel || level!.IsPredefined);

        if (hasSelector && selector!.DwordValue == NvApiDrsSettingIds.AnisoSelectorApp)
        {
            return (GameAnisotropicFilteringOption.ApplicationControlled, isPredefined);
        }

        if (hasLevel)
        {
            GameAnisotropicFilteringOption opt = level!.DwordValue switch
            {
                NvApiDrsSettingIds.AnisoLevel2x => GameAnisotropicFilteringOption.X2,
                NvApiDrsSettingIds.AnisoLevel4x => GameAnisotropicFilteringOption.X4,
                NvApiDrsSettingIds.AnisoLevel8x => GameAnisotropicFilteringOption.X8,
                NvApiDrsSettingIds.AnisoLevel16x => GameAnisotropicFilteringOption.X16,
                _ => GameAnisotropicFilteringOption.ApplicationControlled
            };
            return (opt, isPredefined);
        }

        return (GameAnisotropicFilteringOption.ApplicationControlled, isPredefined);
    }

    private static (GameVSyncOption Value, bool IsPredefined) ParseVSync(
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> settings)
    {
        if (!TryGetProfileDefined(settings, NvApiDrsSettingIds.VSyncMode, out NvApiDrsProfileSettingValue? entry))
        {
            return (GameVSyncOption.InheritGlobal, false);
        }

        GameVSyncOption opt = entry.DwordValue switch
        {
            NvApiDrsSettingIds.VSyncModeForceOff => GameVSyncOption.ForceOff,
            NvApiDrsSettingIds.VSyncModeForceOn => GameVSyncOption.ForceOn,
            NvApiDrsSettingIds.VSyncModeFastSync => GameVSyncOption.FastSync,
            _ => GameVSyncOption.ApplicationControlled
        };
        return (opt, entry.IsPredefined);
    }

    private static (GameResizableBarOption Value, bool IsPredefined) ParseReBar(
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> settings)
    {
        if (!TryGetProfileDefined(settings, NvApiDrsSettingIds.RbarFeature, out NvApiDrsProfileSettingValue? entry))
        {
            return (GameResizableBarOption.InheritGlobal, false);
        }

        GameResizableBarOption opt = entry.DwordValue == NvApiDrsSettingIds.RbarEnabled
            ? GameResizableBarOption.Enabled
            : GameResizableBarOption.Disabled;
        return (opt, entry.IsPredefined);
    }

    private static bool TryGetProfileDefined(
        IReadOnlyDictionary<uint, NvApiDrsProfileSettingValue> settings,
        uint settingId,
        out NvApiDrsProfileSettingValue value)
    {
        if (settings.TryGetValue(settingId, out NvApiDrsProfileSettingValue? found) &&
            found.IsDefinedInCurrentProfile)
        {
            value = found;
            return true;
        }

        value = null!;
        return false;
    }
}
