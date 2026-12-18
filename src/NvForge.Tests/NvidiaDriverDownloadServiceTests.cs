using System.Net;
using System.Net.Http.Headers;
using NvForge.Core.DriverCatalog;
using NvForge.Core.Logging;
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
        var service = new NvidiaDriverDownloadService(httpClient, _env, logger);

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
        var service = new NvidiaDriverDownloadService(httpClient, _env, logger);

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
        var service = new NvidiaDriverDownloadService(httpClient, _env, logger);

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
        var validService = new NvidiaDriverDownloadService(validClient, _env, new DiagnosticLogger());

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
        var service = new NvidiaDriverDownloadService(httpClient, _env, logger);

        DriverDownloadResult result = await service.DownloadDriverAsync(
            CreateValidLookup() with { SuggestedFileName = "582.80-cancel.exe" },
            isDryRun: false,
            cancellationToken: cts.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.WasCancelled);
        Assert.False(File.Exists(result.TargetFilePath));
        Assert.False(File.Exists(result.TargetFilePath + ".part"));
        Assert.Contains(logger.Entries, e => e.Message.Contains("[INFO]", StringComparison.Ordinal));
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
