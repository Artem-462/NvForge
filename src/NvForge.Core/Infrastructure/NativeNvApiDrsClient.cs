using System.Runtime.InteropServices;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Defensive P/Invoke wrapper over nvapi64.dll using nvapi_QueryInterface for Driver Settings (DRS) Base Profile management.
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

    private const int NvApiOk = 0;
    private const int NvApiSettingNotFound = -160; // NVAPI_SETTING_NOT_FOUND
    private const uint NvDrsDwordType = 0;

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

    private const int OffsetVersion = 0;
    private const int OffsetSettingId = 4100;
    private const int OffsetSettingType = 4104;
    private const int OffsetIsCurrentPredefined = 4112;
    private const int OffsetPredefinedDword = 4120;
    private const int OffsetCurrentDword = 8220;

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

    private readonly object _sync = new();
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
                if (session != nint.Zero && _destroySession is not null)
                {
                    try
                    {
                        _destroySession(session);
                    }
                    catch
                    {
                        // Ignore cleanup error during probe.
                    }
                }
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

                buffer = Marshal.AllocHGlobal(NvDrsSettingV1Size);
                byte[] zeroBytes = new byte[NvDrsSettingV1Size];

                foreach (uint settingId in settingIds)
                {
                    Marshal.Copy(zeroBytes, 0, buffer, NvDrsSettingV1Size);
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
                if (buffer != nint.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                }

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
        }
    }

    public NvApiDrsOperationResult WriteBaseProfileDwordSettings(
        IReadOnlyDictionary<uint, uint> settingsToSet,
        IReadOnlyCollection<uint> settingsToRestoreDefault)
    {
        ArgumentNullException.ThrowIfNull(settingsToSet);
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

                if (settingsToSet.Count > 0)
                {
                    buffer = Marshal.AllocHGlobal(NvDrsSettingV1Size);
                    byte[] zeroBytes = new byte[NvDrsSettingV1Size];

                    foreach ((uint settingId, uint value) in settingsToSet)
                    {
                        Marshal.Copy(zeroBytes, 0, buffer, NvDrsSettingV1Size);
                        Marshal.WriteInt32(buffer, OffsetVersion, unchecked((int)NvDrsSettingVer1));
                        Marshal.WriteInt32(buffer, OffsetSettingId, unchecked((int)settingId));
                        Marshal.WriteInt32(buffer, OffsetSettingType, unchecked((int)NvDrsDwordType));
                        Marshal.WriteInt32(buffer, OffsetPredefinedDword, unchecked((int)value));
                        Marshal.WriteInt32(buffer, OffsetCurrentDword, unchecked((int)value));

                        int setStatus = _setSetting!(session, baseProfile, buffer);
                        if (setStatus != NvApiOk)
                        {
                            return new NvApiDrsOperationResult(
                                false,
                                setStatus,
                                $"NvAPI_DRS_SetSetting(0x{settingId:X8} = 0x{value:X8}) failed ({setStatus}).");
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
                if (buffer != nint.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                }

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
                NativeLibrary.Free(_libraryHandle);
                _libraryHandle = nint.Zero;
            }
        }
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
            string sys32Path = Path.Combine(Environment.SystemDirectory, "nvapi64.dll");
            if (!NativeLibrary.TryLoad(sys32Path, out _libraryHandle) &&
                !NativeLibrary.TryLoad("nvapi64.dll", out _libraryHandle))
            {
                errorCode = "DllMissing";
                errorMessage = "nvapi64.dll was not found on this system.";
                return false;
            }
        }

        if (!NativeLibrary.TryGetExport(_libraryHandle, "nvapi_QueryInterface", out nint queryPtr) ||
            queryPtr == nint.Zero)
        {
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
            errorCode = "InterfaceUnsupported";
            errorMessage = "Required NVAPI DRS entry points could not be resolved.";
            return false;
        }

        try
        {
            int initStatus = _initialize();
            if (initStatus != NvApiOk)
            {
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
            errorCode = "InitException";
            errorMessage = ex.Message;
            return false;
        }
    }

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
