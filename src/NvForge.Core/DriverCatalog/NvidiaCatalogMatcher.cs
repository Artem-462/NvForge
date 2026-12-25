using System.Globalization;
using System.Text.RegularExpressions;
using NvForge.Core.Models;
using NvForge.Core.Services;

namespace NvForge.Core.DriverCatalog;

/// <summary>
/// Deterministically maps detected GPU and Windows OS metadata to NVIDIA catalog series/product/OS IDs
/// and compares installed vs latest driver versions.
/// </summary>
public static partial class NvidiaCatalogMatcher
{
    private static readonly string[] VariantTokens =
    [
        "TI",
        "SUPER",
        "MAXQ",
        "XT",
        "SE",
        "D",
        "ULTRA",
        "LE",
        "BOOST",
        "KO"
    ];

    public static bool IsNotebookGpu(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName))
        {
            return false;
        }

        if (NotebookGpuIndicatorRegex().IsMatch(gpuName))
        {
            return true;
        }

        return MobileSuffixModelRegex().IsMatch(gpuName) || MxSeriesModelRegex().IsMatch(gpuName);
    }

    public static bool IsNotebookSeries(string? seriesName)
    {
        if (string.IsNullOrWhiteSpace(seriesName))
        {
            return false;
        }

        return NotebookSeriesIndicatorRegex().IsMatch(seriesName) ||
               MxSeriesModelRegex().IsMatch(seriesName) ||
               MobileSeriesNumberRegex().IsMatch(seriesName);
    }

    public static NvidiaCatalogEntry? MatchSeries(string? gpuName, IReadOnlyList<NvidiaCatalogEntry> seriesList)
    {
        ArgumentNullException.ThrowIfNull(seriesList);
        if (string.IsNullOrWhiteSpace(gpuName) || seriesList.Count == 0)
        {
            return null;
        }

        bool isNotebook = IsNotebookGpu(gpuName);
        List<NvidiaCatalogEntry> scopedSeries = seriesList
            .Where(s => IsNotebookSeries(s.Name) == isNotebook)
            .ToList();

        if (scopedSeries.Count == 0)
        {
            return null;
        }

        // Check Workstation / Quadro / RTX Ada Generation before consumer GeForce RTX patterns.
        if (gpuName.Contains("Quadro", StringComparison.OrdinalIgnoreCase))
        {
            return FindBestSeriesCandidate(scopedSeries, ["Quadro RTX", "Quadro"]);
        }

        if (WorkstationAdaOrAmpereRegex().IsMatch(gpuName))
        {
            List<NvidiaCatalogEntry> nonQuadro = scopedSeries
                .Where(s => !s.Name.Contains("Quadro", StringComparison.OrdinalIgnoreCase))
                .ToList();
            return FindBestSeriesCandidate(nonQuadro.Count > 0 ? nonQuadro : scopedSeries, ["NVIDIA RTX", "RTX Series"]);
        }

        // Consumer GeForce RTX / GTX / GT / MX families
        Match rtxMatch = RtxGenerationRegex().Match(gpuName);
        if (rtxMatch.Success)
        {
            string gen = rtxMatch.Groups[1].Value; // 50, 40, 30, 20
            return FindBestSeriesCandidate(scopedSeries, [$"RTX {gen} Series", $"RTX {gen}"]);
        }

        Match gtx16Match = Gtx16GenerationRegex().Match(gpuName);
        if (gtx16Match.Success)
        {
            return FindBestSeriesCandidate(scopedSeries, ["GeForce 16 Series", "16 Series"]);
        }

        Match geforce10Match = Geforce10GenerationRegex().Match(gpuName);
        if (geforce10Match.Success)
        {
            return FindBestSeriesCandidate(scopedSeries, ["GeForce 10 Series", "10 Series"]);
        }

        Match mxMatch = MxSeriesModelRegex().Match(gpuName);
        if (mxMatch.Success)
        {
            string digit = mxMatch.Groups[1].Value;
            return FindBestSeriesCandidate(scopedSeries, [$"MX{digit}00 Series", $"MX{digit}00"]);
        }

        Match geforce900Match = Geforce900GenerationRegex().Match(gpuName);
        if (geforce900Match.Success)
        {
            return isNotebook
                ? FindBestSeriesCandidate(scopedSeries, ["900M Series", "900M"])
                : FindBestSeriesCandidate(scopedSeries, ["GeForce 900 Series", "900 Series"]);
        }

        Match geforce800Match = Geforce800GenerationRegex().Match(gpuName);
        if (geforce800Match.Success)
        {
            return FindBestSeriesCandidate(scopedSeries, ["800M Series", "GeForce 800 Series", "800M", "800 Series"]);
        }

        Match geforce700Match = Geforce700GenerationRegex().Match(gpuName);
        if (geforce700Match.Success)
        {
            return isNotebook
                ? FindBestSeriesCandidate(scopedSeries, ["700M Series", "700M"])
                : FindBestSeriesCandidate(scopedSeries, ["GeForce 700 Series", "700 Series"]);
        }

        Match geforce600Match = Geforce600GenerationRegex().Match(gpuName);
        if (geforce600Match.Success)
        {
            return isNotebook
                ? FindBestSeriesCandidate(scopedSeries, ["600M Series", "600M"])
                : FindBestSeriesCandidate(scopedSeries, ["GeForce 600 Series", "600 Series"]);
        }

        if (gpuName.Contains("TITAN", StringComparison.OrdinalIgnoreCase))
        {
            return FindBestSeriesCandidate(scopedSeries, ["TITAN"]);
        }

        return null;
    }

    public static NvidiaCatalogEntry? MatchProduct(string? gpuName, IReadOnlyList<NvidiaCatalogEntry> products)
    {
        ArgumentNullException.ThrowIfNull(products);
        if (string.IsNullOrWhiteSpace(gpuName) || products.Count == 0)
        {
            return null;
        }

        bool isNotebook = IsNotebookGpu(gpuName);
        string gpuFull = NormalizeProductName(gpuName, stripVram: false, stripMobileWords: false);
        string gpuNoVram = NormalizeProductName(gpuName, stripVram: true, stripMobileWords: false);
        string gpuNoMobile = NormalizeProductName(gpuName, stripVram: true, stripMobileWords: true);

        string gpuCore = ExtractModelCore(gpuName);
        HashSet<string> gpuVariants = ExtractVariantModifiers(gpuName);

        NvidiaCatalogEntry? bestEntry = null;
        int bestScore = 0;

        foreach (NvidiaCatalogEntry candidate in products)
        {
            if (string.IsNullOrWhiteSpace(candidate.Name))
            {
                continue;
            }

            // Avoid matching a desktop GPU to a notebook product entry or vice versa when the entry carries an explicit cue.
            bool candidateHasMobileCue = IsNotebookGpu(candidate.Name);
            if (!isNotebook && candidateHasMobileCue)
            {
                continue;
            }

            string candFull = NormalizeProductName(candidate.Name, stripVram: false, stripMobileWords: false);
            string candNoVram = NormalizeProductName(candidate.Name, stripVram: true, stripMobileWords: false);
            string candNoMobile = NormalizeProductName(candidate.Name, stripVram: true, stripMobileWords: true);

            int score = 0;

            if (string.Equals(gpuFull, candFull, StringComparison.OrdinalIgnoreCase))
            {
                score = 1000;
            }
            else if (string.Equals(gpuNoVram, candNoVram, StringComparison.OrdinalIgnoreCase))
            {
                score = 900;
            }
            else if (string.Equals(gpuNoMobile, candNoMobile, StringComparison.OrdinalIgnoreCase))
            {
                score = candidateHasMobileCue == isNotebook ? 850 : 780;
            }
            else
            {
                string candCore = ExtractModelCore(candidate.Name);
                HashSet<string> candVariants = ExtractVariantModifiers(candidate.Name);

                if (!string.IsNullOrEmpty(gpuCore) &&
                    string.Equals(gpuCore, candCore, StringComparison.OrdinalIgnoreCase) &&
                    gpuVariants.SetEquals(candVariants))
                {
                    score = candidateHasMobileCue == isNotebook ? 750 : 680;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestEntry = candidate;
            }
        }

        return bestScore >= 680 ? bestEntry : null;
    }

    public static NvidiaCatalogEntry? MatchOperatingSystem(
        WindowsSystemInfo? windows,
        IReadOnlyList<NvidiaCatalogEntry> osList)
    {
        ArgumentNullException.ThrowIfNull(osList);
        if (windows is null || osList.Count == 0)
        {
            return null;
        }

        bool isWin11 = windows.IsWindows11 ||
                       windows.BuildNumber >= 22000 ||
                       windows.ProductName.Contains("Windows 11", StringComparison.OrdinalIgnoreCase);

        bool isArm64 = windows.OsArchitecture.Contains("ARM", StringComparison.OrdinalIgnoreCase);
        bool is32Bit = !isArm64 &&
                       (windows.OsArchitecture.Contains("32", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(windows.OsArchitecture.Trim(), "x86", StringComparison.OrdinalIgnoreCase));

        if (isWin11)
        {
            NvidiaCatalogEntry? exactWin11 = osList.FirstOrDefault(os =>
            {
                bool hasWin11 = os.Name.Contains("Windows 11", StringComparison.OrdinalIgnoreCase);
                bool hasArm = os.Name.Contains("ARM", StringComparison.OrdinalIgnoreCase);
                return hasWin11 && hasArm == isArm64;
            });

            if (exactWin11 is not null)
            {
                return exactWin11;
            }
        }

        // Never fall back ARM64 Windows systems to x64/x86 Windows 10 installers.
        if (isArm64)
        {
            return osList.FirstOrDefault(os =>
                os.Name.Contains("Windows", StringComparison.OrdinalIgnoreCase) &&
                os.Name.Contains("ARM", StringComparison.OrdinalIgnoreCase));
        }

        string targetBitLabel = is32Bit ? "32-bit" : "64-bit";
        NvidiaCatalogEntry? win10 = osList.FirstOrDefault(os =>
            os.Name.Contains("Windows 10", StringComparison.OrdinalIgnoreCase) &&
            os.Name.Contains(targetBitLabel, StringComparison.OrdinalIgnoreCase) &&
            !os.Name.Contains("ARM", StringComparison.OrdinalIgnoreCase));

        if (win10 is not null)
        {
            return win10;
        }

        return osList.FirstOrDefault(os =>
            os.Name.Contains("Windows 10", StringComparison.OrdinalIgnoreCase) &&
            !os.Name.Contains("32-bit", StringComparison.OrdinalIgnoreCase) &&
            !os.Name.Contains("ARM", StringComparison.OrdinalIgnoreCase));
    }

    public static NvidiaCatalogMatchResult MatchSystem(
        GpuInfo? gpu,
        WindowsSystemInfo? windows,
        IReadOnlyList<NvidiaCatalogEntry> seriesList,
        Func<int, IReadOnlyList<NvidiaCatalogEntry>> getProductsForSeries,
        IReadOnlyList<NvidiaCatalogEntry> osList)
    {
        ArgumentNullException.ThrowIfNull(seriesList);
        ArgumentNullException.ThrowIfNull(getProductsForSeries);
        ArgumentNullException.ThrowIfNull(osList);

        if (gpu is null || !gpu.IsDetected || !gpu.IsNvidia)
        {
            return new NvidiaCatalogMatchResult(false, null, null, null, false, "No NVIDIA GPU detected.");
        }

        bool isNotebook = IsNotebookGpu(gpu.Name);
        NvidiaCatalogEntry? os = MatchOperatingSystem(windows, osList);
        if (os is null)
        {
            return new NvidiaCatalogMatchResult(false, null, null, null, isNotebook, "Could not match Windows OS in NVIDIA catalog.");
        }

        NvidiaCatalogEntry? series = MatchSeries(gpu.Name, seriesList);
        if (series is null)
        {
            return new NvidiaCatalogMatchResult(false, null, null, os, isNotebook, $"Could not match GPU series for '{gpu.Name}'.");
        }

        IReadOnlyList<NvidiaCatalogEntry> products = getProductsForSeries(series.Id);
        NvidiaCatalogEntry? product = MatchProduct(gpu.Name, products);
        if (product is null)
        {
            return new NvidiaCatalogMatchResult(false, series, null, os, isNotebook, $"Could not match GPU model '{gpu.Name}' inside '{series.Name}'.");
        }

        return new NvidiaCatalogMatchResult(true, series, product, os, isNotebook);
    }

    public static bool TryParseDriverVersion(string? versionText, out int major, out int minor)
    {
        major = 0;
        minor = 0;

        if (string.IsNullOrWhiteSpace(versionText))
        {
            return false;
        }

        string normalized = versionText.Trim();
        if (FourPartWmiVersionRegex().IsMatch(normalized))
        {
            normalized = NvidiaDriverVersionFormatter.FormatDriverVersion(normalized);
        }

        Match match = ShortDriverVersionRegex().Match(normalized);
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out major) ||
            !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out minor))
        {
            return false;
        }

        return major >= 100;
    }

    public static int? CompareDriverVersions(string? installedVersion, string? latestVersion)
    {
        if (!TryParseDriverVersion(installedVersion, out int instMajor, out int instMinor) ||
            !TryParseDriverVersion(latestVersion, out int latMajor, out int latMinor))
        {
            return null;
        }

        int majorCmp = instMajor.CompareTo(latMajor);
        return majorCmp != 0 ? majorCmp : instMinor.CompareTo(latMinor);
    }

    public static (DriverComparisonStatus Status, string Summary) EvaluateComparison(
        string? installedVersion,
        string? latestVersion)
    {
        string cleanLatest = string.IsNullOrWhiteSpace(latestVersion) ? "Unknown" : latestVersion.Trim();
        string cleanInstalled = ResolveInstalledVersionString(installedVersion);

        int? cmp = CompareDriverVersions(cleanInstalled, cleanLatest);
        if (!cmp.HasValue)
        {
            return (DriverComparisonStatus.Unknown, $"Latest official driver: {cleanLatest}");
        }

        if (cmp.Value < 0)
        {
            return (DriverComparisonStatus.UpdateAvailable, $"Update available: {cleanInstalled} -> {cleanLatest}");
        }

        return (DriverComparisonStatus.UpToDate, $"Up to date ({cleanLatest})");
    }

    public static string ResolveInstalledVersionString(string? installedVersion)
    {
        if (string.IsNullOrWhiteSpace(installedVersion) ||
            string.Equals(installedVersion.Trim(), "Unknown", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(installedVersion.Trim(), "N/A", StringComparison.OrdinalIgnoreCase))
        {
            return "Unknown";
        }

        string trimmed = installedVersion.Trim();
        if (FourPartWmiVersionRegex().IsMatch(trimmed))
        {
            return NvidiaDriverVersionFormatter.FormatDriverVersion(trimmed);
        }

        return trimmed;
    }

    private static NvidiaCatalogEntry? FindBestSeriesCandidate(
        IReadOnlyList<NvidiaCatalogEntry> scopedSeries,
        IReadOnlyList<string> preferredPatterns)
    {
        foreach (string pattern in preferredPatterns)
        {
            NvidiaCatalogEntry? exact = scopedSeries.FirstOrDefault(s =>
                s.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return null;
    }

    private static string NormalizeProductName(string rawName, bool stripVram, bool stripMobileWords)
    {
        string result = rawName.Trim();

        if (result.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase))
        {
            result = result["NVIDIA ".Length..];
        }

        if (result.StartsWith("GeForce ", StringComparison.OrdinalIgnoreCase))
        {
            result = result["GeForce ".Length..];
        }

        if (stripMobileWords)
        {
            result = MobileWordsRegex().Replace(result, " ");
        }

        if (stripVram)
        {
            result = VramSuffixRegex().Replace(result, " ");
        }

        result = MaxQDesignRegex().Replace(result, " Max-Q");
        result = WhitespaceRegex().Replace(result, " ").Trim();
        return result;
    }

    private static string ExtractModelCore(string rawName)
    {
        string cleaned = NormalizeProductName(rawName, stripVram: true, stripMobileWords: true);
        Match m = ModelCoreRegex().Match(cleaned);
        if (m.Success)
        {
            return WhitespaceRegex().Replace(m.Value.ToUpperInvariant(), " ").Trim();
        }

        return cleaned.ToUpperInvariant();
    }

    private static HashSet<string> ExtractVariantModifiers(string rawName)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string upper = MaxQDesignRegex().Replace(rawName, " MAXQ ").ToUpperInvariant();

        foreach (string token in VariantTokens)
        {
            if (Regex.IsMatch(upper, $@"\b{Regex.Escape(token)}\b"))
            {
                set.Add(token);
            }
        }

        return set;
    }

    [GeneratedRegex(@"\b(Laptop\s+GPU|Laptop|Notebooks?|Mobile|Max-?Q)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotebookGpuIndicatorRegex();

    [GeneratedRegex(@"\b(Notebooks?|Laptop|Mobile)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotebookSeriesIndicatorRegex();

    [GeneratedRegex(@"\b(?:GTX|GT|GTS|RTX)\s*\d{3,4}M\b", RegexOptions.IgnoreCase)]
    private static partial Regex MobileSuffixModelRegex();

    [GeneratedRegex(@"\b\d{3}M\s+Series\b", RegexOptions.IgnoreCase)]
    private static partial Regex MobileSeriesNumberRegex();

    [GeneratedRegex(@"\bMX\s*([1-9])\d{2}\b", RegexOptions.IgnoreCase)]
    private static partial Regex MxSeriesModelRegex();

    [GeneratedRegex(@"\bRTX\s*(50|40|30|20)\d{2}\b", RegexOptions.IgnoreCase)]
    private static partial Regex RtxGenerationRegex();

    [GeneratedRegex(@"\bGTX\s*16\d{2}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Gtx16GenerationRegex();

    [GeneratedRegex(@"\b(?:GTX|GT)\s*10\d{2}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Geforce10GenerationRegex();

    [GeneratedRegex(@"\b(?:GTX|GT)\s*9\d{2}M?\b", RegexOptions.IgnoreCase)]
    private static partial Regex Geforce900GenerationRegex();

    [GeneratedRegex(@"\b(?:GTX|GT)\s*8\d{2}M?\b", RegexOptions.IgnoreCase)]
    private static partial Regex Geforce800GenerationRegex();

    [GeneratedRegex(@"\b(?:GTX|GT)\s*7\d{2}M?\b", RegexOptions.IgnoreCase)]
    private static partial Regex Geforce700GenerationRegex();

    [GeneratedRegex(@"\b(?:GTX|GT)\s*6\d{2}M?\b", RegexOptions.IgnoreCase)]
    private static partial Regex Geforce600GenerationRegex();

    [GeneratedRegex(@"\bRTX\s+(?:A\d{3,4}|\d{3,4}\s+Ada)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WorkstationAdaOrAmpereRegex();

    [GeneratedRegex(@"\b\d+\s*GB\b", RegexOptions.IgnoreCase)]
    private static partial Regex VramSuffixRegex();

    [GeneratedRegex(@"\b(?:with\s+)?Max-?Q(?:\s+Design)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex MaxQDesignRegex();

    [GeneratedRegex(@"\b(?:Laptop\s+GPU|Laptop|Notebooks?|Mobile|\(Mobile\)|\(Notebook\))\b", RegexOptions.IgnoreCase)]
    private static partial Regex MobileWordsRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\b(?:RTX|GTX|GT|GTS|MX|TITAN|QUADRO)\s*[A-Z]?\d{3,4}M?\b|\bTITAN\s+(?:XP|V|RTX|X|BLACK|Z)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ModelCoreRegex();

    [GeneratedRegex(@"^\d+\.\d+\.\d+\.\d+$")]
    private static partial Regex FourPartWmiVersionRegex();

    [GeneratedRegex(@"^(\d{3})\.(\d{1,3})$")]
    private static partial Regex ShortDriverVersionRegex();
}
