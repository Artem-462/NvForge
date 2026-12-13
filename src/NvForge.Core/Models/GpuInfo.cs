namespace NvForge.Core.Models;

/// <summary>
/// Detailed read-only information about the primary display adapter.
/// </summary>
public sealed record GpuInfo
{
    public bool IsDetected { get; init; }
    public bool IsNvidia { get; init; }
    public string Name { get; init; } = "No NVIDIA GPU detected";
    public uint? VendorId { get; init; }
    public uint? DeviceId { get; init; }
    public uint? SubSystemId { get; init; }
    public string VendorIdHex { get; init; } = "N/A";
    public string DeviceIdHex { get; init; } = "N/A";
    public string PciIdDisplay { get; init; } = "N/A";
    public string PnpDeviceId { get; init; } = string.Empty;
    public GpuArchitecture Architecture { get; init; } = GpuArchitecture.Unknown;
    public string RawDriverVersion { get; init; } = "N/A";
    public string FormattedDriverVersion { get; init; } = "Unknown";
    public string DriverDate { get; init; } = "Unknown";
    public ulong VramBytes { get; init; }
    public string VramFormatted { get; init; } = "Unknown";
    public string AdapterStatus { get; init; } = "Unknown";

    public static GpuInfo NotDetected() => new()
    {
        IsDetected = false,
        IsNvidia = false,
        Name = "No NVIDIA GPU detected",
        Architecture = GpuArchitecture.Unknown,
        RawDriverVersion = "N/A",
        FormattedDriverVersion = "N/A",
        DriverDate = "N/A",
        VramFormatted = "N/A",
        AdapterStatus = "Not Detected"
    };
}
