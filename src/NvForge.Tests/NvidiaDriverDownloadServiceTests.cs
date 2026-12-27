using System.Net;
using System.Net.Http.Headers;
using NvForge.Core.Abstractions;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Logging;
using NvForge.Core.Models;
using Xunit;

namespace NvForge.Tests;

public sealed class NvidiaDriverDownloadServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SandboxEnvironmentPathProvider _env;

    public NvidiaDriverDownloadServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"NvForge_DlTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _env = new SandboxEnvironmentPathProvider(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadDriverAsync_DryRunMakesZeroHttpRequestsAndWritesZeroFiles()
    {
        int httpCalls = 0;
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverDownloadService(
            httpClient,
            _env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation));

        DriverLookupResult lookup = CreateValidLookup();
        DriverDownloadResult result = await service.DownloadDriverAsync(lookup, isDryRun: true);

        Assert.True(result.Succeeded);
        Assert.True(result.WasDryRun);
        Assert.Equal(0, httpCalls);
        Assert.False(Directory.Exists(service.GetDefaultDownloadsDirectory()));
        Assert.False(File.Exists(result.TargetFilePath));
        Assert.Contains(logger.Entries, e => e.Message.Contains("[DRY-RUN]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadDriverAsync_DryRunStillBlocksUntrustedUrl()
    {
        int httpCalls = 0;
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverDownloadService(
            httpClient,
            _env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation));

        DriverLookupResult badLookup = CreateValidLookup() with
        {
            DownloadUrl = "https://untrusted.example.com/582.80.exe"
        };

        DriverDownloadResult result = await service.DownloadDriverAsync(badLookup, isDryRun: true);

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedBySecurity);
        Assert.Equal(0, httpCalls);
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadDriverAsync_LiveStreamsWritesPartThenAtomicallyMovesToExe()
    {
        byte[] payload = new byte[256 * 1024];
        new Random(42).NextBytes(payload);

        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            response.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(response);
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverDownloadService(
            httpClient,
            _env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation));

        var reportedPercentages = new List<double>();
        var progress = new SyncProgress<DriverDownloadProgress>(p => reportedPercentages.Add(p.Percentage));

        DriverDownloadResult result = await service.DownloadDriverAsync(
            CreateValidLookup(),
            isDryRun: false,
            progress: progress);

        Assert.True(result.Succeeded);
        Assert.False(result.WasDryRun);
        Assert.Equal(payload.Length, result.BytesWritten);
        Assert.True(File.Exists(result.TargetFilePath));
        Assert.False(File.Exists(result.TargetFilePath + ".part"));
        Assert.Equal(payload, await File.ReadAllBytesAsync(result.TargetFilePath));
        Assert.Contains(100.0, reportedPercentages);
    }

    [Fact]
    public async Task DownloadDriverAsync_AllowsNvidiaRedirectAndBlocksRedirectEscape()
    {
        byte[] payload = "NVDA_STUB_INSTALLER"u8.ToArray();

        var validRedirectHandler = new AsyncStubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "download.nvidia.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://international.download.nvidia.com/Windows/582.80/582.80-test.exe");
                return Task.FromResult(redirect);
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            ok.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(ok);
        });

        using var validClient = new HttpClient(validRedirectHandler);
        var validService = new NvidiaDriverDownloadService(
            validClient,
            _env,
            new DiagnosticLogger(),
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation));

        DriverDownloadResult validResult = await validService.DownloadDriverAsync(
            CreateValidLookup() with
            {
                DownloadUrl = "https://download.nvidia.com/Windows/582.80/582.80-test.exe",
                SuggestedFileName = "582.80-test.exe"
            },
            isDryRun: false);

        Assert.True(validResult.Succeeded);
        Assert.True(File.Exists(validResult.TargetFilePath));

        var escapeRedirectHandler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://attacker.example.com/payload.exe");
            return Task.FromResult(redirect);
        });

        using var escapeClient = new HttpClient(escapeRedirectHandler);
        var escapeLogger = new DiagnosticLogger();
        var escapeService = new NvidiaDriverDownloadService(escapeClient, _env, escapeLogger);

        DriverDownloadResult blockedResult = await escapeService.DownloadDriverAsync(
            CreateValidLookup() with { SuggestedFileName = "582.80-escaped.exe" },
            isDryRun: false);

        Assert.False(blockedResult.Succeeded);
        Assert.True(blockedResult.BlockedBySecurity);
        Assert.False(File.Exists(blockedResult.TargetFilePath));
        Assert.Contains(escapeLogger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadDriverAsync_CancellationDeletesIncompletePartFile()
    {
        using var cts = new CancellationTokenSource();

        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var slowStream = new CancelingChunkStream(cts);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(slowStream)
            };
            response.Content.Headers.ContentLength = 1024 * 1024;
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(response);
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverDownloadService(
            httpClient,
            _env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation));

        DriverDownloadResult result = await service.DownloadDriverAsync(
            CreateValidLookup() with { SuggestedFileName = "582.80-cancel.exe" },
            isDryRun: false,
            cancellationToken: cts.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.WasCancelled);
        Assert.False(File.Exists(result.TargetFilePath));
        Assert.False(File.Exists(result.TargetFilePath + ".part"));
        Assert.Contains(
            logger.Entries,
            e => e.Level == DiagnosticLogLevel.Info &&
                 e.Message.Contains("cancelled", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DownloadDriverAsync_UntrustedSignature_DeletesFileAndLogsSecurity()
    {
        byte[] payload = "UNSIGNED_FAKE_INSTALLER"u8.ToArray();
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            resp.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(resp);
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverDownloadService(
            httpClient,
            _env,
            logger,
            new FakeAuthenticodeVerifier(shouldSucceed: false, failureReason: "Invalid signature"));

        DriverDownloadResult result = await service.DownloadDriverAsync(
            CreateValidLookup() with { SuggestedFileName = "582.80-unsigned.exe" },
            isDryRun: false);

        Assert.False(result.Succeeded);
        Assert.True(result.BlockedBySecurity);
        Assert.False(File.Exists(result.TargetFilePath));
        Assert.False(File.Exists(result.TargetFilePath + ".part"));
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CachedInstaller_UntrustedSignature_RejectedByFindAndDownloadReuse()
    {
        string downloadsDir = Path.Combine(_env.LocalAppData, "NvForge", "Downloads");
        Directory.CreateDirectory(downloadsDir);
        string cachedPath = Path.Combine(downloadsDir, "582.80-cached.exe");
        await File.WriteAllBytesAsync(cachedPath, "tampered-cached-bytes"u8.ToArray());

        int httpCalls = 0;
        byte[] freshPayload = "fresh-signed-bytes"u8.ToArray();
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            httpCalls++;
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(freshPayload)
            };
            resp.Content.Headers.ContentLength = freshPayload.Length;
            return Task.FromResult(resp);
        });

        int verifyCount = 0;
        var verifier = new CallbackAuthenticodeVerifier((path, publisher) =>
        {
            Assert.Equal(TrustedAuthenticodePublishers.NvidiaCorporation, publisher);
            verifyCount++;
            // Reject the tampered cached file; accept the freshly downloaded .part file.
            return path.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                ? new AuthenticodeVerificationResult(true, "CN=NVIDIA Corporation", 0, string.Empty)
                : new AuthenticodeVerificationResult(false, string.Empty, -2146762496, "Untrusted cached file");
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverDownloadService(httpClient, _env, logger, verifier);

        Assert.Null(service.FindExistingInstallerPath("582.80-cached.exe"));
        Assert.Contains(logger.Entries, e => e.Message.Contains("[SECURITY]", StringComparison.Ordinal));

        DriverDownloadResult result = await service.DownloadDriverAsync(
            CreateValidLookup() with { SuggestedFileName = "582.80-cached.exe" },
            isDryRun: false);

        Assert.True(result.Succeeded);
        Assert.False(result.AlreadyExisted);
        Assert.Equal(1, httpCalls);
        Assert.Equal(freshPayload, await File.ReadAllBytesAsync(cachedPath));
    }

    [Fact]
    public async Task DownloadDriverAsync_IdleTimeout_ReturnsFailedNotCancelledAndDeletesPart()
    {
        var handler = new AsyncStubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new NeverEndingDelayStream())
            };
            resp.Content.Headers.ContentLength = 4096;
            return Task.FromResult(resp);
        });

        using var httpClient = new HttpClient(handler);
        var logger = new DiagnosticLogger();
        var service = new NvidiaDriverDownloadService(
            httpClient,
            _env,
            logger,
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation),
            readIdleTimeout: TimeSpan.FromMilliseconds(60));

        DriverDownloadResult result = await service.DownloadDriverAsync(
            CreateValidLookup() with { SuggestedFileName = "582.80-timeout.exe" },
            isDryRun: false);

        Assert.False(result.Succeeded);
        Assert.False(result.WasCancelled);
        Assert.False(File.Exists(result.TargetFilePath));
        Assert.False(File.Exists(result.TargetFilePath + ".part"));
    }

    [Fact]
    public async Task DownloadDriverAsync_RejectsWhenFreeDiskSpaceBelow2Gb()
    {
        using var http = new HttpClient(new AsyncStubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var downloader = new NvidiaDriverDownloadService(
            http,
            _env,
            new DiagnosticLogger(),
            new FakeAuthenticodeVerifier(TrustedAuthenticodePublishers.NvidiaCorporation),
            availableFreeSpaceProvider: _ => 500L * 1024 * 1024);

        DriverDownloadResult dlResult = await downloader.DownloadDriverAsync(
            CreateValidLookup() with
            {
                LatestVersion = "582.78",
                DownloadUrl = "https://us.download.nvidia.com/Windows/582.78/582.78-desktop.exe",
                SuggestedFileName = "582.78-desktop.exe"
            },
            isDryRun: false);

        Assert.False(dlResult.Succeeded);
        Assert.Contains("InsufficientDiskSpace", dlResult.ErrorMessage, StringComparison.Ordinal);
    }

    private sealed class NeverEndingDelayStream : Stream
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

    private static DriverLookupResult CreateValidLookup() => new()
    {
        Succeeded = true,
        LatestVersion = "582.80",
        FileSizeDisplay = "684.5 MB",
        DownloadUrl = "https://us.download.nvidia.com/Windows/582.80/582.80-desktop-win10-win11-64bit-international-dch-whql.exe",
        DownloadHost = "us.download.nvidia.com",
        SuggestedFileName = "582.80-desktop-win10-win11-64bit-international-dch-whql.exe"
    };
}

internal sealed class AsyncStubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

    public AsyncStubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        _responder(request, cancellationToken);
}

internal sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

internal sealed class CancelingChunkStream(CancellationTokenSource cts) : Stream
{
    private int _reads;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_reads == 0)
        {
            _reads++;
            int count = Math.Min(buffer.Length, 4096);
            buffer.Span[..count].Fill(0x5A);
            return ValueTask.FromResult(count);
        }

        cts.Cancel();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(0);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
