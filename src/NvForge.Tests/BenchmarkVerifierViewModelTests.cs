using NvForge.Core.Abstractions;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Infrastructure;
using NvForge.Core.Localization;
using NvForge.Core.Logging;
using NvForge.Core.Services;
using NvForge.Tests.TestDoubles;
using NvForge.UI.ViewModels;
using Xunit;

namespace NvForge.Tests;

public sealed class BenchmarkVerifierViewModelTests : IDisposable
{
    private readonly string _tempRoot;

    public BenchmarkVerifierViewModelTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_BenchVmTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LoadCsvFileAsync_ComputesComparisonVerdictAndChartGeometryOffline()
    {
        string csvA = Path.Combine(_tempRoot, "runA.csv");
        string csvB = Path.Combine(_tempRoot, "runB.csv");
        WriteSyntheticPresentMonCsv(csvA, "SampleGame.exe", frameCount: 400, frameTimeMs: 12.5);
        WriteSyntheticPresentMonCsv(csvB, "SampleGame.exe", frameCount: 400, frameTimeMs: 10.0);

        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");
        using BenchmarkVerifierViewModel vm = CreateViewModel(loc);

        await vm.LoadCsvFileAsync(BenchmarkRunSlot.RunA, csvA);
        Assert.True(vm.HasRunA);
        Assert.False(vm.HasComparison);

        await vm.LoadCsvFileAsync(BenchmarkRunSlot.RunB, csvB);
        Assert.True(vm.HasRunB);
        Assert.True(vm.HasComparison);
        Assert.True(vm.IsVerdictImproved);
        Assert.NotEmpty(vm.ComparisonRows);
        Assert.True(vm.HasChartData);
        Assert.NotEmpty(vm.RunAChartPoints);
        Assert.NotEmpty(vm.RunBChartPoints);

        loc.SetLanguage("ru");
        vm.RefreshLocalizedTexts();
        Assert.Equal("Улучшение", vm.VerdictBadgeText);

        vm.ClearAllRunsCommand.Execute(null);
        Assert.False(vm.HasRunA);
        Assert.False(vm.HasRunB);
        Assert.False(vm.HasComparison);
    }

    [Fact]
    public async Task CaptureRunA_DryRunPreviewsCommandWithoutRunningPresentMon()
    {
        string fakePresentMon = Path.Combine(_tempRoot, "PresentMon-2.3.0-x64.exe");
        File.WriteAllText(fakePresentMon, "stub");

        LocalizationService loc = CreateRepoLocalizationService();
        loc.SetLanguage("en");
        var runner = new FakeCommandRunner();
        using BenchmarkVerifierViewModel vm = CreateViewModel(loc, runner);
        vm.PresentMonPath = fakePresentMon;
        vm.IsDryRunMode = true;

        await vm.CaptureRunACommand.ExecuteAsync(null);

        Assert.Empty(runner.Invocations);
        Assert.True(vm.HasStatusMessage);
        Assert.False(vm.IsStatusError);
        Assert.Contains("[Dry-Run]", vm.StatusMessage, StringComparison.Ordinal);
    }

    private BenchmarkVerifierViewModel CreateViewModel(ILocalizationService loc, ISystemCommandRunner? runner = null)
    {
        var env = new SandboxEnvironmentPathProvider(_tempRoot);
        var fs = new WindowsFileSystemOperator();
        var logger = new DiagnosticLogger();
        var priv = new FakePrivilegeChecker(isAdmin: false);
        var parser = new PresentMonCsvParser(logger);
        var capture = new PresentMonCaptureService(
            runner ?? new FakeCommandRunner(),
            fs,
            priv,
            env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.IntelCorporation));
        var settings = new AppSettingsService(fs, env, logger);

        return new BenchmarkVerifierViewModel(
            parser,
            capture,
            settings,
            new DummyShellLauncher(),
            priv,
            loc,
            logger);
    }

    private static void WriteSyntheticPresentMonCsv(string path, string appName, int frameCount, double frameTimeMs)
    {
        var lines = new List<string>(frameCount + 1)
        {
            "Application,TimeInSeconds,MsBetweenPresents"
        };
        double t = 0.0;
        for (int i = 0; i < frameCount; i++)
        {
            t += frameTimeMs / 1000.0;
            lines.Add(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{appName},{t:F4},{frameTimeMs:F2}"));
        }

        File.WriteAllLines(path, lines);
    }

    private static LocalizationService CreateRepoLocalizationService()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NvForge.sln")))
            {
                return new LocalizationService(Path.Combine(dir.FullName, "src", "NvForge.UI", "Locales"));
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate NvForge.sln.");
    }

    private sealed class DummyShellLauncher : IShellLauncher
    {
        public bool LaunchProcess(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, bool runAsAdmin = false) => true;
        public bool OpenFolder(string folderPath) => true;
        public bool OpenUrl(string url) => true;
    }
}
