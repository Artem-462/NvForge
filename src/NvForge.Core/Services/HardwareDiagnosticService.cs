using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using NvForge.Core.Logging;
using NvForge.Core.Models;

namespace NvForge.Core.Services;

/// <summary>
/// Performs strictly read-only hardware and Windows readiness diagnostics via WMI, DXGI, and HKLM registry queries.
/// </summary>
public sealed partial class HardwareDiagnosticService : IHardwareDiagnosticService
{
    private const uint NvidiaVendorId = 0x10DE;
    private const ulong ResizableBarThresholdBytes = 512UL * 1024 * 1024;
    private const string DisplayClassRegistryPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string WindowsCurrentVersionPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const string GraphicsDriversRegistryPath = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";

    private readonly IDiagnosticLogger _logger;
    private readonly string _appVersion;

    public HardwareDiagnosticService(IDiagnosticLogger logger, string? appVersion = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _appVersion = string.IsNullOrWhiteSpace(appVersion) ? AppVersionInfo.Current : appVersion.Trim();
    }

    public Task<SystemDiagnosticReport> CollectDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() => CollectDiagnosticsInternal(cancellationToken), cancellationToken);
    }

    private SystemDiagnosticReport CollectDiagnosticsInternal(CancellationToken cancellationToken)
    {
        _logger.LogInfo("Diagnostics", "Starting read-only hardware and Windows diagnostics scan...");

        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<DxgiAdapterRecord> dxgiAdapters = ProbeDxgiAdapters();

        cancellationToken.ThrowIfCancellationRequested();
        List<WmiVideoControllerRecord> wmiControllers = QueryWmiVideoControllers(cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        Dictionary<string, ulong> registryVramMap = ReadRegistryVramMap();

        (GpuInfo primaryGpu, List<SecondaryAdapterInfo> otherAdapters) =
            ResolveAdapters(dxgiAdapters, wmiControllers, registryVramMap);

        cancellationToken.ThrowIfCancellationRequested();
        WindowsSystemInfo windowsInfo = ReadWindowsSystemInfo();

        cancellationToken.ThrowIfCancellationRequested();
        FeatureReadinessInfo features = CheckFeatureReadiness(primaryGpu, windowsInfo, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        DriverBranchRecommendation recommendation = DriverBranchAdvisor.Advise(primaryGpu, windowsInfo);
        _logger.LogInfo(
            "Advisor",
            $"Recommended driver branch: {recommendation.RecommendedBranch} ({recommendation.BranchFlavor}).");

        _logger.LogInfo("Diagnostics", "Diagnostics scan completed.");

        return new SystemDiagnosticReport
        {
            CollectedAtUtc = DateTime.UtcNow,
            AppVersion = _appVersion,
            PrimaryGpu = primaryGpu,
            OtherAdapters = otherAdapters,
            Windows = windowsInfo,
            Features = features,
            DriverRecommendation = recommendation
        };
    }

    private IReadOnlyList<DxgiAdapterRecord> ProbeDxgiAdapters()
    {
        _logger.LogInfo("GPU", "Probing display adapters via DXGI (read-only)...");
        IReadOnlyList<DxgiAdapterRecord> adapters = DxgiAdapterProbe.EnumerateHardwareAdapters();
        _logger.LogInfo("GPU", $"DXGI enumerated {adapters.Count} hardware display adapter(s).");
        return adapters;
    }

    private List<WmiVideoControllerRecord> QueryWmiVideoControllers(CancellationToken cancellationToken)
    {
        var results = new List<WmiVideoControllerRecord>();
        _logger.LogInfo("GPU", "Querying WMI Win32_VideoController (read-only)...");

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, AdapterRAM, DriverVersion, DriverDate, PNPDeviceID, Status FROM Win32_VideoController");
            searcher.Options.Timeout = TimeSpan.FromSeconds(10);

            using ManagementObjectCollection collection = searcher.Get();
            foreach (ManagementBaseObject obj in collection)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (obj)
                {
                    string name = obj["Name"]?.ToString()?.Trim() ?? "Unknown Adapter";
                    string rawDriverVersion = obj["DriverVersion"]?.ToString()?.Trim() ?? string.Empty;
                    string rawDriverDate = obj["DriverDate"]?.ToString()?.Trim() ?? string.Empty;
                    string pnpDeviceId = obj["PNPDeviceID"]?.ToString()?.Trim() ?? string.Empty;
                    string status = obj["Status"]?.ToString()?.Trim() ?? "Unknown";

                    ulong adapterRam = 0;
                    if (obj["AdapterRAM"] is not null && ulong.TryParse(obj["AdapterRAM"].ToString(), out ulong parsedRam))
                    {
                        adapterRam = parsedRam;
                    }

                    (uint? vendorId, uint? deviceId) = ParsePciIdsFromPnpId(pnpDeviceId);

                    results.Add(new WmiVideoControllerRecord(
                        name,
                        adapterRam,
                        rawDriverVersion,
                        rawDriverDate,
                        pnpDeviceId,
                        status,
                        vendorId,
                        deviceId));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("GPU", $"WMI Win32_VideoController query failed: {ex.Message}");
        }

        _logger.LogInfo("GPU", $"WMI returned {results.Count} video controller record(s).");
        return results;
    }

    private Dictionary<string, ulong> ReadRegistryVramMap()
    {
        var map = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        _logger.LogInfo("GPU", $@"Reading display class VRAM metadata from HKLM\{DisplayClassRegistryPath} (read-only)...");

        try
        {
            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(DisplayClassRegistryPath, writable: false);
            if (classKey is null)
            {
                return map;
            }

            foreach (string subKeyName in classKey.GetSubKeyNames())
            {
                if (subKeyName.Length != 4 || !char.IsDigit(subKeyName[0]))
                {
                    continue;
                }

                using RegistryKey? subKey = classKey.OpenSubKey(subKeyName, writable: false);
                if (subKey is null)
                {
                    continue;
                }

                string? driverDesc = subKey.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(driverDesc))
                {
                    continue;
                }

                object? qwMemorySize = subKey.GetValue("HardwareInformation.qwMemorySize");
                if (TryConvertToUInt64(qwMemorySize, out ulong memoryBytes) && memoryBytes > 0)
                {
                    map[driverDesc.Trim()] = memoryBytes;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("GPU", $"Unable to inspect display class registry metadata: {ex.Message}");
        }

        return map;
    }

    private (GpuInfo PrimaryGpu, List<SecondaryAdapterInfo> OtherAdapters) ResolveAdapters(
        IReadOnlyList<DxgiAdapterRecord> dxgiAdapters,
        List<WmiVideoControllerRecord> wmiControllers,
        Dictionary<string, ulong> registryVramMap)
    {
        var allResolved = new List<GpuInfo>();

        foreach (WmiVideoControllerRecord wmi in wmiControllers)
        {
            DxgiAdapterRecord? matchingDxgi = FindMatchingDxgiAdapter(wmi, dxgiAdapters);

            uint? vendorId = matchingDxgi?.VendorId ?? wmi.VendorId;
            uint? deviceId = matchingDxgi?.DeviceId ?? wmi.DeviceId;
            uint? subSysId = matchingDxgi?.SubSystemId;

            bool isNvidia = vendorId == NvidiaVendorId ||
                            wmi.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                            wmi.PnpDeviceId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase);

            ulong vramBytes = 0;
            if (matchingDxgi is { DedicatedVideoMemory: > 0 })
            {
                vramBytes = matchingDxgi.DedicatedVideoMemory;
            }
            else if (registryVramMap.TryGetValue(wmi.Name, out ulong regBytes) && regBytes > 0)
            {
                vramBytes = regBytes;
            }
            else if (wmi.AdapterRam > 0)
            {
                vramBytes = wmi.AdapterRam;
            }

            string vendorHex = vendorId.HasValue ? $"{vendorId.Value:X4}" : "N/A";
            string deviceHex = deviceId.HasValue ? $"{deviceId.Value:X4}" : "N/A";
            string pciDisplay = vendorId.HasValue && deviceId.HasValue ? $"{vendorHex}:{deviceHex}" : "N/A";

            GpuArchitecture architecture = isNvidia
                ? GpuArchitectureClassifier.Classify(deviceId, wmi.Name)
                : GpuArchitecture.Unknown;

            string formattedDriver = isNvidia
                ? NvidiaDriverVersionFormatter.FormatDriverVersion(wmi.RawDriverVersion)
                : (string.IsNullOrWhiteSpace(wmi.RawDriverVersion) ? "Unknown" : wmi.RawDriverVersion);

            allResolved.Add(new GpuInfo
            {
                IsDetected = true,
                IsNvidia = isNvidia,
                Name = wmi.Name,
                VendorId = vendorId,
                DeviceId = deviceId,
                SubSystemId = subSysId,
                VendorIdHex = vendorHex,
                DeviceIdHex = deviceHex,
                PciIdDisplay = pciDisplay,
                PnpDeviceId = wmi.PnpDeviceId,
                Architecture = architecture,
                RawDriverVersion = string.IsNullOrWhiteSpace(wmi.RawDriverVersion) ? "Unknown" : wmi.RawDriverVersion,
                FormattedDriverVersion = formattedDriver,
                DriverDate = NvidiaDriverVersionFormatter.FormatWmiDriverDate(wmi.RawDriverDate),
                VramBytes = vramBytes,
                VramFormatted = NvidiaDriverVersionFormatter.FormatBytes(vramBytes),
                AdapterStatus = wmi.Status
            });
        }

        // If WMI returned nothing (unusual), fall back to DXGI records directly.
        if (allResolved.Count == 0 && dxgiAdapters.Count > 0)
        {
            foreach (DxgiAdapterRecord dxgi in dxgiAdapters)
            {
                bool isNvidia = dxgi.VendorId == NvidiaVendorId ||
                                dxgi.Description.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
                string vendorHex = $"{dxgi.VendorId:X4}";
                string deviceHex = $"{dxgi.DeviceId:X4}";

                allResolved.Add(new GpuInfo
                {
                    IsDetected = true,
                    IsNvidia = isNvidia,
                    Name = string.IsNullOrWhiteSpace(dxgi.Description) ? "Display Adapter" : dxgi.Description,
                    VendorId = dxgi.VendorId,
                    DeviceId = dxgi.DeviceId,
                    SubSystemId = dxgi.SubSystemId,
                    VendorIdHex = vendorHex,
                    DeviceIdHex = deviceHex,
                    PciIdDisplay = $"{vendorHex}:{deviceHex}",
                    Architecture = isNvidia ? GpuArchitectureClassifier.Classify(dxgi.DeviceId, dxgi.Description) : GpuArchitecture.Unknown,
                    RawDriverVersion = "Unknown",
                    FormattedDriverVersion = "Unknown",
                    DriverDate = "Unknown",
                    VramBytes = dxgi.DedicatedVideoMemory,
                    VramFormatted = NvidiaDriverVersionFormatter.FormatBytes(dxgi.DedicatedVideoMemory),
                    AdapterStatus = "OK"
                });
            }
        }

        GpuInfo? nvidiaPrimary = allResolved
            .Where(g => g.IsNvidia)
            .OrderByDescending(g => g.VramBytes)
            .FirstOrDefault();

        if (nvidiaPrimary is null)
        {
            _logger.LogWarning("GPU", "No NVIDIA GPU was detected on this system.");

            var others = allResolved
                .Select(g => new SecondaryAdapterInfo(g.Name, g.VendorIdHex, g.DeviceIdHex, g.VramFormatted))
                .ToList();

            foreach (SecondaryAdapterInfo other in others)
            {
                _logger.LogInfo("GPU", $"Detected non-NVIDIA adapter: {other.Name} ({other.VendorIdHex}:{other.DeviceIdHex}, {other.VramFormatted}).");
            }

            return (GpuInfo.NotDetected(), others);
        }

        var secondaryAdapters = allResolved
            .Where(g => !ReferenceEquals(g, nvidiaPrimary))
            .Select(g => new SecondaryAdapterInfo(g.Name, g.VendorIdHex, g.DeviceIdHex, g.VramFormatted))
            .ToList();

        _logger.LogInfo(
            "GPU",
            $"Detected primary NVIDIA GPU: {nvidiaPrimary.Name} | Arch: {nvidiaPrimary.Architecture.ToDisplayName()} | Driver: {nvidiaPrimary.FormattedDriverVersion} ({nvidiaPrimary.RawDriverVersion}) | VRAM: {nvidiaPrimary.VramFormatted} | PCI: {nvidiaPrimary.PciIdDisplay}");

        foreach (SecondaryAdapterInfo other in secondaryAdapters)
        {
            _logger.LogInfo(
                "GPU",
                $"Detected secondary/integrated adapter: {other.Name} ({other.VendorIdHex}:{other.DeviceIdHex}, {other.VramFormatted}).");
        }

        return (nvidiaPrimary, secondaryAdapters);
    }

    private static DxgiAdapterRecord? FindMatchingDxgiAdapter(
        WmiVideoControllerRecord wmi,
        IReadOnlyList<DxgiAdapterRecord> dxgiAdapters)
    {
        if (wmi.VendorId.HasValue && wmi.DeviceId.HasValue)
        {
            DxgiAdapterRecord? byPci = dxgiAdapters.FirstOrDefault(d =>
                d.VendorId == wmi.VendorId.Value && d.DeviceId == wmi.DeviceId.Value);
            if (byPci is not null)
            {
                return byPci;
            }
        }

        return dxgiAdapters.FirstOrDefault(d =>
            !string.IsNullOrWhiteSpace(d.Description) &&
            (string.Equals(d.Description, wmi.Name, StringComparison.OrdinalIgnoreCase) ||
             wmi.Name.Contains(d.Description, StringComparison.OrdinalIgnoreCase) ||
             d.Description.Contains(wmi.Name, StringComparison.OrdinalIgnoreCase)));
    }

    private WindowsSystemInfo ReadWindowsSystemInfo()
    {
        _logger.LogInfo("Windows", $@"Reading OS build metadata from HKLM\{WindowsCurrentVersionPath} (read-only)...");

        string productName = "Windows";
        string displayVersion = "Unknown";
        int buildNumber = Environment.OSVersion.Version.Build;
        int ubr = 0;

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(WindowsCurrentVersionPath, writable: false);
            if (key is not null)
            {
                productName = key.GetValue("ProductName") as string ?? productName;

                string? rawDisplayVersion = key.GetValue("DisplayVersion") as string
                                            ?? key.GetValue("ReleaseId") as string;
                if (!string.IsNullOrWhiteSpace(rawDisplayVersion))
                {
                    displayVersion = rawDisplayVersion.Trim();
                }

                if (key.GetValue("CurrentBuildNumber") is string buildStr &&
                    int.TryParse(buildStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedBuild))
                {
                    buildNumber = parsedBuild;
                }

                if (key.GetValue("UBR") is int parsedUbr)
                {
                    ubr = parsedUbr;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Windows", $"Failed to read Windows version registry key: {ex.Message}");
        }

        bool isWindows11 = buildNumber >= 22000;
        if (isWindows11 && productName.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
        {
            productName = productName.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
        }

        string osArch = RuntimeInformation.OSArchitecture.ToString();
        string fullBuild = ubr > 0 ? $"{buildNumber}.{ubr}" : buildNumber.ToString(CultureInfo.InvariantCulture);
        string fullDisplay = $"{productName} {displayVersion} (Build {fullBuild})";

        _logger.LogInfo("Windows", $"Detected OS: {fullDisplay} [{osArch}]");

        return new WindowsSystemInfo
        {
            Edition = productName,
            ProductName = productName,
            DisplayVersion = displayVersion,
            BuildNumber = buildNumber,
            UpdateBuildRevision = ubr,
            IsWindows11 = isWindows11,
            OsArchitecture = osArch,
            FullDisplayString = fullDisplay
        };
    }

    private FeatureReadinessInfo CheckFeatureReadiness(
        GpuInfo primaryGpu,
        WindowsSystemInfo windowsInfo,
        CancellationToken cancellationToken)
    {
        (HagsStatus hagsStatus, int? hagsRaw) = CheckHagsStatus(windowsInfo);
        (ResizableBarStatus rebarStatus, ulong? maxBarBytes, string rebarDetails, string rebarDetailsKey, string rebarDetailsArg) =
            CheckResizableBarStatus(primaryGpu, cancellationToken);

        return new FeatureReadinessInfo
        {
            HagsStatus = hagsStatus,
            HagsRawRegistryValue = hagsRaw,
            ResizableBarStatus = rebarStatus,
            MaxBarMemoryRangeBytes = maxBarBytes,
            ResizableBarDetails = rebarDetails,
            ResizableBarDetailsKey = rebarDetailsKey,
            ResizableBarDetailsArg = rebarDetailsArg
        };
    }

    private (HagsStatus Status, int? RawValue) CheckHagsStatus(WindowsSystemInfo windowsInfo)
    {
        _logger.LogInfo("HAGS", $@"Checked HKLM\{GraphicsDriversRegistryPath}\HwSchMode (read-only)...");

        if (windowsInfo.BuildNumber > 0 && windowsInfo.BuildNumber < 19041)
        {
            _logger.LogInfo("HAGS", $"HAGS requires Windows 10 2004 (Build 19041) or newer; current build is {windowsInfo.BuildNumber}.");
            return (HagsStatus.Unsupported, null);
        }

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(GraphicsDriversRegistryPath, writable: false);
            if (key is null)
            {
                _logger.LogWarning("HAGS", "GraphicsDrivers registry key was not found.");
                return (HagsStatus.Unknown, null);
            }

            object? rawObj = key.GetValue("HwSchMode");
            if (rawObj is null)
            {
                if (windowsInfo.IsWindows11 || windowsInfo.BuildNumber >= 22000)
                {
                    _logger.LogInfo("HAGS", "HwSchMode value not present; HAGS defaults to Enabled on Windows 11.");
                    return (HagsStatus.Enabled, null);
                }

                _logger.LogInfo("HAGS", "HwSchMode value not present; HAGS is Disabled (Windows 10 default).");
                return (HagsStatus.Disabled, null);
            }

            int rawValue = Convert.ToInt32(rawObj, CultureInfo.InvariantCulture);
            HagsStatus status = rawValue == 2 ? HagsStatus.Enabled : HagsStatus.Disabled;
            _logger.LogInfo("HAGS", $"HwSchMode = {rawValue} -> HAGS is {status}.");
            return (status, rawValue);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("HAGS", $"Unable to read HwSchMode registry key: {ex.Message}");
            return (HagsStatus.Unknown, null);
        }
    }

    private (ResizableBarStatus Status, ulong? MaxRangeBytes, string Details, string DetailsKey, string DetailsArg) CheckResizableBarStatus(
        GpuInfo primaryGpu,
        CancellationToken cancellationToken)
    {
        if (!primaryGpu.IsDetected || !primaryGpu.IsNvidia)
        {
            _logger.LogInfo("ReBAR", "Skipping Resizable BAR probe because no NVIDIA GPU was detected.");
            return (ResizableBarStatus.Unsupported, null, "No NVIDIA GPU detected", "ReBar_Reason_NoNvidiaGpu", string.Empty);
        }

        if (primaryGpu.Architecture is GpuArchitecture.Kepler
            or GpuArchitecture.Maxwell
            or GpuArchitecture.Pascal
            or GpuArchitecture.Volta
            or GpuArchitecture.Turing)
        {
            string archDisplay = primaryGpu.Architecture.ToDisplayName();
            string reason = $"Not supported on {archDisplay} (requires RTX 3000 / Ampere or newer)";
            _logger.LogInfo("ReBAR", $"Resizable BAR status: Unsupported ({reason}).");
            return (ResizableBarStatus.Unsupported, null, reason, "ReBar_Reason_ArchUnsupported", archDisplay);
        }

        if (string.IsNullOrWhiteSpace(primaryGpu.PnpDeviceId))
        {
            _logger.LogWarning("ReBAR", "PNPDeviceID is unavailable; cannot inspect PCI memory address ranges.");
            return (ResizableBarStatus.Unknown, null, "PCI device path unavailable", "ReBar_Reason_PciPathUnavailable", string.Empty);
        }

        _logger.LogInfo("ReBAR", "Inspecting PCI device memory address ranges via WMI Win32_DeviceMemoryAddress (read-only)...");

        try
        {
            string escapedPnpId = primaryGpu.PnpDeviceId
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("'", "\\'", StringComparison.Ordinal);

            string query = $"ASSOCIATORS OF {{Win32_PnPEntity.DeviceID='{escapedPnpId}'}} WHERE ResultClass = Win32_DeviceMemoryAddress";
            using var searcher = new ManagementObjectSearcher(query);
            searcher.Options.Timeout = TimeSpan.FromSeconds(10);

            ulong maxRangeBytes = 0;
            using ManagementObjectCollection collection = searcher.Get();
            foreach (ManagementBaseObject mem in collection)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (mem)
                {
                    if (TryConvertToUInt64(mem["StartingAddress"], out ulong startAddr) &&
                        TryConvertToUInt64(mem["EndingAddress"], out ulong endAddr) &&
                        endAddr >= startAddr)
                    {
                        ulong size = (endAddr - startAddr) + 1;
                        if (size > maxRangeBytes)
                        {
                            maxRangeBytes = size;
                        }
                    }
                }
            }

            if (maxRangeBytes == 0)
            {
                _logger.LogInfo("ReBAR", "No PCI memory ranges returned for the GPU; reporting Resizable BAR as Disabled / Unavailable.");
                return (ResizableBarStatus.Disabled, null, "No large BAR allocation detected", "ReBar_Reason_NoLargeBar", string.Empty);
            }

            string rangeFormatted = NvidiaDriverVersionFormatter.FormatBytes(maxRangeBytes);
            if (maxRangeBytes > ResizableBarThresholdBytes)
            {
                _logger.LogInfo("ReBAR", $"Max PCI BAR range = {rangeFormatted} (> 512 MB) -> Resizable BAR is Enabled.");
                return (ResizableBarStatus.Enabled, maxRangeBytes, $"Max BAR allocation: {rangeFormatted}", "ReBar_Reason_MaxBarAllocation", rangeFormatted);
            }

            _logger.LogInfo("ReBAR", $"Max PCI BAR range = {rangeFormatted} (<= 512 MB) -> Resizable BAR is Disabled.");
            return (ResizableBarStatus.Disabled, maxRangeBytes, $"Legacy BAR allocation: {rangeFormatted}", "ReBar_Reason_LegacyBarAllocation", rangeFormatted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("ReBAR", $"PCI memory range check failed: {ex.Message}");
            return (ResizableBarStatus.Unknown, null, "WMI memory range query failed", "ReBar_Reason_WmiQueryFailed", string.Empty);
        }
    }

    private static (uint? VendorId, uint? DeviceId) ParsePciIdsFromPnpId(string? pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId))
        {
            return (null, null);
        }

        Match match = PciIdRegex().Match(pnpDeviceId);
        if (!match.Success)
        {
            return (null, null);
        }

        uint? vendorId = uint.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v) ? v : null;
        uint? deviceId = uint.TryParse(match.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint d) ? d : null;
        return (vendorId, deviceId);
    }

    private static bool TryConvertToUInt64(object? rawValue, out ulong result)
    {
        result = 0;
        if (rawValue is null)
        {
            return false;
        }

        try
        {
            result = rawValue switch
            {
                ulong ul => ul,
                long l when l >= 0 => (ulong)l,
                uint ui => ui,
                int i when i >= 0 => (ulong)i,
                byte[] bytes when bytes.Length >= 8 => BitConverter.ToUInt64(bytes, 0),
                byte[] bytes when bytes.Length >= 4 => BitConverter.ToUInt32(bytes, 0),
                _ => Convert.ToUInt64(rawValue, CultureInfo.InvariantCulture)
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    [GeneratedRegex(@"VEN_([0-9A-Fa-f]{4})&DEV_([0-9A-Fa-f]{4})")]
    private static partial Regex PciIdRegex();

    private sealed record WmiVideoControllerRecord(
        string Name,
        ulong AdapterRam,
        string RawDriverVersion,
        string RawDriverDate,
        string PnpDeviceId,
        string Status,
        uint? VendorId,
        uint? DeviceId);
}
