using System.Globalization;
using System.Text.RegularExpressions;
using NvForge.Core.Models;

namespace NvForge.Core.Services;

/// <summary>
/// Infers NVIDIA GPU microarchitecture from PCI Device IDs with model-name fallback.
/// </summary>
public static partial class GpuArchitectureClassifier
{
    public static GpuArchitecture Classify(string? pciDeviceIdHex, string? modelName)
    {
        uint? parsedId = null;
        if (!string.IsNullOrWhiteSpace(pciDeviceIdHex))
        {
            string cleaned = pciDeviceIdHex.Trim();
            if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned[2..];
            }

            if (uint.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value))
            {
                parsedId = value;
            }
        }

        return Classify(parsedId, modelName);
    }

    public static GpuArchitecture Classify(uint? pciDeviceId, string? modelName)
    {
        if (pciDeviceId is > 0)
        {
            GpuArchitecture fromDeviceId = ClassifyByPciDeviceId(pciDeviceId.Value);
            if (fromDeviceId != GpuArchitecture.Unknown)
            {
                return fromDeviceId;
            }
        }

        return ClassifyByModelName(modelName);
    }

    private static GpuArchitecture ClassifyByPciDeviceId(uint deviceId) => deviceId switch
    {
        // Blackwell (RTX 50-series / GB100-GB202 / B100 / B200)
        >= 0x2900 and <= 0x29FF => GpuArchitecture.Blackwell,
        >= 0x2B00 and <= 0x2FFF => GpuArchitecture.Blackwell,

        // Ada Lovelace (RTX 40-series / L-series / RTX Ada Workstation)
        >= 0x2680 and <= 0x28FF => GpuArchitecture.AdaLovelace,

        // Hopper (H100 / H200 / GH100)
        >= 0x2300 and <= 0x237F => GpuArchitecture.Hopper,

        // Ampere (RTX 30-series / RTX A-series / A100)
        >= 0x2200 and <= 0x25FF => GpuArchitecture.Ampere,
        >= 0x2080 and <= 0x20FF => GpuArchitecture.Ampere,

        // Turing (RTX 20-series / GTX 16-series / Quadro RTX / T-series)
        >= 0x1E00 and <= 0x207F => GpuArchitecture.Turing,
        >= 0x2100 and <= 0x21FF => GpuArchitecture.Turing,

        // Volta (TITAN V / GV100)
        >= 0x1D80 and <= 0x1DFF => GpuArchitecture.Volta,

        // Pascal (GTX 10-series / GP100 / GP102-108)
        >= 0x15F0 and <= 0x15FF => GpuArchitecture.Pascal,
        >= 0x1B00 and <= 0x1CFF => GpuArchitecture.Pascal,
        >= 0x1D00 and <= 0x1D5F => GpuArchitecture.Pascal,

        // Maxwell (GTX 900-series / GTX 750 / Quadro M-series)
        >= 0x1340 and <= 0x14FF => GpuArchitecture.Maxwell,
        >= 0x1617 and <= 0x1667 => GpuArchitecture.Maxwell,
        >= 0x17C0 and <= 0x17FF => GpuArchitecture.Maxwell,

        // Kepler (GTX 600/700-series / Quadro K-series)
        >= 0x0FC0 and <= 0x12FF => GpuArchitecture.Kepler,

        _ => GpuArchitecture.Unknown
    };

    private static GpuArchitecture ClassifyByModelName(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return GpuArchitecture.Unknown;
        }

        // Check Workstation / Quadro / Data Center rules before consumer GeForce RTX patterns
        // so models like "RTX 5000 Ada Generation" and "Quadro RTX 5000" are never misclassified as RTX 50-series.
        if (WorkstationAdaNameRegex().IsMatch(modelName)) return GpuArchitecture.AdaLovelace;
        if (QuadroRtxNameRegex().IsMatch(modelName)) return GpuArchitecture.Turing;
        if (HopperNameRegex().IsMatch(modelName)) return GpuArchitecture.Hopper;
        if (BlackwellNameRegex().IsMatch(modelName)) return GpuArchitecture.Blackwell;
        if (AdaNameRegex().IsMatch(modelName)) return GpuArchitecture.AdaLovelace;
        if (AmpereNameRegex().IsMatch(modelName)) return GpuArchitecture.Ampere;
        if (TuringNameRegex().IsMatch(modelName)) return GpuArchitecture.Turing;
        if (VoltaNameRegex().IsMatch(modelName)) return GpuArchitecture.Volta;
        if (PascalNameRegex().IsMatch(modelName)) return GpuArchitecture.Pascal;
        if (MaxwellNameRegex().IsMatch(modelName)) return GpuArchitecture.Maxwell;
        if (KeplerNameRegex().IsMatch(modelName)) return GpuArchitecture.Kepler;

        return GpuArchitecture.Unknown;
    }

    [GeneratedRegex(@"\b(Ada\s+Generation|RTX\s+\d{3,4}\s+Ada|L40S?|L4)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WorkstationAdaNameRegex();

    [GeneratedRegex(@"\bQuadro\s+RTX\s+\d{3,4}\b", RegexOptions.IgnoreCase)]
    private static partial Regex QuadroRtxNameRegex();

    [GeneratedRegex(@"\b(H100|H200|H800|GH100|GH200|Hopper)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HopperNameRegex();

    [GeneratedRegex(@"\b(RTX\s*50\d{2}|RTX\s+PRO\s+\d{3,4}\s+Blackwell|Blackwell|GB[123]00|B[123]00)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BlackwellNameRegex();

    [GeneratedRegex(@"\b(RTX\s*40\d{2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex AdaNameRegex();

    [GeneratedRegex(@"\b(RTX\s*30\d{2}|RTX\s+A\d{3,4}|A(100|40|30|16|10|2))\b", RegexOptions.IgnoreCase)]
    private static partial Regex AmpereNameRegex();

    [GeneratedRegex(@"\b(RTX\s*20\d{2}|GTX\s*16\d{2}|TITAN\s+RTX|T(400|600|1000|2000))\b", RegexOptions.IgnoreCase)]
    private static partial Regex TuringNameRegex();

    [GeneratedRegex(@"\b(TITAN\s+V|GV100|Tesla\s+V100)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VoltaNameRegex();

    [GeneratedRegex(@"\b(GTX\s*10\d{2}|GT\s*1030|TITAN\s+Xp|TITAN\s+X\s*\(Pascal\)|Quadro\s+P\d{3,4}|MX(150|230|250|330|350))\b", RegexOptions.IgnoreCase)]
    private static partial Regex PascalNameRegex();

    [GeneratedRegex(@"\b(GTX\s*9\d{2}M?|GTX\s*750(\s*Ti)?|GTX\s*745|GTX\s*8[56]0M|TITAN\s+X|Quadro\s+M\d{3,4}|MX130)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MaxwellNameRegex();

    [GeneratedRegex(@"\b(GTX\s*7[678]\dM?|GTX\s*6\d{2}M?|GT\s*7[1234]0|GT\s*6\d{2}|GTX\s*TITAN(\s+(Black|Z))?|Quadro\s+K\d{3,4})\b", RegexOptions.IgnoreCase)]
    private static partial Regex KeplerNameRegex();
}
