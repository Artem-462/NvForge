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
    public async Task ParseFileAsync_ParsesV1CsvWithQuotedFieldsAndSkippedMalformedRows()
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
        Assert.Equal(4, result.ValidFrameCount);
        Assert.Equal(4, result.SkippedRowCount);
        Assert.Equal([16.50, 15.50, 17.00, 18.00], result.FrameTimesMs);
        Assert.Equal(1.0, result.DurationSeconds, precision: 3);
        Assert.Contains(logger.Entries, e => e.Message.Contains("Skipped 4 malformed", StringComparison.OrdinalIgnoreCase));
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
