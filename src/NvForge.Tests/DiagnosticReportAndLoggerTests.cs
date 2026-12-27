using NvForge.Core;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using NvForge.Core.Services;
using Xunit;

namespace NvForge.Tests;

public sealed class DiagnosticReportAndLoggerTests
{
    [Fact]
    public void DiagnosticLogger_RecordsAndClearsEntries()
    {
        var logger = new DiagnosticLogger();
        int loggedEvents = 0;
        logger.EntryLogged += (_, _) => loggedEvents++;

        logger.LogInfo("GPU", "Detected RTX 4070");
        logger.LogWarning("HAGS", "HwSchMode missing");

        Assert.Equal(2, loggedEvents);
        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains("[INFO] [GPU] Detected RTX 4070", logger.ExportPlainText());

        logger.Clear();
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void DiagnosticReportFormatter_ProducesCleanMarkdownReport()
    {
        var report = new SystemDiagnosticReport
        {
            CollectedAtUtc = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc),
            AppVersion = "0.1.0",
            PrimaryGpu = new GpuInfo
            {
                IsDetected = true,
                IsNvidia = true,
                Name = "NVIDIA GeForce RTX 4070",
                Architecture = GpuArchitecture.AdaLovelace,
                RawDriverVersion = "32.0.15.6636",
                FormattedDriverVersion = "566.36",
                DriverDate = "2024-12-03",
                VramFormatted = "12 GB",
                PciIdDisplay = "10DE:2786"
            },
            Windows = new WindowsSystemInfo
            {
                FullDisplayString = "Windows 11 Pro 24H2 (Build 26100.2033)",
                OsArchitecture = "X64",
                IsWindows11 = true,
                BuildNumber = 26100
            },
            Features = new FeatureReadinessInfo
            {
                HagsStatus = HagsStatus.Enabled,
                HagsRawRegistryValue = 2,
                ResizableBarStatus = ResizableBarStatus.Enabled,
                ResizableBarDetails = "Max BAR allocation: 16 GB"
            },
            DriverRecommendation = new DriverBranchRecommendation
            {
                Tier = DriverBranchTier.CurrentGameReady,
                RecommendedBranch = "590+",
                BranchFlavor = "Game Ready / Studio"
            },
            OtherAdapters =
            [
                new SecondaryAdapterInfo("AMD Radeon(TM) Graphics", "1002", "164E", "512 MB")
            ]
        };

        string markdown = DiagnosticReportFormatter.ToMarkdown(report);

        Assert.Contains("## NvForge System Diagnostic Report", markdown);
        Assert.Contains("NVIDIA GeForce RTX 4070", markdown);
        Assert.Contains("Ada Lovelace", markdown);
        Assert.Contains("566.36 (`32.0.15.6636`)", markdown);
        Assert.Contains("`590+`", markdown);
        Assert.Contains("Read-Only Mode", markdown);
        Assert.Contains("AMD Radeon(TM) Graphics", markdown);
    }

    [Fact]
    public async Task HardwareDiagnosticService_CollectDiagnosticsAsync_CompletesSafelyInReadOnlyMode()
    {
        var logger = new DiagnosticLogger();
        var service = new HardwareDiagnosticService(logger, "0.1.0");

        SystemDiagnosticReport report = await service.CollectDiagnosticsAsync();

        Assert.NotNull(report);
        Assert.NotNull(report.PrimaryGpu);
        Assert.NotNull(report.Windows);
        Assert.True(report.Windows.BuildNumber > 0);
        Assert.NotNull(report.Features);
        Assert.NotNull(report.DriverRecommendation);
        Assert.NotEmpty(logger.Entries);
    }

    [Fact]
    public void AppVersionInfo_ResolvesCurrentVersionAndStripsCommitSuffix()
    {
        string expectedVersion = AppVersionInfo.GetVersion(typeof(AppVersionInfo).Assembly);
        Assert.False(string.IsNullOrWhiteSpace(expectedVersion));
        Assert.NotEqual(AppVersionInfo.FallbackVersion, expectedVersion);
        Assert.Equal(expectedVersion, AppVersionInfo.Current);
        Assert.Equal(AppVersionInfo.Current, new SystemDiagnosticReport().AppVersion);
        Assert.Equal("0.4.0", AppVersionInfo.NormalizeVersionString("0.4.0+abcdef1234"));
        Assert.Equal("0.4.0-rc.1", AppVersionInfo.NormalizeVersionString(" v0.4.0-rc.1+deadbeef "));
        Assert.Null(AppVersionInfo.NormalizeVersionString(null));
        Assert.Null(AppVersionInfo.NormalizeVersionString("   "));
        Assert.Null(AppVersionInfo.NormalizeVersionString("+abc"));
        Assert.Equal(AppVersionInfo.FallbackVersion, AppVersionInfo.GetVersion(null));
    }

    [Fact]
    public void DiagnosticLogger_Enforces5000EntryRingBufferCap()
    {
        var logger = new DiagnosticLogger();
        for (int i = 1; i <= 5050; i++)
        {
            logger.LogInfo("Perf", $"Entry {i}");
        }

        IReadOnlyList<DiagnosticLogEntry> entries = logger.Entries;
        Assert.Equal(DiagnosticLogger.MaxEntries, entries.Count);
        Assert.Equal("Entry 51", entries[0].Message);
        Assert.Equal("Entry 5050", entries[^1].Message);
    }

    [Fact]
    public async Task DiagnosticLogger_MultiThreadedStressWithReentrantSubscriberDoesNotDeadlock()
    {
        var logger = new DiagnosticLogger();
        int observed = 0;
        int reentrantErrors = 0;

        logger.EntryLogged += (_, _) =>
        {
            int count = Interlocked.Increment(ref observed);
            if (count % 10 == 0)
            {
                try
                {
                    // Re-entering Entries inside EntryLogged would deadlock if the lock were still held.
                    _ = logger.Entries.Count;
                }
                catch
                {
                    Interlocked.Increment(ref reentrantErrors);
                }
            }
        };

        const int threadCount = 16;
        const int perThread = 400;
        var tasks = new List<Task>(threadCount);

        for (int t = 0; t < threadCount; t++)
        {
            int threadId = t;
            tasks.Add(Task.Run(() =>
            {
                for (int i = 0; i < perThread; i++)
                {
                    logger.LogInfo($"T{threadId}", $"Msg {i}");
                    if (i % 100 == 0)
                    {
                        _ = logger.ExportPlainText();
                    }
                }
            }));
        }

        Task all = Task.WhenAll(tasks);
        Task completed = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(all, completed);
        await all;

        Assert.Equal(0, reentrantErrors);
        Assert.Equal(threadCount * perThread, observed);
        Assert.Equal(DiagnosticLogger.MaxEntries, logger.Entries.Count);
    }

    [Fact]
    public void CrashLogWriter_WritesAtomicLastCrashLogAndHandlesInvalidPathsSafely()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_CrashLogTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var env = new SandboxEnvironmentPathProvider(tempRoot);
            Directory.CreateDirectory(env.LocalAppData);

            string path = CrashLogWriter.GetDefaultCrashLogPath(env);
            Assert.EndsWith(Path.Combine("NvForge", CrashLogWriter.CrashLogFileName), path, StringComparison.OrdinalIgnoreCase);

            InvalidOperationException sampleEx;
            try
            {
                throw new InvalidOperationException("Simulated boom");
            }
            catch (InvalidOperationException ex)
            {
                sampleEx = ex;
            }

            bool ok = CrashLogWriter.WriteAtomicCrashReport(path, "DispatcherUnhandledException", sampleEx);
            Assert.True(ok);
            Assert.True(File.Exists(path));

            string content = File.ReadAllText(path);
            Assert.Contains("TimestampUtc:", content, StringComparison.Ordinal);
            Assert.Contains("Source: DispatcherUnhandledException", content, StringComparison.Ordinal);
            Assert.Contains("System.InvalidOperationException: Simulated boom", content, StringComparison.Ordinal);
            Assert.Contains(nameof(CrashLogWriter_WritesAtomicLastCrashLogAndHandlesInvalidPathsSafely), content, StringComparison.Ordinal);

            Assert.False(CrashLogWriter.WriteAtomicCrashReport(string.Empty, "Test", sampleEx));
            Assert.True(CrashLogWriter.IsFatalOrCorruptedStateException(new AccessViolationException()));
            Assert.True(CrashLogWriter.IsFatalOrCorruptedStateException(new OutOfMemoryException()));
            Assert.False(CrashLogWriter.IsFatalOrCorruptedStateException(new InvalidOperationException()));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
