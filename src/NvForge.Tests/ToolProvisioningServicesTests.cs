using System.Net;
using System.Security.Cryptography;
using System.Text;
using NvForge.Core.Abstractions;
using NvForge.Core.Experimental.Benchmarking;
using NvForge.Core.Infrastructure;
using NvForge.Core.Logging;
using NvForge.Core.Services;
using NvForge.Core.Tools;
using NvForge.Tests.TestDoubles;
using Xunit;

namespace NvForge.Tests;

public sealed class ToolProvisioningServicesTests : IDisposable
{
    private readonly string _sandboxRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public ToolProvisioningServicesTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"NvForge_ToolProvTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
        _env = new SandboxEnvironmentPathProvider(_sandboxRoot);
        Directory.CreateDirectory(_env.LocalAppData);
        Directory.CreateDirectory(_env.ProgramFiles);
        Directory.CreateDirectory(_env.ProgramFilesX86);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxRoot))
        {
            Directory.Delete(_sandboxRoot, recursive: true);
        }
    }

    [Fact]
    public async Task SevenZip_DryRun_PerformsZeroHttpCallsZeroWritesAndZeroMsiexec()
    {
        int httpCalls = 0;
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var httpClient = new HttpClient(handler);
        var runner = new FakeCommandRunner();
        var logger = new DiagnosticLogger();
        var service = new SevenZipProvisioningService(httpClient, runner, _env, logger);

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: true);

        Assert.True(result.Succeeded);
        Assert.True(result.WasDryRun);
        Assert.Equal(0, httpCalls);
        Assert.Empty(runner.Invocations);
        Assert.False(Directory.Exists(service.ToolsDirectory));
        Assert.Contains(logger.Entries, e => e.Message.Contains("[DRY-RUN]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SevenZip_Sha256Mismatch_AbortsDeletesFileAndLogsSecurity()
    {
        byte[] badPayload = Encoding.UTF8.GetBytes("corrupted-msi-bytes");
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(badPayload)
            };
            resp.Content.Headers.ContentLength = badPayload.Length;
            return Task.FromResult(resp);
        });

        using var httpClient = new HttpClient(handler);
        var runner = new FakeCommandRunner();
        var logger = new DiagnosticLogger();
        var service = new SevenZipProvisioningService(httpClient, runner, _env, logger);

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: false);

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedBySecurity);
        Assert.Equal("ToolDl_ErrorSha256Mismatch", result.ErrorLocalizationKey);
        Assert.Empty(runner.Invocations);
        Assert.False(File.Exists(service.TargetExecutablePath));
        Assert.Empty(Directory.GetFiles(service.ToolsDirectory));
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SevenZip_RedirectEscape_AbortsAndLogsSecurity()
    {
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://evil.example.com/7z2606-x64.msi");
            return Task.FromResult(resp);
        });

        using var httpClient = new HttpClient(handler);
        var runner = new FakeCommandRunner();
        var logger = new DiagnosticLogger();
        var service = new SevenZipProvisioningService(httpClient, runner, _env, logger);

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: false);

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedBySecurity);
        Assert.Empty(runner.Invocations);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SevenZip_HappyPath_VerifiesSha256ExtractsViaMsiexecAndAutoDetects()
    {
        byte[] fakeMsiPayload = Encoding.UTF8.GetBytes("verified-fake-7zip-msi");
        string expectedHash = ComputeSha256Hex(fakeMsiPayload);

        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(fakeMsiPayload)
            };
            resp.Content.Headers.ContentLength = fakeMsiPayload.Length;
            return Task.FromResult(resp);
        });

        var runner = new FakeCommandRunner(onRunRaw: (fileName, rawArgs) =>
        {
            Assert.Equal(WindowsSystemPaths.MsiExec, fileName);
            Assert.Contains("/a \"", rawArgs, StringComparison.Ordinal);
            Assert.Contains("/qn", rawArgs, StringComparison.Ordinal);
            Assert.Contains("TARGETDIR=\"", rawArgs, StringComparison.Ordinal);
            Assert.DoesNotContain("\"TARGETDIR=", rawArgs, StringComparison.Ordinal);

            int markerIdx = rawArgs.IndexOf("TARGETDIR=\"", StringComparison.Ordinal);
            int start = markerIdx + "TARGETDIR=\"".Length;
            int end = rawArgs.IndexOf('"', start);
            Assert.True(end > start);
            string extractRoot = rawArgs[start..end];
            string nested = Path.Combine(extractRoot, "Files", "7-Zip");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "7z.exe"), "stub-7z-exe");
            File.WriteAllText(Path.Combine(nested, "7z.dll"), "stub-7z-dll");
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new SevenZipProvisioningService(
            httpClient,
            runner,
            _env,
            logger,
            expectedSha256Override: expectedHash);

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: false);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Single(runner.RawInvocations);
        Assert.Equal(expectedHash, result.ComputedSha256);
        Assert.True(File.Exists(Path.Combine(service.ToolsDirectory, "7z.exe")));
        Assert.True(File.Exists(Path.Combine(service.ToolsDirectory, "7z.dll")));
        Assert.False(File.Exists(Path.Combine(service.ToolsDirectory, SevenZipProvisioningService.PinnedMsiFileName)));

        var stripper = new DriverStripperService(runner, new WindowsFileSystemOperator(), _env, logger);
        Assert.Equal(service.TargetExecutablePath, stripper.DetectSevenZipPath());
    }

    [Fact]
    public async Task SevenZip_MsiExecTargetDirFormatting_SupportsSpacesInPathAndRejectsEmbeddedQuotes()
    {
        string spacedMsi = @"C:\Users\John Doe\AppData\Local\NvForge\Tools\7-Zip\7z2606-x64.msi";
        string spacedDir = @"C:\Users\John Doe\AppData\Local\NvForge\Tools\7-Zip\_extract_abc\";

        string formatted = SevenZipProvisioningService.BuildMsiAdminExtractArguments(spacedMsi, spacedDir);

        Assert.Equal(
            "/a \"C:\\Users\\John Doe\\AppData\\Local\\NvForge\\Tools\\7-Zip\\7z2606-x64.msi\" /qn TARGETDIR=\"C:\\Users\\John Doe\\AppData\\Local\\NvForge\\Tools\\7-Zip\\_extract_abc\"",
            formatted);
        Assert.DoesNotContain("\"TARGETDIR=", formatted, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() =>
            SevenZipProvisioningService.BuildMsiAdminExtractArguments(spacedMsi, @"C:\Users\John ""Doe""\extract"));
        Assert.Throws<ArgumentException>(() =>
            SevenZipProvisioningService.BuildMsiAdminExtractArguments(spacedMsi, "C:\\Users\\John\nDoe\\extract"));
        Assert.Throws<ArgumentException>(() =>
            SevenZipProvisioningService.BuildMsiAdminExtractArguments(@"relative\7z.msi", spacedDir));

        string spacedSandbox = Path.Combine(_sandboxRoot, "John Doe Profile");
        Directory.CreateDirectory(spacedSandbox);
        var spacedEnv = new SandboxEnvironmentPathProvider(spacedSandbox);
        Directory.CreateDirectory(spacedEnv.LocalAppData);

        byte[] payload = Encoding.UTF8.GetBytes("spaced-path-msi");
        string expectedHash = ComputeSha256Hex(payload);
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            resp.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(resp);
        });

        var runner = new FakeCommandRunner(onRunRaw: (_, rawArgs) =>
        {
            Assert.Contains("John Doe Profile", rawArgs, StringComparison.Ordinal);
            Assert.DoesNotContain("\"TARGETDIR=", rawArgs, StringComparison.Ordinal);
            int start = rawArgs.IndexOf("TARGETDIR=\"", StringComparison.Ordinal) + "TARGETDIR=\"".Length;
            int end = rawArgs.IndexOf('"', start);
            string extractRoot = rawArgs[start..end];
            Directory.CreateDirectory(extractRoot);
            File.WriteAllText(Path.Combine(extractRoot, "7z.exe"), "exe");
            File.WriteAllText(Path.Combine(extractRoot, "7z.dll"), "dll");
        });

        using var httpClient = new HttpClient(handler);
        var service = new SevenZipProvisioningService(
            httpClient,
            runner,
            spacedEnv,
            new DiagnosticLogger(),
            expectedSha256Override: expectedHash);

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: false);
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(service.ToolsDirectory, "7z.exe")));
        Assert.True(File.Exists(Path.Combine(service.ToolsDirectory, "7z.dll")));
    }

    [Fact]
    public async Task PresentMon_DryRun_PerformsZeroHttpCallsAndZeroWrites()
    {
        int httpCalls = 0;
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new PresentMonProvisioningService(httpClient, _env, logger);

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: true);

        Assert.True(result.Succeeded);
        Assert.True(result.WasDryRun);
        Assert.Equal(0, httpCalls);
        Assert.False(Directory.Exists(service.ToolsDirectory));
        Assert.Contains(logger.Entries, e => e.Message.Contains("[DRY-RUN]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PresentMon_Sha256DigestMismatch_AbortsDeletesFileAndLogsSecurity()
    {
        const string expectedDigest = "0000000000000000000000000000000000000000000000000000000000000000";
        string releaseJson = $$"""
            {
              "tag_name": "v2.6.1",
              "assets": [
                {
                  "name": "PresentMon-2.6.1-x64.exe",
                  "browser_download_url": "https://github.com/GameTechDev/PresentMon/releases/download/v2.6.1/PresentMon-2.6.1-x64.exe",
                  "digest": "sha256:{{expectedDigest}}"
                }
              ]
            }
            """;

        byte[] badExe = Encoding.UTF8.GetBytes("tampered-presentmon-binary");
        var handler = new AsyncStubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "api.github.com")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                });
            }

            var dlResp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(badExe)
            };
            dlResp.Content.Headers.ContentLength = badExe.Length;
            return Task.FromResult(dlResp);
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new PresentMonProvisioningService(httpClient, _env, logger);

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: false);

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedBySecurity);
        Assert.Equal("ToolDl_ErrorSha256Mismatch", result.ErrorLocalizationKey);
        Assert.Empty(Directory.GetFiles(service.ToolsDirectory));
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PresentMon_HappyPath_FollowsAllowedRedirectVerifiesDigestAndAutoDetects()
    {
        byte[] validExe = Encoding.UTF8.GetBytes("verified-presentmon-2.6.1");
        string validHash = ComputeSha256Hex(validExe);
        string releaseJson = $$"""
            {
              "tag_name": "v2.6.1",
              "assets": [
                {
                  "name": "PresentMon-v2.6.1.msi",
                  "browser_download_url": "https://github.com/GameTechDev/PresentMon/releases/download/v2.6.1/PresentMon-v2.6.1.msi"
                },
                {
                  "name": "PresentMon-2.6.1-x64.exe",
                  "browser_download_url": "https://github.com/GameTechDev/PresentMon/releases/download/v2.6.1/PresentMon-2.6.1-x64.exe",
                  "digest": "sha256:{{validHash}}"
                }
              ]
            }
            """;

        var handler = new AsyncStubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "api.github.com")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                });
            }

            if (req.RequestUri.Host == "github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://objects.githubusercontent.com/presentmon-asset");
                return Task.FromResult(redirect);
            }

            var dlResp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(validExe)
            };
            dlResp.Content.Headers.ContentLength = validExe.Length;
            return Task.FromResult(dlResp);
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var verifier = new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.IntelCorporation);
        var service = new PresentMonProvisioningService(httpClient, _env, logger, verifier);

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: false);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal("v2.6.1", result.Version);
        Assert.Equal(validHash, result.ComputedSha256);
        Assert.True(File.Exists(result.ExecutablePath));
        Assert.Equal("PresentMon-2.6.1-x64.exe", Path.GetFileName(result.ExecutablePath));

        var capture = new PresentMonCaptureService(
            new FakeCommandRunner(),
            new WindowsFileSystemOperator(),
            new FakePrivilegeChecker(isAdmin: false),
            _env,
            logger,
            verifier);
        Assert.Equal(result.ExecutablePath, capture.DetectPresentMonPath());
    }

    [Fact]
    public async Task PresentMon_MissingDigest_FailsClosedAndLogsSecurity()
    {
        const string releaseJson = """
            {
              "tag_name": "v2.6.1",
              "assets": [
                {
                  "name": "PresentMon-2.6.1-x64.exe",
                  "browser_download_url": "https://github.com/GameTechDev/PresentMon/releases/download/v2.6.1/PresentMon-2.6.1-x64.exe"
                }
              ]
            }
            """;

        int downloadCalls = 0;
        var handler = new AsyncStubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "api.github.com")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                });
            }

            downloadCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new PresentMonProvisioningService(
            httpClient,
            _env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.IntelCorporation));

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: false);

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedBySecurity);
        Assert.Equal(0, downloadCalls);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PresentMon_UntrustedSignature_DeletesFileAndLogsSecurity()
    {
        byte[] exeBytes = Encoding.UTF8.GetBytes("unsigned-presentmon-2.6.1");
        string validHash = ComputeSha256Hex(exeBytes);
        string releaseJson = $$"""
            {
              "tag_name": "v2.6.1",
              "assets": [
                {
                  "name": "PresentMon-2.6.1-x64.exe",
                  "browser_download_url": "https://github.com/GameTechDev/PresentMon/releases/download/v2.6.1/PresentMon-2.6.1-x64.exe",
                  "digest": "sha256:{{validHash}}"
                }
              ]
            }
            """;

        var handler = new AsyncStubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "api.github.com")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                });
            }

            var dlResp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(exeBytes)
            };
            dlResp.Content.Headers.ContentLength = exeBytes.Length;
            return Task.FromResult(dlResp);
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new PresentMonProvisioningService(
            httpClient,
            _env,
            logger,
            new FakeAuthenticodeVerifier(shouldSucceed: false, failureReason: "Unsigned binary"));

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: false);

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedBySecurity);
        Assert.Empty(Directory.GetFiles(service.ToolsDirectory));
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SevenZip_IdleTimeoutDistinguishedFromUserCancellation()
    {
        var stallHandler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream())
            };
            resp.Content.Headers.ContentLength = 1024;
            return Task.FromResult(resp);
        });

        using var stallClient = new HttpClient(stallHandler);
        var stallLogger = new DiagnosticLogger();
        var stallService = new SevenZipProvisioningService(
            stallClient,
            new FakeCommandRunner(),
            _env,
            stallLogger,
            readIdleTimeout: TimeSpan.FromMilliseconds(60));

        ToolProvisioningResult timeoutResult = await stallService.ProvisionAsync(isDryRun: false);
        Assert.False(timeoutResult.Succeeded);
        Assert.False(timeoutResult.WasCancelled);
        Assert.Empty(Directory.GetFiles(stallService.ToolsDirectory));
    }

    [Fact]
    public async Task PresentMon_IdleTimeoutDistinguishedFromUserCancellation()
    {
        string fakeHash = ComputeSha256Hex(Encoding.UTF8.GetBytes("placeholder"));
        string releaseJson = $$"""
            {
              "tag_name": "v2.6.1",
              "assets": [
                {
                  "name": "PresentMon-2.6.1-x64.exe",
                  "browser_download_url": "https://github.com/GameTechDev/PresentMon/releases/download/v2.6.1/PresentMon-2.6.1-x64.exe",
                  "digest": "sha256:{{fakeHash}}"
                }
              ]
            }
            """;

        var handler = new AsyncStubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "api.github.com")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                });
            }

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream())
            };
            resp.Content.Headers.ContentLength = 1024;
            return Task.FromResult(resp);
        });

        using var httpClient = new HttpClient(handler);
        var service = new PresentMonProvisioningService(
            httpClient,
            _env,
            new DiagnosticLogger(),
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.IntelCorporation),
            readIdleTimeout: TimeSpan.FromMilliseconds(60));

        ToolProvisioningResult result = await service.ProvisionAsync(isDryRun: false);
        Assert.False(result.Succeeded);
        Assert.False(result.WasCancelled);
        Assert.Empty(Directory.GetFiles(service.ToolsDirectory));
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}
