using VibeOCR.App.Features.Batch;
using VibeOCR.App.Features.Settings;
using VibeOCR.App.Services;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Windows.Storage;
using Windows.Storage.Pickers;
using System.Text.Json;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;

namespace VibeOCR.App.Workbench;

internal sealed class WorkbenchBatchOwner(Func<BatchViewModel> batchFactory, Func<nint> windowHandle, WorkbenchSettingsOwner settingsOwner, WorkbenchResourcesOwner resources, WorkbenchSelectionOwner selectionPolicy, WorkbenchOperations operations)
{
  internal bool Handles(WorkbenchCommand command) => command is AddBatchFilesCommand or AddDroppedBatchFilesCommand or ExportBatchCommand or StartBatchCommand or CancelBatchCommand or ClearBatchCommand or MoveBatchItemCommand or RemoveBatchItemCommand or SetBatchItemPageRangeCommand or SetBatchWindowCommand or SetBatchTaskEngineCommand or SetBatchTaskModelPresetCommand or EditBatchTableCommand;

  internal async ValueTask<WorkbenchState?> ExecuteAsync(WorkbenchCommand command, CancellationToken cancellationToken) => command switch
  {
    AddBatchFilesCommand => await AddBatchFilesAsync(cancellationToken),
    AddDroppedBatchFilesCommand dropped => await AddDroppedBatchFilesAsync(
      dropped,
      cancellationToken),
    ExportBatchCommand export => await ExportBatchAsync(export, cancellationToken),
    EditBatchTableCommand edit => await EditTableAsync(edit.Edit, cancellationToken),
    StartBatchCommand => await StartBatchAsync(cancellationToken),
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

  private readonly Dictionary<Guid, (RecognizeResponse Result, WorkbenchResourceReference Reference)> batchStructured = [];
  private BatchViewModel? batch;
  private string? batchModelProgress;
  private string? batchTaskEngine;
  private string? batchTaskModelPreset;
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
    await batch.PickFilesAsync(cancellationToken);
    return await BatchStateAsync(batch, cancellationToken);
  }

  private async Task<BatchWorkbenchState> AddDroppedBatchFilesAsync(
    AddDroppedBatchFilesCommand command,
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    batch.AddFiles(command.Paths);
    return await BatchStateAsync(batch, cancellationToken);
  }

  private static bool CanEditStructure(BatchItemViewModel item) =>
    item.PdfPages is not null || item.Result?.Pipeline == RecognitionModeCatalog.VlDocumentPipeline;

  private async Task<BatchWorkbenchState> EditTableAsync(EditRecognitionTableCommand command, CancellationToken ct)
  {
    BatchViewModel model = batch ?? throw new InvalidOperationException("批量文件队列为空。");
    var published = batchStructured.SingleOrDefault(entry => entry.Value.Reference.Url == command.ResourceUri);
    BatchItemViewModel? target = model.Items.FirstOrDefault(item => item.Id == published.Key && CanEditStructure(item));
    bool Current() => !model.IsRunning && batchPreparation is null && target is not null && model.Items.Contains(target) &&
      ReferenceEquals(target.Result, published.Value.Result) &&
      batchStructured.TryGetValue(target.Id, out var current) && current.Reference == published.Value.Reference &&
      resources.IsResourceActive(current.Reference);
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
    RemoveStructuredResult(target.Id);
    batchStructured[target.Id] = (edit.UpdatedResult, candidate);
    return BatchState(model);
  }

  private async Task<BatchWorkbenchState> ExportBatchAsync(
    ExportBatchCommand command,
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    var picker = new FolderPicker
    {
      SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
    };
    picker.FileTypeFilter.Add("*");
    WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle());
    StorageFolder? folder = await picker.PickSingleFolderAsync();
    if (folder is not null)
    {
      IReadOnlyList<ExportResult> exports = await batch.ExportAllAsync(
        folder.Path, command.Format, cancellationToken);
      batchExportIncomplete = exports.Any(result => result.Incomplete is true);
    }
    return await BatchStateAsync(batch, cancellationToken);
  }

  private Task<BatchWorkbenchState?> StartBatchAsync(
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    if (batchPreparation is not null || batch.IsRunning) return Task.FromResult<BatchWorkbenchState?>(BatchState(batch));
    if (settingsOwner.IsDeviceChanging) return Task.FromResult<BatchWorkbenchState?>(BatchState(batch));
    if (settingsOwner.CurrentModel?.RecognitionSelection is not null) SynchronizeBatchMode(requireUsable: true);
    var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operations.Token);
    batchPreparation = preparation;
    long generation = Interlocked.Increment(ref batchGeneration);
    batchResultPublication?.Cancel();
    BatchWorkbenchState start = new(
      true,
      batch.Items.Count,
      batch.CompletedCount,
      batch.FailedCount);
    return Task.FromResult(operations.Start(start,
      () => CompleteBatchAsync(generation, preparation)));
  }

  private async Task CompleteBatchAsync(
    long generation,
    CancellationTokenSource preparation)
  {
    CancellationToken cancellationToken = preparation.Token;
    // 终态在 finally 清理 preparation 后重算并只发布一次，避免清理前的伪运行终态与重复 terminal 触发 mailbox resync。
    try
    {
      if (!await selectionPolicy.EnsureSelectionLoadedForSubmitAsync(cancellationToken)) return;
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
      void Publish(string message)
      {
        if (batchModelProgress == message || cancellationToken.IsCancellationRequested ||
          generation != Volatile.Read(ref batchGeneration)) return;
        batchModelProgress = message;
        operations.Publish(BatchState(model));
      }
      void PublishProgress(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
      {
        if (change.PropertyName == nameof(BatchViewModel.Progress) && !cancellationToken.IsCancellationRequested &&
            generation == Volatile.Read(ref batchGeneration))
          operations.Publish(BatchState(model));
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
      return;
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

    // The queue is usable as soon as recognition settles. Structured assets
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
        bool published = await PublishVisibleStructuredResultsAsync(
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
      AppLog.Error("Batch structured result publication failed", error);
    }
    finally
    {
      if (ReferenceEquals(batchResultPublication, publication)) batchResultPublication = null;
    }
  }

  private BatchWorkbenchState? CancelBatch()
  {
    batch ??= batchFactory();
    bool active = batchPreparation is not null || batch.IsRunning;
    batchPreparation?.Cancel();
    batch.CancelAll();
    return active ? null : BatchState(batch);
  }

  private BatchWorkbenchState ClearBatch()
  {
    batch ??= batchFactory();
    Interlocked.Increment(ref batchGeneration);
    batchModelProgress = null;
    batch.ResetTemporaryQueue();
    batchExportIncomplete = false;
    batchWindowStart = 0;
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
    if (batch.IsRunning)
    {
      throw new InvalidOperationException("A running batch cannot be reordered.");
    }
    batch.Move(command.ItemId, command.Delta);
    return await BatchStateAsync(batch, cancellationToken);
  }

  private BatchWorkbenchState SetBatchItemPageRange(SetBatchItemPageRangeCommand command)
  {
    batch ??= batchFactory();
    batch.SetPageRange(command.ItemId, command.PageRange);
    RemoveStructuredResult(command.ItemId);
    return BatchState(batch);
  }

  private async Task<BatchWorkbenchState> RemoveBatchItemAsync(
    RemoveBatchItemCommand command,
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    batch.Remove(command.ItemId);
    RemoveStructuredResult(command.ItemId);
    return await BatchStateAsync(batch, cancellationToken);
  }

  private async Task<BatchWorkbenchState> SetBatchWindowAsync(
    SetBatchWindowCommand command,
    CancellationToken cancellationToken)
  {
    batch ??= batchFactory();
    batchWindowStart = DesktopWorkbenchCommandHandler.ClampWindowStart(command.Start, batch.Items.Count, 40);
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
    if (batch.IsRunning) throw new InvalidOperationException("A running batch cannot change recognition mode.");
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

  /// <summary>
  /// PDF 页面 OCR 与单次/批量共享同一模式合同：切换目录/环境后重投影，
  /// 提交前 requireUsable 严格协商；显式选择的模式在当前环境不可用时
  /// 拒绝提交并指向环境，不静默回退通用文字识别。
  /// </summary>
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

  private BatchWorkbenchState BatchState(BatchViewModel viewModel)
  {
    SynchronizeBatchMode();
    RuntimeSelectionService? catalog = settingsOwner.CurrentModel?.RecognitionSelection?.Catalog;
    batchWindowStart = DesktopWorkbenchCommandHandler.ClampWindowStart(batchWindowStart, viewModel.Items.Count, 40);
    return new BatchWorkbenchState(
    viewModel.IsRunning || batchPreparation is not null,
    viewModel.Items.Count,
    viewModel.CompletedCount,
    viewModel.FailedCount,
    viewModel.Items
      .Skip(batchWindowStart)
      .Take(40)
      .Select(item => new BatchWorkbenchItem(
        item.Id,
        DesktopWorkbenchCommandHandler.Truncate(item.Name, 80),
        $"batch.item.{item.State.ToString().ToLowerInvariant()}",
        item.Result is not null
          ? DesktopWorkbenchCommandHandler.Truncate(item.Result.Text, 120)
          : item.State is BatchItemState.Failed or BatchItemState.OwnershipUnknown && item.Error is not null
            ? DesktopWorkbenchCommandHandler.Truncate(item.Error, 120)
            : null,
        batchStructured.TryGetValue(item.Id, out var cached) && ReferenceEquals(cached.Result, item.Result)
          ? cached.Reference
          : null,
        item.PageRange,
        !BatchCommands.IsNativeOfficeDocument(item.Path),
        item.PdfPages?.SelectedPages.Length,
        item.PdfPages?.Succeeded.Count ?? 0,
        item.Result is not null && item.Error is { } error
          ? DesktopWorkbenchCommandHandler.Truncate(error, 120) : null,
        CanEditStructure(item) && catalog?.SupportsTableCellEdit is true,
        CanEditStructure(item) && catalog?.SupportsTableRangeEdit is true))
      .ToArray(),
    batchWindowStart,
    BatchEngines(),
    batchTaskEngine,
    batchExportIncomplete,
    BatchInputKindNotice(viewModel), batchModelProgress,
    HasExportableResults: viewModel.Items.Any(item => item.Result is not null));
  }

  /// <summary>含 Word/Excel/PowerPoint 文档且为 MinerU 模式时的档位说明。</summary>
  private static string? BatchInputKindNotice(BatchViewModel viewModel) =>
    viewModel is { HasNativeOfficeInputs: true, IsMineruDocumentMode: true }
      ? viewModel.MineruFlashTierAvailable
        ? "Word、Excel、PowerPoint 文档使用 Flash 档整篇解析；PDF 和图片沿用当前档位。"
        : "包含 Word、Excel 或 PowerPoint 文档：这些文档需要在 Flash 档解析，当前环境暂不可用；请在设置中检查 MinerU 连接后重试。"
      : null;

  /// <summary>
  /// 可视窗口内可用的结构化结果发布：以 Result 对象身份为键缓存，
  /// 重跑/移除后旧引用不再复用；与单次/PDF 共用同一发布路径。
  /// </summary>
  private async Task<BatchWorkbenchState> BatchStateAsync(
    BatchViewModel viewModel,
    CancellationToken cancellationToken)
  {
    // A removal or reorder can change the visible rows without moving the window.
    long revision = Interlocked.Increment(ref batchVisibleResultsRevision);
    RemoveOffscreenResults(viewModel);
    if (batchResultPublication is null)
      await PublishVisibleStructuredResultsAsync(
        viewModel, cancellationToken, Volatile.Read(ref batchGeneration), revision);
    return BatchState(viewModel);
  }

  private void RemoveOffscreenResults(BatchViewModel viewModel)
  {
    batchWindowStart = DesktopWorkbenchCommandHandler.ClampWindowStart(batchWindowStart, viewModel.Items.Count, 40);
    HashSet<Guid> visible = viewModel.Items.Skip(batchWindowStart).Take(40).Select(item => item.Id).ToHashSet();
    foreach (Guid id in batchStructured.Keys.Where(id => !visible.Contains(id)).ToArray())
      RemoveStructuredResult(id);
  }

  private async Task<bool> PublishVisibleStructuredResultsAsync(
    BatchViewModel viewModel, CancellationToken cancellationToken, long generation, long revision)
  {
    bool CurrentWindow() => generation == Volatile.Read(ref batchGeneration) &&
      revision == Volatile.Read(ref batchVisibleResultsRevision);
    bool published = false;
    foreach (BatchItemViewModel item in viewModel.Items.Skip(batchWindowStart).Take(40).ToArray())
    {
      if (!CurrentWindow()) break;
      if (item.Result is not { ContentBlocks.Length: > 0 } result)
      {
        RemoveStructuredResult(item.Id);
        continue;
      }
      if (batchStructured.TryGetValue(item.Id, out var cached) &&
        ReferenceEquals(cached.Result, result))
      {
        continue;
      }
      WorkbenchResourceReference? reference = await resources.PublishStructuredResultAsync(
        result.ContentBlocks,
        viewModel.FetchResultAssetAsync,
        cancellationToken,
        deferImages: true);
      if (!CurrentWindow() || cancellationToken.IsCancellationRequested ||
        !ReferenceEquals(item.Result, result) || !viewModel.Items.Contains(item))
      {
        if (reference is not null) resources.ReleaseResource(reference);
        cancellationToken.ThrowIfCancellationRequested();
        continue;
      }
      if (batchStructured.TryGetValue(item.Id, out cached) && ReferenceEquals(cached.Result, result))
      {
        if (reference is not null) resources.ReleaseResource(reference);
        continue;
      }
      RemoveStructuredResult(item.Id);
      if (reference is not null)
      {
        batchStructured[item.Id] = (result, reference);
        published = true;
      }
    }
    return published;
  }

  private void RemoveStructuredResult(Guid id)
  {
    if (batchStructured.Remove(id, out var previous)) resources.ReleaseResource(previous.Reference);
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
    foreach (var cached in batchStructured.Values) resources.ReleaseResource(cached.Reference);
    batchStructured.Clear();
  }
}
