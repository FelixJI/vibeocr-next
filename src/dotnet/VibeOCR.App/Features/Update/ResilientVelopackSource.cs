using System.Runtime.ExceptionServices;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace VibeOCR.App.Features.Update;

/// <summary>
/// 单个更新包下载端点。公共镜像标记 <see cref="IsPublicMirror"/> 后，
/// 仅允许下载官方清单附带 SHA-256 摘要的更新包（完整性由 Velopack 既有校验保证）。
/// </summary>
internal sealed record VelopackPackageEndpoint(
    Uri BaseUri,
    IFileDownloader Downloader,
    bool IsPublicMirror = false);

/// <summary>
/// 将官方清单直连检查与更新包下载回退解耦的 <see cref="IUpdateSource"/>：
/// 清单检查固定走单一权威 feed（有限暂时性重试 + 语义有效性校验）；
/// 更新包下载按给定候选端点串行尝试，失败清理残片并切源，取消立即停止。
/// </summary>
internal sealed class ResilientVelopackSource : IUpdateSource
{
    private readonly VelopackFeedEndpoint _feedEndpoint;
    private readonly IReadOnlyList<VelopackPackageEndpoint> _packageEndpoints;
    private readonly UpdateTransportOptions _options;

    internal ResilientVelopackSource(
        VelopackFeedEndpoint feedEndpoint,
        IReadOnlyList<VelopackPackageEndpoint> packageEndpoints,
        UpdateTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(feedEndpoint);
        ArgumentNullException.ThrowIfNull(packageEndpoints);
        if (packageEndpoints.Count == 0)
        {
            throw new ArgumentException("At least one package endpoint is required.", nameof(packageEndpoints));
        }

        _feedEndpoint = feedEndpoint;
        _packageEndpoints = packageEndpoints;
        _options = options ?? UpdateTransportOptions.OfficialDefault;
    }

    public async Task<VelopackAssetFeed> GetReleaseFeed(
        IVelopackLogger logger,
        string? appId,
        string channel,
        Guid? stagingId = null,
        VelopackAsset? latestLocalRelease = null)
    {
        CancellationToken cancelToken = UpdateCancellationScope.Current;
        cancelToken.ThrowIfCancellationRequested();

        for (int retry = 0; ; retry++)
        {
            cancelToken.ThrowIfCancellationRequested();
            try
            {
                return await FetchAndValidateFeedOnceAsync(
                    logger, appId, channel, stagingId, latestLocalRelease, cancelToken).ConfigureAwait(false);
            }
            catch (Exception error) when (retry < _options.FeedMaxTransientRetries &&
                ResilientHttpFileDownloader.IsTransientError(error))
            {
                await Task.Delay(_options.FeedRetryDelay, cancelToken).ConfigureAwait(false);
            }
        }
    }

    public async Task DownloadReleaseEntry(
        IVelopackLogger logger,
        VelopackAsset releaseEntry,
        string localFile,
        Action<int> progress,
        CancellationToken cancelToken = default)
    {
        ArgumentNullException.ThrowIfNull(releaseEntry);
        ArgumentException.ThrowIfNullOrWhiteSpace(localFile);
        cancelToken.ThrowIfCancellationRequested();

        if (!IsSafeAssetFileName(releaseEntry.FileName))
        {
            throw new InvalidDataException($"更新包文件名不安全：{releaseEntry.FileName}");
        }

        bool hasSha256 = IsHexString(releaseEntry.SHA256, 64);
        string fullLocalFile = Path.GetFullPath(localFile);
        Exception? lastError = null;
        int attempted = 0;

        foreach (VelopackPackageEndpoint endpoint in _packageEndpoints)
        {
            cancelToken.ThrowIfCancellationRequested();

            if (endpoint.IsPublicMirror && !hasSha256)
            {
                continue;
            }

            if (attempted > 0)
            {
                progress?.Invoke(0);
            }
            attempted++;

            var attemptDownloader = new SizeGuardedAttemptDownloader(endpoint.Downloader, releaseEntry);
            var source = new SimpleWebSource(endpoint.BaseUri, attemptDownloader);

            try
            {
                await source.DownloadReleaseEntry(
                    logger,
                    releaseEntry,
                    fullLocalFile,
                    progress ?? (_ => { }),
                    cancelToken).ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (error is HttpRequestException or TimeoutException or
                IOException or InvalidDataException or OperationCanceledException)
            {
                // 每次传输只清理自己创建的临时文件，目标由 Velopack 管理。
                cancelToken.ThrowIfCancellationRequested();
                lastError = error;
            }
        }

        if (lastError is not null)
        {
            ExceptionDispatchInfo.Capture(lastError).Throw();
        }
        throw new InvalidDataException("没有可用的更新包下载源（公共镜像要求官方清单提供 SHA-256 摘要）。");
    }

    private async Task<VelopackAssetFeed> FetchAndValidateFeedOnceAsync(
        IVelopackLogger logger,
        string? appId,
        string channel,
        Guid? stagingId,
        VelopackAsset? latestLocalRelease,
        CancellationToken cancelToken)
    {
        using IDisposable cancelScope = UpdateCancellationScope.Begin(cancelToken);
        var source = new SimpleWebSource(_feedEndpoint.BaseUri, _feedEndpoint.Downloader);
        Task<VelopackAssetFeed> fetchTask = source.GetReleaseFeed(
            logger,
            appId,
            channel,
            stagingId,
            latestLocalRelease);

        VelopackAssetFeed feed;
        if (_feedEndpoint.Downloader is ResilientHttpFileDownloader)
        {
            feed = await fetchTask.ConfigureAwait(false);
        }
        else
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
            timeoutCts.CancelAfter(_options.FeedRequestTimeout);
            try
            {
                feed = await fetchTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancelToken.IsCancellationRequested &&
                timeoutCts.IsCancellationRequested)
            {
                throw new TimeoutException("检查更新请求超时。");
            }
        }

        ValidateFeed(feed, appId);
        return feed;
    }

    internal static void ValidateFeed(VelopackAssetFeed? feed, string? appId)
    {
        if (feed?.Assets is null || feed.Assets.Length == 0)
        {
            throw new InvalidDataException("更新清单为空，拒绝采纳。");
        }

        bool hasMatchingFull = false;
        foreach (VelopackAsset asset in feed.Assets)
        {
            if (asset is null)
            {
                throw new InvalidDataException("更新清单包含空资产条目。");
            }
            if (!IsSafeAssetFileName(asset.FileName))
            {
                throw new InvalidDataException($"更新清单包含不安全文件名：{asset.FileName}");
            }
            if (asset.Version is null)
            {
                throw new InvalidDataException($"更新清单资产缺少版本号：{asset.FileName}");
            }
            if (asset.Size <= 0)
            {
                throw new InvalidDataException($"更新清单资产大小无效：{asset.FileName}");
            }

            bool hasSha256 = !string.IsNullOrWhiteSpace(asset.SHA256);
            bool hasSha1 = !string.IsNullOrWhiteSpace(asset.SHA1);
            if (hasSha256 && !IsHexString(asset.SHA256, 64))
            {
                throw new InvalidDataException($"更新清单资产 SHA-256 格式无效：{asset.FileName}");
            }
            if (hasSha1 && !IsHexString(asset.SHA1, 40))
            {
                throw new InvalidDataException($"更新清单资产 SHA-1 格式无效：{asset.FileName}");
            }
            if (!hasSha256 && !hasSha1)
            {
                throw new InvalidDataException($"更新清单资产缺少校验摘要：{asset.FileName}");
            }

            bool matchesPackage = string.IsNullOrWhiteSpace(appId) ||
                string.Equals(asset.PackageId, appId, StringComparison.OrdinalIgnoreCase);
            if (matchesPackage && asset.Type == VelopackAssetType.Full)
            {
                hasMatchingFull = true;
            }
        }

        if (!hasMatchingFull)
        {
            throw new InvalidDataException("更新清单不包含适用于当前产品的完整包条目。");
        }
    }

    internal static bool IsSafeAssetFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (fileName.Contains('/') || fileName.Contains('\\') ||
            fileName.Contains(':') || fileName.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }
        return string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal);
    }

    internal static bool IsHexString(string? value, int expectedLength)
    {
        return value is not null && value.Length == expectedLength && value.All(Uri.IsHexDigit);
    }

    private sealed class SizeGuardedAttemptDownloader(
        IFileDownloader inner,
        VelopackAsset asset) : IFileDownloader
    {
        public Task<string> DownloadString(
            string url,
            IDictionary<string, string>? headers = null,
            double timeout = 30) =>
            inner.DownloadString(url, headers, timeout);

        public Task<byte[]> DownloadBytes(
            string url,
            IDictionary<string, string>? headers = null,
            double timeout = 30) =>
            inner.DownloadBytes(url, headers, timeout);

        public async Task DownloadFile(
            string url,
            string targetFile,
            Action<int> progress,
            IDictionary<string, string>? headers = null,
            double timeout = 30,
            CancellationToken cancelToken = default)
        {
            if (inner is ResilientHttpFileDownloader resilient)
            {
                await resilient.DownloadFileAsync(
                    url,
                    targetFile,
                    progress,
                    headers,
                    expectedSize: asset.Size > 0 ? asset.Size : null,
                    cancelToken).ConfigureAwait(false);
                return;
            }

            cancelToken.ThrowIfCancellationRequested();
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
                await inner.DownloadFile(
                    url,
                    tempFile,
                    progress,
                    headers,
                    timeout,
                    cancelToken).ConfigureAwait(false);
                var info = new FileInfo(tempFile);
                if (!info.Exists || info.Length == 0)
                {
                    throw new InvalidDataException("更新包文件为空。");
                }
                if (asset.Size > 0 && info.Length != asset.Size)
                {
                    throw new InvalidDataException(
                        $"更新包大小不匹配（期望 {asset.Size} 字节，实际 {info.Length} 字节）。");
                }
                cancelToken.ThrowIfCancellationRequested();
                File.Move(tempFile, fullTarget, overwrite: true);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    ResilientHttpFileDownloader.TryDeleteFile(tempFile);
                }
            }
        }
    }
}
