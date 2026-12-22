using System.Text;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Logging;
using Xunit;

namespace NvForge.Tests;

public sealed class PresentMonCsvParserTests : IDisposable
{
    private readonly string _tempDir;

    public PresentMonCsvParserTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"NvForge_PmParserTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ParseFileAsync_ParsesV1CsvWithQuotedFieldsIsolatesDominantAppAndSkipsMalformedRows()
    {
        string csvPath = Path.Combine(_tempDir, "presentmon_v1.csv");
        string content = string.Join(Environment.NewLine, [
            "Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,Dropped,TimeInSeconds,msBetweenPresents,msBetweenDisplayChange,msUntilRenderComplete",
            "\"Cyberpunk, 2077.exe\",1234,0x01,DXGI,0,0,1,Hardware: Independent Flip,0,0.000,16.50,16.60,12.10",
            "\"Cyberpunk, 2077.exe\",1234,0x01,DXGI,0,0,1,Hardware: Independent Flip,0,0.016,15.50,15.40,11.80",
            "overlay.exe,5678,0x02,DXGI,0,0,0,Composed,0,0.032,17.00,17.00,10.00",
            "\"Cyberpunk, 2077.exe\",1234,0x01,DXGI,0,0,1,Hardware: Independent Flip,0,0.050,NaN,16.00,12.00",
            "\"Cyberpunk, 2077.exe\",1234,0x01,DXGI,0,0,1,Hardware: Independent Flip,0,0.066,0,16.00,12.00",
            "\"Cyberpunk, 2077.exe\",1234,0x01,DXGI,0,0,1,Hardware: Independent Flip,0,0.082,-4.2,16.00,12.00",
            "\"Cyberpunk, 2077.exe\",1234,0x01,DXGI,0,0,1,Hardware: Independent Flip,0,0.100,bad_val,16.00,12.00",
            "\"Cyberpunk, 2077.exe\",1234,0x01,DXGI,0,0,1,Hardware: Independent Flip,0,1.000,18.00,18.00,13.00"
        ]);
        File.WriteAllText(csvPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var logger = new DiagnosticLogger();
        var parser = new PresentMonCsvParser(logger);
        PresentMonParseResult result = await parser.ParseFileAsync(csvPath);

        Assert.True(result.Succeeded);
        Assert.Equal("msBetweenPresents", result.FrameTimeColumnName);
        Assert.Equal("Cyberpunk, 2077.exe", result.ApplicationName);
        Assert.Equal(3, result.ValidFrameCount);
        Assert.Equal(4, result.SkippedRowCount);
        Assert.Equal(1, result.FilteredRowCount);
        Assert.Equal([16.50, 15.50, 18.00], result.FrameTimesMs);
        Assert.Equal(1.0, result.DurationSeconds, precision: 3);
        Assert.Contains(logger.Entries, e => e.Message.Contains("Filtered out 1 non-target", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(logger.Entries, e => e.Message.Contains("Skipped 4 malformed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseReader_MixedProcessCsvWithoutFilter_ExcludesDwmAndNvForgeAndIsolatesDominantGame()
    {
        const string csv = """
            Application,CPUStartTime,FrameTime
            dwm.exe,0.000,16.66
            dwm.exe,0.016,16.66
            dwm.exe,0.033,16.66
            dwm.exe,0.050,16.66
            dwm.exe,0.066,16.66
            NvForge.exe,0.010,33.33
            NvForge.UI.exe,0.020,33.33
            explorer.exe,0.025,50.00
            Game.exe,1.000,8.00
            Game.exe,1.500,8.50
            Game.exe,2.000,7.50
            overlay.exe,1.250,40.00
            """;

        var logger = new DiagnosticLogger();
        var parser = new PresentMonCsvParser(logger);
        using var reader = new StringReader(csv);
        PresentMonParseResult result = parser.ParseReader(reader, "mixed.csv");

        Assert.True(result.Succeeded);
        Assert.Equal("Game.exe", result.ApplicationName);
        Assert.Equal(3, result.ValidFrameCount);
        Assert.Equal(9, result.FilteredRowCount);
        Assert.Equal([8.00, 8.50, 7.50], result.FrameTimesMs);
        Assert.Equal(1.0, result.DurationSeconds, precision: 3);
        Assert.Contains(logger.Entries, e => e.Message.Contains("Filtered out 9 non-target", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseReader_WithExplicitProcessFilter_KeepsOnlyMatchingExecutableCaseInsensitive()
    {
        const string csv = """
            Application,CPUStartTime,FrameTime
            GameA.exe,0.000,10.0
            GameA.exe,0.010,10.0
            GameA.exe,0.020,10.0
            GameB.exe,5.000,6.5
            GameB.exe,5.500,7.0
            """;

        var parser = new PresentMonCsvParser();
        using var reader = new StringReader(csv);
        PresentMonParseResult result = parser.ParseReader(reader, "multi.csv", targetProcessFilter: "gameb.exe");

        Assert.True(result.Succeeded);
        Assert.Equal("GameB.exe", result.ApplicationName);
        Assert.Equal(2, result.ValidFrameCount);
        Assert.Equal(3, result.FilteredRowCount);
        Assert.Equal([6.5, 7.0], result.FrameTimesMs);
        Assert.Equal(0.5, result.DurationSeconds, precision: 3);
    }

    [Fact]
    public void ParseReader_DoesNotUseMsUntilRenderCompleteAsFrameTimeFallback()
    {
        const string csv = """
            Application,ProcessID,MsUntilRenderComplete
            Cyberpunk2077.exe,1234,11.2
            Cyberpunk2077.exe,1234,12.4
            """;

        var parser = new PresentMonCsvParser();
        using var reader = new StringReader(csv);
        PresentMonParseResult result = parser.ParseReader(reader, "render_complete_only.csv");

        Assert.False(result.Succeeded);
        Assert.Contains("missing MsBetweenPresents", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseReader_SupportsV2CpuStartTimeDurationCalculation()
    {
        const string csv = """
            Application,CPUStartTime,FrameTime
            DoomEternal.exe,10.000,8.0
            DoomEternal.exe,25.000,8.5
            DoomEternal.exe,40.000,7.5
            """;

        var parser = new PresentMonCsvParser();
        using var reader = new StringReader(csv);
        PresentMonParseResult result = parser.ParseReader(reader, "v2_cpustart.csv");

        Assert.True(result.Succeeded);
        Assert.Equal("FrameTime", result.FrameTimeColumnName);
        Assert.Equal("DoomEternal.exe", result.ApplicationName);
        Assert.Equal(3, result.ValidFrameCount);
        Assert.Equal(30.0, result.DurationSeconds, precision: 3);
    }

    [Fact]
    public void ParseReader_SupportsV2CpuStartQpcAndDateTimeDurationHeaders()
    {
        const string qpcCsv = """
            Application,CPUStartQPC,FrameTime
            DoomEternal.exe,100000000,8.0
            DoomEternal.exe,125000000,8.2
            DoomEternal.exe,150000000,7.8
            """;

        var qpcParser = new PresentMonCsvParser(qpcFrequencyHz: 10_000_000.0);
        using var qpcReader = new StringReader(qpcCsv);
        PresentMonParseResult qpcResult = qpcParser.ParseReader(qpcReader, "v2_qpc.csv");

        Assert.True(qpcResult.Succeeded);
        Assert.Equal(5.0, qpcResult.DurationSeconds, precision: 3);

        const string dateTimeCsv = """
            Application,CPUStartDateTime,FrameTime
            DoomEternal.exe,2026-12-22 10:00:00.000,8.0
            DoomEternal.exe,2026-12-22 10:00:12.500,8.1
            DoomEternal.exe,2026-12-22 10:00:25.000,7.9
            """;

        var dtParser = new PresentMonCsvParser();
        using var dtReader = new StringReader(dateTimeCsv);
        PresentMonParseResult dtResult = dtParser.ParseReader(dtReader, "v2_datetime.csv");

        Assert.True(dtResult.Succeeded);
        Assert.Equal(25.0, dtResult.DurationSeconds, precision: 3);
    }

    [Fact]
    public void ParseReader_SupportsV2FrameTimeHeaderCaseInsensitive()
    {
        const string csv = """
            application,FRAMETIME,msUntilRenderComplete
            DoomEternal.exe,8.0,6.2
            DoomEternal.exe,8.5,6.5
            DoomEternal.exe,7.5,6.0
            """;

        var parser = new PresentMonCsvParser();
        using var reader = new StringReader(csv);
        PresentMonParseResult result = parser.ParseReader(reader, "v2.csv");

        Assert.True(result.Succeeded);
        Assert.Equal("FRAMETIME", result.FrameTimeColumnName);
        Assert.Equal("DoomEternal.exe", result.ApplicationName);
        Assert.Equal(3, result.ValidFrameCount);
        Assert.Equal(0, result.SkippedRowCount);
        Assert.Equal(0.024, result.DurationSeconds, precision: 4);
    }

    [Fact]
    public void ParseReader_FallsBackToCpuStartTimeDeltasAndConvertsSecondsToMs()
    {
        const string csv = """
            Application,CPUStartTime
            Starfield.exe,1.000
            Starfield.exe,1.016
            Starfield.exe,1.036
            Starfield.exe,1.036
            Starfield.exe,1.052
            """;

        var parser = new PresentMonCsvParser();
        using var reader = new StringReader(csv);
        PresentMonParseResult result = parser.ParseReader(reader, "cpu_fallback.csv");

        Assert.True(result.Succeeded);
        Assert.Equal("CPUStartTime", result.FrameTimeColumnName);
        Assert.Equal("Starfield.exe", result.ApplicationName);
        Assert.Equal(3, result.ValidFrameCount);
        Assert.Equal(1, result.SkippedRowCount);
        Assert.Equal(16.0, result.FrameTimesMs[0], precision: 3);
        Assert.Equal(20.0, result.FrameTimesMs[1], precision: 3);
        Assert.Equal(16.0, result.FrameTimesMs[2], precision: 3);
        Assert.Equal(0.052, result.DurationSeconds, precision: 4);
    }

    [Fact]
    public void ParseReader_ReturnsFailureWhenNoSupportedFrameTimeColumnExists()
    {
        const string csv = """
            Application,ProcessID,Notes
            Game.exe,123,NoTimingData
            """;

        var parser = new PresentMonCsvParser();
        using var reader = new StringReader(csv);
        PresentMonParseResult result = parser.ParseReader(reader, "invalid.csv");

        Assert.False(result.Succeeded);
        Assert.Contains("missing MsBetweenPresents", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ParseFileAsync_ReturnsFailureForMissingOrEmptyFile()
    {
        var parser = new PresentMonCsvParser();

        PresentMonParseResult missing = await parser.ParseFileAsync(Path.Combine(_tempDir, "does_not_exist.csv"));
        Assert.False(missing.Succeeded);

        string emptyPath = Path.Combine(_tempDir, "empty.csv");
        File.WriteAllText(emptyPath, string.Empty);
        PresentMonParseResult empty = await parser.ParseFileAsync(emptyPath);
        Assert.False(empty.Succeeded);
    }
}
