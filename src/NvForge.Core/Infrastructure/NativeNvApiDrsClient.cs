using System.Runtime.InteropServices;
using System.Text;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Defensive P/Invoke wrapper over nvapi64.dll using nvapi_QueryInterface for Driver Settings (DRS) management.
/// </summary>
public sealed class NativeNvApiDrsClient : INvApiDrsClient, IDisposable
{
    private const uint NvApiIdInitialize = 0x0150E828u;
    private const uint NvApiIdUnload = 0xD22BDD7Eu;
    private const uint NvApiIdDrsCreateSession = 0x0694D52Eu;
    private const uint NvApiIdDrsDestroySession = 0xDAD9CFF8u;
    private const uint NvApiIdDrsLoadSettings = 0x375DBD6Bu;
    private const uint NvApiIdDrsSaveSettings = 0xFCBC7E14u;
    private const uint NvApiIdDrsGetBaseProfile = 0xDA8466A0u;
    private const uint NvApiIdDrsGetSetting = 0x73BF8338u;
    private const uint NvApiIdDrsSetSetting = 0x577DD202u;
    private const uint NvApiIdDrsRestoreProfileDefaultSetting = 0x53F0381Eu;

    private const uint NvApiIdDrsFindApplicationByName = 0xEEE566B2u;
    private const uint NvApiIdDrsFindProfileByName = 0x7E4A9A0Bu;
    private const uint NvApiIdDrsCreateProfile = 0xCC176068u;
    private const uint NvApiIdDrsCreateApplication = 0x4347A9DEu;
    private const uint NvApiIdDrsDeleteProfileSetting = 0xE4A26362u;
    private const uint NvApiIdDrsRestoreProfileDefault = 0xFA5F6134u;
    private const uint NvApiIdDrsEnumProfiles = 0xBC371EE0u;
    private const uint NvApiIdDrsEnumApplications = 0x7FA2173Au;
    private const uint NvApiIdDrsGetProfileInfo = 0x61CD6FD6u;
    private const uint NvApiIdDrsEnumSettings = 0xAE3039DAu;
    private const uint NvApiIdDrsGetSettingNameFromId = 0xD61CBE6Eu;

    private const int NvApiOk = 0;
    private const int NvApiEndEnumeration = -7;
    private const int NvApiSettingNotFound = -160;
    private const int NvApiProfileNotFound = -163;
    private const int NvApiProfileNameInUse = -164;
    private const int NvApiExecutableNotFound = -166;
    private const int NvApiExecutableAlreadyInUse = -167;

    private const int NvApiUnicodeStringMaxChars = 2048;
    private const int NvApiUnicodeStringMaxBytes = NvApiUnicodeStringMaxChars * 2;
    private const uint NvDrsDwordType = 0;
    private const uint NvDrsBinaryType = 1;
    private const uint NvDrsAnsiStringType = 2;
    private const uint NvDrsUnicodeStringType = 3;
    private const int MaxBinarySettingBytes = 4096;
    private const uint MaxEnumAppsBatch = 512;
    private const uint MaxEnumSettingsBatch = 2048;

    // Exact 64-bit NVDRS_SETTING_V1 byte layout constants:
    // offset 0:    version (uint, 4 bytes)
    // offset 4:    settingName (2048 WCHARs = 4096 bytes)
    // offset 4100: settingId (uint, 4 bytes)
    // offset 4104: settingType (uint, 4 bytes)
    // offset 4108: settingLocation (uint, 4 bytes)
    // offset 4112: isCurrentPredefined (uint, 4 bytes)
    // offset 4116: isPredefinedValid (uint, 4 bytes)
    // offset 4120: predefinedValue union (4096 + 4 = 4100 bytes; 4120 + 4100 = 8220)
    // offset 8220: currentValue union (4100 bytes; total = 12320 bytes)
    public const int NvDrsSettingV1Size = 12320;
    public const uint NvDrsSettingVer1 = (1u << 16) | (uint)NvDrsSettingV1Size;

    // Exact 64-bit NVDRS_PROFILE_V1 byte layout constants:
    // offset 0:    version (uint, 4 bytes)
    // offset 4:    profileName (2048 WCHARs = 4096 bytes)
    // offset 4100: gpuSupport (uint, 4 bytes)
    // offset 4104: isPredefined (uint, 4 bytes)
    // offset 4108: numOfApps (uint, 4 bytes)
    // offset 4112: numOfSettings (uint, 4 bytes; total = 4116 bytes)
    public const int NvDrsProfileV1Size = 4116;
    public const uint NvDrsProfileVer1 = (1u << 16) | (uint)NvDrsProfileV1Size;

    // Exact 64-bit NVDRS_APPLICATION_V3 byte layout constants:
    // offset 0:     version (uint, 4 bytes)
    // offset 4:     isPredefined (uint, 4 bytes)
    // offset 8:     appName (2048 WCHARs = 4096 bytes)
    // offset 4104:  userFriendlyName (2048 WCHARs = 4096 bytes)
    // offset 8200:  launcher (2048 WCHARs = 4096 bytes)
    // offset 12296: fileInFolder (2048 WCHARs = 4096 bytes)
    // offset 16392: flags (uint bitfield, 4 bytes; total = 16396 bytes)
    public const int NvDrsApplicationV3Size = 16396;
    public const uint NvDrsApplicationVer3 = (3u << 16) | (uint)NvDrsApplicationV3Size;

    // NVDRS_SETTING_V1 field offsets
    private const int OffsetVersion = 0;
    private const int OffsetSettingName = 4;
    private const int OffsetSettingId = 4100;
    private const int OffsetSettingType = 4104;
    private const int OffsetSettingLocation = 4108;
    private const int OffsetIsCurrentPredefined = 4112;
    private const int OffsetIsPredefinedValid = 4116;
    private const int OffsetPredefinedDword = 4120;
    private const int OffsetPredefinedBinaryLength = 4120;
    private const int OffsetPredefinedBinaryData = 4124;
    private const int OffsetCurrentDword = 8220;
    private const int OffsetCurrentBinaryLength = 8220;
    private const int OffsetCurrentBinaryData = 8224;

    // NVDRS_PROFILE_V1 field offsets
    private const int OffsetProfileName = 4;
    private const int OffsetProfileGpuSupport = 4100;
    private const int OffsetProfileIsPredefined = 4104;
    private const int OffsetProfileNumApps = 4108;
    private const int OffsetProfileNumSettings = 4112;

    // NVDRS_APPLICATION_V3 field offsets
    private const int OffsetAppIsPredefined = 4;
    private const int OffsetAppName = 8;
    private const int OffsetAppFriendlyName = 4104;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint NvApiQueryInterfaceDelegate(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiInitializeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiUnloadDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsCreateSessionDelegate(out nint hSession);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsDestroySessionDelegate(nint hSession);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsLoadSettingsDelegate(nint hSession);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsSaveSettingsDelegate(nint hSession);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsGetBaseProfileDelegate(nint hSession, out nint hProfile);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsGetSettingDelegate(nint hSession, nint hProfile, uint settingId, nint pSetting);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsSetSettingDelegate(nint hSession, nint hProfile, nint pSetting);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsRestoreProfileDefaultSettingDelegate(nint hSession, nint hProfile, uint settingId);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsFindApplicationByNameDelegate(nint hSession, nint appName, out nint phProfile, nint pApplication);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsFindProfileByNameDelegate(nint hSession, nint profileName, out nint phProfile);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsCreateProfileDelegate(nint hSession, nint pProfileInfo, out nint phProfile);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsCreateApplicationDelegate(nint hSession, nint hProfile, nint pApplication);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsDeleteProfileSettingDelegate(nint hSession, nint hProfile, uint settingId);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsRestoreProfileDefaultDelegate(nint hSession, nint hProfile);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsEnumProfilesDelegate(nint hSession, uint index, out nint phProfile);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsEnumApplicationsDelegate(nint hSession, nint hProfile, uint startIndex, ref uint appCount, nint pApplication);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsGetProfileInfoDelegate(nint hSession, nint hProfile, nint pProfileInfo);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsEnumSettingsDelegate(nint hSession, nint hProfile, uint startIndex, ref uint settingsCount, nint pSetting);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiDrsGetSettingNameFromIdDelegate(uint settingId, nint pSettingName);

    private readonly object _sync = new();
    private readonly Dictionary<uint, bool> _settingSupportCache = new();
    private nint _libraryHandle;
    private bool _initialized;
    private bool _disposed;

    private NvApiInitializeDelegate? _initialize;
    private NvApiUnloadDelegate? _unload;
    private NvApiDrsCreateSessionDelegate? _createSession;
    private NvApiDrsDestroySessionDelegate? _destroySession;
    private NvApiDrsLoadSettingsDelegate? _loadSettings;
    private NvApiDrsSaveSettingsDelegate? _saveSettings;
    private NvApiDrsGetBaseProfileDelegate? _getBaseProfile;
    private NvApiDrsGetSettingDelegate? _getSetting;
    private NvApiDrsSetSettingDelegate? _setSetting;
    private NvApiDrsRestoreProfileDefaultSettingDelegate? _restoreDefaultSetting;

    private NvApiDrsFindApplicationByNameDelegate? _findApplicationByName;
    private NvApiDrsFindProfileByNameDelegate? _findProfileByName;
    private NvApiDrsCreateProfileDelegate? _createProfile;
    private NvApiDrsCreateApplicationDelegate? _createApplication;
    private NvApiDrsDeleteProfileSettingDelegate? _deleteProfileSetting;
    private NvApiDrsRestoreProfileDefaultDelegate? _restoreProfileDefault;
    private NvApiDrsEnumProfilesDelegate? _enumProfiles;
    private NvApiDrsEnumApplicationsDelegate? _enumApplications;
    private NvApiDrsGetProfileInfoDelegate? _getProfileInfo;
    private NvApiDrsEnumSettingsDelegate? _enumSettings;
    private NvApiDrsGetSettingNameFromIdDelegate? _getSettingNameFromId;

    private bool HasExtendedReadInterfaces =>
        _findApplicationByName is not null &&
        _findProfileByName is not null &&
        _getProfileInfo is not null &&
        _enumApplications is not null &&
        _enumSettings is not null;

    private bool HasExtendedWriteInterfaces =>
        HasExtendedReadInterfaces &&
        _createProfile is not null &&
        _createApplication is not null &&
        _deleteProfileSetting is not null &&
        _restoreProfileDefault is not null;

    public NvApiDrsAvailability ProbeAvailability()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return new NvApiDrsAvailability(false, "Disposed", "NVAPI client has been disposed.");
            }

            if (!EnsureLoadedAndInitialized(out string errorCode, out string errorMessage))
            {
                return new NvApiDrsAvailability(false, errorCode, errorMessage);
            }

            nint session = nint.Zero;
            try
            {
                int status = _createSession!(out session);
                if (status != NvApiOk || session == nint.Zero)
                {
                    return new NvApiDrsAvailability(false, $"Status_{status}", $"NvAPI_DRS_CreateSession returned {status}.");
                }

                status = _loadSettings!(session);
                if (status != NvApiOk)
                {
                    return new NvApiDrsAvailability(false, $"Status_{status}", $"NvAPI_DRS_LoadSettings returned {status}.");
                }

                status = _getBaseProfile!(session, out nint baseProfile);
                if (status != NvApiOk || baseProfile == nint.Zero)
                {
                    return new NvApiDrsAvailability(false, $"Status_{status}", $"NvAPI_DRS_GetBaseProfile returned {status}.");
                }

                return new NvApiDrsAvailability(true, "OK", "NVAPI DRS session initialized successfully.");
            }
            catch (Exception ex)
            {
                return new NvApiDrsAvailability(false, "Exception", ex.Message);
            }
            finally
            {
                DestroySessionSafe(session);
            }
        }
    }

    public bool IsSettingIdSupported(uint settingId)
    {
        lock (_sync)
        {
            if (_settingSupportCache.TryGetValue(settingId, out bool cached))
            {
                return cached;
            }

            if (_disposed || !EnsureLoadedAndInitialized(out _, out _))
            {
                return false;
            }

            if (_getSettingNameFromId is not null)
            {
                nint nameBuf = nint.Zero;
                try
                {
                    nameBuf = AllocZeroedBuffer(NvApiUnicodeStringMaxBytes);
                    if (_getSettingNameFromId(settingId, nameBuf) == NvApiOk)
                    {
                        _settingSupportCache[settingId] = true;
                        return true;
                    }
                }
                finally
                {
                    FreeBufferSafe(nameBuf);
                }
            }

            // Read-only probe against Base Profile: restricted/filtered IDs (e.g., 0x0005F543 / 0x10835000 on R582)
            // return -160 immediately without populating settingLocation (stays 0 instead of default location 3).
            nint session = nint.Zero;
            nint settingBuf = nint.Zero;
            try
            {
                if (!OpenAndLoadSession(out session, out _, out _))
                {
                    return false;
                }

                if (_getBaseProfile!(session, out nint baseProfile) != NvApiOk || baseProfile == nint.Zero)
                {
                    return false;
                }

                settingBuf = AllocZeroedBuffer(NvDrsSettingV1Size);
                Marshal.WriteInt32(settingBuf, OffsetVersion, unchecked((int)NvDrsSettingVer1));
                int status = _getSetting!(session, baseProfile, settingId, settingBuf);
                if (status == NvApiOk)
                {
                    _settingSupportCache[settingId] = true;
                    return true;
                }

                uint location = unchecked((uint)Marshal.ReadInt32(settingBuf, OffsetSettingLocation));
                bool supported = status == NvApiSettingNotFound && location != 0;
                _settingSupportCache[settingId] = supported;
                return supported;
            }
            catch
            {
                return false;
            }
            finally
            {
                FreeBufferSafe(settingBuf);
                DestroySessionSafe(session);
            }
        }
    }

    public IReadOnlyDictionary<uint, NvApiDrsSettingReadResult> ReadBaseProfileDwordSettings(
        IReadOnlyCollection<uint> settingIds)
    {
        ArgumentNullException.ThrowIfNull(settingIds);
        var results = new Dictionary<uint, NvApiDrsSettingReadResult>();

        lock (_sync)
        {
            string initError = string.Empty;
            if (_disposed || !EnsureLoadedAndInitialized(out _, out initError))
            {
                string msg = _disposed ? "NVAPI client disposed." : initError;
                foreach (uint id in settingIds)
                {
                    results[id] = new NvApiDrsSettingReadResult(false, false, 0, 0, -1, msg);
                }

                return results;
            }

            nint session = nint.Zero;
            nint buffer = nint.Zero;
            try
            {
                int status = _createSession!(out session);
                if (status != NvApiOk || session == nint.Zero)
                {
                    return CreateUniformFailure(settingIds, status, $"NvAPI_DRS_CreateSession failed ({status}).");
                }

                status = _loadSettings!(session);
                if (status != NvApiOk)
                {
                    return CreateUniformFailure(settingIds, status, $"NvAPI_DRS_LoadSettings failed ({status}).");
                }

                status = _getBaseProfile!(session, out nint baseProfile);
                if (status != NvApiOk || baseProfile == nint.Zero)
                {
                    return CreateUniformFailure(settingIds, status, $"NvAPI_DRS_GetBaseProfile failed ({status}).");
                }

                buffer = AllocZeroedBuffer(NvDrsSettingV1Size);

                foreach (uint settingId in settingIds)
                {
                    ClearBuffer(buffer, NvDrsSettingV1Size);
                    Marshal.WriteInt32(buffer, OffsetVersion, unchecked((int)NvDrsSettingVer1));

                    int readStatus = _getSetting!(session, baseProfile, settingId, buffer);
                    if (readStatus == NvApiSettingNotFound)
                    {
                        results[settingId] = new NvApiDrsSettingReadResult(
                            Succeeded: true,
                            IsDefaultOrUnset: true,
                            CurrentValue: 0,
                            PredefinedValue: 0,
                            RawStatus: readStatus,
                            ErrorMessage: string.Empty);
                        continue;
                    }

                    if (readStatus != NvApiOk)
                    {
                        results[settingId] = new NvApiDrsSettingReadResult(
                            Succeeded: false,
                            IsDefaultOrUnset: false,
                            CurrentValue: 0,
                            PredefinedValue: 0,
                            RawStatus: readStatus,
                            ErrorMessage: $"NvAPI_DRS_GetSetting(0x{settingId:X8}) returned {readStatus}.");
                        continue;
                    }

                    uint settingType = unchecked((uint)Marshal.ReadInt32(buffer, OffsetSettingType));
                    if (settingType != NvDrsDwordType)
                    {
                        results[settingId] = new NvApiDrsSettingReadResult(
                            Succeeded: false,
                            IsDefaultOrUnset: false,
                            CurrentValue: 0,
                            PredefinedValue: 0,
                            RawStatus: readStatus,
                            ErrorMessage: $"Unexpected setting type {settingType} for 0x{settingId:X8}.");
                        continue;
                    }

                    uint isPredefined = unchecked((uint)Marshal.ReadInt32(buffer, OffsetIsCurrentPredefined));
                    uint predefinedVal = unchecked((uint)Marshal.ReadInt32(buffer, OffsetPredefinedDword));
                    uint currentVal = unchecked((uint)Marshal.ReadInt32(buffer, OffsetCurrentDword));

                    results[settingId] = new NvApiDrsSettingReadResult(
                        Succeeded: true,
                        IsDefaultOrUnset: isPredefined != 0,
                        CurrentValue: currentVal,
                        PredefinedValue: predefinedVal,
                        RawStatus: readStatus,
                        ErrorMessage: string.Empty);
                }

                return results;
            }
            catch (Exception ex)
            {
                return CreateUniformFailure(settingIds, -1, ex.Message);
            }
            finally
            {
                FreeBufferSafe(buffer);
                DestroySessionSafe(session);
            }
        }
    }

    public NvApiDrsOperationResult WriteBaseProfileDwordSettings(
        IReadOnlyDictionary<uint, uint> settingsToSet,
        IReadOnlyCollection<uint> settingsToRestoreDefault) =>
        WriteBaseProfileSettings(
            settingsToSet,
            new Dictionary<uint, byte[]>(),
            new Dictionary<uint, string>(),
            settingsToRestoreDefault);

    public NvApiDrsOperationResult WriteBaseProfileSettings(
        IReadOnlyDictionary<uint, uint> dwordSettingsToSet,
        IReadOnlyDictionary<uint, byte[]> binarySettingsToSet,
        IReadOnlyDictionary<uint, string> stringSettingsToSet,
        IReadOnlyCollection<uint> settingsToRestoreDefault)
    {
        ArgumentNullException.ThrowIfNull(dwordSettingsToSet);
        ArgumentNullException.ThrowIfNull(binarySettingsToSet);
        ArgumentNullException.ThrowIfNull(stringSettingsToSet);
        ArgumentNullException.ThrowIfNull(settingsToRestoreDefault);

        lock (_sync)
        {
            if (_disposed)
            {
                return new NvApiDrsOperationResult(false, -1, "NVAPI client has been disposed.");
            }

            if (!EnsureLoadedAndInitialized(out _, out string initError))
            {
                return new NvApiDrsOperationResult(false, -1, initError);
            }

            nint session = nint.Zero;
            nint buffer = nint.Zero;
            try
            {
                int status = _createSession!(out session);
                if (status != NvApiOk || session == nint.Zero)
                {
                    return new NvApiDrsOperationResult(false, status, $"NvAPI_DRS_CreateSession failed ({status}).");
                }

                status = _loadSettings!(session);
                if (status != NvApiOk)
                {
                    return new NvApiDrsOperationResult(false, status, $"NvAPI_DRS_LoadSettings failed ({status}).");
                }

                status = _getBaseProfile!(session, out nint baseProfile);
                if (status != NvApiOk || baseProfile == nint.Zero)
                {
                    return new NvApiDrsOperationResult(false, status, $"NvAPI_DRS_GetBaseProfile failed ({status}).");
                }

                foreach (uint settingId in settingsToRestoreDefault)
                {
                    int restoreStatus = _restoreDefaultSetting!(session, baseProfile, settingId);
                    if (restoreStatus != NvApiOk && restoreStatus != NvApiSettingNotFound)
                    {
                        return new NvApiDrsOperationResult(
                            false,
                            restoreStatus,
                            $"NvAPI_DRS_RestoreProfileDefaultSetting(0x{settingId:X8}) failed ({restoreStatus}).");
                    }
                }

                if (dwordSettingsToSet.Count > 0 || binarySettingsToSet.Count > 0 || stringSettingsToSet.Count > 0)
                {
                    buffer = AllocZeroedBuffer(NvDrsSettingV1Size);

                    foreach ((uint settingId, uint value) in dwordSettingsToSet)
                    {
                        int setStatus = WriteDwordSetting(session, baseProfile, buffer, settingId, value);
                        if (setStatus != NvApiOk)
                        {
                            return new NvApiDrsOperationResult(
                                false,
                                setStatus,
                                $"NvAPI_DRS_SetSetting(0x{settingId:X8} = 0x{value:X8}) failed ({setStatus}).");
                        }
                    }

                    foreach ((uint settingId, byte[] bytes) in binarySettingsToSet)
                    {
                        if (bytes is null || bytes.Length > MaxBinarySettingBytes)
                        {
                            return new NvApiDrsOperationResult(
                                false,
                                -1,
                                $"Binary setting 0x{settingId:X8} exceeds maximum length ({MaxBinarySettingBytes} bytes).");
                        }

                        int setStatus = WriteBinarySetting(session, baseProfile, buffer, settingId, bytes);
                        if (setStatus != NvApiOk)
                        {
                            return new NvApiDrsOperationResult(
                                false,
                                setStatus,
                                $"NvAPI_DRS_SetSetting(binary 0x{settingId:X8}) failed ({setStatus}).");
                        }
                    }

                    foreach ((uint settingId, string strVal) in stringSettingsToSet)
                    {
                        int setStatus = WriteStringSetting(session, baseProfile, buffer, settingId, strVal ?? string.Empty);
                        if (setStatus != NvApiOk)
                        {
                            return new NvApiDrsOperationResult(
                                false,
                                setStatus,
                                $"NvAPI_DRS_SetSetting(string 0x{settingId:X8}) failed ({setStatus}).");
                        }
                    }
                }

                status = _saveSettings!(session);
                if (status != NvApiOk)
                {
                    return new NvApiDrsOperationResult(false, status, $"NvAPI_DRS_SaveSettings failed ({status}).");
                }

                return new NvApiDrsOperationResult(true, NvApiOk, "NVAPI DRS settings saved successfully.");
            }
            catch (Exception ex)
            {
                return new NvApiDrsOperationResult(false, -1, ex.Message);
            }
            finally
            {
                FreeBufferSafe(buffer);
                DestroySessionSafe(session);
            }
        }
    }

    public NvApiDrsProfileSnapshot ReadProfileByApplication(
        string executableName,
        IReadOnlyCollection<uint> settingIdsToQuery)
    {
        ArgumentNullException.ThrowIfNull(settingIdsToQuery);
        string normalizedExe = NormalizeExecutableName(executableName);
        if (string.IsNullOrWhiteSpace(normalizedExe))
        {
            return EmptyProfileSnapshot(-1, "Executable name is empty.");
        }

        lock (_sync)
        {
            string initError = string.Empty;
            if (_disposed || !EnsureLoadedAndInitialized(out _, out initError))
            {
                return EmptyProfileSnapshot(-1, _disposed ? "NVAPI client disposed." : initError);
            }

            if (!HasExtendedReadInterfaces)
            {
                return EmptyProfileSnapshot(-1, "Extended NVAPI DRS profile interfaces are unavailable.");
            }

            nint session = nint.Zero;
            try
            {
                if (!OpenAndLoadSession(out session, out int status, out string err))
                {
                    return EmptyProfileSnapshot(status, err);
                }

                int findStatus = FindProfileByAppName(session, normalizedExe, out nint hProfile);
                if (findStatus == NvApiExecutableNotFound || hProfile == nint.Zero)
                {
                    return EmptyProfileSnapshot(findStatus, string.Empty);
                }

                if (findStatus != NvApiOk)
                {
                    return EmptyProfileSnapshot(findStatus, $"NvAPI_DRS_FindApplicationByName returned {findStatus}.");
                }

                return ReadProfileSnapshotInternal(session, hProfile, settingIdsToQuery);
            }
            catch (Exception ex)
            {
                return EmptyProfileSnapshot(-1, ex.Message);
            }
            finally
            {
                DestroySessionSafe(session);
            }
        }
    }

    public NvApiDrsProfileSnapshot ReadProfileByName(
        string profileName,
        IReadOnlyCollection<uint> settingIdsToQuery)
    {
        ArgumentNullException.ThrowIfNull(settingIdsToQuery);
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return EmptyProfileSnapshot(-1, "Profile name is empty.");
        }

        lock (_sync)
        {
            string initError = string.Empty;
            if (_disposed || !EnsureLoadedAndInitialized(out _, out initError))
            {
                return EmptyProfileSnapshot(-1, _disposed ? "NVAPI client disposed." : initError);
            }

            if (!HasExtendedReadInterfaces)
            {
                return EmptyProfileSnapshot(-1, "Extended NVAPI DRS profile interfaces are unavailable.");
            }

            nint session = nint.Zero;
            try
            {
                if (!OpenAndLoadSession(out session, out int status, out string err))
                {
                    return EmptyProfileSnapshot(status, err);
                }

                int findStatus = FindProfileByNameInternal(session, profileName.Trim(), out nint hProfile);
                if (findStatus == NvApiProfileNotFound || hProfile == nint.Zero)
                {
                    return EmptyProfileSnapshot(findStatus, string.Empty);
                }

                if (findStatus != NvApiOk)
                {
                    return EmptyProfileSnapshot(findStatus, $"NvAPI_DRS_FindProfileByName returned {findStatus}.");
                }

                return ReadProfileSnapshotInternal(session, hProfile, settingIdsToQuery);
            }
            catch (Exception ex)
            {
                return EmptyProfileSnapshot(-1, ex.Message);
            }
            finally
            {
                DestroySessionSafe(session);
            }
        }
    }

    public IReadOnlyDictionary<string, NvApiDrsAppProfileSummary> QueryApplicationProfileSummaries(
        IReadOnlyCollection<string> executableNames,
        IReadOnlyCollection<uint> trackedSettingIds)
    {
        ArgumentNullException.ThrowIfNull(executableNames);
        ArgumentNullException.ThrowIfNull(trackedSettingIds);

        var summaries = new Dictionary<string, NvApiDrsAppProfileSummary>(StringComparer.OrdinalIgnoreCase);
        if (executableNames.Count == 0)
        {
            return summaries;
        }

        lock (_sync)
        {
            if (_disposed || !EnsureLoadedAndInitialized(out _, out _) || !HasExtendedReadInterfaces)
            {
                return summaries;
            }

            nint session = nint.Zero;
            nint profileBuf = nint.Zero;
            try
            {
                if (!OpenAndLoadSession(out session, out _, out _))
                {
                    return summaries;
                }

                profileBuf = AllocZeroedBuffer(NvDrsProfileV1Size);
                var trackedSet = trackedSettingIds.Count > 0 ? new HashSet<uint>(trackedSettingIds) : null;

                foreach (string rawExe in executableNames)
                {
                    string normalizedExe = NormalizeExecutableName(rawExe);
                    if (string.IsNullOrWhiteSpace(normalizedExe) || summaries.ContainsKey(normalizedExe))
                    {
                        continue;
                    }

                    int findStatus = FindProfileByAppName(session, normalizedExe, out nint hProfile);
                    if (findStatus != NvApiOk || hProfile == nint.Zero)
                    {
                        summaries[normalizedExe] = new NvApiDrsAppProfileSummary(
                            normalizedExe,
                            HasProfile: false,
                            ProfileName: string.Empty,
                            IsPredefined: false,
                            HasActiveUserOverrides: false,
                            ActiveUserOverrideCount: 0);
                        continue;
                    }

                    if (!TryGetProfileInfo(session, hProfile, profileBuf, out string profileName, out bool isPredefined, out _, out uint numSettings))
                    {
                        summaries[normalizedExe] = new NvApiDrsAppProfileSummary(
                            normalizedExe,
                            HasProfile: true,
                            ProfileName: string.Empty,
                            IsPredefined: false,
                            HasActiveUserOverrides: false,
                            ActiveUserOverrideCount: 0);
                        continue;
                    }

                    int userOverrideCount = 0;
                    if (numSettings > 0)
                    {
                        List<NvApiDrsProfileSettingValue> profileSettings = EnumerateProfileSettingsBatch(session, hProfile, numSettings);
                        foreach (NvApiDrsProfileSettingValue setting in profileSettings)
                        {
                            if (!setting.IsUserOverride)
                            {
                                continue;
                            }

                            if (trackedSet is null || trackedSet.Contains(setting.SettingId))
                            {
                                userOverrideCount++;
                            }
                        }
                    }

                    summaries[normalizedExe] = new NvApiDrsAppProfileSummary(
                        normalizedExe,
                        HasProfile: true,
                        ProfileName: profileName,
                        IsPredefined: isPredefined,
                        HasActiveUserOverrides: userOverrideCount > 0,
                        ActiveUserOverrideCount: userOverrideCount);
                }

                return summaries;
            }
            catch
            {
                return summaries;
            }
            finally
            {
                FreeBufferSafe(profileBuf);
                DestroySessionSafe(session);
            }
        }
    }

    public IReadOnlyList<string> EnumerateProfileNames(int maxCount = 5000)
    {
        var names = new List<string>();
        if (maxCount <= 0)
        {
            return names;
        }

        lock (_sync)
        {
            if (_disposed || !EnsureLoadedAndInitialized(out _, out _) || _enumProfiles is null || _getProfileInfo is null)
            {
                return names;
            }

            nint session = nint.Zero;
            nint profileBuf = nint.Zero;
            try
            {
                if (!OpenAndLoadSession(out session, out _, out _))
                {
                    return names;
                }

                profileBuf = AllocZeroedBuffer(NvDrsProfileV1Size);

                for (uint i = 0; i < (uint)maxCount; i++)
                {
                    int status = _enumProfiles(session, i, out nint hProfile);
                    if (status == NvApiEndEnumeration || hProfile == nint.Zero)
                    {
                        break;
                    }

                    if (status != NvApiOk)
                    {
                        break;
                    }

                    if (TryGetProfileInfo(session, hProfile, profileBuf, out string profileName, out _, out _, out _) &&
                        !string.IsNullOrWhiteSpace(profileName))
                    {
                        names.Add(profileName);
                    }
                }

                return names;
            }
            catch
            {
                return names;
            }
            finally
            {
                FreeBufferSafe(profileBuf);
                DestroySessionSafe(session);
            }
        }
    }

    public NvApiDrsOperationResult WriteProfileSettings(NvApiDrsProfileWriteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string primaryExe = NormalizeExecutableName(request.ExecutableName);
        if (string.IsNullOrWhiteSpace(primaryExe))
        {
            return new NvApiDrsOperationResult(false, -1, "Executable name is required.");
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return new NvApiDrsOperationResult(false, -1, "NVAPI client has been disposed.");
            }

            if (!EnsureLoadedAndInitialized(out _, out string initError))
            {
                return new NvApiDrsOperationResult(false, -1, initError);
            }

            if (!HasExtendedWriteInterfaces)
            {
                return new NvApiDrsOperationResult(false, -1, "Extended NVAPI DRS write interfaces are unavailable.");
            }

            nint session = nint.Zero;
            nint settingBuf = nint.Zero;
            try
            {
                if (!OpenAndLoadSession(out session, out int status, out string err))
                {
                    return new NvApiDrsOperationResult(false, status, err);
                }

                nint hProfile = nint.Zero;
                int findStatus = FindProfileByAppName(session, primaryExe, out hProfile);

                if ((findStatus != NvApiOk || hProfile == nint.Zero) && !string.IsNullOrWhiteSpace(request.ProfileName))
                {
                    findStatus = FindProfileByNameInternal(session, request.ProfileName.Trim(), out hProfile);
                }

                if (hProfile == nint.Zero)
                {
                    if (!request.CreateProfileIfMissing)
                    {
                        return new NvApiDrsOperationResult(false, NvApiProfileNotFound, $"No DRS profile found for '{primaryExe}'.");
                    }

                    string desiredProfileName = !string.IsNullOrWhiteSpace(request.ProfileName)
                        ? request.ProfileName.Trim()
                        : Path.GetFileNameWithoutExtension(primaryExe);

                    int createStatus = CreateProfileInternal(session, desiredProfileName, out hProfile);
                    if (createStatus == NvApiProfileNameInUse)
                    {
                        int retryFind = FindProfileByNameInternal(session, desiredProfileName, out hProfile);
                        if (retryFind != NvApiOk || hProfile == nint.Zero)
                        {
                            string customName = $"{desiredProfileName} (Custom)";
                            createStatus = CreateProfileInternal(session, customName, out hProfile);
                            if (createStatus != NvApiOk || hProfile == nint.Zero)
                            {
                                return new NvApiDrsOperationResult(false, createStatus, $"NvAPI_DRS_CreateProfile('{customName}') failed ({createStatus}).");
                            }
                        }
                    }
                    else if (createStatus != NvApiOk || hProfile == nint.Zero)
                    {
                        return new NvApiDrsOperationResult(false, createStatus, $"NvAPI_DRS_CreateProfile('{desiredProfileName}') failed ({createStatus}).");
                    }
                }

                var exesToBind = new List<string> { primaryExe };
                foreach (string extraExe in request.AdditionalExecutables)
                {
                    string normalizedExtra = NormalizeExecutableName(extraExe);
                    if (!string.IsNullOrWhiteSpace(normalizedExtra) &&
                        !exesToBind.Contains(normalizedExtra, StringComparer.OrdinalIgnoreCase))
                    {
                        exesToBind.Add(normalizedExtra);
                    }
                }

                foreach (string exe in exesToBind)
                {
                    int appStatus = EnsureApplicationBound(session, hProfile, exe);
                    if (appStatus != NvApiOk)
                    {
                        return new NvApiDrsOperationResult(false, appStatus, $"NvAPI_DRS_CreateApplication('{exe}') failed ({appStatus}).");
                    }
                }

                foreach (uint settingId in request.SettingsToDelete)
                {
                    int delStatus = _deleteProfileSetting!(session, hProfile, settingId);
                    if (delStatus != NvApiOk && delStatus != NvApiSettingNotFound)
                    {
                        return new NvApiDrsOperationResult(
                            false,
                            delStatus,
                            $"NvAPI_DRS_DeleteProfileSetting(0x{settingId:X8}) failed ({delStatus}).");
                    }
                }

                bool hasStringWrites = request.StringSettingsToSet is { Count: > 0 };
                if (request.DwordSettingsToSet.Count > 0 || request.BinarySettingsToSet.Count > 0 || hasStringWrites)
                {
                    settingBuf = AllocZeroedBuffer(NvDrsSettingV1Size);

                    foreach ((uint settingId, uint value) in request.DwordSettingsToSet)
                    {
                        int setStatus = WriteDwordSetting(session, hProfile, settingBuf, settingId, value);
                        if (setStatus != NvApiOk)
                        {
                            return new NvApiDrsOperationResult(
                                false,
                                setStatus,
                                $"NvAPI_DRS_SetSetting(0x{settingId:X8} = 0x{value:X8}) failed ({setStatus}).");
                        }
                    }

                    foreach ((uint settingId, byte[] bytes) in request.BinarySettingsToSet)
                    {
                        if (bytes is null || bytes.Length > MaxBinarySettingBytes)
                        {
                            return new NvApiDrsOperationResult(
                                false,
                                -1,
                                $"Binary setting 0x{settingId:X8} exceeds maximum length ({MaxBinarySettingBytes} bytes).");
                        }

                        int setStatus = WriteBinarySetting(session, hProfile, settingBuf, settingId, bytes);
                        if (setStatus != NvApiOk)
                        {
                            return new NvApiDrsOperationResult(
                                false,
                                setStatus,
                                $"NvAPI_DRS_SetSetting(binary 0x{settingId:X8}) failed ({setStatus}).");
                        }
                    }

                    if (request.StringSettingsToSet is not null)
                    {
                        foreach ((uint settingId, string strVal) in request.StringSettingsToSet)
                        {
                            int setStatus = WriteStringSetting(session, hProfile, settingBuf, settingId, strVal ?? string.Empty);
                            if (setStatus != NvApiOk)
                            {
                                return new NvApiDrsOperationResult(
                                    false,
                                    setStatus,
                                    $"NvAPI_DRS_SetSetting(string 0x{settingId:X8}) failed ({setStatus}).");
                            }
                        }
                    }
                }

                status = _saveSettings!(session);
                if (status != NvApiOk)
                {
                    return new NvApiDrsOperationResult(false, status, $"NvAPI_DRS_SaveSettings failed ({status}).");
                }

                return new NvApiDrsOperationResult(true, NvApiOk, "NVAPI DRS game profile saved successfully.");
            }
            catch (Exception ex)
            {
                return new NvApiDrsOperationResult(false, -1, ex.Message);
            }
            finally
            {
                FreeBufferSafe(settingBuf);
                DestroySessionSafe(session);
            }
        }
    }

    public NvApiDrsOperationResult ResetProfileToGlobal(
        string executableName,
        string? profileName,
        IReadOnlyCollection<uint> settingIdsToDelete)
    {
        ArgumentNullException.ThrowIfNull(settingIdsToDelete);
        string normalizedExe = NormalizeExecutableName(executableName);

        lock (_sync)
        {
            if (_disposed)
            {
                return new NvApiDrsOperationResult(false, -1, "NVAPI client has been disposed.");
            }

            if (!EnsureLoadedAndInitialized(out _, out string initError))
            {
                return new NvApiDrsOperationResult(false, -1, initError);
            }

            if (!HasExtendedWriteInterfaces)
            {
                return new NvApiDrsOperationResult(false, -1, "Extended NVAPI DRS write interfaces are unavailable.");
            }

            nint session = nint.Zero;
            nint profileBuf = nint.Zero;
            try
            {
                if (!OpenAndLoadSession(out session, out int status, out string err))
                {
                    return new NvApiDrsOperationResult(false, status, err);
                }

                nint hProfile = nint.Zero;
                if (!string.IsNullOrWhiteSpace(normalizedExe))
                {
                    FindProfileByAppName(session, normalizedExe, out hProfile);
                }

                if (hProfile == nint.Zero && !string.IsNullOrWhiteSpace(profileName))
                {
                    FindProfileByNameInternal(session, profileName.Trim(), out hProfile);
                }

                if (hProfile == nint.Zero)
                {
                    return new NvApiDrsOperationResult(true, NvApiOk, "No custom DRS profile found; already inheriting global profile.");
                }

                profileBuf = AllocZeroedBuffer(NvDrsProfileV1Size);
                TryGetProfileInfo(session, hProfile, profileBuf, out _, out bool isPredefined, out _, out uint numSettings);

                if (isPredefined)
                {
                    int restoreStatus = _restoreProfileDefault!(session, hProfile);
                    if (restoreStatus != NvApiOk)
                    {
                        foreach (uint id in settingIdsToDelete)
                        {
                            int delStatus = _deleteProfileSetting!(session, hProfile, id);
                            if (delStatus != NvApiOk && delStatus != NvApiSettingNotFound)
                            {
                                return new NvApiDrsOperationResult(false, delStatus, $"NvAPI_DRS_DeleteProfileSetting(0x{id:X8}) failed ({delStatus}).");
                            }
                        }
                    }
                }
                else
                {
                    var idsToRemove = new HashSet<uint>(settingIdsToDelete);
                    if (numSettings > 0)
                    {
                        foreach (NvApiDrsProfileSettingValue setting in EnumerateProfileSettingsBatch(session, hProfile, numSettings))
                        {
                            idsToRemove.Add(setting.SettingId);
                        }
                    }

                    foreach (uint id in idsToRemove)
                    {
                        int delStatus = _deleteProfileSetting!(session, hProfile, id);
                        if (delStatus != NvApiOk && delStatus != NvApiSettingNotFound)
                        {
                            return new NvApiDrsOperationResult(false, delStatus, $"NvAPI_DRS_DeleteProfileSetting(0x{id:X8}) failed ({delStatus}).");
                        }
                    }
                }

                status = _saveSettings!(session);
                if (status != NvApiOk)
                {
                    return new NvApiDrsOperationResult(false, status, $"NvAPI_DRS_SaveSettings failed ({status}).");
                }

                return new NvApiDrsOperationResult(true, NvApiOk, "NVAPI DRS game profile reset to global defaults.");
            }
            catch (Exception ex)
            {
                return new NvApiDrsOperationResult(false, -1, ex.Message);
            }
            finally
            {
                FreeBufferSafe(profileBuf);
                DestroySessionSafe(session);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_initialized && _unload is not null)
            {
                try
                {
                    _unload();
                }
                catch
                {
                    // Ignore unload errors on shutdown.
                }

                _initialized = false;
            }

            if (_libraryHandle != nint.Zero)
            {
                ResetDelegates();
                NativeLibrary.Free(_libraryHandle);
                _libraryHandle = nint.Zero;
            }
        }
    }

    private bool OpenAndLoadSession(out nint session, out int status, out string errorMessage)
    {
        session = nint.Zero;
        status = _createSession!(out session);
        if (status != NvApiOk || session == nint.Zero)
        {
            errorMessage = $"NvAPI_DRS_CreateSession failed ({status}).";
            return false;
        }

        status = _loadSettings!(session);
        if (status != NvApiOk)
        {
            DestroySessionSafe(session);
            session = nint.Zero;
            errorMessage = $"NvAPI_DRS_LoadSettings failed ({status}).";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    private int FindProfileByAppName(nint session, string normalizedExe, out nint hProfile)
    {
        hProfile = nint.Zero;
        nint nameBuf = nint.Zero;
        nint appBuf = nint.Zero;
        try
        {
            nameBuf = AllocUnicodeString(normalizedExe);
            appBuf = AllocZeroedBuffer(NvDrsApplicationV3Size);
            Marshal.WriteInt32(appBuf, OffsetVersion, unchecked((int)NvDrsApplicationVer3));

            return _findApplicationByName!(session, nameBuf, out hProfile, appBuf);
        }
        finally
        {
            FreeBufferSafe(appBuf);
            FreeBufferSafe(nameBuf);
        }
    }

    private int FindProfileByNameInternal(nint session, string profileName, out nint hProfile)
    {
        hProfile = nint.Zero;
        nint nameBuf = nint.Zero;
        try
        {
            nameBuf = AllocUnicodeString(profileName);
            return _findProfileByName!(session, nameBuf, out hProfile);
        }
        finally
        {
            FreeBufferSafe(nameBuf);
        }
    }

    private int CreateProfileInternal(nint session, string profileName, out nint hProfile)
    {
        hProfile = nint.Zero;
        nint profileBuf = nint.Zero;
        try
        {
            profileBuf = AllocZeroedBuffer(NvDrsProfileV1Size);
            Marshal.WriteInt32(profileBuf, OffsetVersion, unchecked((int)NvDrsProfileVer1));
            WriteUtf16Z(profileBuf, OffsetProfileName, profileName);
            Marshal.WriteInt32(profileBuf, OffsetProfileGpuSupport, 0);
            Marshal.WriteInt32(profileBuf, OffsetProfileIsPredefined, 0);

            return _createProfile!(session, profileBuf, out hProfile);
        }
        finally
        {
            FreeBufferSafe(profileBuf);
        }
    }

    private int EnsureApplicationBound(nint session, nint hProfile, string normalizedExe)
    {
        int findStatus = FindProfileByAppName(session, normalizedExe, out nint existingProfile);
        if (findStatus == NvApiOk)
        {
            return existingProfile == hProfile ? NvApiOk : NvApiExecutableAlreadyInUse;
        }

        if (findStatus != NvApiExecutableNotFound)
        {
            return findStatus;
        }

        nint appBuf = nint.Zero;
        try
        {
            appBuf = AllocZeroedBuffer(NvDrsApplicationV3Size);
            Marshal.WriteInt32(appBuf, OffsetVersion, unchecked((int)NvDrsApplicationVer3));
            Marshal.WriteInt32(appBuf, OffsetAppIsPredefined, 0);
            WriteUtf16Z(appBuf, OffsetAppName, normalizedExe);
            WriteUtf16Z(appBuf, OffsetAppFriendlyName, Path.GetFileNameWithoutExtension(normalizedExe));

            int createStatus = _createApplication!(session, hProfile, appBuf);
            if (createStatus == NvApiExecutableAlreadyInUse)
            {
                if (FindProfileByAppName(session, normalizedExe, out nint retryProfile) == NvApiOk &&
                    retryProfile == hProfile)
                {
                    return NvApiOk;
                }
            }

            return createStatus;
        }
        finally
        {
            FreeBufferSafe(appBuf);
        }
    }

    private NvApiDrsProfileSnapshot ReadProfileSnapshotInternal(
        nint session,
        nint hProfile,
        IReadOnlyCollection<uint> settingIdsToQuery)
    {
        nint profileBuf = nint.Zero;
        nint settingBuf = nint.Zero;
        try
        {
            profileBuf = AllocZeroedBuffer(NvDrsProfileV1Size);
            if (!TryGetProfileInfo(session, hProfile, profileBuf, out string profileName, out bool isPredefined, out uint numApps, out uint numSettings))
            {
                return EmptyProfileSnapshot(-1, "NvAPI_DRS_GetProfileInfo failed.");
            }

            IReadOnlyList<string> apps = numApps > 0
                ? EnumerateProfileApplicationsBatch(session, hProfile, numApps)
                : Array.Empty<string>();

            var settings = new Dictionary<uint, NvApiDrsProfileSettingValue>();
            if (numSettings > 0)
            {
                foreach (NvApiDrsProfileSettingValue entry in EnumerateProfileSettingsBatch(session, hProfile, numSettings))
                {
                    settings[entry.SettingId] = entry;
                }
            }

            if (settingIdsToQuery.Count > 0)
            {
                settingBuf = AllocZeroedBuffer(NvDrsSettingV1Size);

                foreach (uint settingId in settingIdsToQuery)
                {
                    if (settings.ContainsKey(settingId))
                    {
                        continue;
                    }

                    ClearBuffer(settingBuf, NvDrsSettingV1Size);
                    Marshal.WriteInt32(settingBuf, OffsetVersion, unchecked((int)NvDrsSettingVer1));

                    int readStatus = _getSetting!(session, hProfile, settingId, settingBuf);
                    if (readStatus == NvApiSettingNotFound)
                    {
                        continue;
                    }

                    if (readStatus != NvApiOk)
                    {
                        continue;
                    }

                    NvApiDrsProfileSettingValue? parsed = ParseSettingFromBuffer(settingBuf, 0, forceCurrentLocation: false);
                    if (parsed is not null)
                    {
                        settings[settingId] = parsed;
                    }
                }
            }

            return new NvApiDrsProfileSnapshot(
                Found: true,
                ProfileName: profileName,
                IsPredefined: isPredefined,
                Applications: apps,
                Settings: settings,
                RawStatus: NvApiOk,
                ErrorMessage: string.Empty);
        }
        finally
        {
            FreeBufferSafe(settingBuf);
            FreeBufferSafe(profileBuf);
        }
    }

    private bool TryGetProfileInfo(
        nint session,
        nint hProfile,
        nint profileBuf,
        out string profileName,
        out bool isPredefined,
        out uint numApps,
        out uint numSettings)
    {
        ClearBuffer(profileBuf, NvDrsProfileV1Size);
        Marshal.WriteInt32(profileBuf, OffsetVersion, unchecked((int)NvDrsProfileVer1));

        int status = _getProfileInfo!(session, hProfile, profileBuf);
        if (status != NvApiOk)
        {
            profileName = string.Empty;
            isPredefined = false;
            numApps = 0;
            numSettings = 0;
            return false;
        }

        profileName = ReadUtf16Z(profileBuf, OffsetProfileName, NvApiUnicodeStringMaxChars);
        isPredefined = Marshal.ReadInt32(profileBuf, OffsetProfileIsPredefined) != 0;
        numApps = unchecked((uint)Marshal.ReadInt32(profileBuf, OffsetProfileNumApps));
        numSettings = unchecked((uint)Marshal.ReadInt32(profileBuf, OffsetProfileNumSettings));
        return true;
    }

    private List<string> EnumerateProfileApplicationsBatch(nint session, nint hProfile, uint numApps)
    {
        var apps = new List<string>();
        uint batchCount = Math.Min(numApps, MaxEnumAppsBatch);
        if (batchCount == 0)
        {
            return apps;
        }

        int totalBytes = checked((int)batchCount * NvDrsApplicationV3Size);
        nint appsBuf = nint.Zero;
        try
        {
            appsBuf = AllocZeroedBuffer(totalBytes);
            for (int i = 0; i < (int)batchCount; i++)
            {
                Marshal.WriteInt32(appsBuf, i * NvDrsApplicationV3Size + OffsetVersion, unchecked((int)NvDrsApplicationVer3));
            }

            uint count = batchCount;
            int status = _enumApplications!(session, hProfile, 0, ref count, appsBuf);
            if (status != NvApiOk && status != NvApiEndEnumeration)
            {
                return apps;
            }

            int returned = (int)Math.Min(count, batchCount);
            for (int i = 0; i < returned; i++)
            {
                string appName = ReadUtf16Z(appsBuf, i * NvDrsApplicationV3Size + OffsetAppName, NvApiUnicodeStringMaxChars);
                if (!string.IsNullOrWhiteSpace(appName))
                {
                    apps.Add(appName);
                }
            }

            return apps;
        }
        finally
        {
            FreeBufferSafe(appsBuf);
        }
    }

    private List<NvApiDrsProfileSettingValue> EnumerateProfileSettingsBatch(nint session, nint hProfile, uint numSettings)
    {
        var list = new List<NvApiDrsProfileSettingValue>();
        uint batchCount = Math.Min(numSettings, MaxEnumSettingsBatch);
        if (batchCount == 0)
        {
            return list;
        }

        int totalBytes = checked((int)batchCount * NvDrsSettingV1Size);
        nint setsBuf = nint.Zero;
        try
        {
            setsBuf = AllocZeroedBuffer(totalBytes);
            for (int i = 0; i < (int)batchCount; i++)
            {
                Marshal.WriteInt32(setsBuf, i * NvDrsSettingV1Size + OffsetVersion, unchecked((int)NvDrsSettingVer1));
            }

            uint count = batchCount;
            int status = _enumSettings!(session, hProfile, 0, ref count, setsBuf);
            if (status != NvApiOk && status != NvApiEndEnumeration)
            {
                return list;
            }

            int returned = (int)Math.Min(count, batchCount);
            for (int i = 0; i < returned; i++)
            {
                NvApiDrsProfileSettingValue? parsed = ParseSettingFromBuffer(
                    setsBuf,
                    i * NvDrsSettingV1Size,
                    forceCurrentLocation: true);
                if (parsed is not null)
                {
                    list.Add(parsed);
                }
            }

            return list;
        }
        finally
        {
            FreeBufferSafe(setsBuf);
        }
    }

    private static NvApiDrsProfileSettingValue? ParseSettingFromBuffer(
        nint buffer,
        int baseOffset,
        bool forceCurrentLocation)
    {
        uint settingType = unchecked((uint)Marshal.ReadInt32(buffer, baseOffset + OffsetSettingType));
        if (settingType != NvDrsDwordType &&
            settingType != NvDrsBinaryType &&
            settingType != NvDrsAnsiStringType &&
            settingType != NvDrsUnicodeStringType)
        {
            return null;
        }

        uint settingId = unchecked((uint)Marshal.ReadInt32(buffer, baseOffset + OffsetSettingId));
        uint rawLocation = unchecked((uint)Marshal.ReadInt32(buffer, baseOffset + OffsetSettingLocation));
        bool isPredefined = Marshal.ReadInt32(buffer, baseOffset + OffsetIsCurrentPredefined) != 0;
        bool isPredefinedValid = Marshal.ReadInt32(buffer, baseOffset + OffsetIsPredefinedValid) != 0;
        string settingName = ReadUtf16Z(buffer, baseOffset + OffsetSettingName, 256);

        NvApiDrsSettingLocation location = forceCurrentLocation
            ? NvApiDrsSettingLocation.CurrentProfile
            : rawLocation switch
            {
                0 => NvApiDrsSettingLocation.CurrentProfile,
                1 => NvApiDrsSettingLocation.GlobalProfile,
                2 => NvApiDrsSettingLocation.BaseProfile,
                3 => NvApiDrsSettingLocation.DefaultProfile,
                _ => NvApiDrsSettingLocation.NotFound
            };

        if (settingType == NvDrsDwordType)
        {
            uint dwordVal = unchecked((uint)Marshal.ReadInt32(buffer, baseOffset + OffsetCurrentDword));
            if (isPredefined && isPredefinedValid && dwordVal == 0)
            {
                uint predefinedVal = unchecked((uint)Marshal.ReadInt32(buffer, baseOffset + OffsetPredefinedDword));
                if (predefinedVal != 0)
                {
                    dwordVal = predefinedVal;
                }
            }

            return new NvApiDrsProfileSettingValue(
                settingId,
                NvApiDrsValueType.Dword,
                location,
                isPredefined,
                dwordVal,
                BinaryValue: null,
                settingName);
        }

        if (settingType == NvDrsUnicodeStringType || settingType == NvDrsAnsiStringType)
        {
            string strVal = settingType == NvDrsUnicodeStringType
                ? ReadUtf16Z(buffer, baseOffset + OffsetCurrentDword, NvApiUnicodeStringMaxChars)
                : ReadAnsiZ(buffer, baseOffset + OffsetCurrentDword, NvApiUnicodeStringMaxBytes);

            if (isPredefined && isPredefinedValid && string.IsNullOrEmpty(strVal))
            {
                strVal = settingType == NvDrsUnicodeStringType
                    ? ReadUtf16Z(buffer, baseOffset + OffsetPredefinedDword, NvApiUnicodeStringMaxChars)
                    : ReadAnsiZ(buffer, baseOffset + OffsetPredefinedDword, NvApiUnicodeStringMaxBytes);
            }

            return new NvApiDrsProfileSettingValue(
                settingId,
                NvApiDrsValueType.UnicodeString,
                location,
                isPredefined,
                DwordValue: 0,
                BinaryValue: null,
                settingName,
                StringValue: strVal);
        }

        int curLen = Marshal.ReadInt32(buffer, baseOffset + OffsetCurrentBinaryLength);
        int dataOffset = baseOffset + OffsetCurrentBinaryData;

        if (isPredefined && isPredefinedValid && curLen == 0)
        {
            int preLen = Marshal.ReadInt32(buffer, baseOffset + OffsetPredefinedBinaryLength);
            if (preLen > 0)
            {
                curLen = preLen;
                dataOffset = baseOffset + OffsetPredefinedBinaryData;
            }
        }

        if (curLen < 0)
        {
            curLen = 0;
        }
        else if (curLen > MaxBinarySettingBytes)
        {
            curLen = MaxBinarySettingBytes;
        }

        byte[] bytes = curLen > 0 ? new byte[curLen] : [];
        if (curLen > 0)
        {
            Marshal.Copy(nint.Add(buffer, dataOffset), bytes, 0, curLen);
        }

        return new NvApiDrsProfileSettingValue(
            settingId,
            NvApiDrsValueType.Binary,
            location,
            isPredefined,
            DwordValue: 0,
            bytes,
            settingName);
    }

    private int WriteDwordSetting(
        nint session,
        nint hProfile,
        nint buffer,
        uint settingId,
        uint value)
    {
        ClearBuffer(buffer, NvDrsSettingV1Size);
        Marshal.WriteInt32(buffer, OffsetVersion, unchecked((int)NvDrsSettingVer1));
        Marshal.WriteInt32(buffer, OffsetSettingId, unchecked((int)settingId));
        Marshal.WriteInt32(buffer, OffsetSettingType, unchecked((int)NvDrsDwordType));
        Marshal.WriteInt32(buffer, OffsetSettingLocation, 0);
        Marshal.WriteInt32(buffer, OffsetIsCurrentPredefined, 0);
        Marshal.WriteInt32(buffer, OffsetIsPredefinedValid, 0);
        Marshal.WriteInt32(buffer, OffsetCurrentDword, unchecked((int)value));
        return _setSetting!(session, hProfile, buffer);
    }

    private int WriteBinarySetting(
        nint session,
        nint hProfile,
        nint buffer,
        uint settingId,
        byte[] value)
    {
        ClearBuffer(buffer, NvDrsSettingV1Size);
        Marshal.WriteInt32(buffer, OffsetVersion, unchecked((int)NvDrsSettingVer1));
        Marshal.WriteInt32(buffer, OffsetSettingId, unchecked((int)settingId));
        Marshal.WriteInt32(buffer, OffsetSettingType, unchecked((int)NvDrsBinaryType));
        Marshal.WriteInt32(buffer, OffsetSettingLocation, 0);
        Marshal.WriteInt32(buffer, OffsetIsCurrentPredefined, 0);
        Marshal.WriteInt32(buffer, OffsetIsPredefinedValid, 0);
        Marshal.WriteInt32(buffer, OffsetCurrentBinaryLength, value.Length);
        if (value.Length > 0)
        {
            Marshal.Copy(value, 0, nint.Add(buffer, OffsetCurrentBinaryData), value.Length);
        }

        return _setSetting!(session, hProfile, buffer);
    }

    private int WriteStringSetting(
        nint session,
        nint hProfile,
        nint buffer,
        uint settingId,
        string value)
    {
        ClearBuffer(buffer, NvDrsSettingV1Size);
        Marshal.WriteInt32(buffer, OffsetVersion, unchecked((int)NvDrsSettingVer1));
        Marshal.WriteInt32(buffer, OffsetSettingId, unchecked((int)settingId));
        Marshal.WriteInt32(buffer, OffsetSettingType, unchecked((int)NvDrsUnicodeStringType));
        Marshal.WriteInt32(buffer, OffsetSettingLocation, 0);
        Marshal.WriteInt32(buffer, OffsetIsCurrentPredefined, 0);
        Marshal.WriteInt32(buffer, OffsetIsPredefinedValid, 0);
        WriteUtf16Z(buffer, OffsetCurrentDword, value);
        return _setSetting!(session, hProfile, buffer);
    }

    private bool EnsureLoadedAndInitialized(out string errorCode, out string errorMessage)
    {
        if (_initialized)
        {
            errorCode = "OK";
            errorMessage = string.Empty;
            return true;
        }

        if (_libraryHandle == nint.Zero)
        {
            string systemDir = Environment.SystemDirectory;
            if (string.IsNullOrWhiteSpace(systemDir) || !Path.IsPathRooted(systemDir))
            {
                errorCode = "DllMissing";
                errorMessage = "System32 directory could not be resolved for nvapi64.dll.";
                return false;
            }

            string sys32Path = Path.Combine(systemDir, "nvapi64.dll");
            if (!NativeLibrary.TryLoad(sys32Path, out _libraryHandle))
            {
                errorCode = "DllMissing";
                errorMessage = "nvapi64.dll was not found in System32.";
                return false;
            }
        }

        if (!NativeLibrary.TryGetExport(_libraryHandle, "nvapi_QueryInterface", out nint queryPtr) ||
            queryPtr == nint.Zero)
        {
            ReleaseLibraryHandle();
            errorCode = "ExportMissing";
            errorMessage = "nvapi_QueryInterface export not found in nvapi64.dll.";
            return false;
        }

        var query = Marshal.GetDelegateForFunctionPointer<NvApiQueryInterfaceDelegate>(queryPtr);

        _initialize = Resolve<NvApiInitializeDelegate>(query, NvApiIdInitialize);
        _unload = Resolve<NvApiUnloadDelegate>(query, NvApiIdUnload);
        _createSession = Resolve<NvApiDrsCreateSessionDelegate>(query, NvApiIdDrsCreateSession);
        _destroySession = Resolve<NvApiDrsDestroySessionDelegate>(query, NvApiIdDrsDestroySession);
        _loadSettings = Resolve<NvApiDrsLoadSettingsDelegate>(query, NvApiIdDrsLoadSettings);
        _saveSettings = Resolve<NvApiDrsSaveSettingsDelegate>(query, NvApiIdDrsSaveSettings);
        _getBaseProfile = Resolve<NvApiDrsGetBaseProfileDelegate>(query, NvApiIdDrsGetBaseProfile);
        _getSetting = Resolve<NvApiDrsGetSettingDelegate>(query, NvApiIdDrsGetSetting);
        _setSetting = Resolve<NvApiDrsSetSettingDelegate>(query, NvApiIdDrsSetSetting);
        _restoreDefaultSetting = Resolve<NvApiDrsRestoreProfileDefaultSettingDelegate>(query, NvApiIdDrsRestoreProfileDefaultSetting);

        // Extended per-game profile entry points (optional on legacy drivers so Base Profile remains available).
        _findApplicationByName = Resolve<NvApiDrsFindApplicationByNameDelegate>(query, NvApiIdDrsFindApplicationByName);
        _findProfileByName = Resolve<NvApiDrsFindProfileByNameDelegate>(query, NvApiIdDrsFindProfileByName);
        _createProfile = Resolve<NvApiDrsCreateProfileDelegate>(query, NvApiIdDrsCreateProfile);
        _createApplication = Resolve<NvApiDrsCreateApplicationDelegate>(query, NvApiIdDrsCreateApplication);
        _deleteProfileSetting = Resolve<NvApiDrsDeleteProfileSettingDelegate>(query, NvApiIdDrsDeleteProfileSetting);
        _restoreProfileDefault = Resolve<NvApiDrsRestoreProfileDefaultDelegate>(query, NvApiIdDrsRestoreProfileDefault);
        _enumProfiles = Resolve<NvApiDrsEnumProfilesDelegate>(query, NvApiIdDrsEnumProfiles);
        _enumApplications = Resolve<NvApiDrsEnumApplicationsDelegate>(query, NvApiIdDrsEnumApplications);
        _getProfileInfo = Resolve<NvApiDrsGetProfileInfoDelegate>(query, NvApiIdDrsGetProfileInfo);
        _enumSettings = Resolve<NvApiDrsEnumSettingsDelegate>(query, NvApiIdDrsEnumSettings);
        _getSettingNameFromId = Resolve<NvApiDrsGetSettingNameFromIdDelegate>(query, NvApiIdDrsGetSettingNameFromId);

        if (_initialize is null ||
            _createSession is null ||
            _destroySession is null ||
            _loadSettings is null ||
            _saveSettings is null ||
            _getBaseProfile is null ||
            _getSetting is null ||
            _setSetting is null ||
            _restoreDefaultSetting is null)
        {
            ReleaseLibraryHandle();
            errorCode = "InterfaceUnsupported";
            errorMessage = "Required NVAPI DRS entry points could not be resolved.";
            return false;
        }

        try
        {
            int initStatus = _initialize();
            if (initStatus != NvApiOk)
            {
                ReleaseLibraryHandle();
                errorCode = $"Init_{initStatus}";
                errorMessage = $"NvAPI_Initialize returned {initStatus}.";
                return false;
            }

            _initialized = true;
            errorCode = "OK";
            errorMessage = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            ReleaseLibraryHandle();
            errorCode = "InitException";
            errorMessage = ex.Message;
            return false;
        }
    }

    private void ReleaseLibraryHandle()
    {
        ResetDelegates();
        if (_libraryHandle != nint.Zero)
        {
            NativeLibrary.Free(_libraryHandle);
            _libraryHandle = nint.Zero;
        }
    }

    private void ResetDelegates()
    {
        // Clear managed delegate wrappers before freeing nvapi64.dll so no stale code pointer remains reachable.
        _initialize = null;
        _unload = null;
        _createSession = null;
        _destroySession = null;
        _loadSettings = null;
        _saveSettings = null;
        _getBaseProfile = null;
        _getSetting = null;
        _setSetting = null;
        _restoreDefaultSetting = null;
        _findApplicationByName = null;
        _findProfileByName = null;
        _createProfile = null;
        _createApplication = null;
        _deleteProfileSetting = null;
        _restoreProfileDefault = null;
        _enumProfiles = null;
        _enumApplications = null;
        _getProfileInfo = null;
        _enumSettings = null;
        _getSettingNameFromId = null;
    }

    private void DestroySessionSafe(nint session)
    {
        if (session != nint.Zero && _destroySession is not null)
        {
            try
            {
                _destroySession(session);
            }
            catch
            {
                // Ignore cleanup error.
            }
        }
    }

    private static unsafe nint AllocZeroedBuffer(int byteCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteCount);
        return (nint)NativeMemory.AllocZeroed((nuint)byteCount);
    }

    private static unsafe void ClearBuffer(nint buffer, int byteCount)
    {
        if (buffer != nint.Zero && byteCount > 0)
        {
            NativeMemory.Clear((void*)buffer, (nuint)byteCount);
        }
    }

    private static unsafe void FreeBufferSafe(nint buffer)
    {
        if (buffer != nint.Zero)
        {
            NativeMemory.Free((void*)buffer);
        }
    }

    private static nint AllocUnicodeString(string value)
    {
        nint ptr = AllocZeroedBuffer(NvApiUnicodeStringMaxBytes);
        WriteUtf16Z(ptr, 0, value);
        return ptr;
    }

    private static string ReadAnsiZ(nint buffer, int offset, int maxBytes)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < maxBytes; i++)
        {
            byte b = Marshal.ReadByte(buffer, offset + i);
            if (b == 0)
            {
                break;
            }

            sb.Append((char)b);
        }

        return sb.ToString();
    }

    private static void WriteUtf16Z(nint buffer, int offset, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            Marshal.WriteInt16(buffer, offset, 0);
            return;
        }

        byte[] bytes = Encoding.Unicode.GetBytes(value);
        int copyLen = Math.Min(bytes.Length, NvApiUnicodeStringMaxBytes - 2);
        copyLen &= ~1;
        if (copyLen > 0)
        {
            Marshal.Copy(bytes, 0, nint.Add(buffer, offset), copyLen);
        }

        Marshal.WriteInt16(buffer, offset + copyLen, 0);
    }

    private static string ReadUtf16Z(nint buffer, int offset, int maxChars)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < maxChars; i++)
        {
            short ch = Marshal.ReadInt16(buffer, offset + (i * 2));
            if (ch == 0)
            {
                break;
            }

            sb.Append((char)ch);
        }

        return sb.ToString();
    }

    private static string NormalizeExecutableName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return raw.Trim().Replace('\\', '/').ToLowerInvariant();
    }

    private static NvApiDrsProfileSnapshot EmptyProfileSnapshot(int status, string error) =>
        new(
            Found: false,
            ProfileName: string.Empty,
            IsPredefined: false,
            Applications: Array.Empty<string>(),
            Settings: new Dictionary<uint, NvApiDrsProfileSettingValue>(),
            RawStatus: status,
            ErrorMessage: error);

    private static TDelegate? Resolve<TDelegate>(NvApiQueryInterfaceDelegate query, uint id) where TDelegate : Delegate
    {
        nint ptr = query(id);
        return ptr == nint.Zero ? null : Marshal.GetDelegateForFunctionPointer<TDelegate>(ptr);
    }

    private static Dictionary<uint, NvApiDrsSettingReadResult> CreateUniformFailure(
        IReadOnlyCollection<uint> settingIds,
        int status,
        string error)
    {
        var dict = new Dictionary<uint, NvApiDrsSettingReadResult>(settingIds.Count);
        foreach (uint id in settingIds)
        {
            dict[id] = new NvApiDrsSettingReadResult(false, false, 0, 0, status, error);
        }

        return dict;
    }
}
