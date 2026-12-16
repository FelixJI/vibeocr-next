using System.Net;
using System.Text;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;
using VibeOCR.App.Features.Update;
using Xunit;

namespace VibeOCR.App.Tests;

/// <summary>
/// 更新传输韧性回归：短有界检查超时、HTML/清单校验、下载串行切源、
/// 公共镜像 SHA-256 安全边界、取消清理残片，全部无真实网络。
/// </summary>
public sealed class ResilientUpdateTransportTests
{
    private static readonly Uri OfficialBase = new(VelopackFeedFactory.DirectBaseUrl);
    private static readonly Uri MirrorBase = new("https://gh-proxy.com/https://github.com/");
    private const string PackageName = "VibeOCRNext-win-full-2.0.0.nupkg";
    private const int PackageSize = 4096;

    private static readonly IVelopackLogger NoopLogger = new NoopVelopackLogger();

    [Fact]
    public async Task FeedRequestTimesOutWithinBoundedBudgetAndRetriesOnce()
    {
        var options = new UpdateTransportOptions
        {
            FeedRequestTimeout = TimeSpan.FromMilliseconds(200),
            FeedMaxTransientRetries = 1,
            FeedRetryDelay = TimeSpan.FromMilliseconds(10),
        };
        int hits = 0;
        var downloader = new ResilientHttpFileDownloader(
            options,
            () => new StubHandler(async (_, ct) =>
            {
                Interlocked.Increment(ref hits);
                await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

        var source = new ResilientVelopackSource(
            new VelopackFeedEndpoint(OfficialBase, downloader),
            SingleRoute(OfficialBase, downloader));

        DateTimeOffset start = DateTimeOffset.UtcNow;
        await Assert.ThrowsAsync<TimeoutException>(() =>
            source.GetReleaseFeed(NoopLogger, VelopackUpdateCoordinator.PackId, VelopackUpdateCoordinator.Channel));

        Assert.Equal(2, hits);
        Assert.True(DateTimeOffset.UtcNow - start < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task FeedHtmlPageIsRejected()
    {
        var downloader = new ResilientHttpFileDownloader(
            UpdateTransportOptions.IsolatedDefault,
            () => new StubHandler((_, _) => Task.FromResult(HtmlResponse())));
        var source = new ResilientVelopackSource(
            new VelopackFeedEndpoint(OfficialBase, downloader),
            SingleRoute(OfficialBase, downloader));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            source.GetReleaseFeed(NoopLogger, VelopackUpdateCoordinator.PackId, VelopackUpdateCoordinator.Channel));
    }

    [Fact]
    public async Task MalformedFeedIsRejectedBeforeAdoption()
    {
        var source = CreateSourceWithFeed(SampleFeed(fileName: "../evil.nupkg"));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            source.GetReleaseFeed(NoopLogger, VelopackUpdateCoordinator.PackId, VelopackUpdateCoordinator.Channel));
    }

    [Fact]
    public async Task EmptyFeedIsRejected()
    {
        var source = CreateSourceWithFeed("{\"Assets\":[]}");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            source.GetReleaseFeed(NoopLogger, VelopackUpdateCoordinator.PackId, VelopackUpdateCoordinator.Channel));
    }

    [Fact]
    public async Task PublicMirrorWithoutOfficialSha256IsNeverContacted()
    {
        var recorder = new RecordingDownloader();
        var source = new ResilientVelopackSource(
            new VelopackFeedEndpoint(OfficialBase, new FakeFeedDownloader(SampleFeed(sha256: null))),
            new[]
            {
                new VelopackPackageEndpoint(OfficialBase, recorder, IsPublicMirror: false),
                new VelopackPackageEndpoint(MirrorBase, recorder, IsPublicMirror: true),
            });

        await source.GetReleaseFeed(NoopLogger, VelopackUpdateCoordinator.PackId, VelopackUpdateCoordinator.Channel);

        using var temp = new TempDir();
        string target = Path.Combine(temp.Path, "pkg.zip");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            source.DownloadReleaseEntry(
                NoopLogger,
                Asset(sha256: null),
                target,
                _ => { },
                CancellationToken.None));

        // 仅尝试官方端点；镜像因缺少官方 SHA-256 摘要被跳过。
        Assert.DoesNotContain(recorder.Urls, url => url.Host == "gh-proxy.com");
        Assert.Single(recorder.Urls, url => url.Host == "github.com");
    }

    [Fact]
    public async Task DownloadFallsBackToMirrorWhenOfficialPackageFailsAndCleansPartials()
    {
        var handler = new SequenceHandler(request =>
            request.RequestUri!.Host == "github.com"
                ? Task.FromResult(Failure(HttpStatusCode.ServiceUnavailable))
                : Task.FromResult(PackageResponse(Bytes(PackageSize))));
        var downloader = new ResilientHttpFileDownloader(
            UpdateTransportOptions.IsolatedDefault, () => handler);
        var source = new ResilientVelopackSource(
            new VelopackFeedEndpoint(OfficialBase, new FakeFeedDownloader(SampleFeed())),
            new[]
            {
                new VelopackPackageEndpoint(OfficialBase, downloader, IsPublicMirror: false),
                new VelopackPackageEndpoint(MirrorBase, downloader, IsPublicMirror: true),
            });

        await source.GetReleaseFeed(NoopLogger, VelopackUpdateCoordinator.PackId, VelopackUpdateCoordinator.Channel);

        using var temp = new TempDir();
        string target = Path.Combine(temp.Path, "pkg.zip");
        var progress = new List<int>();
        await source.DownloadReleaseEntry(NoopLogger, Asset(new string('a', 64)), target, progress.Add, CancellationToken.None);

        Assert.True(File.Exists(target));
        Assert.Equal(PackageSize, new FileInfo(target).Length);
        Assert.Empty(Directory.GetFiles(temp.Path, "*.part.*"));
        Assert.Contains(handler.Requests, r => r.Host == "github.com");
        Uri mirrorAttempt = Assert.Single(handler.Requests, r => r.Host == "gh-proxy.com");
        Assert.StartsWith(MirrorBase.AbsoluteUri, mirrorAttempt.AbsoluteUri);
        Assert.Contains(0, progress);
    }

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task StalledPackageBodyTimesOutAndRemovesTempFile()
    {
        var options = new UpdateTransportOptions { DownloadReadIdleTimeout = TimeSpan.FromMilliseconds(100) };
        var downloader = new ResilientHttpFileDownloader(options, () => new StubHandler((_, _) =>
        {
            var content = new StreamContent(new StalledStream());
            content.Headers.ContentLength = PackageSize;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        using var temp = new TempDir();
        await Assert.ThrowsAsync<TimeoutException>(() => downloader.DownloadFileAsync(
            VelopackFeedFactory.DirectBaseUrl + PackageName,
            Path.Combine(temp.Path, PackageName), null, null, PackageSize, CancellationToken.None)
            );
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task CancelledDownloadLeavesNoPartialFile()
    {
        var cts = new CancellationTokenSource();
        var handler = new StubHandler(async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return PackageResponse(Bytes(PackageSize));
        });
        var downloader = new ResilientHttpFileDownloader(
            UpdateTransportOptions.IsolatedDefault, () => handler);

        using var temp = new TempDir();
        string target = Path.Combine(temp.Path, "pkg.zip");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            downloader.DownloadFileAsync(
                VelopackFeedFactory.DirectBaseUrl + PackageName,
                target,
                null,
                null,
                expectedSize: PackageSize,
                cancelToken: cts.Token));

        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(temp.Path, "*.part.*"));
    }

    [Fact]
    public async Task TruncatedPackageIsRejected()
    {
        // 响应头声明 4096 字节，但实际只发送 2048 字节。
        var handler = new StubHandler((_, _) => Task.FromResult(PackageResponse(Bytes(2048), contentLengthOverride: PackageSize)));
        var downloader = new ResilientHttpFileDownloader(
            UpdateTransportOptions.IsolatedDefault, () => handler);

        using var temp = new TempDir();
        string target = Path.Combine(temp.Path, "pkg.zip");
        await Assert.ThrowsAsync<IOException>(() =>
            downloader.DownloadFileAsync(
                VelopackFeedFactory.DirectBaseUrl + PackageName,
                target,
                null,
                null,
                expectedSize: PackageSize,
                cancelToken: CancellationToken.None));

        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(temp.Path, "*.part.*"));
    }

    private static VelopackPackageEndpoint[] SingleRoute(Uri baseUri, IFileDownloader downloader) =>
        [new(baseUri, downloader, IsPublicMirror: false)];

    private static ResilientVelopackSource CreateSourceWithFeed(string json)
    {
        var feedDownloader = new FakeFeedDownloader(json);
        return new ResilientVelopackSource(
            new VelopackFeedEndpoint(OfficialBase, feedDownloader),
            SingleRoute(OfficialBase, feedDownloader));
    }

    private static VelopackAsset Asset(string? sha256 = null) => new()
    {
        PackageId = VelopackUpdateCoordinator.PackId,
        Version = new SemanticVersion(2, 0, 0),
        Type = VelopackAssetType.Full,
        FileName = PackageName,
        SHA256 = sha256,
        SHA1 = new string('b', 40),
        Size = PackageSize,
    };

    private static string SampleFeed(string? sha256 = null, string? fileName = null) => $$"""
        {"Assets":[{"PackageId":"{{VelopackUpdateCoordinator.PackId}}","Version":"2.0.0","Type":"Full",
        "FileName":"{{fileName ?? PackageName}}","SHA256":"{{sha256 ?? new string('a', 64)}}",
        "SHA1":"{{new string('b', 40)}}","Size":{{PackageSize}},"NotesMarkdown":""}]}
        """;

    private static byte[] Bytes(int length)
    {
        var bytes = new byte[length];
        new Random(12345).NextBytes(bytes);
        return bytes;
    }

    private static HttpResponseMessage HtmlResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("<html><body>mirror error</body></html>", Encoding.UTF8, "text/html"),
    };

    private static HttpResponseMessage Failure(HttpStatusCode status) => new(status)
    {
        Content = new StringContent("unavailable", Encoding.UTF8, "text/plain"),
    };

    private static HttpResponseMessage PackageResponse(byte[] bytes, long? contentLengthOverride = null)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        if (contentLengthOverride is { } length)
        {
            content.Headers.ContentLength = length;
        }
        return response;
    }

    private sealed class NoopVelopackLogger : IVelopackLogger
    {
        public void Log(VelopackLogLevel logLevel, string? message, Exception? exception) { }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class SequenceHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return await respond(request);
        }
    }

    private sealed class FakeFeedDownloader(string json) : IFileDownloader
    {
        public Task<string> DownloadString(
            string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
            Task.FromResult(json);

        public Task<byte[]> DownloadBytes(
            string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
            Task.FromResult(Encoding.UTF8.GetBytes(json));

        public Task DownloadFile(
            string url, string targetFile, Action<int> progress,
            IDictionary<string, string>? headers = null, double timeout = 30,
            CancellationToken cancelToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingDownloader : IFileDownloader
    {
        public List<Uri> Urls { get; } = [];

        public Task<string> DownloadString(
            string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
            throw new NotSupportedException();

        public Task<byte[]> DownloadBytes(
            string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
            throw new NotSupportedException();

        public Task DownloadFile(
            string url, string targetFile, Action<int> progress,
            IDictionary<string, string>? headers = null, double timeout = 30,
            CancellationToken cancelToken = default)
        {
            Urls.Add(new Uri(url));
            return Task.CompletedTask;
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"vibeocr-{Guid.NewGuid():N}");

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
