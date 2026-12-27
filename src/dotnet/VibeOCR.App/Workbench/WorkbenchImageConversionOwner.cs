using VibeOCR.App.Features;
using VibeOCR.App.Features.Configuration;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace VibeOCR.App.Workbench;

internal sealed partial class WorkbenchImageConversionOwner(Func<nint> windowHandle, WorkbenchSettingsOwner settingsOwner,
  Func<Task<string?>> pickExportFolder, Func<VibeOCR.Platform.Inference.IInferenceClient> pdfClient,
  Func<CancellationToken, Task>? ensureRuntimeReady, WorkbenchOperations operations)
{
  internal sealed class RetiredException : InvalidOperationException;

  private const int WindowSize = 50;

  private sealed record Batch(Guid Id, QueuedFile[] Items, ImageOutputBinding Binding)
  {
    internal HashSet<Guid> RequestIds { get; } = [];
    internal HashSet<int> AttemptedItems { get; } = [];
    internal ConversionRequest? Request { get; set; }
  }

  private sealed record ConversionRequest(QueuedFile Item, CancellationTokenSource Cancellation)
  {
    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }

  private readonly object gate = new();
  private readonly SemaphoreSlim encodeSlot = new(1, 1);
  private readonly HashSet<ConversionRequest> inFlight = [];
  private readonly List<QueuedFile> items = [];
  private Batch? batch;
  // 失败项按冻结队列中的原序号定位。只在成员或顺序变化时让旧序号失效。
  private long queueRevision;
  private int windowStart;
  private bool routeActive;
  private int routeGeneration;

  internal IReadOnlyList<QueuedFile> Items { get { lock (gate) return items.ToArray(); } }
  internal Func<string, Task>? BeforeExportCommit { get; set; }

  internal bool Handles(WorkbenchCommand command) => command is AddImageConversionFilesCommand or AddDroppedImageConversionFilesCommand or ClearImageConversionCommand or RemoveImageConversionItemCommand or MoveImageConversionItemCommand or SetImageConversionWindowCommand or StartImageConversionCommand or CancelImageConversionCommand or ConvertImageItemCommand or CreateImagePdfCommand or CancelImagePdfCommand;

  internal async ValueTask<WorkbenchState?> ExecuteAsync(WorkbenchCommand command, CancellationToken token)
  {
    switch (command)
    {
      case AddImageConversionFilesCommand:
        return await PickFilesAsync(token);
      case CreateImagePdfCommand create:
        return await ExportPdfAsync(create, token);
      case CancelImagePdfCommand cancelPdf:
        CancelPdfExport(cancelPdf.Generation);
        return CurrentState();
      case ConvertImageItemCommand convert:
        await ConvertImageAsync(convert, token);
        return null;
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
          if (items.Count > 0) QueueChanged();
          items.Clear();
          windowStart = 0;
          break;
        case RemoveImageConversionItemCommand remove:
          if (batch?.Items.Any(item => item.Id == remove.ItemId) == true)
            RetireBatch();
          if (items.RemoveAll(item => item.Id == remove.ItemId) > 0) QueueChanged();
          break;
        case MoveImageConversionItemCommand move:
          int index = items.FindIndex(item => item.Id == move.ItemId);
          int target = index + move.Delta;
          if (move.Delta is not (-1 or 1) || index < 0 || target < 0 || target >= items.Count)
            throw new InvalidOperationException("图片移动位置无效。");
          (items[index], items[target]) = (items[target], items[index]);
          QueueChanged();
          break;
        case SetImageConversionWindowCommand window:
          windowStart = Math.Max(0, window.Start);
          break;
        case StartImageConversionCommand start:
          if (!routeActive || pdfRequest is not null) throw new RetiredException();
          if (start.BatchId == Guid.Empty || start.ItemCount <= 0 || start.ItemCount != items.Count ||
            batch?.Id == start.BatchId || (start.QueueRevision is { } revision && revision != queueRevision))
            throw new InvalidDataException("批量图片项已变化。");
          if (start.Binding is not { Preset: { } preset }) throw new InvalidDataException("缺少输出预设。");
          settingsOwner.ValidatePresetBinding(preset.Id, start.Binding);
          RetireBatch();
          batch = new(start.BatchId, items.ToArray(), start.Binding);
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
      if (!active)
      {
        RetireBatch();
        CancelPdf();
      }
    }
  }

  internal ImageConversionWorkbenchState? RetireDocument()
  {
    lock (gate)
    {
      routeGeneration++;
      if (batch is null && pdfRequest is null) return null;
      RetireBatch();
      CancelPdf();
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
    foreach (string extension in QueuedFile.ImageExtensions) picker.FileTypeFilter.Add(extension);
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
    QueuedFile[] inputs = QueuedFile.NewFiles(paths, items.Select(item => item.Path));
    if (inputs.Any(file => file.Kind != QueuedFileKind.Image))
      throw new InvalidDataException("图像转换仅接受图片，请将文档添加到批量识别。");
    items.AddRange(inputs);
    if (inputs.Length > 0) QueueChanged();
  }

  private void QueueChanged()
  {
    queueRevision++;
    // 取消可能同步结束正在等待目录的请求，保留本次取消提示。
    if (pdfRequest is not null) CancelPdf();
    else if (pdfExport.Phase is "failed" or "cancelled")
      pdfExport = new(pdfExport.Generation, "idle");
  }

  internal ImageConversionWorkbenchState CurrentState()
  {
    lock (gate) return ProjectState();
  }

  private ImageConversionWorkbenchState ProjectState()
  {
    windowStart = DesktopWorkbenchCommandHandler.ClampWindowStart(windowStart, items.Count, WindowSize);
    return new ImageConversionWorkbenchState(items.Count, items.Skip(windowStart).Take(WindowSize)
      .Select(item => new ImageConversionItem(item.Id, QueuedFile.DisplayName(item.Name, 120)))
      .ToArray(), windowStart) { QueueRevision = queueRevision, BatchId = batch?.Id, WindowSize = WindowSize, PdfExport = pdfExport };
  }

  private void RetireBatch()
  {
    ConversionRequest? request = batch?.Request;
    batch = null;
    request?.Cancellation.Cancel();
  }

  internal Task StopAsync()
  {
    lock (gate)
    {
      SetRouteActive(false);
      return Task.WhenAll(inFlight.Select(request => request.Finished.Task)
        .Append(pdfRequest?.Finished.Task ?? Task.CompletedTask));
    }
  }

  private void EnsureCurrent(ConversionRequest request, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    if (!ReferenceEquals(batch?.Request, request) || !items.Contains(request.Item))
      throw new RetiredException();
  }

  private async Task ConvertImageAsync(ConvertImageItemCommand command, CancellationToken token)
  {
    ConversionRequest request;
    ImageOutputBinding binding;
    lock (gate)
    {
      if (batch is not { } current || current.Id != command.BatchId) throw new RetiredException();
      if (command.RequestId == Guid.Empty || command.Index < 0 || command.Index >= current.Items.Length ||
        current.Request is not null || current.RequestIds.Contains(command.RequestId) || current.AttemptedItems.Contains(command.Index))
        throw new InvalidDataException("批量图片项已变化或已经提交。");

      binding = current.Binding;
      settingsOwner.ValidatePresetBinding(binding.Preset.Id, binding);
      request = new(current.Items[command.Index], CancellationTokenSource.CreateLinkedTokenSource(token));
      current.RequestIds.Add(command.RequestId);
      current.AttemptedItems.Add(command.Index);
      current.Request = request;
      inFlight.Add(request);
    }

    CancellationToken workToken = request.Cancellation.Token;
    try
    {
      string name = EditorPreferencesStore.FileName(binding.Preset, request.Item.Name, command.Index + 1);
      // WinRT 解码、像素处理、编码和临时文件 I/O 统一离开 WinUI 消息线程。
      await Task.Run(() => EditorPreferencesStore.WriteNewAsync(binding.Directory, name, workToken,
        async (temporary, ct) =>
        {
          await encodeSlot.WaitAsync(ct);
          try { await WorkbenchImageConversionCodec.EncodeAsync(request.Item.Path, temporary, binding.Preset, ct); }
          finally { encodeSlot.Release(); }
        },
        async (temporary, candidate) =>
        {
          if (BeforeExportCommit is { } beforeCommit) await beforeCommit(temporary);
          lock (gate)
          {
            EnsureCurrent(request, workToken);
            settingsOwner.CommitBoundPresetImage(binding, temporary, candidate);
          }
        }), workToken);
    }
    catch
    {
      // 使用调用方 token 保留宿主退出的取消语义，批次退休则拒绝迟到回执。
      lock (gate) EnsureCurrent(request, token);
      throw;
    }
    finally
    {
      lock (gate)
      {
        if (batch is { } current && ReferenceEquals(current.Request, request)) current.Request = null;
        request.Cancellation.Dispose();
        inFlight.Remove(request);
        request.Finished.TrySetResult();
      }
    }
  }
}
