using System.Runtime.InteropServices;
using NvForge.Core.Abstractions;

namespace NvForge.Core.Infrastructure;

/// <summary>
/// Dynamic P/Invoke wrapper over nvml.dll for GPU telemetry, PCIe link health, throttle reasons,
/// and official hardware-bounded power/fan controls.
/// </summary>
public sealed class NativeNvmlClient : INvmlClient
{
    private const int NvmlSuccess = 0;
    private const int NvmlErrorNotSupported = 3;
    private const int NvmlErrorNoPermission = 4;
    private const uint NvmlTemperatureGpu = 0;
    private const uint NvmlTemperatureThresholdShutdown = 0;
    private const uint NvmlTemperatureThresholdSlowdown = 1;
    private const uint NvmlClockGraphics = 0;
    private const uint NvmlClockMem = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    // Exact 68-byte nvmlPciInfo_t layout (nvml.h).
    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlPciInfo
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] BusIdLegacy;
        public uint Domain;
        public uint Bus;
        public uint Device;
        public uint PciDeviceId;
        public uint PciSubSystemId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] BusId;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPciInfoDelegate(nint device, out NvmlPciInfo pci);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitV2Delegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlShutdownDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetHandleByIndexV2Delegate(uint index, out nint device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetUIntMetricDelegate(nint device, out uint value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetTemperatureDelegate(nint device, uint sensorType, out uint temp);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetClockInfoDelegate(nint device, uint clockType, out uint clockMHz);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetUtilizationRatesDelegate(nint device, out NvmlUtilization utilization);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetCurrentClocksThrottleReasonsDelegate(nint device, out ulong reasons);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerConstraintsDelegate(nint device, out uint minLimitMw, out uint maxLimitMw);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetIndexedUIntDelegate(nint device, uint indexOrType, out uint value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceSetUIntDelegate(nint device, uint value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceSetFanSpeedV2Delegate(nint device, uint fanIndex, uint speedPercent);

    private readonly object _sync = new();
    private nint _libraryHandle;
    private string _loadedPath = string.Empty;
    private bool _initialized;
    private bool _disposed;

    private NvmlInitV2Delegate? _init;
    private NvmlShutdownDelegate? _shutdown;
    private NvmlDeviceGetHandleByIndexV2Delegate? _getHandleByIndex;
    private NvmlDeviceGetTemperatureDelegate? _getTemperature;
    private NvmlDeviceGetClockInfoDelegate? _getClockInfo;
    private NvmlDeviceGetUIntMetricDelegate? _getPowerUsage;
    private NvmlDeviceGetUIntMetricDelegate? _getEnforcedPowerLimit;
    private NvmlDeviceGetUIntMetricDelegate? _getFanSpeed;
    private NvmlDeviceGetUIntMetricDelegate? _getCurrPcieGen;
    private NvmlDeviceGetUIntMetricDelegate? _getCurrPcieWidth;
    private NvmlDeviceGetUIntMetricDelegate? _getMaxPcieGen;
    private NvmlDeviceGetUIntMetricDelegate? _getMaxPcieWidth;
    private NvmlDeviceGetCurrentClocksThrottleReasonsDelegate? _getThrottleReasons;
    private NvmlDeviceGetUtilizationRatesDelegate? _getUtilizationRates;
    private NvmlDeviceGetPowerConstraintsDelegate? _getPowerConstraints;
    private NvmlDeviceGetUIntMetricDelegate? _getDefaultPowerLimit;
    private NvmlDeviceGetUIntMetricDelegate? _getPowerManagementLimit;
    private NvmlDeviceGetUIntMetricDelegate? _getNumFans;
    private NvmlDeviceGetIndexedUIntDelegate? _getFanSpeedV2;
    private NvmlDeviceGetIndexedUIntDelegate? _getFanControlPolicyV2;
    private NvmlDeviceGetIndexedUIntDelegate? _getTemperatureThreshold;
    private NvmlDeviceSetUIntDelegate? _setPowerManagementLimit;
    private NvmlDeviceSetFanSpeedV2Delegate? _setFanSpeedV2;
    private NvmlDeviceSetUIntDelegate? _setDefaultFanSpeedV2;
    private NvmlDeviceGetPciInfoDelegate? _getPciInfo;

    public NvmlAvailability ProbeAvailability()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return new NvmlAvailability(false, string.Empty, "NVML client disposed.");
            }

            if (!EnsureInitialized(out string error))
            {
                return new NvmlAvailability(false, _loadedPath, error);
            }

            return new NvmlAvailability(true, _loadedPath, string.Empty);
        }
    }

    public NvmlRawGpuSample ReadPrimaryGpuSample(uint deviceIndex = 0)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return Failure("NVML client disposed.");
            }

            if (!EnsureInitialized(out string initError))
            {
                return Failure(initError);
            }

            try
            {
                int handleStatus = _getHandleByIndex!(deviceIndex, out nint device);
                if (handleStatus != NvmlSuccess || device == nint.Zero)
                {
                    return Failure($"nvmlDeviceGetHandleByIndex_v2({deviceIndex}) returned {handleStatus}.");
                }

                uint? temp = _getTemperature is not null && _getTemperature(device, NvmlTemperatureGpu, out uint t) == NvmlSuccess
                    ? t
                    : null;

                uint? gpuUtil = null;
                uint? memUtil = null;
                if (_getUtilizationRates is not null && _getUtilizationRates(device, out NvmlUtilization util) == NvmlSuccess)
                {
                    gpuUtil = util.Gpu;
                    memUtil = util.Memory;
                }

                uint? gfxClock = _getClockInfo is not null && _getClockInfo(device, NvmlClockGraphics, out uint gc) == NvmlSuccess
                    ? gc
                    : null;

                uint? memClock = _getClockInfo is not null && _getClockInfo(device, NvmlClockMem, out uint mc) == NvmlSuccess
                    ? mc
                    : null;

                uint? powerMw = ReadOptionalUInt(_getPowerUsage, device);
                uint? powerLimitMw = ReadOptionalUInt(_getEnforcedPowerLimit, device);
                uint? fanPercent = ReadOptionalUInt(_getFanSpeed, device);
                uint? currGen = ReadOptionalUInt(_getCurrPcieGen, device);
                uint? currWidth = ReadOptionalUInt(_getCurrPcieWidth, device);
                uint? maxGen = ReadOptionalUInt(_getMaxPcieGen, device);
                uint? maxWidth = ReadOptionalUInt(_getMaxPcieWidth, device);

                ulong? throttle = _getThrottleReasons is not null && _getThrottleReasons(device, out ulong mask) == NvmlSuccess
                    ? mask
                    : null;

                return new NvmlRawGpuSample(
                    Succeeded: true,
                    ErrorMessage: string.Empty,
                    TemperatureC: temp,
                    GpuUtilizationPercent: gpuUtil,
                    MemoryUtilizationPercent: memUtil,
                    GraphicsClockMHz: gfxClock,
                    MemoryClockMHz: memClock,
                    PowerUsageMilliwatts: powerMw,
                    PowerLimitMilliwatts: powerLimitMw,
                    FanSpeedPercent: fanPercent,
                    CurrentPcieGen: currGen,
                    CurrentPcieWidth: currWidth,
                    MaxPcieGen: maxGen,
                    MaxPcieWidth: maxWidth,
                    ThrottleReasonsBitmask: throttle);
            }
            catch (Exception ex)
            {
                return Failure(ex.Message);
            }
        }
    }

    public NvmlRawTuningCapabilities ReadTuningCapabilities(uint deviceIndex = 0)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return TuningFailure("NVML client disposed.");
            }

            if (!EnsureInitialized(out string initError))
            {
                return TuningFailure(initError);
            }

            try
            {
                int handleStatus = _getHandleByIndex!(deviceIndex, out nint device);
                if (handleStatus != NvmlSuccess || device == nint.Zero)
                {
                    return TuningFailure($"nvmlDeviceGetHandleByIndex_v2({deviceIndex}) returned {handleStatus}.");
                }

                uint? currentLimitMw = ReadOptionalUInt(_getPowerManagementLimit, device)
                    ?? ReadOptionalUInt(_getEnforcedPowerLimit, device);
                uint? defaultLimitMw = ReadOptionalUInt(_getDefaultPowerLimit, device);

                uint? minLimitMw = null;
                uint? maxLimitMw = null;
                if (_getPowerConstraints is not null &&
                    _getPowerConstraints(device, out uint minVal, out uint maxVal) == NvmlSuccess)
                {
                    minLimitMw = minVal;
                    maxLimitMw = maxVal;
                }

                uint? fanCount = ReadOptionalUInt(_getNumFans, device);
                uint? temp = _getTemperature is not null && _getTemperature(device, NvmlTemperatureGpu, out uint t) == NvmlSuccess
                    ? t
                    : null;

                uint? fanPercent = ReadOptionalUInt(_getFanSpeed, device);
                if (!fanPercent.HasValue && _getFanSpeedV2 is not null &&
                    _getFanSpeedV2(device, 0, out uint f2) == NvmlSuccess)
                {
                    fanPercent = f2;
                }

                NvmlFanControlPolicy? policy = null;
                if (_getFanControlPolicyV2 is not null)
                {
                    uint fansToInspect = fanCount is > 0 ? fanCount.Value : 1;
                    bool sawAuto = false;
                    bool sawManual = false;
                    for (uint fi = 0; fi < fansToInspect; fi++)
                    {
                        if (_getFanControlPolicyV2(device, fi, out uint policyRaw) == NvmlSuccess)
                        {
                            if (policyRaw == 1)
                            {
                                sawManual = true;
                                break;
                            }

                            if (policyRaw == 0)
                            {
                                sawAuto = true;
                            }
                        }
                    }

                    policy = sawManual
                        ? NvmlFanControlPolicy.Manual
                        : sawAuto
                            ? NvmlFanControlPolicy.Auto
                            : NvmlFanControlPolicy.Unknown;
                }

                uint? slowdownTemp = ReadOptionalIndexedUInt(_getTemperatureThreshold, device, NvmlTemperatureThresholdSlowdown);
                uint? shutdownTemp = ReadOptionalIndexedUInt(_getTemperatureThreshold, device, NvmlTemperatureThresholdShutdown);
                string? pciDeviceId = ReadOptionalPciDeviceId(_getPciInfo, device);

                return new NvmlRawTuningCapabilities(
                    Succeeded: true,
                    ErrorMessage: string.Empty,
                    CurrentPowerLimitMilliwatts: currentLimitMw,
                    DefaultPowerLimitMilliwatts: defaultLimitMw,
                    MinPowerLimitMilliwatts: minLimitMw,
                    MaxPowerLimitMilliwatts: maxLimitMw,
                    FanCount: fanCount,
                    CurrentTemperatureC: temp,
                    CurrentFanSpeedPercent: fanPercent,
                    FanControlPolicy: policy,
                    SlowdownTemperatureThresholdC: slowdownTemp,
                    ShutdownTemperatureThresholdC: shutdownTemp,
                    HasSetPowerLimitExport: _setPowerManagementLimit is not null,
                    HasSetFanSpeedExport: _setFanSpeedV2 is not null,
                    HasSetDefaultFanSpeedExport: _setDefaultFanSpeedV2 is not null,
                    PciDeviceId: pciDeviceId);
            }
            catch (Exception ex)
            {
                return TuningFailure(ex.Message);
            }
        }
    }

    public NvmlWriteResult SetPowerManagementLimit(uint limitMilliwatts, uint deviceIndex = 0)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return WriteFailure(-1, false, false, "NVML client disposed.");
            }

            if (!EnsureInitialized(out string initError))
            {
                return WriteFailure(-1, false, false, initError);
            }

            if (_setPowerManagementLimit is null)
            {
                return WriteFailure(NvmlErrorNotSupported, true, false, "nvmlDeviceSetPowerManagementLimit export is unavailable.");
            }

            try
            {
                int handleStatus = _getHandleByIndex!(deviceIndex, out nint device);
                if (handleStatus != NvmlSuccess || device == nint.Zero)
                {
                    return MapWriteStatus(handleStatus, $"nvmlDeviceGetHandleByIndex_v2({deviceIndex})");
                }

                int status = _setPowerManagementLimit(device, limitMilliwatts);
                return MapWriteStatus(status, $"nvmlDeviceSetPowerManagementLimit({limitMilliwatts} mW)");
            }
            catch (Exception ex)
            {
                return WriteFailure(-1, false, false, ex.Message);
            }
        }
    }

    public NvmlWriteResult SetFanSpeedPercent(uint fanIndex, uint speedPercent, uint deviceIndex = 0)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return WriteFailure(-1, false, false, "NVML client disposed.");
            }

            if (!EnsureInitialized(out string initError))
            {
                return WriteFailure(-1, false, false, initError);
            }

            if (_setFanSpeedV2 is null)
            {
                return WriteFailure(NvmlErrorNotSupported, true, false, "nvmlDeviceSetFanSpeed_v2 export is unavailable.");
            }

            try
            {
                int handleStatus = _getHandleByIndex!(deviceIndex, out nint device);
                if (handleStatus != NvmlSuccess || device == nint.Zero)
                {
                    return MapWriteStatus(handleStatus, $"nvmlDeviceGetHandleByIndex_v2({deviceIndex})");
                }

                int status = _setFanSpeedV2(device, fanIndex, speedPercent);
                return MapWriteStatus(status, $"nvmlDeviceSetFanSpeed_v2(fan={fanIndex}, speed={speedPercent}%)");
            }
            catch (Exception ex)
            {
                return WriteFailure(-1, false, false, ex.Message);
            }
        }
    }

    public NvmlWriteResult SetDefaultFanSpeed(uint fanIndex, uint deviceIndex = 0)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return WriteFailure(-1, false, false, "NVML client disposed.");
            }

            if (!EnsureInitialized(out string initError))
            {
                return WriteFailure(-1, false, false, initError);
            }

            if (_setDefaultFanSpeedV2 is null)
            {
                return WriteFailure(NvmlErrorNotSupported, true, false, "nvmlDeviceSetDefaultFanSpeed_v2 export is unavailable.");
            }

            try
            {
                int handleStatus = _getHandleByIndex!(deviceIndex, out nint device);
                if (handleStatus != NvmlSuccess || device == nint.Zero)
                {
                    return MapWriteStatus(handleStatus, $"nvmlDeviceGetHandleByIndex_v2({deviceIndex})");
                }

                int status = _setDefaultFanSpeedV2(device, fanIndex);
                return MapWriteStatus(status, $"nvmlDeviceSetDefaultFanSpeed_v2(fan={fanIndex})");
            }
            catch (Exception ex)
            {
                return WriteFailure(-1, false, false, ex.Message);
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

            if (_initialized && _shutdown is not null)
            {
                try
                {
                    _shutdown();
                }
                catch
                {
                    // Ignore NVML shutdown errors on exit.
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

    private bool EnsureInitialized(out string errorMessage)
    {
        if (_initialized)
        {
            errorMessage = string.Empty;
            return true;
        }

        if (_libraryHandle == nint.Zero && !TryLoadNvmlLibrary(out _libraryHandle, out _loadedPath))
        {
            errorMessage = "nvml.dll was not found in System32 or NVIDIA NVSMI directories.";
            return false;
        }

        _init = ResolveExport<NvmlInitV2Delegate>("nvmlInit_v2");
        _shutdown = ResolveExport<NvmlShutdownDelegate>("nvmlShutdown");
        _getHandleByIndex = ResolveExport<NvmlDeviceGetHandleByIndexV2Delegate>("nvmlDeviceGetHandleByIndex_v2");
        _getTemperature = ResolveExport<NvmlDeviceGetTemperatureDelegate>("nvmlDeviceGetTemperature");
        _getClockInfo = ResolveExport<NvmlDeviceGetClockInfoDelegate>("nvmlDeviceGetClockInfo");
        _getPowerUsage = ResolveExport<NvmlDeviceGetUIntMetricDelegate>("nvmlDeviceGetPowerUsage");
        _getEnforcedPowerLimit = ResolveExport<NvmlDeviceGetUIntMetricDelegate>("nvmlDeviceGetEnforcedPowerLimit");
        _getFanSpeed = ResolveExport<NvmlDeviceGetUIntMetricDelegate>("nvmlDeviceGetFanSpeed");
        _getCurrPcieGen = ResolveExport<NvmlDeviceGetUIntMetricDelegate>("nvmlDeviceGetCurrPcieLinkGeneration");
        _getCurrPcieWidth = ResolveExport<NvmlDeviceGetUIntMetricDelegate>("nvmlDeviceGetCurrPcieLinkWidth");
        _getMaxPcieGen = ResolveExport<NvmlDeviceGetUIntMetricDelegate>("nvmlDeviceGetMaxPcieLinkGeneration");
        _getMaxPcieWidth = ResolveExport<NvmlDeviceGetUIntMetricDelegate>("nvmlDeviceGetMaxPcieLinkWidth");
        _getThrottleReasons = ResolveExport<NvmlDeviceGetCurrentClocksThrottleReasonsDelegate>("nvmlDeviceGetCurrentClocksThrottleReasons");
        _getUtilizationRates = ResolveExport<NvmlDeviceGetUtilizationRatesDelegate>("nvmlDeviceGetUtilizationRates");
        _getPowerConstraints = ResolveExport<NvmlDeviceGetPowerConstraintsDelegate>("nvmlDeviceGetPowerManagementLimitConstraints");
        _getDefaultPowerLimit = ResolveExport<NvmlDeviceGetUIntMetricDelegate>("nvmlDeviceGetPowerManagementDefaultLimit");
        _getPowerManagementLimit = ResolveExport<NvmlDeviceGetUIntMetricDelegate>("nvmlDeviceGetPowerManagementLimit");
        _getNumFans = ResolveExport<NvmlDeviceGetUIntMetricDelegate>("nvmlDeviceGetNumFans");
        _getFanSpeedV2 = ResolveExport<NvmlDeviceGetIndexedUIntDelegate>("nvmlDeviceGetFanSpeed_v2");
        _getFanControlPolicyV2 = ResolveExport<NvmlDeviceGetIndexedUIntDelegate>("nvmlDeviceGetFanControlPolicy_v2");
        _getTemperatureThreshold = ResolveExport<NvmlDeviceGetIndexedUIntDelegate>("nvmlDeviceGetTemperatureThreshold");
        _setPowerManagementLimit = ResolveExport<NvmlDeviceSetUIntDelegate>("nvmlDeviceSetPowerManagementLimit");
        _setFanSpeedV2 = ResolveExport<NvmlDeviceSetFanSpeedV2Delegate>("nvmlDeviceSetFanSpeed_v2");
        _setDefaultFanSpeedV2 = ResolveExport<NvmlDeviceSetUIntDelegate>("nvmlDeviceSetDefaultFanSpeed_v2");
        _getPciInfo = ResolveExport<NvmlDeviceGetPciInfoDelegate>("nvmlDeviceGetPciInfo_v3")
            ?? ResolveExport<NvmlDeviceGetPciInfoDelegate>("nvmlDeviceGetPciInfo_v2");

        if (_init is null || _shutdown is null || _getHandleByIndex is null)
        {
            ReleaseLibraryHandle();
            errorMessage = "Core NVML exports (nvmlInit_v2, nvmlShutdown, nvmlDeviceGetHandleByIndex_v2) could not be resolved.";
            return false;
        }

        try
        {
            int status = _init();
            if (status != NvmlSuccess)
            {
                ReleaseLibraryHandle();
                errorMessage = $"nvmlInit_v2 returned status {status}.";
                return false;
            }

            _initialized = true;
            errorMessage = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            ReleaseLibraryHandle();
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

        _loadedPath = string.Empty;
    }

    private void ResetDelegates()
    {
        // Clear managed delegate wrappers before freeing nvml.dll so no stale code pointer remains reachable.
        _init = null;
        _shutdown = null;
        _getHandleByIndex = null;
        _getTemperature = null;
        _getClockInfo = null;
        _getPowerUsage = null;
        _getEnforcedPowerLimit = null;
        _getFanSpeed = null;
        _getCurrPcieGen = null;
        _getCurrPcieWidth = null;
        _getMaxPcieGen = null;
        _getMaxPcieWidth = null;
        _getThrottleReasons = null;
        _getUtilizationRates = null;
        _getPowerConstraints = null;
        _getDefaultPowerLimit = null;
        _getPowerManagementLimit = null;
        _getNumFans = null;
        _getFanSpeedV2 = null;
        _getFanControlPolicyV2 = null;
        _getTemperatureThreshold = null;
        _setPowerManagementLimit = null;
        _setFanSpeedV2 = null;
        _setDefaultFanSpeedV2 = null;
        _getPciInfo = null;
    }

    private static string? ReadOptionalPciDeviceId(NvmlDeviceGetPciInfoDelegate? fn, nint device)
    {
        if (fn is null)
        {
            return null;
        }

        if (fn(device, out NvmlPciInfo pci) != NvmlSuccess || pci.PciDeviceId == 0)
        {
            return null;
        }

        uint vendorId = pci.PciDeviceId & 0xFFFFu;
        uint deviceId = (pci.PciDeviceId >> 16) & 0xFFFFu;
        return pci.PciSubSystemId != 0
            ? $"{vendorId:X4}:{deviceId:X4}:{pci.PciSubSystemId:X8}"
            : $"{vendorId:X4}:{deviceId:X4}";
    }

    private static bool TryLoadNvmlLibrary(out nint handle, out string loadedPath)
    {
        var candidates = new List<string>(2);
        string systemDir = Environment.SystemDirectory;
        if (!string.IsNullOrWhiteSpace(systemDir) && Path.IsPathRooted(systemDir))
        {
            candidates.Add(Path.Combine(systemDir, "nvml.dll"));
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles) && Path.IsPathRooted(programFiles))
        {
            candidates.Add(Path.Combine(programFiles, "NVIDIA Corporation", "NVSMI", "nvml.dll"));
        }

        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out handle))
            {
                loadedPath = candidate;
                return true;
            }
        }

        handle = nint.Zero;
        loadedPath = string.Empty;
        return false;
    }

    private TDelegate? ResolveExport<TDelegate>(string exportName) where TDelegate : Delegate
    {
        if (!NativeLibrary.TryGetExport(_libraryHandle, exportName, out nint ptr) || ptr == nint.Zero)
        {
            return null;
        }

        return Marshal.GetDelegateForFunctionPointer<TDelegate>(ptr);
    }

    private static uint? ReadOptionalUInt(NvmlDeviceGetUIntMetricDelegate? fn, nint device)
    {
        if (fn is null)
        {
            return null;
        }

        return fn(device, out uint value) == NvmlSuccess ? value : null;
    }

    private static uint? ReadOptionalIndexedUInt(NvmlDeviceGetIndexedUIntDelegate? fn, nint device, uint arg)
    {
        if (fn is null)
        {
            return null;
        }

        return fn(device, arg, out uint value) == NvmlSuccess ? value : null;
    }

    private static NvmlWriteResult MapWriteStatus(int status, string operation)
    {
        if (status == NvmlSuccess)
        {
            return new NvmlWriteResult(true, status, false, false, string.Empty);
        }

        bool notSupported = status == NvmlErrorNotSupported;
        bool noPermission = status == NvmlErrorNoPermission;
        return new NvmlWriteResult(false, status, notSupported, noPermission, $"{operation} returned NVML status {status}.");
    }

    private static NvmlWriteResult WriteFailure(int status, bool notSupported, bool noPermission, string message) =>
        new(false, status, notSupported, noPermission, message);

    private static NvmlRawTuningCapabilities TuningFailure(string message) =>
        new(false, message, null, null, null, null, null, null, null, null, null, null, false, false, false);

    private static NvmlRawGpuSample Failure(string message) =>
        new(false, message, null, null, null, null, null, null, null, null, null, null, null, null, null);
}
