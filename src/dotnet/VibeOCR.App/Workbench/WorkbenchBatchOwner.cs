using VibeOCR.App.Features;
using VibeOCR.App.Features.Batch;
using VibeOCR.App.Features.Settings;
using VibeOCR.App.Services;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using System.Text.Json;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;

namespace VibeOCR.App.Workbench;

internal sealed class WorkbenchBatchOwner(Func<BatchViewModel> batchFactory, Func<Task<string?>> pickExportFolder, WorkbenchSettingsOwner settingsOwner, WorkbenchResourcesOwner resources, WorkbenchSelectionOwner selectionPolicy, WorkbenchOperations operations)
{
  internal bool Handles(WorkbenchCommand command) => command is AddBatchFilesCommand or AddDroppedBatchFilesCommand or ExportBatchCommand or StartBatchCommand or CancelBatchCommand or ClearBatchCommand or MoveBatchItemCommand or RemoveBatchItemCommand or SetBatchItemPageRangeCommand or SetBatchWindowCommand or SetBatchTaskEngineCommand or SetBatchTaskModelPresetCommand or EditBatchTableCommand;

  internal async ValueTask<WorkbenchState?> ExecuteAsync(WorkbenchCommand command, CancellationToken cancellationToken)
  {
    // 准备目录和等待取消期间，ViewModel 可能还没有（或已经没有）活动作业。
    if (queueCommandPending || (IsRunning && command is not
        (CancelBatchCommand or ClearBatchCommand or SetBatchWindowCommand or StartBatchCommand)))
      throw new InvalidOperationException("当前操作尚未结束，请稍后再修改批量队列。");

    bool exclusive = command is AddBatchFilesCommand or ExportBatchCommand or EditBatchTableCommand;
    if (exclusive) queueCommandPending = true;
    try { return await DispatchAsync(command, cancellationToken); }
    finally { if (exclusive) queueCommandPending = false; }
  }

  private bool queueCommandPending;
  private bool IsRunning => batchPreparation is not null || batch?.IsRunning is true;

  private async ValueTask<WorkbenchState?> DispatchAsync(WorkbenchCommand command, CancellationToken cancellationToken) => command switch
  {
    AddBatchFilesCommand => await AddBatchFilesAsync(cancellationToken),
    AddDroppedBatchFilesCommand dropped => await AddDroppedBatchFilesAsync(
      dropped,
      cancellationToken),
    ExportBatchCommand export => await ExportBatchAsync(export, cancellationToken),
    EditBatchTableCommand edit => await EditTableAsync(edit.Edit, cancellationToken),
    StartBatchCommand => StartBatch(cancellationToken),
    CancelBatchCommand => CancelBatch(),
    ClearBatchCommand => ClearBatch(),
    MoveBatchItemCommand move => await MoveBatchItemAsync(move, cancellationToken),
    RemoveBatchItemCommand remove => await RemoveBatchItemAsync(remove, cancellationToken),
    SetBatchItemPageRangeCommand range => SetBatchItemPageRange(range),
    SetBatchWindowCommand window => await SetBatchWindowAsync(window, cancellationToken),
    SetBatchTaskEngineCommand taskEngine => SetBatchTaskEngine(taskEngine),
    SetBatchTaskModelPresetCommand preset => SetBatchTaskModelPreset(preset),
    _ => throw new InvalidOperationException("Unsupported Batch workbench command."),
  };

  private const int SummaryLength = 80;
  // 页码最多 512 字符，PDF 还可能同时带有部分结果和错误。每组按 40 个普通项或 20 个 PDF
  // 分配空间，混排时累加。追加文件不会挤掉正在查看的行，逐页进度也不再遍历整个队列。
  private readonly List<int> windowStarts = [0];
  private int windowItemCount;
  private int previousWindowStart;
  private int windowSize = BatchWorkbenchState.DefaultWindowSize;

  // 空引用表示该结果发布失败。保留摘要和导出入口，等待用户主动重新读取。
  private readonly Dictionary<Guid, (RecognizeResponse Result, WorkbenchResourceReference? Reference)> batchPreviews = [];
  private BatchViewModel? batch;
  private string? batchModelProgress;
  private string? batchProblem;
  private string? batchTaskEngine;
  private string? batchTaskModelPreset;
  private int batchExportedCount;
  private bool batchExportIncomplete;
  private long batchGeneration;
  private CancellationTokenSource? batchPreparation;
  private CancellationTokenSource? batchResultPublication;
  private long batchVisibleResultsRevision;
  private int batchWindowStart;
  private async Task<BatchWorkbenchState> AddBatchFilesAsync(
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    int previousCount = batch.Items.Count;
    await batch.PickFilesAsync(cancellationToken);
    if (batch.Items.Count != previousCount) ResetFeedback();
    return await BatchStateAsync(batch, cancellationToken);
  }

  private async Task<BatchWorkbenchState> AddDroppedBatchFilesAsync(
    AddDroppedBatchFilesCommand command,
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    int previousCount = batch.Items.Count;
    batch.AddFiles(command.Paths);
    if (batch.Items.Count != previousCount) ResetFeedback();
    return await BatchStateAsync(batch, cancellationToken);
  }

  private static bool CanEditStructure(BatchItemViewModel item) =>
    item.PdfPages is not null || item.Result?.Pipeline == RecognitionModeCatalog.VlDocumentPipeline;

  private async Task<BatchWorkbenchState> EditTableAsync(EditRecognitionTableCommand command, CancellationToken ct)
  {
    BatchViewModel model = batch ?? throw new InvalidOperationException("批量文件队列为空。");
    var published = batchPreviews.SingleOrDefault(entry =>
      entry.Value.Reference?.Url == command.ResourceUri && entry.Value.Result.ContentBlocks is { Length: > 0 });
    BatchItemViewModel? target = model.Items.FirstOrDefault(item => item.Id == published.Key && CanEditStructure(item));
    bool Current() => !model.IsRunning && batchPreparation is null && target is not null && model.Items.Contains(target) &&
      ReferenceEquals(target.Result, published.Value.Result) &&
      batchPreviews.TryGetValue(target.Id, out var current) && current.Reference == published.Value.Reference &&
      current.Reference is not null && resources.IsResourceActive(current.Reference);
    if (target is null || !Current()) throw new InvalidOperationException("该文件识别结果已变化，请刷新后重试。");

    RuntimeSelectionService? catalog = settingsOwner.CurrentModel?.RecognitionSelection?.Catalog;
    IReadOnlyList<Wire.TableCellChange> edits = command switch
    {
      UpdateRecognitionTableCellCommand cell when catalog?.SupportsTableCellEdit is true =>
        new[] { new Wire.TableCellChange {
          Row = cell.Row, Column = cell.Column, ExpectedOldText = cell.ExpectedOldText, NewText = cell.NewText,
        } },
      UpdateRecognitionTableCellsCommand cells when catalog?.SupportsTableRangeEdit is true => cells.Edits,
      _ => throw new InvalidOperationException("当前运行时不支持表格编辑。"),
    };
    BatchViewModel.TableEdit edit = await model.PrepareTableEditAsync(
      target, command.BlockIndex, edits, command is UpdateRecognitionTableCellsCommand, ct);
    if (!Current()) throw new InvalidOperationException("该文件识别结果已变化，请刷新后重试。");
    WorkbenchResourceReference candidate = await resources.PublishEditedTableAsync(
      command.ResourceUri, command.BlockIndex, edit.UpdatedResult.ContentBlocks![command.BlockIndex], ct)
      ?? throw new InvalidOperationException("无法发布编辑后的表格。");
    if (ct.IsCancellationRequested || !Current())
    {
      resources.ReleaseResource(candidate);
      ct.ThrowIfCancellationRequested();
      throw new InvalidOperationException("该文件识别结果已变化，请刷新后重试。");
    }
    if (edit.PdfUpdate is { } update) target.PdfPages!.Succeeded[update.Page] = update.Result;
    target.Result = edit.UpdatedResult;
    ResetFeedback();
    RemovePreview(target.Id);
    batchPreviews[target.Id] = (edit.UpdatedResult, candidate);
    return BatchState(model);
  }

  private void ResetFeedback()
  {
    batchProblem = null;
    batchExportedCount = 0;
    batchExportIncomplete = false;
  }

  private async Task<BatchWorkbenchState> ExportBatchAsync(
    ExportBatchCommand command,
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    if (!batch.Items.Any(item => item.Result is not null))
      throw new InvalidOperationException("没有可导出的识别结果。");
    ResetFeedback();
    try
    {
      string? folder = await pickExportFolder();
      cancellationToken.ThrowIfCancellationRequested();
      if (folder is not null)
      {
        await foreach (ExportResult result in batch.ExportAllAsync(folder, command.Format, cancellationToken))
        {
          batchExportedCount++;
          batchExportIncomplete |= result.Incomplete;
        }
      }
    }
    catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
      error is IOException or UnauthorizedAccessException or InvalidOperationException or
        ArgumentException or InferenceClientException or HttpRequestException or TimeoutException or
        OperationCanceledException or System.Runtime.InteropServices.COMException)
    {
      batchProblem = "导出中断，请先检查输出目录与已保存文件，再决定是否重试。";
      operations.Publish(BatchState(batch));
      throw new InvalidOperationException(batchProblem, error);
    }
    return BatchState(batch);
  }

  private BatchWorkbenchState? StartBatch(
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    if (IsRunning) return BatchState(batch);
    ResetFeedback();
    if (settingsOwner.IsDeviceChanging)
    {
      batchProblem = "正在切换计算设备，请稍后再开始识别。";
      return BatchState(batch);
    }
    if (settingsOwner.CurrentModel?.RecognitionSelection is not null) SynchronizeBatchMode(requireUsable: true);
    var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operations.Token);
    batchPreparation = preparation;
    long generation = Interlocked.Increment(ref batchGeneration);
    batchResultPublication?.Cancel();
    return operations.Start(BatchState(batch), () => CompleteBatchAsync(generation, preparation));
  }

  private async Task CompleteBatchAsync(
    long generation,
    CancellationTokenSource preparation)
  {
    CancellationToken cancellationToken = preparation.Token;
    // 终态在 finally 清理 preparation 后重算并只发布一次，避免清理前的伪运行终态与重复 terminal 触发 mailbox resync。
    try
    {
      if (!await selectionPolicy.EnsureSelectionLoadedForSubmitAsync(cancellationToken))
      {
        if (!cancellationToken.IsCancellationRequested && generation == Volatile.Read(ref batchGeneration))
          batchProblem = "识别设置已更改，任务未启动。请确认识别模式后重试。";
        return;
      }
      cancellationToken.ThrowIfCancellationRequested();
      if (generation != Volatile.Read(ref batchGeneration)) return;
      SynchronizeBatchMode(requireUsable: true);
      var model = batch!;
      if (settingsOwner.CurrentModel is { } preparationSettings)
        model.PdfRuntimeSettings = JsonSerializer.Serialize(new
        {
          preparationSettings.RecognitionDevice,
          instanceId = preparationSettings.RecognitionSelection?.Catalog.Health.InstanceId,
          sources = preparationSettings.Sources.Where(source => source.Selected).Select(source => source.Id).Order(StringComparer.Ordinal),
        });
      // 本次任务的模式和文件集合已冻结，逐页进度只更新可见行与计数。
      BatchOptions options = ProjectOptions(model);
      void Publish(string message)
      {
        if (batchModelProgress == message || cancellationToken.IsCancellationRequested ||
          generation != Volatile.Read(ref batchGeneration)) return;
        batchModelProgress = message;
        operations.Publish(BatchState(model, options));
      }
      void PublishProgress(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
      {
        if (change.PropertyName == nameof(BatchViewModel.Progress) && !cancellationToken.IsCancellationRequested &&
            generation == Volatile.Read(ref batchGeneration))
          operations.Publish(BatchState(model, options));
      }
      model.ModelProgress += Publish;
      model.PropertyChanged += PublishProgress;
      try { await model.StartAsync(cancellationToken); }
      finally
      {
        model.PropertyChanged -= PublishProgress;
        model.ModelProgress -= Publish;
      }
      if (!cancellationToken.IsCancellationRequested && settingsOwner.CurrentModel is { } settings &&
          (settings.HasMissingPaddleModels || batchModelProgress is not null))
        await settings.RefreshPaddleCacheAsync(cancellationToken);
    }
    catch (OperationCanceledException) { return; }
    catch (Exception error)
    {
      AppLog.Error("Batch workbench operation failed", error);
      if (!cancellationToken.IsCancellationRequested && generation == Volatile.Read(ref batchGeneration))
        batchProblem = "批量识别遇到问题，请检查识别模式和服务状态后重试。";
    }
    finally
    {
      bool ownsPreparation = ReferenceEquals(batchPreparation, preparation);
      if (ownsPreparation)
      {
        batchModelProgress = null;
        batchPreparation = null;
      }
      preparation.Dispose();
      if (ownsPreparation && !operations.IsDisposed) operations.PublishTerminal(BatchState(batch!));
    }

    // The queue is usable as soon as recognition settles. Result previews
    // have their own lifetime and can update the settled snapshot later.
    if (generation == Volatile.Read(ref batchGeneration) && !operations.IsDisposed)
      await PublishBatchResultsAsync(batch!, generation);
  }

  private async Task PublishBatchResultsAsync(BatchViewModel viewModel, long generation)
  {
    using var publication = CancellationTokenSource.CreateLinkedTokenSource(operations.Token);
    batchResultPublication = publication;
    CancellationToken token = publication.Token;
    try
    {
      int windowStart;
      long visibleResultsRevision;
      do
      {
        windowStart = batchWindowStart;
        visibleResultsRevision = Volatile.Read(ref batchVisibleResultsRevision);
        bool published = await PublishVisiblePreviewsAsync(
          viewModel, token, generation, visibleResultsRevision);
        if (token.IsCancellationRequested || generation != Volatile.Read(ref batchGeneration)) return;
        if (published) operations.Publish(BatchState(viewModel));
      }
      while (windowStart != batchWindowStart ||
        visibleResultsRevision != Volatile.Read(ref batchVisibleResultsRevision));
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    catch (Exception error)
    {
      AppLog.Error("Batch preview publication failed", error);
    }
    finally
    {
      if (ReferenceEquals(batchResultPublication, publication)) batchResultPublication = null;
    }
  }

  private BatchWorkbenchState? CancelBatch()
  {
    batch ??= batchFactory();
    if (!IsRunning) return BatchState(batch);
    var preparation = batchPreparation;
    if (preparation?.IsCancellationRequested is true) return null;
    batch.CancelAll();
    if (ReferenceEquals(preparation, batchPreparation)) preparation?.Cancel();
    // 取消回执不携带未结算的队列。通过进度通知展示等待状态，清理完成后只发布一次终态。
    if (IsRunning && ReferenceEquals(preparation, batchPreparation))
      operations.Publish(BatchState(batch));
    return null;
  }

  private BatchWorkbenchState ClearBatch()
  {
    batch ??= batchFactory();
    Interlocked.Increment(ref batchGeneration);
    batchModelProgress = null;
    batch.ResetTemporaryQueue();
    ResetFeedback();
    SelectWindow(batch, 0);
    Release();
    batchPreparation?.Cancel();
    batchResultPublication?.Cancel();
    return BatchState(batch);
  }

  private async Task<BatchWorkbenchState> MoveBatchItemAsync(
    MoveBatchItemCommand command,
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    batch.Move(command.ItemId, command.Delta);
    SelectWindow(batch, batchWindowStart, reordered: true);
    return await BatchStateAsync(batch, cancellationToken);
  }

  private BatchWorkbenchState SetBatchItemPageRange(SetBatchItemPageRangeCommand command)
  {
    batch ??= batchFactory();
    PageRangeUpdate update = batch.SetPageRange(command.ItemId, command.PageRange);
    if (update == PageRangeUpdate.Unavailable)
      throw new InvalidOperationException("当前文件无法更改页码范围。");
    if (update == PageRangeUpdate.Updated)
    {
      ResetFeedback();
      RemovePreview(command.ItemId);
    }
    return BatchState(batch);
  }

  private async Task<BatchWorkbenchState> RemoveBatchItemAsync(
    RemoveBatchItemCommand command,
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    batch.Remove(command.ItemId);
    ResetFeedback();
    RemovePreview(command.ItemId);
    return await BatchStateAsync(batch, cancellationToken);
  }

  private void SelectWindow(BatchViewModel model, int requested, bool reordered = false)
  {
    int count = model.Items.Count;
    if (reordered || windowItemCount != count)
    {
      windowItemCount = count;
      windowStarts.Clear();
      windowStarts.Add(0);
      int used = 0;
      for (int index = 0; index < count; index++)
      {
        int cost = model.Items[index].Kind == QueuedFileKind.Pdf ? 2 : 1;
        if (used + cost > BatchWorkbenchState.DefaultWindowSize)
        {
          windowStarts.Add(index);
          used = 0;
        }
        used += cost;
      }
    }
    int position = windowStarts.BinarySearch(Math.Max(0, requested));
    if (position < 0) position = ~position - 1;
    previousWindowStart = windowStarts[Math.Max(0, position - 1)];
    batchWindowStart = windowStarts[position];
    int end = position + 1 < windowStarts.Count ? windowStarts[position + 1] : count;
    windowSize = count == 0 ? BatchWorkbenchState.DefaultWindowSize : end - batchWindowStart;
  }

  private async Task<BatchWorkbenchState> SetBatchWindowAsync(
    SetBatchWindowCommand command,
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    SelectWindow(batch, command.Start);
    foreach (Guid id in batchPreviews.Where(pair => pair.Value.Reference is null).Select(pair => pair.Key).ToArray())
      RemovePreview(id);
    return await BatchStateAsync(batch, cancellationToken);
  }

  private BatchWorkbenchState SetBatchTaskModelPreset(SetBatchTaskModelPresetCommand command)
  {
    WorkbenchSelectionOwner.ValidateTaskModelPreset(command.Preset);
    batchTaskModelPreset = command.Preset;
    batch ??= batchFactory();
    SynchronizeBatchMode();
    return BatchState(batch);
  }

  private BatchWorkbenchState SetBatchTaskEngine(SetBatchTaskEngineCommand command)
  {
    batch ??= batchFactory();
    RecognitionSelectionSnapshot? snapshot = settingsOwner.CurrentModel?.RecognitionSelection;
    RuntimeSelectionService? selection = snapshot?.Catalog;
    if (command.Engine is not null)
    {
      WorkbenchSelectionOwner.RejectVlRegionForDocuments(command.Engine);
      if (snapshot is null || selection?.SupportsRecognitionModes is not true)
        throw new RuntimeSelectionException(RuntimeSelectionErrorKind.CapabilityMissing,
          "The runtime does not provide recognition modes.");
      RecognitionModeOption mode = selection.SelectRecognitionMode(command.Engine);
      snapshot.MineruConfigFor(mode.Id);
    }
    batchTaskEngine = command.Engine;
    SynchronizeBatchMode();
    return BatchState(batch);
  }

  internal void SynchronizeBatchMode(bool requireUsable = false)
  {
    RecognitionSelectionSnapshot? snapshot = settingsOwner.CurrentModel?.RecognitionSelection;
    if (batch is null || snapshot?.Catalog.SupportsRecognitionModes is not true)
    {
      if (requireUsable) WorkbenchSelectionOwner.EnsureUsableModeOverrideOrThrow(selection: snapshot?.Catalog, taskEngine: batchTaskEngine);
      batch?.SetRecognitionMode(null, taskModeId: batchTaskEngine);
      return;
    }
    RuntimeSelectionService selection = snapshot.Catalog;
    string? effectiveId = WorkbenchSelectionOwner.EffectiveModeIdOrDefault(
      snapshot, batchTaskEngine, requireUsable);
    if (requireUsable) WorkbenchSelectionOwner.RejectVlRegionForDocuments(effectiveId);
    RecognitionModeOption? mode = string.IsNullOrWhiteSpace(effectiveId) ? null : requireUsable
      ? selection.SelectRecognitionMode(effectiveId)
      : WorkbenchSelectionOwner.TryFindRecognitionMode(selection, effectiveId);
    MineruConfig? config = requireUsable
      ? snapshot.MineruConfigFor(mode?.Id)
      : WorkbenchSelectionOwner.TryProjectMineruConfig(snapshot, mode?.Id, out MineruConfig? projected)
        ? projected : null;
    // 原生 Office 仅 flash 档可整篇解析：flash 可用性随配置一起冻结给
    // 批量任务，提交时按原生格式分组，不改 PDF/图片默认档。
    bool mineruFlashUsable = mode is not null && selection.IsMineruTierUsable(MineruTier.Flash);
    VlRegionPreference? vlPreference = requireUsable && mode?.Id == RecognitionModeCatalog.VlDocumentModeId
      ? WorkbenchSelectionOwner.GetVlPreferenceForSubmit(mode, snapshot) : snapshot.VlRegion;
    batch.SetRecognitionMode(mode, config, selectionPolicy.GetTaskModeOptions(mode, batchTaskModelPreset),
      batchTaskEngine, mineruFlashUsable, vlPreference);
  }

  internal BatchWorkbenchState CurrentBatchState() => batch is null
    ? new BatchWorkbenchState(false, 0, 0, 0, Engines: BatchEngines())
    : BatchState(batch);

  private IReadOnlyList<RecognitionEngineChoice>? BatchEngines()
  {
    string? defaultId = selectionPolicy.RuntimeDefaultModeId;
    return selectionPolicy.RecognitionEngines(batchTaskModelPreset, includeVlRegion: false)?.Select(choice => choice with
    {
      // IsDefault 从目录投影继承；Selected 仅显式选择或（未覆盖时）默认。
      Selected = choice.Engine == batchTaskEngine ||
        (batchTaskEngine is null && choice.Engine == defaultId),
      IsTaskOverride = choice.Engine == batchTaskEngine,
    }).ToArray();
  }

  private sealed record BatchOptions(
    IReadOnlyList<RecognitionEngineChoice>? Engines, string? InputKindNotice, RuntimeSelectionService? Catalog);

  private BatchOptions ProjectOptions(BatchViewModel viewModel) =>
    new(BatchEngines(), BatchInputKindNotice(viewModel), settingsOwner.CurrentModel?.RecognitionSelection?.Catalog);

  private BatchWorkbenchState BatchState(BatchViewModel viewModel, BatchOptions? options = null)
  {
    if (options is null)
    {
      SynchronizeBatchMode();
      options = ProjectOptions(viewModel);
    }
    if (windowItemCount != viewModel.Items.Count) SelectWindow(viewModel, batchWindowStart);
    bool running = IsRunning;
    int cancelled = running ? 0 : viewModel.Items.Count(item => item.State == BatchItemState.Cancelled);
    int unconfirmed = running ? 0 : viewModel.Items.Count(item => item.State == BatchItemState.OwnershipUnknown);

    // 组内按已发布的文件顺序定位。跨组只给出下一项，不传递组外文件名和结果。
    BatchQueueTarget? NextOutsideWindow(BatchItemState state)
    {
      int count = viewModel.Items.Count;
      for (int offset = windowSize; offset < count; offset++)
      {
        int index = (batchWindowStart + offset) % count;
        var item = viewModel.Items[index];
        if (item.State == state) return new(index, item.Id);
      }
      return null;
    }

    return new BatchWorkbenchState(
      running,
      viewModel.Items.Count,
      viewModel.CompletedCount,
      viewModel.FailedCount,
      viewModel.Items.Skip(batchWindowStart).Take(windowSize).Select(item => ProjectItem(item, options.Catalog)).ToArray(),
      batchWindowStart,
      options.Engines,
      batchTaskEngine,
      batchExportIncomplete,
      options.InputKindNotice, batchModelProgress,
      HasExportableResults: !running && (viewModel.CompletedCount > 0 || viewModel.Items.Any(item => item.Result is not null)),
      IsCancelling: batchPreparation?.IsCancellationRequested is true,
      CancelledCount: cancelled,
      UnconfirmedCount: unconfirmed,
      Problem: batchProblem)
    {
      PreviousWindowStart = previousWindowStart,
      WindowSize = windowSize,
      NextFailed = !running && viewModel.FailedCount > 0 ? NextOutsideWindow(BatchItemState.Failed) : null,
      NextCancelled = cancelled > 0 ? NextOutsideWindow(BatchItemState.Cancelled) : null,
      NextUnconfirmed = unconfirmed > 0 ? NextOutsideWindow(BatchItemState.OwnershipUnknown) : null,
      ExportedCount = batchExportedCount,
    };
  }

  private BatchWorkbenchItem ProjectItem(BatchItemViewModel item, RuntimeSelectionService? catalog)
  {
    bool published = batchPreviews.TryGetValue(item.Id, out var cached) && ReferenceEquals(cached.Result, item.Result);
    WorkbenchResourceReference? preview = published ? cached.Reference : null;
    bool structured = item.Result?.ContentBlocks is { Length: > 0 };
    bool editable = structured && CanEditStructure(item);
    return new BatchWorkbenchItem(
      item.Id,
      QueuedFile.DisplayName(item.Name),
      $"batch.item.{item.State.ToString().ToLowerInvariant()}",
      preview is null && item.Result is { } result
        ? DesktopWorkbenchCommandHandler.Truncate(result.Text, SummaryLength) : null,
      structured ? preview : null,
      item.PageRange,
      item.Kind.ToString().ToLowerInvariant(),
      item.PdfPages?.SelectedPages.Length,
      item.PdfPages?.Succeeded.Count ?? 0,
      item.Error is { } error ? DesktopWorkbenchCommandHandler.Truncate(ProblemText(error), item.Kind == QueuedFileKind.Pdf ? 120 : 80) : null,
      editable && catalog?.SupportsTableCellEdit is true,
      editable && catalog?.SupportsTableRangeEdit is true,
      TextResult: structured ? null : preview,
      PreviewUnavailable: published && preview is null);
  }

  private static string ProblemText(string error)
  {
    const string invalidInput = "UNSUPPORTED_INPUT_KIND: ";
    const string invalidOptions = "INVALID_MODE_OPTIONS: ";
    if (error.StartsWith(invalidInput, StringComparison.Ordinal)) return error[invalidInput.Length..];
    if (error.StartsWith(invalidOptions, StringComparison.Ordinal)) return error[invalidOptions.Length..];
    return error switch
    {
      "OUT_OF_MEMORY" or nameof(HttpV2ErrorCode.OutOfMemory) => "内存或显存不足，请关闭其他应用或分批识别。",
      nameof(HttpV2ErrorCode.BackendUnavailable) or nameof(HttpV2ErrorCode.TransientBackend) =>
        "识别服务暂不可用，请稍后重试。",
      nameof(HttpV2ErrorCode.ProtocolMismatch) or nameof(HttpV2ErrorCode.AdapterProtocolViolation) =>
        "识别服务返回的结果格式异常，请重启应用后重试。",
      _ => error,
    };
  }

  /// <summary>含 Word/Excel/PowerPoint 文档且为 MinerU 模式时的档位说明。</summary>
  private static string? BatchInputKindNotice(BatchViewModel viewModel) =>
    viewModel is { IsMineruDocumentMode: true, HasNativeOfficeInputs: true }
      ? viewModel.MineruFlashTierAvailable
        ? "Word、Excel、PowerPoint 文档使用 Flash 档整篇解析；PDF 和图片沿用当前档位。"
        : "包含 Word、Excel 或 PowerPoint 文档：这些文档需要在 Flash 档解析，当前环境暂不可用；请在设置中检查 MinerU 连接后重试。"
      : null;

  /// <summary>
  /// 可视窗口内可用的结构化结果与长文本预览：以 Result 对象身份为键缓存，
  /// 重跑/移除后旧引用不再复用；与单次/PDF 共用同一发布路径。
  /// </summary>
  private async Task<BatchWorkbenchState> BatchStateAsync(
    BatchViewModel viewModel,
    CancellationToken cancellationToken)
  {
    if (windowItemCount != viewModel.Items.Count) SelectWindow(viewModel, batchWindowStart);
    // A removal or reorder can change the visible rows without moving the window.
    long revision = Interlocked.Increment(ref batchVisibleResultsRevision);
    RemoveOffscreenResults(viewModel);
    if (batchResultPublication is null)
      await PublishVisiblePreviewsAsync(
        viewModel, cancellationToken, Volatile.Read(ref batchGeneration), revision);
    return BatchState(viewModel);
  }

  private void RemoveOffscreenResults(BatchViewModel viewModel)
  {
    HashSet<Guid> visible = viewModel.Items.Skip(batchWindowStart).Take(windowSize).Select(item => item.Id).ToHashSet();
    foreach (Guid id in batchPreviews.Keys.Where(id => !visible.Contains(id)).ToArray())
      RemovePreview(id);
  }

  private async Task<bool> PublishVisiblePreviewsAsync(
    BatchViewModel viewModel, CancellationToken cancellationToken, long generation, long revision)
  {
    bool CurrentWindow() => generation == Volatile.Read(ref batchGeneration) &&
      revision == Volatile.Read(ref batchVisibleResultsRevision);
    bool published = false;
    foreach (BatchItemViewModel item in viewModel.Items.Skip(batchWindowStart).Take(windowSize).ToArray())
    {
      if (!CurrentWindow()) break;
      if (item.Result is not { } result ||
          (result.ContentBlocks is not { Length: > 0 } && result.Text.Length <= SummaryLength))
      {
        RemovePreview(item.Id);
        continue;
      }
      if (batchPreviews.TryGetValue(item.Id, out var cached))
      {
        if (ReferenceEquals(cached.Result, result) &&
            (cached.Reference is null || resources.IsResourceActive(cached.Reference))) continue;
        RemovePreview(item.Id);
      }
      WorkbenchResourceReference? reference;
      try
      {
        reference = result.ContentBlocks is { Length: > 0 } blocks
          ? await resources.PublishStructuredResultAsync(
              blocks, viewModel.FetchResultAssetAsync, cancellationToken, deferImages: true)
          : resources.LeasePreviewText(result.Text);
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
      {
        AppLog.Error("Batch file preview unavailable", error);
        reference = null;
      }
      if (!CurrentWindow() || cancellationToken.IsCancellationRequested ||
        !ReferenceEquals(item.Result, result) || !viewModel.Items.Contains(item))
      {
        if (reference is not null) resources.ReleaseResource(reference);
        cancellationToken.ThrowIfCancellationRequested();
        continue;
      }
      if (batchPreviews.TryGetValue(item.Id, out cached) && ReferenceEquals(cached.Result, result))
      {
        if (reference is not null) resources.ReleaseResource(reference);
        continue;
      }
      RemovePreview(item.Id);
      batchPreviews[item.Id] = (result, reference);
      published = true;
    }
    return published;
  }

  private void RemovePreview(Guid id)
  {
    if (batchPreviews.Remove(id, out var previous) && previous.Reference is not null)
      resources.ReleaseResource(previous.Reference);
  }

  internal void Stop()
  {
    Interlocked.Increment(ref batchGeneration);
    batchPreparation?.Cancel();
    batchResultPublication?.Cancel();
    batch?.CancelAll();
  }

  internal void Release()
  {
    foreach (var cached in batchPreviews.Values)
      if (cached.Reference is not null) resources.ReleaseResource(cached.Reference);
    batchPreviews.Clear();
  }
}
