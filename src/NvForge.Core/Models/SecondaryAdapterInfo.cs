namespace NvForge.Core.Models;

public sealed record SecondaryAdapterInfo(
    string Name,
    string VendorIdHex,
    string DeviceIdHex,
    string VramFormatted);
