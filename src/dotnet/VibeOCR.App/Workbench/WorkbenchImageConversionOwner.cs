using VibeOCR.App.Features.Batch;
using VibeOCR.App.Features.QrCode;
using VibeOCR.App.Services;
using VibeOCR.App.Web;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace VibeOCR.App.Workbench;

internal sealed class WorkbenchImageConversionOwner(Func<nint> windowHandle, WorkbenchSettingsOwner settingsOwner, WorkbenchResourcesOwner resources, WorkbenchAnnotationStore annotationStore)
{
  internal sealed class RetiredException : InvalidOperationException;

  private sealed record Batch(Guid Id, BatchItemViewModel[] Items)
  {
    internal PrepareRequest? Request { get; set; }
  }

  private sealed record PrepareRequest(Guid Id, BatchItemViewModel Item, int Index)
  {
    internal WorkbenchResourceReference? Resource { get; set; }
    internal string? Error { get; set; }
    internal bool Exporting { get; set; }
  }

  private readonly object gate = new();
  private readonly List<BatchItemViewModel> items = [];
  private Batch? batch;
  private int windowStart;
  private bool routeActive;
  private int routeGeneration;

  internal IReadOnlyList<BatchItemViewModel> Items { get { lock (gate) return items.ToArray(); } }
  internal Func<WorkbenchResourceReference, Task>? BeforePrepareAdoption { get; set; }
  internal Func<Task>? BeforeExportSave { get; set; }

  internal bool Handles(WorkbenchCommand command) => command is AddImageConversionFilesCommand or AddDroppedImageConversionFilesCommand or ClearImageConversionCommand or RemoveImageConversionItemCommand or MoveImageConversionItemCommand or SetImageConversionWindowCommand or StartImageConversionCommand or CancelImageConversionCommand or PrepareImageConversionCommand or ExportConvertedImageCommand;

  internal async ValueTask<WorkbenchState?> ExecuteAsync(WorkbenchCommand command, CancellationToken token)
  {
    switch (command)
    {
      case AddImageConversionFilesCommand:
        return await PickFilesAsync(token);
      case PrepareImageConversionCommand prepare:
        return await PrepareImageAsync(prepare, token);
      case ExportConvertedImageCommand export:
        return await ExportImageAsync(export, token);
    }

    lock (gate)
    {
      switch (command)
      {
        case AddDroppedImageConversionFilesCommand dropped:
          AddFiles(dropped.Paths);
          break;
        case ClearImageConversionCommand:
          RetireBatch();
          items.Clear();
          windowStart = 0;
          break;
        case RemoveImageConversionItemCommand remove:
          if (batch?.Items.Any(item => item.Id == remove.ItemId) == true)
            RetireBatch();
          items.RemoveAll(item => item.Id == remove.ItemId);
          break;
        case MoveImageConversionItemCommand move:
          int index = items.FindIndex(item => item.Id == move.ItemId);
          int target = index + move.Delta;
          if (move.Delta is not (-1 or 1) || index < 0 || target < 0 || target >= items.Count)
            throw new InvalidOperationException("图片移动位置无效。");
          (items[index], items[target]) = (items[target], items[index]);
          break;
        case SetImageConversionWindowCommand window:
          windowStart = Math.Max(0, window.Start);
          break;
        case StartImageConversionCommand start:
          if (!routeActive) throw new RetiredException();
          if (start.BatchId == Guid.Empty || start.ItemCount <= 0 || start.ItemCount != items.Count)
            throw new InvalidDataException("批量图片项已变化。");
          RetireBatch();
          batch = new(start.BatchId, items.ToArray());
          break;
        case CancelImageConversionCommand cancel:
          if (batch?.Id != cancel.BatchId) return null;
          RetireBatch();
          break;
        default:
          throw new InvalidOperationException("Unsupported image conversion command.");
      }
      return ProjectState();
    }
  }

  internal void SetRouteActive(bool active)
  {
    lock (gate)
    {
      if (routeActive == active) return;
      routeActive = active;
      routeGeneration++;
      if (!active) RetireBatch();
    }
  }

  internal ImageConversionWorkbenchState? RetireDocument()
  {
    lock (gate)
    {
      routeGeneration++;
      if (batch is null) return null;
      RetireBatch();
      return ProjectState();
    }
  }

  private async Task<ImageConversionWorkbenchState> PickFilesAsync(CancellationToken token)
  {
    int generation;
    lock (gate)
    {
      if (!routeActive) throw new RetiredException();
      generation = routeGeneration;
    }
    var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary, ViewMode = PickerViewMode.Thumbnail };
    foreach (string extension in BatchCommands.Extensions.Where(extension => BatchCommands.MediaType(extension).StartsWith("image/", StringComparison.Ordinal))) picker.FileTypeFilter.Add(extension);
    WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle());
    IReadOnlyList<StorageFile> files = await picker.PickMultipleFilesAsync();
    token.ThrowIfCancellationRequested();
    lock (gate)
    {
      if (routeGeneration != generation) throw new RetiredException();
      AddFiles(files.Select(file => file.Path));
      return ProjectState();
    }
  }

  private void AddFiles(IEnumerable<string> paths)
  {
    string[] inputs = paths.Select(Path.GetFullPath).ToArray();
    if (inputs.Any(path => !BatchCommands.MediaType(Path.GetExtension(path)).StartsWith("image/", StringComparison.Ordinal)))
      throw new InvalidDataException("图像转换仅接受图片，请将文档添加到批量识别。");
    var known = items.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
    foreach (string path in inputs)
      if (known.Add(path)) items.Add(new BatchItemViewModel(path));
  }

  internal ImageConversionWorkbenchState CurrentState()
  {
    lock (gate) return ProjectState();
  }

  private ImageConversionWorkbenchState ProjectState()
  {
    windowStart = Math.Min(windowStart, Math.Max(0, items.Count - 1));
    var state = new ImageConversionWorkbenchState(items.Count, items.Skip(windowStart).Take(50)
      .Select(item => new ImageConversionItem(item.Id, item.Name)).ToArray(), windowStart) { BatchId = batch?.Id };
    return batch?.Request is { Exporting: false } request && (request.Resource is not null || request.Error is not null)
      ? state with { PrepareRequestId = request.Id, ExportImage = request.Resource, ExportImageId = request.Item.Id, ExportImageError = request.Error }
      : state;
  }

  private void RetireBatch()
  {
    RetireRequest();
    batch = null;
  }

  private void RetireRequest()
  {
    if (batch?.Request is not { } request) return;
    batch.Request = null;
    if (request.Resource is not null) resources.ReleaseResource(request.Resource);
  }

  private bool Owns(PrepareRequest request) =>
    ReferenceEquals(batch?.Request, request) && items.Contains(request.Item);

  private void EnsureCurrent(PrepareRequest request, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    lock (gate)
    {
      if (Owns(request)) return;
    }
    throw new RetiredException();
  }

  private async Task<ImageConversionWorkbenchState> PrepareImageAsync(PrepareImageConversionCommand command, CancellationToken token)
  {
    PrepareRequest request;
    lock (gate)
    {
      if (batch is not { } current || current.Id != command.BatchId) throw new RetiredException();
      if (command.RequestId == Guid.Empty || command.Index < 0 || command.Index >= current.Items.Length)
        throw new InvalidDataException("批量图片项已变化。");
      RetireRequest();
      request = new(command.RequestId, current.Items[command.Index], command.Index);
      current.Request = request;
    }

    WorkbenchResourceReference? resource = null;
    try
    {
      byte[] bytes = await ReadStaticImageAsync(request, token);
      EnsureCurrent(request, token);
      if (bytes.LongLength > 67108864) throw new InvalidDataException("图片静态编码超过 64MiB 上限。");
      resource = await resources.PublishBytesAsync(bytes, "image/png", ".png", token);
      if (BeforePrepareAdoption is { } beforeAdoption)
      {
        EnsureCurrent(request, token);
        await beforeAdoption(resource);
      }
      token.ThrowIfCancellationRequested();
      lock (gate)
      {
        if (Owns(request))
        {
          request.Resource = resource;
          resource = null;
          return ProjectState();
        }
      }
      throw new RetiredException();
    }
    catch (Exception error) when (error is COMException or NotSupportedException)
    {
      token.ThrowIfCancellationRequested();
      AppLog.Warn($"Batch image format decode unavailable ({Path.GetExtension(request.Item.Path)}): {error.Message}");
      lock (gate)
      {
        if (Owns(request))
        {
          request.Error = "decode_unavailable";
          return ProjectState();
        }
      }
      throw new RetiredException();
    }
    catch (RetiredException) { throw; }
    catch
    {
      EnsureCurrent(request, token);
      throw;
    }
    finally
    {
      // 未被收养的资源只由产生它的 prepare 回收。
      if (resource is not null) resources.ReleaseResource(resource);
    }
  }

  private async Task<byte[]> ReadStaticImageAsync(PrepareRequest request, CancellationToken token)
  {
    string path = request.Item.Path;
    if (!BatchCommands.MediaType(Path.GetExtension(path).ToLowerInvariant()).StartsWith("image/", StringComparison.Ordinal))
      throw new InvalidDataException("此队列项不是可导出的图片。");
    using FileStream input = File.OpenRead(path);
    if (input.Length is < 1 or > 67108864) throw new InvalidDataException("图片超过 64MiB 上限。");
    using var random = input.AsRandomAccessStream();
    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(random).AsTask(token);
    EnsureCurrent(request, token);
    if (decoder.OrientedPixelWidth == 0 || decoder.OrientedPixelHeight == 0 ||
      decoder.OrientedPixelWidth > 32768 || decoder.OrientedPixelHeight > 32768 ||
      (long)decoder.OrientedPixelWidth * decoder.OrientedPixelHeight > 64_000_000)
      throw new InvalidDataException("图片超过 64MP 或单边 32768 上限。");
    input.Position = 0;
    byte[] original = new byte[checked((int)input.Length)];
    await input.ReadExactlyAsync(original, token);
    EnsureCurrent(request, token);
    // 与宿主已有编码器共用真实解码：固定首帧/首页，TIFF 等不交给浏览器解码。
    return await QrCodeSavePlatform.EncodeImageAsync(original, BitmapEncoder.PngEncoderId, token,
      bypassPassthrough: true, respectExifOrientation: true);
  }

  private async Task<ImageConversionWorkbenchState> ExportImageAsync(ExportConvertedImageCommand command, CancellationToken token)
  {
    var uri = new Uri(command.ResourceUri);
    PrepareRequest? owned = null;
    bool annotationTaken = false;
    try
    {
      token.ThrowIfCancellationRequested();
      lock (gate)
      {
        if (batch is { } current && current.Id == command.BatchId &&
          current.Request is { Resource: not null, Exporting: false } request &&
          request.Id == command.RequestId && request.Item.Id == command.ItemId && Owns(request))
        {
          request.Exporting = true;
          owned = request;
        }
      }
      if (owned is null) throw new RetiredException();

      settingsOwner.ValidatePresetBinding(command.PresetId, command.PresetBinding);
      using WorkbenchAnnotationFile image = annotationStore.Take(uri);
      annotationTaken = true;
      if (BeforeExportSave is { } beforeSave) await beforeSave();
      EnsureCurrent(owned, token);
      await settingsOwner.SavePresetImageAsync(image, command.PresetId, owned.Item.Name, owned.Index + 1, token,
        (temporary, candidate) =>
        {
          token.ThrowIfCancellationRequested();
          lock (gate)
          {
            if (Owns(owned))
            {
              File.Move(temporary, candidate, overwrite: false);
              return;
            }
          }
          throw new RetiredException();
        });
      token.ThrowIfCancellationRequested();
      lock (gate)
      {
        if (Owns(owned))
        {
          RetireRequest();
          return ProjectState();
        }
      }
      throw new RetiredException();
    }
    catch (RetiredException) { throw; }
    catch when (owned is not null)
    {
      EnsureCurrent(owned, token);
      throw;
    }
    finally
    {
      if (!annotationTaken) annotationStore.Revoke(uri);
      if (owned is not null)
      {
        lock (gate)
        {
          if (ReferenceEquals(batch?.Request, owned)) RetireRequest();
        }
      }
    }
  }
}
