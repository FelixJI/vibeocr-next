using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Inference;
using VibeOCR.App.Services;
using VibeOCR.App.Web;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Inference;

namespace VibeOCR.App.Workbench;

internal sealed class WorkbenchResourcesOwner(
  WorkbenchResourceBroker resourceBroker, string resourceRoot, WorkbenchOperations operations,
  Action<string, CancellationTokenSource>? startPreviewTimeout = null)
{
  private readonly object gate = new();
  private readonly List<string> generatedFiles = [];
  private readonly Dictionary<string, string> resourceFiles = new(StringComparer.Ordinal);
  private const int MaxPreviewImageBytes = 8 * 1024 * 1024;
  private const long MaxPreviewBytes = 256L * 1024 * 1024;
  private static readonly TimeSpan PreviewLifetime = TimeSpan.FromHours(1);
  // 本地原文不排在 Runtime 取图之后。文字串行编码，与三路图片共享预览字节上限。
  private readonly SemaphoreSlim imagePreviewSlots = new(3);
  private readonly SemaphoreSlim textPreviewSlot = new(1);
  private readonly Dictionary<string, DeferredPreview> deferredPreviews = new(StringComparer.Ordinal);
  private long previewBytes;

  private enum PreviewKind { Image, Text }

  private sealed class DeferredPreview(string path)
  {
    internal string Path { get; } = path;
    internal CancellationTokenSource Cancellation { get; } = new();
    internal string Url { get; set; } = "";
    // 空文本也是有效的预览文件，null 才代表尚未落盘。
    internal long? OwnedBytes;
    internal bool Writing;
    internal Lazy<Task> Preparation { get; set; } = null!;
  }

  private sealed class StructuredAssets(IReadOnlyList<WorkbenchResourceReference> children)
  {
    internal IReadOnlyList<WorkbenchResourceReference> Children { get; set; } = children;
    internal IReadOnlyDictionary<string, string>? ImageUrls { get; set; }
    internal int Owners = 1;
  }

  private readonly Dictionary<string, StructuredAssets> structuredResourceChildren = new(StringComparer.Ordinal);
  private readonly Dictionary<string, string> structuredResourceFiles = new(StringComparer.Ordinal);

  internal string NewProjectExtractionPath()
  {
    if ((File.GetAttributes(resourceRoot) & FileAttributes.ReparsePoint) != 0)
      throw new IOException("工程临时目录不可经过重解析点。");
    DirectoryInfo extractionRoot = Directory.CreateDirectory(Path.Combine(resourceRoot, "project-open"));
    if ((extractionRoot.Attributes & FileAttributes.ReparsePoint) != 0)
      throw new IOException("工程临时目录不可经过重解析点。");
    return Path.Combine(extractionRoot.FullName, Guid.NewGuid().ToString("N"));
  }

  internal Task<WorkbenchResourceReference?> PublishStructuredResultAsync(
    RecognitionViewModel viewModel,
    CancellationToken cancellationToken)
    => PublishStructuredResultAsync(viewModel.Result, viewModel.FetchResultAssetAsync, cancellationToken);

  internal Task<WorkbenchResourceReference?> PublishStructuredResultAsync(
    RecognizeResponse? result,
    Func<string, string, string, CancellationToken, Task<byte[]>> fetchAsset,
    CancellationToken cancellationToken,
    bool deferImages = false)
  {
    // 纯文本 OCR 无 content_list：用权威 text_blocks 合成 lines 区块
    // （modes 为展示/复制的拼接权威），供结果面板的排版模式、低置信度
    // 提示与行内联编辑使用；结构化结果仍优先使用 content_list。
    if (result?.ContentBlocks is not { Length: > 0 } && result?.RawBlocks is { Length: > 0 })
    {
      JsonObject? linesBlock = RecognitionLinesBlock.BuildBlock(
        result.RawBlocks, result.RawText ?? result.Text);
      if (linesBlock is not null)
      {
        return PublishStructuredJsonAsync([linesBlock], cancellationToken);
      }
    }
    return PublishStructuredResultAsync(
      result?.ContentBlocks,
      fetchAsset,
      cancellationToken,
      deferImages);
  }

  internal async Task<WorkbenchResourceReference?> PublishEditedTableAsync(
    string sourceUri, int blockIndex, JsonElement editedBlock, CancellationToken cancellationToken)
  {
    await using WorkbenchResourceResponse original = await resourceBroker.OpenAsync(new Uri(sourceUri), cancellationToken);
    if (await JsonNode.ParseAsync(original.Content, cancellationToken: cancellationToken) is not JsonArray blocks ||
      (uint)blockIndex >= blocks.Count || blocks[blockIndex] is not JsonObject previous)
      throw new InvalidOperationException("表格资源已失效，请刷新后重试。");
    JsonObject updated = JsonNode.Parse(editedBlock.GetRawText())!.AsObject();
    // Keep the host's authorized image projection (including an unavailable image)
    // while replacing only this block. The stored OCR job may already have expired.
    updated.Remove("image");
    if (previous.TryGetPropertyValue("image", out JsonNode? publishedImage))
      updated["image"] = publishedImage?.DeepClone();
    blocks[blockIndex] = updated;
    return await PublishStructuredJsonAsync(blocks, cancellationToken, sourceUri);
  }

  private async Task<WorkbenchResourceReference?> PublishStructuredJsonAsync(
    JsonArray json, CancellationToken cancellationToken, string? shareChildrenOf = null)
  {
    (WorkbenchResourceReference structured, string structuredPath) =
      await PublishFileAsync(
        Encoding.UTF8.GetBytes(json.ToJsonString()),
        "application/json; charset=utf-8", ".json", cancellationToken);
    lock (gate)
    {
      StructuredAssets assets;
      if (shareChildrenOf is null)
        assets = new([]);
      else if (structuredResourceChildren.TryGetValue(shareChildrenOf, out var shared))
      {
        assets = shared;
        assets.Owners++;
      }
      else
      {
        ReleaseResource(structured);
        throw new InvalidOperationException("结构化结果已更新，请刷新后重试。");
      }
      structuredResourceFiles[structured.Url] = structuredPath;
      structuredResourceChildren[structured.Url] = assets;
      return assets.ImageUrls is null ? structured : structured with { ImageUrls = assets.ImageUrls };
    }
  }

  /// <summary>
  /// 结构化结果与授权图片资产的唯一发布路径：单次/批量项/PDF 页共用，
  /// 不复制三套。图片经 job/item/asset 授权取回后以 opaque 资源发布；
  /// 最终 JSON 也注册进剪贴板复制的资源表，供 CopyStructuredResultAsync
  /// 重读权威内容。
  /// </summary>
  internal async Task<WorkbenchResourceReference?> PublishStructuredResultAsync(
    JsonElement[]? blocks,
    Func<string, string, string, CancellationToken, Task<byte[]>>? fetchAsset,
    CancellationToken cancellationToken,
    bool deferImages = false)
  {
    if (blocks is not { Length: > 0 } content) return null;
    List<WorkbenchResourceReference> children = [];
    bool adopted = false;
    try
    {
      JsonArray json = [];
      int imageCount = 0;
      foreach (JsonElement block in content)
      {
        cancellationToken.ThrowIfCancellationRequested();
        JsonNode? node = JsonNode.Parse(block.GetRawText());
        if (node is not JsonObject item)
        {
          json.Add(node);
          continue;
        }
        if (item["type"] is JsonValue kind && kind.TryGetValue<string>(out string? type) &&
            string.Equals(type, "seal", StringComparison.OrdinalIgnoreCase))
        {
          // Keep the source index stable for table/cell commands; publish no retired content or image.
          json.Add(null);
          continue;
        }
        if (item["image"] is JsonObject asset)
        {
          // resource 只承载宿主发布的 opaque 资源引用：wire 原样携带的
          // 不可信副本先清除，成功取回后再写回权威引用。
          asset.Remove("resource");
          if (++imageCount > 32)
          {
            asset["available"] = false;
            asset["reason"] = "本项图片数量超过 32 张预览上限";
          }
          else if (!(asset["available"] is JsonValue available &&
            available.TryGetValue<bool>(out bool canRead) && !canRead) &&
            fetchAsset is not null &&
            asset["job_id"] is JsonValue job && job.TryGetValue<string>(out string? jobId) &&
            asset["item_id"] is JsonValue sourceItem && sourceItem.TryGetValue<string>(out string? itemId) &&
            asset["asset_id"] is JsonValue identity && identity.TryGetValue<string>(out string? assetId))
          {
            try
            {
              WorkbenchResourceReference reference = deferImages
                ? LeasePreviewImage(token => fetchAsset(jobId!, itemId!, assetId!, token), "image/png")
                : await PublishBytesAsync(await fetchAsset(jobId!, itemId!, assetId!, cancellationToken),
                    "image/png", ".png", cancellationToken);
              children.Add(reference);
              asset["resource"] = JsonSerializer.SerializeToNode(new
              {
                url = reference.Url,
                mediaType = reference.MediaType,
                byteLength = reference.ByteLength,
              });
            }
            // HttpClient 超时按图片降级；调用者取消仍向上传播。
            catch (Exception error) when (error is IOException or
              ArgumentException or NotSupportedException or InferenceClientException or
              HttpRequestException or VibeOCR.Runtime.Client.RuntimeClientException or
              InvalidDataException or InferenceClientNotAttachedException ||
              error is OperationCanceledException { InnerException: TimeoutException } &&
              !cancellationToken.IsCancellationRequested)
            {
              asset["available"] = false;
              asset["reason"] = "结果图片已失效或无法读取";
            }
          }
        }
        json.Add(item);
      }
      (WorkbenchResourceReference structured, string structuredPath) =
        await PublishFileAsync(
          Encoding.UTF8.GetBytes(json.ToJsonString()),
          "application/json; charset=utf-8", ".json", cancellationToken);
      lock (gate)
      {
        structuredResourceFiles[structured.Url] = structuredPath;
        structuredResourceChildren[structured.Url] = new(children); adopted = true;
      }
      return structured;
    }
    finally { if (!adopted) foreach (WorkbenchResourceReference child in children) ReleaseResource(child); }
  }

  // The installed Runtime retains terminal job assets for one hour. Preview GETs
  // started inside that window share one local acquisition per URI. Downloads
  // finish or fail within a finite deadline and never keep a Runtime job alive.
  internal WorkbenchResourceReference LeasePreviewImage(
    Func<CancellationToken, Task<byte[]>> fetch, string mediaType, bool fromRuntime = true) =>
    LeasePreview(PreviewKind.Image, fetch, mediaType, ExtensionForMediaType(mediaType),
      fromRuntime ? MaxPreviewImageBytes : MaxPreviewBytes);

  // 仅在用户查看原文时编码与落盘，沿用图片预览的租约、总量上限和回收路径。
  internal WorkbenchResourceReference LeasePreviewText(string text) => LeasePreview(
    PreviewKind.Text,
    token => Task.Run(() =>
    {
      if (text.Length > MaxPreviewBytes / 3 && Encoding.UTF8.GetByteCount(text) > MaxPreviewBytes)
        throw new IOException("结果文字超过预览字节上限。");
      token.ThrowIfCancellationRequested();
      return Encoding.UTF8.GetBytes(text);
    }, token),
    "text/plain; charset=utf-8", ".txt", MaxPreviewBytes);

  private WorkbenchResourceReference LeasePreview(
    PreviewKind kind, Func<CancellationToken, Task<byte[]>> fetch, string mediaType, string extension, long maxBytes)
  {
    string relative = Path.Combine("session", $"{Guid.NewGuid():N}{extension}");
    string path = Path.Combine(resourceRoot, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    var preview = new DeferredPreview(path);
    CancellationToken owner = preview.Cancellation.Token;
    lock (gate)
    {
      try
      {
        preview.Preparation = new Lazy<Task>(() => PreparePreviewAsync(preview, kind, fetch, maxBytes, owner));
        WorkbenchResourceLease lease = resourceBroker.LeaseDeferred(relative, mediaType, PreviewLifetime, preview.Preparation);
        preview.Url = lease.Uri.AbsoluteUri;
        deferredPreviews.Add(preview.Url, preview);
        // The file length is known only when the GET prepares the preview.
        return new WorkbenchResourceReference(lease.Uri.AbsoluteUri, mediaType, 0);
      }
      catch
      {
        preview.Cancellation.Dispose();
        throw;
      }
    }
  }

  private async Task PreparePreviewAsync(
    DeferredPreview preview, PreviewKind kind, Func<CancellationToken, Task<byte[]>> fetch, long maxBytes, CancellationToken owner)
  {
    // Enroll before writing. The GET owns per-resource failures, while shutdown awaits settlement.
    var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    operations.Track(settled.Task);
    try
    {
      using var deadline = CancellationTokenSource.CreateLinkedTokenSource(owner, operations.Token);
      CancellationToken token = deadline.Token;
      SemaphoreSlim slots = kind == PreviewKind.Text ? textPreviewSlot : imagePreviewSlots;
      await slots.WaitAsync(token);
      try
      {
        // Counting queue time would let unrelated slow previews time out this fetch.
        if (startPreviewTimeout is null) deadline.CancelAfter(TimeSpan.FromSeconds(30));
        else startPreviewTimeout(preview.Path, deadline);
        byte[] bytes = await fetch(token);
        lock (gate)
        {
          token.ThrowIfCancellationRequested();
          if (bytes.Length == 0 && kind == PreviewKind.Image) throw new IOException("预览图片为空。");
          if (bytes.Length > maxBytes || previewBytes + bytes.Length > MaxPreviewBytes)
            throw new IOException("结果内容超过预览字节上限。");
          preview.OwnedBytes = bytes.Length;
          preview.Writing = true;
          previewBytes += bytes.Length;
        }
        bool adopted = false;
        try
        {
          await File.WriteAllBytesAsync(preview.Path, bytes, token);
          token.ThrowIfCancellationRequested();
          adopted = true;
        }
        finally
        {
          lock (gate)
          {
            preview.Writing = false;
            bool revoked = preview.Cancellation.IsCancellationRequested;
            if (!adopted || revoked) DeletePreviewFile(preview);
            if (revoked) ForgetPreview(preview);
          }
        }
      }
      finally { slots.Release(); }
    }
    finally { settled.SetResult(); }
  }

  private void DeletePreviewFile(DeferredPreview preview)
  {
    if (preview.OwnedBytes is not { } bytes) return;
    File.Delete(preview.Path);
    previewBytes -= bytes;
    preview.OwnedBytes = null;
  }

  private void ForgetPreview(DeferredPreview preview)
  {
    deferredPreviews.Remove(preview.Url);
    preview.Cancellation.Dispose();
  }

  internal sealed record ReviewResources(
    WorkbenchResourceReference Text, WorkbenchResourceReference? Input,
    WorkbenchResourceReference? Structured, WorkbenchResourceReference? Image, bool Partial = false);

  // 只续发宿主仍持有的同一份文件。失效链接永不重新登记。延迟预览仍共享
  // 最初的准备任务，已落盘图片不重复拉取、重新编码或计入第二份预算。
  internal ReviewResources RenewReview(ReviewResources current, string rawText, Action ensureCurrent)
  {
    lock (gate)
    {
      List<(string Old, WorkbenchResourceLease Fresh)> pending = [];
      WorkbenchResourceReference? replacementText = null;
      bool committed = false;
      bool partial = false;

      WorkbenchResourceReference? Renew(WorkbenchResourceReference? previous)
      {
        if (previous is null) return null;
        try
        {
          string? path;
          Lazy<Task>? preparation = null;
          if (deferredPreviews.TryGetValue(previous.Url, out var preview))
          {
            if (preview.Cancellation.IsCancellationRequested) return null;
            path = preview.Path;
            preparation = preview.Preparation;
            if (preparation.IsValueCreated && (preparation.Value.IsFaulted || preparation.Value.IsCanceled))
              return null;
          }
          else if (!resourceFiles.TryGetValue(previous.Url, out path)) return null;
          if ((preparation is null || (preparation.IsValueCreated && preparation.Value.IsCompletedSuccessfully)) &&
              !File.Exists(path)) return null;
          if (IsResourceActive(previous)) return previous;

          string relative = Path.GetRelativePath(resourceRoot, path);
          var lease = preparation is null
            ? resourceBroker.Lease(relative, previous.MediaType, PreviewLifetime)
            : resourceBroker.LeaseDeferred(relative, previous.MediaType, PreviewLifetime, preparation);
          pending.Add((previous.Url, lease));
          return previous with { Url = lease.Uri.AbsoluteUri, DisplayKey = previous.DisplayKey ?? previous.Url };
        }
        catch (Exception error) when (error is WorkbenchResourceAccessException or IOException or UnauthorizedAccessException)
        {
          return null;
        }
      }

      try
      {
        var text = Renew(current.Text);
        if (text is null)
          text = replacementText = LeasePreviewText(rawText) with { DisplayKey = current.Text.DisplayKey ?? current.Text.Url };
        var input = Renew(current.Input);
        var image = Renew(current.Image);
        var structured = Renew(current.Structured);
        partial = (input is null && current.Input is not null) || (image is null && current.Image is not null) ||
          (structured is null && current.Structured is not null);
        StructuredAssets? assets = null;
        WorkbenchResourceReference[]? children = null;
        Dictionary<string, string>? urls = null;
        if (structured is not null && structuredResourceChildren.TryGetValue(current.Structured!.Url, out assets))
        {
          children = [.. assets.Children];
          for (int i = 0; i < children.Length; i++)
          {
            var old = children[i];
            var fresh = Renew(old);
            if (fresh is null) partial = true;
            else children[i] = fresh;
            if (fresh is null || fresh.DisplayKey is not null)
              (urls ??= new(StringComparer.Ordinal))[old.DisplayKey ?? old.Url] = fresh?.Url ?? "";
          }
          if (urls is not null) structured = structured with { ImageUrls = urls };
        }

        // 租约注册可能重入取消、切图或新的校正。候选全部就绪再一次性交接。
        ensureCurrent();
        foreach (var (old, fresh) in pending)
        {
          string url = fresh.Uri.AbsoluteUri;
          if (resourceFiles.Remove(old, out var path)) resourceFiles[url] = path;
          if (structuredResourceFiles.Remove(old, out var json)) structuredResourceFiles[url] = json;
          if (structuredResourceChildren.Remove(old, out var shared)) structuredResourceChildren[url] = shared;
          if (deferredPreviews.Remove(old, out var preview))
          {
            preview.Url = url;
            deferredPreviews[url] = preview;
          }
          resourceBroker.Revoke(new WorkbenchResourceLease(new Uri(old), DateTimeOffset.MaxValue));
        }
        if (assets is not null && children is not null)
        {
          assets.Children = children;
          assets.ImageUrls = urls;
        }
        if (replacementText is not null) ReleaseResource(current.Text);
        committed = true;
        return new(text, input ?? current.Input, structured ?? current.Structured, image ?? current.Image, partial);
      }
      finally
      {
        if (!committed)
        {
          foreach (var (_, fresh) in pending) resourceBroker.Revoke(fresh);
          if (replacementText is not null) ReleaseResource(replacementText);
        }
      }
    }
  }

  internal bool IsResourceActive(WorkbenchResourceReference resource) =>
    resourceBroker.IsActive(new Uri(resource.Url));

  internal bool TryGetStructuredFile(string resourceUri, [NotNullWhen(true)] out string? path)
  {
    lock (gate) return structuredResourceFiles.TryGetValue(resourceUri, out path);
  }

  /// <summary>#233 会话持有 source/assets 的直接文件路径读取：不经 broker
  /// 租约/TTL 重新 GET，供保存命令在写入期间持有资源字节；租约过期不
  /// 影响本查询，文件删除只随 ReleaseResource/Release 发生。</summary>
  internal bool TryGetSessionFile(string resourceUri, [NotNullWhen(true)] out string? path)
  {
    lock (gate) return resourceFiles.TryGetValue(resourceUri, out path);
  }
  internal void ReleaseResource(WorkbenchResourceReference resource) => TryReleaseResource(resource);

  internal bool TryReleaseResource(WorkbenchResourceReference resource) => TryReleaseResource(resource.Url);

  private bool TryReleaseResource(string url)
  {
    lock (gate)
    {
      structuredResourceFiles.Remove(url);
      if (structuredResourceChildren.Remove(url, out var assets) && --assets.Owners == 0)
        foreach (WorkbenchResourceReference child in assets.Children) ReleaseResource(child);
      if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return false;
      resourceBroker.Revoke(new WorkbenchResourceLease(uri, DateTimeOffset.MaxValue));
      if (deferredPreviews.TryGetValue(url, out var preview))
      {
        preview.Cancellation.Cancel();
        if (preview.Writing) return false;
        try
        {
          DeletePreviewFile(preview);
          ForgetPreview(preview);
          return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
          AppLog.Warn($"结果预览文件回收失败：{error.Message}");
          return false;
        }
      }
      // Published input files belong to the app and are retained only while leased.
      if (resourceFiles.TryGetValue(url, out string? path))
      {
        try
        {
          File.Delete(path);
          resourceFiles.Remove(url);
          generatedFiles.Remove(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
      }
      return !resourceFiles.ContainsKey(url);
    }
  }

  internal async Task<WorkbenchResourceReference> PublishBytesAsync(
    byte[] data,
    string mediaType,
    string extension,
    CancellationToken cancellationToken) =>
    (await PublishFileAsync(data, mediaType, extension, cancellationToken)).Reference;

  internal async Task<(WorkbenchResourceReference Reference, string Path)> PublishFileAsync(
    byte[] data,
    string mediaType,
    string extension,
    CancellationToken cancellationToken)
  {
    string relative = Path.Combine("session", $"{Guid.NewGuid():N}{extension}");
    string destination = Path.Combine(resourceRoot, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    try
    {
      await File.WriteAllBytesAsync(destination, data, cancellationToken);
      cancellationToken.ThrowIfCancellationRequested();
      WorkbenchResourceLease lease = resourceBroker.Lease(relative, mediaType, PreviewLifetime);
      lock (gate)
      {
        generatedFiles.Add(destination);
        resourceFiles[lease.Uri.AbsoluteUri] = destination;
      }
      return (new WorkbenchResourceReference(lease.Uri.AbsoluteUri, mediaType, data.LongLength), destination);
    }
    catch
    {
      File.Delete(destination);
      throw;
    }
  }

  internal static string ExtensionForMediaType(string mediaType) => mediaType switch
  {
    "image/jpeg" => ".jpg",
    "image/bmp" => ".bmp",
    "image/webp" => ".webp",
    "image/gif" => ".gif",
    _ => ".png",
  };

  internal void Release()
  {
    lock (gate)
    {
      foreach (string url in deferredPreviews.Keys.ToArray())
        TryReleaseResource(url);
      foreach (string file in generatedFiles)
      {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
      }
      generatedFiles.Clear(); structuredResourceFiles.Clear(); structuredResourceChildren.Clear();
    }
  }
}
