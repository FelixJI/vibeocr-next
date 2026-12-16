using System.Net;
using System.Net.Http.Headers;
using Velopack.Sources;

namespace VibeOCR.App.Features.Update;

/// <summary>
/// 更新网络传输超时与重试策略：元数据检查使用短有界超时，包下载禁用
/// HttpClient 短总时限，改用响应头超时 + 逐次读空闲超时。
/// </summary>
internal sealed record UpdateTransportOptions
{
    public TimeSpan FeedRequestTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public int FeedMaxTransientRetries { get; init; } = 1;
    public TimeSpan FeedRetryDelay { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan DownloadResponseHeadersTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan DownloadReadIdleTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxFeedBytes { get; init; } = 4 * 1024 * 1024;

    public static UpdateTransportOptions OfficialDefault { get; } = new();

    public static UpdateTransportOptions IsolatedDefault { get; } = new()
    {
        FeedMaxTransientRetries = 0,
    };
}

/// <summary>
/// 将 <c>CheckAsync(CancellationToken)</c> 的取消令牌桥接到不支持显式
/// <c>CancellationToken</c> 参数的 <see cref="IUpdateSource.GetReleaseFeed"/>
/// 与 <see cref="IFileDownloader.DownloadString"/> 调用链。
/// </summary>
internal static class UpdateCancellationScope
{
    private static readonly AsyncLocal<CancellationToken> AmbientToken = new();

    public static CancellationToken Current => AmbientToken.Value;

    public static IDisposable Begin(CancellationToken cancellationToken)
    {
        CancellationToken previous = AmbientToken.Value;
        AmbientToken.Value = cancellationToken;
        return new Scope(previous);
    }

    private sealed class Scope(CancellationToken previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            AmbientToken.Value = previous;
        }
    }
}

/// <summary>
/// 带短有界检查超时、响应头/读空闲下载超时、HTML/大小/截断防护及残片清理的
/// Velopack <see cref="IFileDownloader"/> 实现；包摘要校验统一交由 Velopack
/// 既有权威校验承担，不重复计算哈希。
/// </summary>
internal class ResilientHttpFileDownloader : IFileDownloader
{
    private const int DownloadBufferSize = 81920;

    private readonly UpdateTransportOptions _options;
    private readonly Func<HttpMessageHandler>? _handlerFactory;

    internal ResilientHttpFileDownloader(
        UpdateTransportOptions? options = null,
        Func<HttpMessageHandler>? handlerFactory = null)
    {
        _options = options ?? UpdateTransportOptions.OfficialDefault;
        _handlerFactory = handlerFactory;
    }

    internal UpdateTransportOptions Options => _options;

    public Task<string> DownloadString(
        string url,
        IDictionary<string, string>? headers = null,
        double timeout = 30) =>
        DownloadStringAsync(url, headers, UpdateCancellationScope.Current);

    public Task<byte[]> DownloadBytes(
        string url,
        IDictionary<string, string>? headers = null,
        double timeout = 30) =>
        DownloadBytesAsync(url, headers, UpdateCancellationScope.Current);

    public Task DownloadFile(
        string url,
        string targetFile,
        Action<int> progress,
        IDictionary<string, string>? headers = null,
        double timeout = 30,
        CancellationToken cancelToken = default) =>
        DownloadFileAsync(
            url,
            targetFile,
            progress,
            headers,
            expectedSize: null,
            cancelToken);

    internal async Task<string> DownloadStringAsync(
        string url,
        IDictionary<string, string>? headers,
        CancellationToken cancellationToken)
    {
        byte[] bytes = await DownloadMetadataBytesAsync(url, headers, cancellationToken)
            .ConfigureAwait(false);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    internal Task<byte[]> DownloadBytesAsync(
        string url,
        IDictionary<string, string>? headers,
        CancellationToken cancellationToken) =>
        DownloadMetadataBytesAsync(url, headers, cancellationToken);

    internal async Task DownloadFileAsync(
        string url,
        string targetFile,
        Action<int>? progress,
        IDictionary<string, string>? headers,
        long? expectedSize,
        CancellationToken cancelToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFile);
        cancelToken.ThrowIfCancellationRequested();

        Uri requestUri = ParseRequestUri(url);
        string fullTarget = Path.GetFullPath(targetFile);
        string? directory = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempFile = $"{fullTarget}.part.{Guid.NewGuid():N}";
        bool committed = false;

        try
        {
            using HttpMessageHandler handler = CreateHttpMessageHandler();
            using HttpClient client = CreateHttpClient(handler, headers);
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);

            using HttpResponseMessage response = await SendHeadersWithTimeoutAsync(
                client,
                request,
                _options.DownloadResponseHeadersTimeout,
                "下载更新响应头超时。",
                cancelToken).ConfigureAwait(false);

            EnsureSafeSuccessResponse(requestUri, response, rejectHtml: true);

            long? contentLength = response.Content.Headers.ContentLength;
            if (contentLength is 0)
            {
                throw new InvalidDataException("更新源返回了空的更新包响应。");
            }
            if (expectedSize is > 0 && contentLength is > 0 && contentLength.Value != expectedSize.Value)
            {
                throw new InvalidDataException(
                    $"更新包大小不匹配（期望 {expectedSize.Value} 字节，响应头为 {contentLength.Value} 字节）。");
            }

            long? progressTotal = contentLength is > 0
                ? contentLength
                : expectedSize is > 0
                    ? expectedSize
                    : null;

            long totalRead = 0;
            int lastPercent = -1;

            await using (Stream responseStream = await ReadResponseStreamWithTimeoutAsync(
                response,
                _options.DownloadResponseHeadersTimeout,
                "读取更新响应流超时。",
                cancelToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                tempFile,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                DownloadBufferSize,
                useAsync: true))
            {
                byte[] buffer = new byte[DownloadBufferSize];
                while (true)
                {
                    cancelToken.ThrowIfCancellationRequested();
                    int bytesRead = await ReadChunkWithIdleTimeoutAsync(
                        responseStream,
                        buffer,
                        _options.DownloadReadIdleTimeout,
                        cancelToken).ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        break;
                    }

                    totalRead += bytesRead;
                    if (expectedSize is > 0 && totalRead > expectedSize.Value)
                    {
                        throw new InvalidDataException(
                            $"更新包大小超出清单声明（期望 {expectedSize.Value} 字节）。");
                    }
                    if (contentLength is > 0 && totalRead > contentLength.Value)
                    {
                        throw new InvalidDataException(
                            $"更新包大小超出响应头声明（期望 {contentLength.Value} 字节）。");
                    }

                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancelToken)
                        .ConfigureAwait(false);

                    if (progress is not null && progressTotal is > 0)
                    {
                        int percent = (int)Math.Clamp((totalRead * 100L) / progressTotal.Value, 0, 100);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            progress(percent);
                        }
                    }
                }

                await fileStream.FlushAsync(cancelToken).ConfigureAwait(false);
            }

            if (totalRead == 0)
            {
                throw new InvalidDataException("更新源返回了空的更新包内容。");
            }
            if (contentLength is > 0 && totalRead != contentLength.Value)
            {
                throw new IOException(
                    $"更新包下载被截断（已接收 {totalRead}/{contentLength.Value} 字节）。");
            }
            if (expectedSize is > 0 && totalRead != expectedSize.Value)
            {
                throw new InvalidDataException(
                    $"更新包大小不匹配（期望 {expectedSize.Value} 字节，实际 {totalRead} 字节）。");
            }

            cancelToken.ThrowIfCancellationRequested();
            File.Move(tempFile, fullTarget, overwrite: true);
            committed = true;

            if (progress is not null && lastPercent < 100)
            {
                progress(100);
            }
        }
        finally
        {
            if (!committed)
            {
                TryDeleteFile(tempFile);
            }
        }
    }

    protected virtual HttpMessageHandler CreateHttpMessageHandler() =>
        _handlerFactory is not null
            ? _handlerFactory()
            : new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
            };

    private async Task<byte[]> DownloadMetadataBytesAsync(
        string url,
        IDictionary<string, string>? headers,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        cancellationToken.ThrowIfCancellationRequested();

        Uri requestUri = ParseRequestUri(url);
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestCts.CancelAfter(_options.FeedRequestTimeout);

        try
        {
            using HttpMessageHandler handler = CreateHttpMessageHandler();
            using HttpClient client = CreateHttpClient(handler, headers);
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestCts.Token)
                .ConfigureAwait(false);

            EnsureSafeSuccessResponse(requestUri, response, rejectHtml: true);

            long? contentLength = response.Content.Headers.ContentLength;
            if (contentLength is > 0 && contentLength.Value > _options.MaxFeedBytes)
            {
                throw new InvalidDataException(
                    $"更新清单响应过大（{contentLength.Value} 字节，上限 {_options.MaxFeedBytes} 字节）。");
            }

            await using Stream stream = await response.Content
                .ReadAsStreamAsync(requestCts.Token)
                .ConfigureAwait(false);
            using var memory = new MemoryStream();
            byte[] buffer = new byte[16384];
            while (true)
            {
                int bytesRead = await stream
                    .ReadAsync(buffer.AsMemory(), requestCts.Token)
                    .ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    break;
                }
                if (memory.Length + bytesRead > _options.MaxFeedBytes)
                {
                    throw new InvalidDataException(
                        $"更新清单响应超出上限（{_options.MaxFeedBytes} 字节）。");
                }
                memory.Write(buffer, 0, bytesRead);
            }
            return memory.ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
            requestCts.IsCancellationRequested)
        {
            throw new TimeoutException("检查更新请求超时。");
        }
    }

    private static HttpClient CreateHttpClient(
        HttpMessageHandler handler,
        IDictionary<string, string>? headers)
    {
        var client = new HttpClient(handler, disposeHandler: false)
        {
            // 禁用 HttpClient 固定总时长超时，由响应头超时与读空闲超时分段控制。
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(HttpClientFileDownloader.UserAgent);
        if (headers is not null)
        {
            foreach ((string key, string value) in headers)
            {
                if (string.Equals(key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    client.DefaultRequestHeaders.UserAgent.Clear();
                }
                client.DefaultRequestHeaders.TryAddWithoutValidation(key, value);
            }
        }
        return client;
    }

    private static async Task<HttpResponseMessage> SendHeadersWithTimeoutAsync(
        HttpClient client,
        HttpRequestMessage request,
        TimeSpan timeout,
        string timeoutMessage,
        CancellationToken cancelToken)
    {
        using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
        headersCts.CancelAfter(timeout);
        try
        {
            return await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancelToken.IsCancellationRequested &&
            headersCts.IsCancellationRequested)
        {
            throw new TimeoutException(timeoutMessage);
        }
    }

    private static async Task<Stream> ReadResponseStreamWithTimeoutAsync(
        HttpResponseMessage response,
        TimeSpan timeout,
        string timeoutMessage,
        CancellationToken cancelToken)
    {
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
        streamCts.CancelAfter(timeout);
        try
        {
            return await response.Content
                .ReadAsStreamAsync(streamCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancelToken.IsCancellationRequested &&
            streamCts.IsCancellationRequested)
        {
            throw new TimeoutException(timeoutMessage);
        }
    }

    private static async Task<int> ReadChunkWithIdleTimeoutAsync(
        Stream stream,
        byte[] buffer,
        TimeSpan idleTimeout,
        CancellationToken cancelToken)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
        readCts.CancelAfter(idleTimeout);
        try
        {
            return await stream
                .ReadAsync(buffer.AsMemory(), readCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancelToken.IsCancellationRequested &&
            readCts.IsCancellationRequested)
        {
            throw new TimeoutException("下载更新数据流空闲超时。");
        }
    }

    private static Uri ParseRequestUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"不支持的更新地址：{url}");
        }
        return uri;
    }

    private static void EnsureSafeSuccessResponse(
        Uri initialUri,
        HttpResponseMessage response,
        bool rejectHtml)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"更新源返回 HTTP {(int)response.StatusCode} ({response.ReasonPhrase})。",
                inner: null,
                statusCode: response.StatusCode);
        }

        Uri? finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is not null &&
            string.Equals(initialUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("更新源发生不安全的 HTTPS 降级重定向，已拒绝响应。");
        }

        if (rejectHtml && IsHtmlMediaType(response.Content.Headers.ContentType))
        {
            throw new InvalidDataException("更新源返回了 HTML 页面而非有效更新数据。");
        }
    }

    private static bool IsHtmlMediaType(MediaTypeHeaderValue? contentType)
    {
        string? mediaType = contentType?.MediaType;
        return string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase);
    }

    internal static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static bool IsTransientError(Exception error) => error switch
    {
        TimeoutException => true,
        IOException => true,
        HttpRequestException http => http.StatusCode is null
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout,
        _ => false,
    };
}
