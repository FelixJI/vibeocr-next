using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VibeOCR.App.Features.QrCode;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Features.Settings;
using VibeOCR.App.Features.Shell;
using VibeOCR.App.Services;
using VibeOCR.App.Web;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace VibeOCR.App.Workbench;

internal sealed partial class WorkbenchImageOwner(IAnnotatedImagePlatform annotatedImagePlatform, WorkbenchAnnotationStore annotationStore, Func<CancellationToken, Task>? ensureRuntimeReady, Func<bool>? inferenceAttached, PortableLayout? optionsLayout, Action<WorkbenchAnnotationFile, Guid, long, RecognitionTextLayerState?, IReadOnlyList<WorkbenchExclusionBox>>? pinScreenshot, Func<RecognitionViewModel> recognitionFactory, WorkbenchResourceBroker resourceBroker, ShellActionDispatcher? shellActions, IStructuredClipboardPlatform structuredClipboard, Func<string?> supervisorInstanceId, Func<RecognitionViewModel> textLayerRecognitionFactory, IResultActionPlatform resultActionPlatform, WorkbenchSettingsOwner settingsOwner, WorkbenchResourcesOwner resources, WorkbenchSelectionOwner selectionPolicy, WorkbenchOperations operations, Action synchronizeBatchMode, ISystemImportReader? systemImportReader, WorkbenchProjectStore? projectStore = null, Func<CancellationToken, Task<string?>>? projectSavePicker = null, Func<CancellationToken, Task<string?>>? projectOpenPicker = null, IPinSnapshotWriter? pinSnapshotWriter = null, IPinHistoryRecorder? pinHistory = null)
{
  internal CapturePreparationMeasurement? CapturePreparationProbe { get; set; }
  internal event Action? ScreenshotSelectionSettingsRequested;
  internal event Action? ScreenshotSelectionRecognized;
  internal event Action<Guid>? ScreenshotSceneRecognitionHandoff;
  internal event Action? ScreenshotCaptureFinished;
  internal event Action? ScreenshotCaptureStarting;
  public event Action<Guid, VibeOCR.Platform.Windows.PhysicalRectangle?>? ScreenshotSessionReady;
  public event Action<Guid, long>? ScreenshotSessionDetached;
  public event Action<Guid, long>? ScreenshotTextLayerInvalidated;
  public event Action<RecognitionTextLayerState?>? ScreenshotTextLayerChanged;
  internal bool Handles(WorkbenchCommand command) => command is SavePresetImageCommand or SelectRecognitionImageCommand or RecognizeDroppedFileCommand or ReadRecognitionClipboardCommand or CaptureRecognitionScreenCommand or SelectImageEditFileCommand or ReadImageEditClipboardCommand or OpenDroppedImageEditFileCommand or OpenRecognitionImageForEditCommand or PasteRecognitionImageForEditCommand or CaptureScreenshotSessionCommand or CaptureScreenshotTextSessionCommand or CaptureScrollingScreenshotCommand or CloseScreenshotSessionCommand or CloseImageEditSessionCommand or ClosePinEditSessionCommand or NotifyScreenshotSessionRevisionCommand or NotifyImageEditRevisionCommand or NotifyPinEditRevisionCommand or CopyScreenshotImageCommand or CopyImageEditImageCommand or CopyPinEditImageCommand or SaveScreenshotImageCommand or SaveImageEditImageCommand or SavePinEditImageCommand or PinScreenshotImageCommand or PinImageEditImageCommand or RecognizeScreenshotImageCommand or RecognizeImageEditImageCommand or PrepareScreenshotTextLayerCommand or PrepareImageEditTextLayerCommand or CancelScreenshotTextLayerCommand or CancelImageEditTextLayerCommand or CopyScreenshotSelectionCommand or CopyImageEditSelectionCommand or CopyPinEditAnnotatedImageCommand or SavePinEditAnnotatedImageCommand or ApplyPinEditSnapshotCommand or RejectPinProjectRestoreCommand or AckPinEditImportCommand or RejectPinEditImportCommand or ReleasePinEditAssetsCommand or SetPinHistoryEnabledCommand or ListPinHistoryCommand or PreviewPinHistoryTextCommand or CopyPinHistoryTextCommand or ReopenPinHistoryEntryCommand or DeletePinHistoryEntryCommand or ClearPinHistoryCommand or ShowPinManagerCommand or CancelRecognitionCommand or RenewRecognitionTextCommand or CopyRecognitionResultCommand or CopyStructuredResultCommand or CopyRecognitionLinesCommand or CopyMatchingRecognitionLinesCommand or CopyStructuredCellsCommand or EditRecognitionResultCommand or ExportRecognitionResultCommand or CopyAnnotatedImageCommand or CopyImageEditAnnotatedImageCommand or SaveAnnotatedImageCommand or SaveImageEditAnnotatedImageCommand or SetTaskEngineCommand or SetTaskModelPresetCommand or SetRecognitionOptionsCommand or PasteImageEditSystemContentCommand or PasteScreenshotSystemContentCommand or ImportDroppedImageEditContentCommand or ImportDroppedScreenshotContentCommand or AckImageEditImportCommand or AckScreenshotImportCommand or RejectImageEditImportCommand or RejectScreenshotImportCommand or ReleaseImageEditAssetsCommand or ReleaseScreenshotAssetsCommand or SaveImageEditProjectCommand or SaveScreenshotProjectCommand or OpenImageEditProjectCommand or AckImageEditProjectOpenCommand or RejectImageEditProjectOpenCommand;

  internal async ValueTask<WorkbenchState?> ExecuteAsync(WorkbenchCommand command, CancellationToken cancellationToken) => command switch
  {
    SavePresetImageCommand preset => await SavePresetImageAsync(preset, cancellationToken),
    SelectRecognitionImageCommand => StartRecognition(
      (viewModel, token, accept) => viewModel.RecognizeFileAsync(
        token, selectionPolicy.AwaitSelectionBeforeFreeze(), accept),
      cancellationToken),
    RecognizeDroppedFileCommand dropped => StartRecognition(
      (viewModel, token, accept) => viewModel.RecognizeDroppedFileAsync(
        dropped.Path,
        token,
        selectionPolicy.AwaitSelectionBeforeFreeze(), accept),
      cancellationToken),
    ReadRecognitionClipboardCommand => StartRecognition(
      (viewModel, token, accept) => viewModel.RecognizeClipboardAsync(
        token, selectionPolicy.AwaitSelectionBeforeFreeze(), accept),
      cancellationToken),
    // 截图识别入口（页面按钮/快捷键/托盘）与纯截图同一链路：框选后
    // 复用选区动作栏；直接确认进入现场编辑会话，不再隐式提交识别。
    CaptureRecognitionScreenCommand => StartScreenshotSession(false, cancellationToken),
    SelectImageEditFileCommand => StartImageEdit(
      imageEditChannel,
      viewModel => viewModel.OpenImageForEditAsync(cancellationToken), cancellationToken),
    ReadImageEditClipboardCommand => StartImageEdit(
      imageEditChannel,
      viewModel => viewModel.PasteImageForEditAsync(cancellationToken), cancellationToken),
    OpenDroppedImageEditFileCommand drop => StartImageEdit(
      imageEditChannel,
      viewModel => viewModel.DropImageForEditAsync(drop.Path, cancellationToken), cancellationToken),
    OpenRecognitionImageForEditCommand => StartImageEdit(
      recognitionChannel,
      viewModel => viewModel.OpenImageForEditAsync(cancellationToken), cancellationToken),
    PasteRecognitionImageForEditCommand => StartImageEdit(
      recognitionChannel,
      viewModel => viewModel.PasteImageForEditAsync(cancellationToken), cancellationToken),
    CaptureScreenshotSessionCommand area =>
        StartScreenshotSession(false, cancellationToken, request: area.Request),
    CaptureScreenshotTextSessionCommand => StartScreenshotSession(true, cancellationToken),
    CaptureScrollingScreenshotCommand => StartScreenshotSession(false, cancellationToken, scrolling: true),
    CloseScreenshotSessionCommand => CloseScreenshotSession(recognitionChannel),
    CloseImageEditSessionCommand => CloseScreenshotSession(imageEditChannel),
    NotifyScreenshotSessionRevisionCommand notify => NotifyScreenshotRevision(
      recognitionChannel, notify),
    NotifyImageEditRevisionCommand notify => NotifyScreenshotRevision(
      imageEditChannel, notify),
    CopyScreenshotImageCommand copy => await CopyScreenshotImageAsync(
      recognitionChannel,
      copy,
      cancellationToken),
    CopyImageEditImageCommand copy => await CopyScreenshotImageAsync(
      imageEditChannel,
      copy,
      cancellationToken),
    SaveScreenshotImageCommand save => await SaveScreenshotImageAsync(
      recognitionChannel,
      save,
      cancellationToken),
    SaveImageEditImageCommand save => await SaveScreenshotImageAsync(
      imageEditChannel,
      save,
      cancellationToken),
    PinScreenshotImageCommand pin => PinScreenshotImage(recognitionChannel, pin),
    PinImageEditImageCommand pin => PinScreenshotImage(imageEditChannel, pin),
    RecognizeScreenshotImageCommand recognize => await StartScreenshotRecognitionAsync(
      recognitionChannel,
      recognize,
      cancellationToken),
    RecognizeImageEditImageCommand recognize => await StartImageEditRecognitionAsync(
      recognize,
      cancellationToken),
    PrepareScreenshotTextLayerCommand prepare => await PrepareScreenshotTextLayerAsync(
      recognitionChannel,
      prepare,
      cancellationToken),
    PrepareImageEditTextLayerCommand prepare => await PrepareScreenshotTextLayerAsync(
      imageEditChannel,
      prepare,
      cancellationToken),
    CancelScreenshotTextLayerCommand cancelTextLayer => CancelScreenshotTextLayer(
      recognitionChannel, cancelTextLayer),
    CancelImageEditTextLayerCommand cancelTextLayer => CancelScreenshotTextLayer(
      imageEditChannel, cancelTextLayer),
    CopyScreenshotSelectionCommand copySelection => await CopyScreenshotSelectionAsync(
      recognitionChannel,
      copySelection,
      cancellationToken),
    CopyImageEditSelectionCommand copySelection => await CopyScreenshotSelectionAsync(
      imageEditChannel,
      copySelection,
      cancellationToken),
    CancelRecognitionCommand => CancelRecognition(),
    RenewRecognitionTextCommand renew => RenewRecognitionText(renew, cancellationToken),
    CopyRecognitionResultCommand copy => await CopyRecognitionAsync(
      copy,
      cancellationToken),
    CopyStructuredResultCommand copyStructured => await CopyStructuredResultAsync(
      copyStructured,
      cancellationToken),
    CopyRecognitionLinesCommand copyLines => await CopyRecognitionLinesAsync(
      copyLines,
      cancellationToken),
    CopyMatchingRecognitionLinesCommand matching => await CopyMatchingLinesAsync(
      matching,
      cancellationToken),
    CopyStructuredCellsCommand copyCells => await CopyStructuredCellsAsync(
      copyCells,
      cancellationToken),
    EditRecognitionResultCommand edit => await EditRecognitionResultAsync(
      edit,
      cancellationToken),
    ExportRecognitionResultCommand export => await ExportRecognitionAsync(
      export,
      cancellationToken),
    CopyAnnotatedImageCommand copy => await CopyAnnotatedImageAsync(
      copy,
      cancellationToken),
    CopyImageEditAnnotatedImageCommand copy => await CopyImageEditAnnotatedImageAsync(
      copy,
      cancellationToken),
    SaveAnnotatedImageCommand save => await SaveAnnotatedImageAsync(
      save,
      cancellationToken),
    SaveImageEditAnnotatedImageCommand save => await SaveImageEditAnnotatedImageAsync(
      save,
      cancellationToken),
    SetTaskEngineCommand taskEngine => SetTaskEngine(taskEngine),
    SetTaskModelPresetCommand preset => SetTaskModelPreset(preset),
    SetRecognitionOptionsCommand options => SetRecognitionOptions(options),
    PasteImageEditSystemContentCommand => await StartSystemPasteAsync(
      imageEditChannel, imageEditImport, cancellationToken),
    PasteScreenshotSystemContentCommand => await StartSystemPasteAsync(
      recognitionChannel, recognitionImport, cancellationToken),
    ImportDroppedImageEditContentCommand drop => await StartDroppedImportAsync(
      imageEditChannel, imageEditImport, drop.Content, cancellationToken),
    ImportDroppedScreenshotContentCommand drop => await StartDroppedImportAsync(
      recognitionChannel, recognitionImport, drop.Content, cancellationToken),
    AckImageEditImportCommand ack => AcknowledgeImport(imageEditChannel, imageEditImport, ack),
    AckScreenshotImportCommand ack => AcknowledgeImport(recognitionChannel, recognitionImport, ack),
    RejectImageEditImportCommand reject => RejectImport(imageEditChannel, imageEditImport, reject),
    RejectScreenshotImportCommand reject => RejectImport(recognitionChannel, recognitionImport, reject),
    ReleaseImageEditAssetsCommand release => ReleaseImportAssets(
      imageEditChannel, imageEditImport, release.SessionId, release.ResourceUris),
    ReleaseScreenshotAssetsCommand release => ReleaseImportAssets(
      recognitionChannel, recognitionImport, release.SessionId, release.ResourceUris),
    NotifyPinEditRevisionCommand notifyPin => NotifyScreenshotRevision(
      pinEditChannel, notifyPin),
    ClosePinEditSessionCommand => ClosePinEditSession(),
    CopyPinEditImageCommand copyPin => await CopyScreenshotImageAsync(
      pinEditChannel,
      copyPin,
      cancellationToken),
    SavePinEditImageCommand savePin => await SaveScreenshotImageAsync(
      pinEditChannel,
      savePin,
      cancellationToken),
    CopyPinEditAnnotatedImageCommand copyPinAnnotated => await CopyPinEditAnnotatedImageAsync(
      copyPinAnnotated,
      cancellationToken),
    SavePinEditAnnotatedImageCommand savePinAnnotated => await SavePinEditAnnotatedImageAsync(
      savePinAnnotated,
      cancellationToken),
    ApplyPinEditSnapshotCommand applyPin => await ApplyPinSnapshotAsync(
      applyPin,
      cancellationToken),
    RejectPinProjectRestoreCommand rejectRestore => RejectPinProjectRestore(rejectRestore),
    AckPinEditImportCommand ackPinImport => AcknowledgeImport(pinEditChannel, pinEditImport, ackPinImport),
    RejectPinEditImportCommand rejectPinImport => RejectImport(pinEditChannel, pinEditImport, rejectPinImport),
    ReleasePinEditAssetsCommand releasePinAssets => ReleaseImportAssets(
      pinEditChannel, pinEditImport, releasePinAssets.SessionId, releasePinAssets.ResourceUris),
    SetPinHistoryEnabledCommand setHistory => SetPinHistoryEnabled(setHistory),
    ListPinHistoryCommand listHistory => ListPinHistory(listHistory),
    PreviewPinHistoryTextCommand preview => PreviewPinHistoryText(preview.EntryId),
    CopyPinHistoryTextCommand copyText => await CopyPinHistoryTextAsync(copyText.ResourceUri, cancellationToken),
    ReopenPinHistoryEntryCommand reopenHistory => await ReopenPinHistoryEntryAsync(
      reopenHistory,
      cancellationToken),
    DeletePinHistoryEntryCommand deleteHistory => DeletePinHistoryEntry(deleteHistory),
    ClearPinHistoryCommand => ClearPinHistory(),
    ShowPinManagerCommand => ShowPinManager(),
    SaveImageEditProjectCommand saveProject => await SaveProjectAsync(
      imageEditChannel, imageEditImport, saveProject.ContributeId, saveProject.SessionId,
      saveProject.Revision, cancellationToken),
    SaveScreenshotProjectCommand saveProject => await SaveProjectAsync(
      recognitionChannel, recognitionImport, saveProject.ContributeId, saveProject.SessionId,
      saveProject.Revision, cancellationToken),
    OpenImageEditProjectCommand => await OpenProjectAsync(cancellationToken),
    AckImageEditProjectOpenCommand ackProject => AcknowledgeProjectOpen(ackProject, cancellationToken),
    RejectImageEditProjectOpenCommand rejectProject => RejectProjectOpen(rejectProject),
    _ => throw new InvalidOperationException("Unsupported Image workbench command."),
  };

  internal sealed class ImageSessionChannel
  {
    public RecognitionViewModel? ViewModel;
    public long Generation;
    public Guid? SessionId;
    public string? HistoryCaptureKey;
    public long Revision;
    public bool TextSelectionRequested;
    public bool SceneEditing;
    public WorkbenchResourceReference? SessionInput;
    public WorkbenchResourceReference? SessionResult;
    public WorkbenchResourceReference? SessionStructuredResult;
    /// <summary>冻结显示基准附带的归一化排除框：仅供前端初始重建屏蔽标记。</summary>
    public IReadOnlyList<WorkbenchExclusionBox> ExcludeBoxes = [];
    public RecognitionTextLayerState? TextLayer;
    public TextLayerSelection? TextSelection;
    public long TextGeneration;
    public RecognitionViewModel? TextLayerViewModel;
    public CancellationTokenSource? TextPreparation;
    public CancellationTokenSource? CaptureDemand;
    public CancellationTokenSource? RecognitionDemand;
  }

  private readonly ImageSessionChannel recognitionChannel = new();
  private readonly ImageSessionChannel imageEditChannel = new();
  /// <summary>#238 pinEdit 通道：钉图内编辑单槽会话；与另两通道完全隔离。</summary>
  private readonly ImageSessionChannel pinEditChannel = new();
  private ResultActions? resultActions;
  // 已写入的文件可能缺图。导入、选图与校正进度不能覆盖这一独立提示。
  private string? exportWarning;
  private string? recognitionImportError;
  /// <summary>当前结果最近发布的结构化资源 URL；与新发布/失效同步维护。</summary>
  private WorkbenchResourceReference? latestStructuredResult;
  private RecognizeResponse? latestStructuredResponse;
  private string? latestStructuredUri => latestStructuredResult?.Url;

  // 每次校对都会更换资源 URL。仅让同一结果的校对共享历史，重新识别时清空。
  private string? resultEditOrigin;
  private void SetStructuredResult(WorkbenchResourceReference? structured, RecognizeResponse? response = null, bool edited = false)
  {
    if (edited) resultEditOrigin ??= latestStructuredResult?.DisplayKey ?? latestStructuredUri;
    else if (latestStructuredUri != structured?.Url) resultEditOrigin = null;
    if (latestStructuredResult is { } previous && previous.Url != structured?.Url) resources.ReleaseResource(previous);
    latestStructuredResult = structured;
    // 同 URL 未携带 response（如会话收编）时保留既有 memo，避免复用误判。
    if (structured is null || response is not null) latestStructuredResponse = response;
  }
  private WorkbenchResourceReference? resultImage;
  private RecognizeResponse? resultImageResponse;
  private RecognitionInput? resultImageInput;
  /// <summary>非会话 input/plain-text 权威发布缓存：同一源复用既有资源，替换才回收。</summary>
  private WorkbenchResourceReference? latestInput;
  private RecognitionInput? latestInputSource;
  private WorkbenchResourceReference? latestPlainText;
  private RecognizeResponse? latestPlainTextSource;
  // 选图与已有结果的校正、导出、文字层加载可以同时进行。
  // 只保留本次读取的提示，迟到回执仍从当前结果取资源。
  private sealed class ReplacementRead(long generation)
  {
    internal long Generation { get; } = generation;
    internal (string Code, string? Message)? Outcome { get; set; }
    internal bool NoticeDismissed { get; set; }
  }

  private ReplacementRead? readingReplacement;
  private CancellationTokenSource? loadingInputCatalog;
  private ReplacementRead? CurrentRead =>
    readingReplacement?.Generation == Volatile.Read(ref recognitionChannel.Generation) ? readingReplacement : null;
  private ReplacementRead? PendingRead =>
    CurrentRead is { Outcome: null } read && recognitionChannel.RecognitionDemand is not null ? read : null;

  private void BeginResultAction()
  {
    // 用户随后主动操作旧结果时让出状态栏。文字层等后台刷新不清除读取结论。
    if (CurrentRead is { Outcome: not null } read) read.NoticeDismissed = true;
    recognitionImportError = null;
  }

  private void SetResultImage(
    WorkbenchResourceReference? image, RecognizeResponse? response = null, RecognitionInput? source = null)
  {
    if (resultImage is { } previous && previous.Url != image?.Url) resources.ReleaseResource(previous);
    resultImage = image;
    resultImageResponse = image is null ? null : response;
    resultImageInput = image is null ? null : source;
  }

  /// <summary>发布非会话输入引用：同一源复用权威发布，仅源变化才新发布；回收由成功收编点负责。</summary>
  private async Task<(WorkbenchResourceReference? Reference, bool Reused)> PublishInputAsync(
    RecognitionInput? source, CancellationToken cancellationToken)
  {
    if (source is null) return (null, true);
    if (latestInput is not null && ReferenceEquals(latestInputSource, source)) return (latestInput, true);
    return (await resources.PublishBytesAsync(source.Data, source.MediaType,
      WorkbenchResourcesOwner.ExtensionForMediaType(source.MediaType), cancellationToken), false);
  }

  private void AdoptInputReference(WorkbenchResourceReference? fresh, RecognitionInput? source)
  {
    if (ReferenceEquals(latestInput, fresh))
    {
      latestInputSource = fresh is null ? null : source;
      return;
    }
    if (latestInput is { } previous) resources.ReleaseResource(previous);
    latestInput = fresh;
    latestInputSource = fresh is null ? null : source;
  }

  private void AdoptPlainText(WorkbenchResourceReference? fresh, RecognizeResponse? response)
  {
    if (ReferenceEquals(latestPlainText, fresh))
    {
      latestPlainTextSource = fresh is null ? null : response;
      return;
    }
    if (latestPlainText is { } previous) resources.ReleaseResource(previous);
    latestPlainText = fresh;
    latestPlainTextSource = fresh is null ? null : response;
  }

  /// <summary>迟到/失败回收：仅回收未被共享字段收编（复用命中）的本次候选资源。</summary>
  private void ReleaseIfFresh(WorkbenchResourceReference? candidate)
  {
    if (candidate is null || ReferenceEquals(candidate, resultImage) ||
      ReferenceEquals(candidate, latestStructuredResult) ||
      ReferenceEquals(candidate, latestInput) || ReferenceEquals(candidate, latestPlainText)) return;
    resources.ReleaseResource(candidate);
  }

  private void ClearResultActions()
  {
    resultActions = null;
    exportWarning = null;
    // structured/参考图由 setter 立即释放；非会话 input/plain-text 缓存
    // 保留到替换收编（AdoptX）时释放——丢引用不等于清理，文件删除只在
    // ReleaseResource 中发生。
    SetStructuredResult(null);
    SetResultImage(null);
  }

  private void DiscardRecognitionResult()
  {
    ClearResultActions();
    if (recognitionChannel.SessionResult is { } result) resources.ReleaseResource(result);
    recognitionChannel.SessionResult = null;
    // 结构化结果与 latestStructuredResult 共用租约，已由 ClearResultActions 回收。
    recognitionChannel.SessionStructuredResult = null;
  }

  /// <summary>
  /// 截图单飞 guard 的持有者票据：null 表示空闲，否则为在途截图操作
  /// （纯截图/滚动截图/截图识别）的票据。释放必须校验票据：旧任务在终态
  /// 同步回调重入新截图之后迟到的 finally 不得释放新截图的 guard。
  /// </summary>
  private object? captureInFlight;

  /// <summary>占用截图单飞 guard；已被其他截图持有时拒绝重复启动。</summary>
  private object AcquireCaptureGuard()
  {
    object owner = new();
    if (Interlocked.CompareExchange(ref captureInFlight, owner, null) is not null)
      throw new CaptureInProgressException();
    return owner;
  }

  /// <summary>
  /// 释放截图单飞 guard：在任何终态/会话状态发布前调用，保证观察者看到
  /// 终态即可重入；动作在途（显式识别/本地输出）仍持 guard。只释放本操作
  /// 持有的 guard：终态回调若已重入启动新截图，finally 内迟到的释放对新
  /// 持有者无效（同步启动段故障的安全网同样幂等）。
  /// </summary>
  private void ReleaseCaptureGuard(object owner) =>
    Interlocked.CompareExchange(ref captureInFlight, null, owner);

  internal Guid? CurrentImageSessionId => recognitionChannel.SessionId;

  /// <summary>recognition 通道的识别 VM（懒创建；与 imageEdit 通道实例独立）。</summary>
  internal string? TaskEngine => recognitionChannel.ViewModel?.TaskEngine;
  private RecognitionViewModel RecognitionVm =>
    recognitionChannel.ViewModel ??= recognitionFactory();

  internal ScreenshotCaptureScene? PendingScreenshotCaptureScene =>
    recognitionChannel.ViewModel?.CurrentInput?.CaptureScene;
  internal ScreenshotCaptureScene? TakeScreenshotCaptureScene(Guid sessionId) =>
    recognitionChannel.SessionId == sessionId
      ? recognitionChannel.ViewModel?.CurrentInput?.TakeCaptureScene()
      : null;

  /// <summary>
  /// Supervisor 连接/就绪/失败终态变更时同步广播诊断投影：宿主快照不
  /// 得滞留在 bootstrap 时的“正在连接”。仅监听代表健康变更的
  /// SupervisorStatus 单属性，避免一次 UpdateSupervisor 的四个通知各
  /// 广播一次。
  /// </summary>
  private async Task<RecognitionWorkbenchState> CopyAnnotatedImageAsync(
    CopyAnnotatedImageCommand command,
    CancellationToken cancellationToken)
  {
    using WorkbenchAnnotationFile annotation = annotationStore.Take(
      new Uri(command.ResourceUri));
    string? historyKey = recognitionChannel.HistoryCaptureKey;
    await annotatedImagePlatform.CopyImageAsync(annotation.Path, cancellationToken);
    await RecordHistorySnapshotAsync(recognitionChannel, annotation, historyKey, cancellationToken);
    return CurrentRecognitionState();
  }

  private async Task<WorkbenchState> SavePresetImageAsync(SavePresetImageCommand command, CancellationToken token)
  {
    ImageSessionChannel channel = command.Scope == "imageEdit" ? imageEditChannel
      : command.Scope == "pinEdit" ? pinEditChannel
      : recognitionChannel;
    // pinEdit 预设输出必须绑定当前钉图会话：拒绝缺失或过期会话，
    // 避免把排版后的钉图快照落到已关闭会话的默认名输出。
    if (command.Scope == "pinEdit")
    {
      if (command.SessionId is not { } pinSessionId)
      {
        throw new InvalidOperationException("pinEdit 预设保存缺少会话绑定");
      }
      ValidateScreenshotSession(channel, pinSessionId, command.Revision ?? -1);
    }
    else if (command.SessionId is { } id)
    {
      ValidateScreenshotSession(channel, id, command.Revision ?? -1);
    }
    try { settingsOwner.ValidatePresetBinding(command.PresetId, command.PresetBinding); }
    catch { annotationStore.Revoke(new Uri(command.ResourceUri)); throw; }
    using WorkbenchAnnotationFile annotation = annotationStore.Take(new Uri(command.ResourceUri));
    await settingsOwner.SavePresetImageAsync(annotation, command.PresetId, channel.ViewModel?.CurrentInput?.DisplayName ?? "vibeocr", 1, token);
    return channel.SceneEditing && command.SessionId is not null &&
      channel.SessionId == command.SessionId && channel.Revision == command.Revision
      ? CloseScreenshotSession(channel)
      : CurrentChannelState(channel);
  }

  private async Task<RecognitionWorkbenchState> SaveAnnotatedImageAsync(
    SaveAnnotatedImageCommand command,
    CancellationToken cancellationToken)
  {
    using WorkbenchAnnotationFile annotation = annotationStore.Take(
      new Uri(command.ResourceUri));
    string? historyKey = recognitionChannel.HistoryCaptureKey;
    if (!await annotatedImagePlatform.SaveImageAsync(annotation.Path, cancellationToken))
    {
      throw new AnnotatedImageOperationCancelledException();
    }
    await RecordHistorySnapshotAsync(recognitionChannel, annotation, historyKey, cancellationToken);
    return CurrentRecognitionState();
  }

  private async Task<ImageEditWorkbenchState> CopyImageEditAnnotatedImageAsync(
    CopyImageEditAnnotatedImageCommand command,
    CancellationToken cancellationToken)
  {
    using WorkbenchAnnotationFile annotation = annotationStore.Take(
      new Uri(command.ResourceUri));
    string? historyKey = imageEditChannel.HistoryCaptureKey;
    await annotatedImagePlatform.CopyImageAsync(annotation.Path, cancellationToken);
    await RecordHistorySnapshotAsync(imageEditChannel, annotation, historyKey, cancellationToken);
    return CurrentImageEditState();
  }

  private async Task<ImageEditWorkbenchState> SaveImageEditAnnotatedImageAsync(
    SaveImageEditAnnotatedImageCommand command,
    CancellationToken cancellationToken)
  {
    using WorkbenchAnnotationFile annotation = annotationStore.Take(
      new Uri(command.ResourceUri));
    string? historyKey = imageEditChannel.HistoryCaptureKey;
    if (!await annotatedImagePlatform.SaveImageAsync(annotation.Path, cancellationToken))
    {
      throw new AnnotatedImageOperationCancelledException();
    }
    await RecordHistorySnapshotAsync(imageEditChannel, annotation, historyKey, cancellationToken);
    return CurrentImageEditState();
  }

  // 只重读原文与恢复整份校对共用交接检查，两者都只能续发当前结果。
  private RecognitionWorkbenchState RenewRecognitionText(RenewRecognitionTextCommand command, CancellationToken cancellationToken)
  {
    var channel = recognitionChannel;
    var session = channel.SessionId;
    var original = session is null ? latestPlainText : channel.SessionResult;
    if (original?.Url != command.ResourceUri ||
        channel.ViewModel is not { IsBusy: false, Result: { } response } ||
        (session is null && !ReferenceEquals(latestPlainTextSource, response)))
      throw new InvalidOperationException("识别结果已更改，请查看当前文件的原文。");

    long generation = Volatile.Read(ref channel.Generation);
    long revision = channel.Revision;
    var actions = resultActions;
    var activeImport = recognitionImport.ActiveRequestId;
    var current = new WorkbenchResourcesOwner.ReviewResources(original,
      session is null ? latestInput : channel.SessionInput, latestStructuredResult, resultImage);

    void EnsureCurrent()
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (actions is null || !ReferenceEquals(resultActions, actions) || operations.IsDisposed ||
          generation != Volatile.Read(ref channel.Generation) || channel.SessionId != session ||
          channel.Revision != revision || channel.CaptureDemand is not null || channel.RecognitionDemand is not null ||
          (command.RestoreReview && ReadingObjects) || recognitionImport.ActiveRequestId != activeImport ||
          channel.ViewModel?.IsBusy != false || !ReferenceEquals(response, channel.ViewModel.Result) ||
          !ReferenceEquals(current.Text, session is null ? latestPlainText : channel.SessionResult) ||
          !ReferenceEquals(current.Input, session is null ? latestInput : channel.SessionInput) ||
          !ReferenceEquals(current.Structured, latestStructuredResult) || !ReferenceEquals(current.Image, resultImage))
        throw new InvalidOperationException("识别结果已更改，请查看当前文件。");
    }

    EnsureCurrent();
    WorkbenchResourcesOwner.ReviewResources requested = command.RestoreReview ? current : new(original, null, null, null);
    var fresh = resources.RenewReview(requested, response.Text, EnsureCurrent);
    current = command.RestoreReview ? fresh : current with { Text = fresh.Text };
    if (session is not null) channel.SessionResult = current.Text;
    else latestPlainText = current.Text;

    RecognitionWorkbenchState reply;
    if (command.RestoreReview)
    {
      // 不经过校正或换图的历史重置路径。
      if (session is not null)
      {
        channel.SessionInput = current.Input;
        channel.SessionStructuredResult = current.Structured;
      }
      else latestInput = current.Input;
      latestStructuredResult = current.Structured;
      resultImage = current.Image;
      BeginResultAction();
      reply = ScreenshotCaptureState(false, "recognition.completed") with
      {
        StatusMessage = current.Partial
          ? "已恢复可用内容，部分图片或校对资料已失效。仍可查看原文。"
          : "已恢复当前校对，可继续核对或导出。",
      };
    }
    else reply = ActiveRecognitionState() ?? ScreenshotCaptureState(false, "recognition.completed");
    // 构造回执时还会查询表格导出能力和租约，可能已重入修订或关闭。
    EnsureCurrent();
    return reply;
  }

  private RecognitionWorkbenchState CurrentRecognitionState()
  {
    if (ActiveRecognitionState() is { } pending) return pending;
    if (recognitionChannel.RecognitionDemand is { IsCancellationRequested: true } ||
      recognitionChannel.CaptureDemand is { IsCancellationRequested: true })
      return ScreenshotCaptureState(true, "recognition.cancelling");
    if (recognitionChannel.ViewModel?.JobOwnershipIssue is not null)
      return ScreenshotCaptureState(false, "recognition.ownershipUnknown");
    if (recognitionChannel.SessionId is not null)
    {
      return SessionRecognitionState(
        false,
        recognitionChannel.SessionResult is null ? "recognition.session" : "recognition.completed");
    }
    return recognitionChannel.ViewModel is { } model
      ? ScreenshotCaptureState(false, RecognitionStatusCode(model))
      : RecognitionState(false, "recognition.ready");
  }

  /// <summary>imageEdit 通道当前投影（命令出口回显）：有会话回会话状态，无会话回就绪。</summary>
  private ImageEditWorkbenchState CurrentImageEditState() =>
    imageEditChannel.SessionId is not null
      ? ImageEditState(false, SessionStatusCode(imageEditChannel))
      : ImageEditState(false, "recognition.ready");

  /// <summary>pinEdit 通道当前投影（命令出口回显）：有会话回会话状态，无会话
  /// 只回历史管理投影，不携带任何 recognition/imageEdit 字段。</summary>
  private PinEditWorkbenchState CurrentPinEditState() =>
    pinEditChannel.SessionId is not null
      ? PinEditState(false, SessionStatusCode(pinEditChannel))
      : PinEditState(false, "pinEdit.ready");

  /// <summary>通道当前投影（命令出口回显）：按通道目标 scope 发布。</summary>
  private WorkbenchState CurrentChannelState(ImageSessionChannel channel) =>
    channel == imageEditChannel ? CurrentImageEditState()
    : channel == pinEditChannel ? CurrentPinEditState()
    : CurrentRecognitionState();

  /// <summary>
  /// 严格模式合同的终态：显式选择的模式不可用时保留引擎目录、用户选择与
  /// 截图会话基准，状态指向环境修复；不发布虚假成功或丢失选择。
  /// #321 R3-1：目录 reason 为 product_runtime_damaged 时使用专属终态码，
  /// 前端按产品损坏报修，不提示重选模式；其它不可用/退役行为不变。
  /// </summary>
  private RecognitionWorkbenchState ModeUnavailableRecognitionState(
    bool retired, string? reasonCode = null, string? statusMessage = null) => new(
    false,
    retired ? "recognition.modeRetired"
      : reasonCode == VibeOCR.Platform.Inference.InferenceClientException.ProductRuntimeDamagedReason
        ? "recognition.productRuntimeDamaged"
        : "recognition.modeUnavailable",
    recognitionChannel.SessionId is null ? null : recognitionChannel.SessionInput,
    recognitionChannel.SessionId is null ? null : recognitionChannel.SessionResult,
    selectionPolicy.RecognitionEngines(selectionPolicy.TaskModelPreset),
    recognitionChannel.ViewModel?.TaskEngine,
    CurrentScreenshotSession(recognitionChannel),
    Import: Volatile.Read(ref recognitionImport.PendingDescriptor),
    RecognitionModes: BuildEditorModeEntries(),
    StatusMessage: reasonCode is "vl_region_preference_invalid" or "vl_document_preference_invalid" ? statusMessage : null);

  /// <summary>通道当前会话的 wire 投影；无会话时为 null。</summary>
  private RecognitionScreenshotSessionState? CurrentScreenshotSession(
    ImageSessionChannel channel) =>
    channel.SessionId is { } id
      ? new RecognitionScreenshotSessionState(id.ToString("N"), channel.Revision,
        channel.TextSelectionRequested, channel.SceneEditing,
        channel.ExcludeBoxes)
      : null;

  /// <summary>imageEdit 通道状态：会话独立，三类识别共用权威目录投影；
  /// ProjectOpen 携带 pending 工程打开投影（仅打开事务期间非空）。</summary>
  internal ImageEditWorkbenchState ImageEditState(
    bool isBusy,
    string statusCode) => new(
    isBusy,
    statusCode,
    imageEditChannel.SessionInput,
    CurrentScreenshotSession(imageEditChannel),
    imageEditChannel.TextLayer,
    Import: Volatile.Read(ref imageEditImport.PendingDescriptor),
    RecognitionModes: BuildEditorModeEntries(),
    ProjectOpen: ProjectOpenProjection());

  /// <summary>pinEdit 通道状态（#238）：仅钉图编辑会话/导入/历史投影；
  /// 不携带识别模式、文字层或工程打开字段。</summary>
  internal PinEditWorkbenchState PinEditState(
    bool isBusy,
    string statusCode) => new(
    isBusy,
    statusCode,
    pinEditChannel.SessionInput,
    CurrentScreenshotSession(pinEditChannel),
    Import: Volatile.Read(ref pinEditImport.PendingDescriptor),
    History: PinHistoryProjection(), ProjectRestore: pinProjectRestore);

  /// <summary>会话状态固定复用缓存的基准图/结果资源，避免重发布新 URL 导致编辑器重置。</summary>
  private RecognitionWorkbenchState SessionRecognitionState(
    bool isBusy,
    string statusCode) => new(
      isBusy,
      statusCode,
      recognitionChannel.SessionInput,
      recognitionChannel.SessionResult,
      selectionPolicy.RecognitionEngines(selectionPolicy.TaskModelPreset),
      recognitionChannel.ViewModel?.TaskEngine,
      CurrentScreenshotSession(recognitionChannel),
      TextLayer: recognitionChannel.TextLayer,
      StructuredResult: recognitionChannel.SessionResult is null
        ? null
        : recognitionChannel.SessionStructuredResult,
      ResultImage: recognitionChannel.SessionResult is null ? null : resultImage,
      Import: Volatile.Read(ref recognitionImport.PendingDescriptor),
      RecognitionModes: BuildEditorModeEntries(),
      StatusMessage: RecognitionStatusMessage(statusCode),
      CanEditTableCells: CanEditTableCells,
      CanEditTableRanges: CanEditTableRanges,
      CanExportNumericTables: CanExportNumericTables,
      ResultEditOrigin: resultEditOrigin,
      ImportError: recognitionImportError,
      ExportWarning: exportWarning);

  /// <summary>通道会话状态：按通道目标 scope 发布（recognition/imageEdit/pinEdit）。</summary>
  private WorkbenchState SessionState(
    ImageSessionChannel channel, bool isBusy, string statusCode) =>
    channel == imageEditChannel
      ? ImageEditState(isBusy, statusCode)
      : channel == pinEditChannel
        ? PinEditState(isBusy, statusCode)
        : ActiveRecognitionState() ?? SessionRecognitionState(isBusy, statusCode);

  private void ValidateScreenshotSession(
    ImageSessionChannel channel, Guid sessionId, long revision)
  {
    if (channel.SessionId != sessionId || channel.Revision != revision)
    {
      throw new ScreenshotSessionStaleException();
    }
  }

  // 替换服务或更换实际生效的计算设备时，清除已失效的文字和原生选区。
  // 旧版轻量模式仍沿用不绑定设备偏好的有效期。
  internal void InvalidateChangedTextEnvironment()
  {
    string instance = supervisorInstanceId() ?? string.Empty;
    foreach (ImageSessionChannel channel in new[] { recognitionChannel, imageEditChannel, pinEditChannel })
    {
      if (channel.TextLayer is not { Status: "textlayer.ready" or "textlayer.preparing" or "textlayer.cancelling" } layer ||
        ((layer.ServiceInstance ?? channel.TextSelection?.ServiceInstance) == instance &&
          TextLayerSelectionMatches(channel.TextSelection)))
        continue;
      InvalidateScreenshotTextLayer(channel, channel.Revision);
      PublishTextLayerState(channel, "textlayer.unavailable", "textlayer.selectionChanged");
    }
  }

  private void ReleaseTextLayerResources(RecognitionTextLayerState? layer)
  {
    if (layer?.Image is { } image) resources.ReleaseResource(image);
    if (layer?.LinesResource is { } lines) resources.ReleaseResource(lines);
  }

  /// <summary>取消在途文字层准备并丢弃旧层；编辑/换图/维护/关闭后调用。</summary>
  private void InvalidateScreenshotTextLayer(
    ImageSessionChannel channel, long? editedRevision = null)
  {
    Interlocked.Increment(ref channel.TextGeneration);
    channel.TextPreparation?.Cancel();
    channel.TextLayerViewModel?.Cancel();
    ReleaseTextLayerResources(channel.TextLayer);
    channel.TextLayer = null;
    channel.TextSelection = null;
    if (editedRevision is { } revision && channel.SessionId is { } id)
      ScreenshotTextLayerInvalidated?.Invoke(id, revision);
  }

  private long AdvanceImageGeneration(ImageSessionChannel channel)
  {
    long generation = Interlocked.Increment(ref channel.Generation);
    if (channel == recognitionChannel)
    {
      // 新一轮读取已经使旧导入失去交付资格。立即让出读取位置，旧任务
      // 在自己的 finally 释放令牌；已采纳的对象仍由原会话持有。
      lock (recognitionImport)
      {
        recognitionImport.RecognitionOutcome = null;
        recognitionImportError = null;
        if (recognitionImport.ActiveRequestId is not null && recognitionImport.SessionGeneration != generation)
        {
          recognitionImport.ActiveRequestId = null;
          var previous = recognitionImport.ActiveCancellation;
          recognitionImport.ActiveCancellation = null;
          previous?.Cancel();
          PruneDocumentRegistrations(recognitionImport);
        }
      }
    }
    // The superseded operation still owns settlement and disposal. It no
    // longer owns the status projected for the current image.
    var recognition = Interlocked.Exchange(ref channel.RecognitionDemand, null);
    var capture = Interlocked.Exchange(ref channel.CaptureDemand, null);
    recognition?.Cancel();
    if (!ReferenceEquals(recognition, capture)) capture?.Cancel();
    return generation;
  }

  private WorkbenchAnnotationFile TakeScreenshotAnnotation(string resourceUri) =>
    annotationStore.Take(new Uri(resourceUri));

  // ---- #232 对象导入：C# 独占读取系统 DataPackage，成功发布 owned 资源
  // 描述符，失败/取消/迟到回收暂存资源，旧画布与会话不变。 ----

  /// <summary>导入图片资产聚合上限：不同 asset（含历史/重做引用与暂存）合计。</summary>
  internal const int MaximumImportAssets = 16;
  internal const long MaximumImportAggregatePixels = InputService.MaximumImportBatchPixels;
  internal const long MaximumImportAggregateBytes = InputService.MaximumImportBatchBytes;

  internal sealed class ImageImportInProgressException : Exception
  {
    public ImageImportInProgressException() : base("An image import is already running.") { }
  }

  /// <summary>同步拒绝（无会话/无内容/入口不可用）：携带 Web 回执 message key。</summary>
  internal sealed class ImageImportRefusedException(string messageKey) : Exception
  {
    public string MessageKey { get; } = messageKey;
  }

  private sealed record StagedImportAsset(
    WorkbenchResourceReference Reference,
    string AssetId,
    long Pixels,
    int Width,
    int Height,
    CancellationToken DocumentToken);

  /// <summary>通道导入状态：在途单飞请求 + 待确认暂存 + 已采纳会话资产。</summary>
  private sealed record StagedImportBatch(long Revision, List<StagedImportAsset> Assets, ImageEditImportState Descriptor);

  private sealed class ImportChannelState
  {
    public string? ActiveRequestId;
    public long SessionGeneration = -1;
    public (string Code, string? Message)? RecognitionOutcome;
    // 仅投影当前唯一暂存批次的同一描述符；builder无锁读取，生命周期仍由Unacknowledged管理。
    public ImageEditImportState? PendingDescriptor;
    public CancellationTokenSource? ActiveCancellation;
    public CancellationToken ActiveDocument;
    public CancellationToken ProjectionDocument;
    public readonly Dictionary<CancellationToken, CancellationTokenRegistration> Documents = [];
    public readonly Dictionary<string, StagedImportBatch> Unacknowledged =
      new(StringComparer.Ordinal);
    public readonly Dictionary<string, StagedImportAsset> Adopted =
      new(StringComparer.Ordinal);
  }

  private readonly ImportChannelState imageEditImport = new();
  private readonly ImportChannelState recognitionImport = new();
  /// <summary>#238 pinEdit 通道的导入状态（文件预览内容收编）。</summary>
  private readonly ImportChannelState pinEditImport = new();
  /// <summary>#238 pin owned 快照写入器与截图历史记录器（无则钉图编辑/历史不可用）。</summary>
  private readonly IPinSnapshotWriter? pinSnapshotWriter = pinSnapshotWriter;
  private readonly IPinHistoryRecorder? pinHistory = pinHistory;

  // 受控并发测试观察点：注册完成且仍持有通道锁，生产默认不设置。
  internal Action<CancellationToken>? ImportDocumentRegistered { get; set; }

  private ImportChannelState ImportStateFor(ImageSessionChannel channel) =>
    ReferenceEquals(channel, imageEditChannel) ? imageEditImport :
    ReferenceEquals(channel, pinEditChannel) ? pinEditImport : recognitionImport;

  private void ReleaseChannelImports(ImportChannelState import)
  {
    lock (import)
    {
      foreach (CancellationTokenRegistration registration in import.Documents.Values) registration.Unregister();
      import.Documents.Clear();
      import.ProjectionDocument = default;
      import.ActiveRequestId = null;
      import.ActiveCancellation?.Cancel();
      import.ActiveCancellation?.Dispose();
      import.ActiveCancellation = null;
      foreach (StagedImportBatch staged in import.Unacknowledged.Values)
        foreach (StagedImportAsset asset in staged.Assets)
          resources.ReleaseResource(asset.Reference);
      import.Unacknowledged.Clear();
      Volatile.Write(ref import.PendingDescriptor, null);
      foreach (StagedImportAsset asset in import.Adopted.Values)
        resources.ReleaseResource(asset.Reference);
      import.Adopted.Clear();
    }
  }

  // 同一通道的资源字典与投影共用锁；文档取消可来自读取线程或宿主线程。
  private void RetireDocumentImports(ImageSessionChannel channel, ImportChannelState import, CancellationToken document)
  {
    lock (import)
    {
      foreach (var pending in import.Unacknowledged.Where(pair => pair.Value.Assets.Any(asset => asset.DocumentToken == document)).ToArray())
      {
        ForgetPendingImport(import, pending.Key);
        foreach (StagedImportAsset asset in pending.Value.Assets) resources.ReleaseResource(asset.Reference);
      }
      foreach (var adopted in import.Adopted.Where(pair => pair.Value.DocumentToken == document).ToArray())
      {
        import.Adopted.Remove(adopted.Key);
        resources.ReleaseResource(adopted.Value.Reference);
      }
      if (import.ActiveDocument == document)
      {
        import.ActiveRequestId = null;
        import.ActiveCancellation?.Cancel();
        import.ActiveCancellation = null;
      }
      if (import.Documents.Remove(document, out CancellationTokenRegistration registration)) registration.Unregister();
      if (import.ProjectionDocument == document)
      {
        import.ProjectionDocument = default;
        operations.PublishTerminal(ImportTerminalState(channel, null, null));
      }
    }
  }

  // 调用者持有通道锁；重复/旧请求不能清除另一批次的投影。
  private static void ForgetPendingImport(ImportChannelState import, string requestId)
  {
    import.Unacknowledged.Remove(requestId);
    if (Volatile.Read(ref import.PendingDescriptor)?.RequestId == requestId)
      Volatile.Write(ref import.PendingDescriptor, null);
  }
  private static void PruneDocumentRegistrations(ImportChannelState import)
  {
    foreach (CancellationToken document in import.Documents.Keys.ToArray())
    {
      if (import.ActiveRequestId is not null && import.ActiveDocument == document) continue;
      if (import.Unacknowledged.Values.Any(batch => batch.Assets.Any(asset => asset.DocumentToken == document)) ||
        import.Adopted.Values.Any(asset => asset.DocumentToken == document)) continue;
      if (import.Documents.Remove(document, out CancellationTokenRegistration registration)) registration.Unregister();
    }
  }
  /// <summary>导入终态：按通道投影，携带描述符或拒绝原因，不改变基准。</summary>
  private WorkbenchState ImportTerminalState(
    ImageSessionChannel channel,
    ImageEditImportState? import,
    string? error, bool isBusy = false)
  {
    if (ReferenceEquals(channel, imageEditChannel))
      return ImageEditState(
        isBusy,
        imageEditChannel.SessionId is null ? "recognition.ready" : SessionStatusCode(imageEditChannel)) with
      {
        Import = import,
        ImportError = error,
      };
    // 原生拖放的结束只结算对象导入，不能打断同时进行的选图或粘贴。
    var current = ActiveRecognitionState(includeImport: isBusy) ?? (recognitionChannel.SessionId is null && resultActions is not null
      ? ScreenshotCaptureState(isBusy, "recognition.completed")
      : SessionRecognitionState(isBusy, recognitionChannel.SessionId is null
        ? "recognition.ready" : SessionStatusCode(recognitionChannel)));
    if (!isBusy && recognitionImport.RecognitionOutcome is { } outcome)
    {
      // 只恢复任务的状态和说明。资源及修订必须取导入结束时的当前值。
      recognitionImport.RecognitionOutcome = null;
      current = ScreenshotCaptureState(false, outcome.Code) with { StatusMessage = outcome.Message };
    }
    else if (!current.IsBusy && recognitionChannel.ViewModel?.JobOwnershipIssue is not null)
    {
      current = ScreenshotCaptureState(false, "recognition.ownershipUnknown");
    }
    // 已在途的校正、导出或文字层刷新会再次推送整帧。保留当前结果的
    // 导入结论，直至下一次主动操作，不能被旧任务回执覆盖为识别成功。
    // 并行选图仍持有进度时，拒绝拖入只给当次回执，不延续到选图结束。
    if (!isBusy && !current.IsBusy) recognitionImportError = resultActions is null ? null : error;
    return current with
    {
      Import = import,
      ImportError = error,
    };
  }

  private async Task<WorkbenchState?> StartSystemPasteAsync(
    ImageSessionChannel channel,
    ImportChannelState import,
    CancellationToken cancellationToken)
  {
    if (systemImportReader is null)
      throw new ImageImportRefusedException("workbench.error.imageImportUnavailable");
    if (channel.SessionId is null)
    {
      if (channel == recognitionChannel && resultActions is not null)
        return await StartImportWithFeedbackAsync(channel, import,
          (reader, token) => reader.ReadClipboardForImportAsync(token), cancellationToken);
      return await OpenImportedBaselineAsync(channel, import,
        token => systemImportReader.ReadClipboardForImportAsync(token), cancellationToken);
    }
    _ = StartSystemImport(
      channel, import,
      token => systemImportReader.ReadClipboardForImportAsync(token),
      cancellationToken);
    return null;
  }

  private Task<WorkbenchState?> StartDroppedImportAsync(
    ImageSessionChannel channel,
    ImportChannelState import,
    DataPackageView content,
    CancellationToken cancellationToken) =>
    StartImportWithFeedbackAsync(channel, import,
      (reader, token) => reader.ReadPackageForImportAsync(content, token), cancellationToken);

  private async Task<WorkbenchState?> StartImportWithFeedbackAsync(
    ImageSessionChannel channel,
    ImportChannelState import,
    Func<ISystemImportReader, CancellationToken, Task<ImportedSystemContent?>> read,
    CancellationToken cancellationToken)
  {
    long generation = Volatile.Read(ref channel.Generation);
    Guid? session = channel.SessionId;
    try
    {
      if (systemImportReader is null)
        throw new ImageImportRefusedException("workbench.error.imageImportUnavailable");
      if (channel.SessionId is null)
        return await OpenImportedBaselineAsync(channel, import, token => read(systemImportReader, token), cancellationToken);
      // 原生 Drop deferral 覆盖实际读取；同步拒绝也经已有状态流显示，不丢弃回执。
      await StartSystemImport(channel, import, token => read(systemImportReader, token), cancellationToken);
      return null;
    }
    catch (Exception error) when (error is ImageImportRefusedException or SystemImportRejectException or
      ImageImportInProgressException or AnnotatedImageOperationCancelledException or
      System.Runtime.InteropServices.COMException or IOException or InvalidDataException or
      InvalidOperationException or UnauthorizedAccessException or ClipboardBusyException)
    {
      lock (import)
      {
        if (!cancellationToken.IsCancellationRequested && generation == Volatile.Read(ref channel.Generation) &&
          session == channel.SessionId)
        {
          string reason = error switch
          {
            ImageImportRefusedException refusal => refusal.MessageKey,
            SystemImportRejectException rejection => rejection.Reason,
            ImageImportInProgressException => "inProgress",
            AnnotatedImageOperationCancelledException => "cancelled",
            _ => "invalid",
          };
          operations.PublishTerminal(ImportTerminalState(channel,
            error is ImageImportInProgressException ? import.Unacknowledged.Values.FirstOrDefault()?.Descriptor : null, reason,
            isBusy: import.ActiveRequestId is not null));
        }
      }
      if (error is InvalidDataException)
        throw new SystemImportRejectException("invalid", "无法读取导入图片。", error);
      throw;
    }
  }
  // 调用者持有导入锁。无编辑会话的直接识别结果也会展示导入进度；
  // 文档退出时必须同步撤回这笔进度，重载不再得到无法取消的旧快照。
  private bool AttachImportDocument(
    ImageSessionChannel channel, ImportChannelState import, CancellationToken document)
  {
    import.ActiveDocument = document;
    import.ProjectionDocument = document;
    if (document.CanBeCanceled && !import.Documents.ContainsKey(document))
      import.Documents[document] = document.Register(() => RetireDocumentImports(channel, import, document));
    ImportDocumentRegistered?.Invoke(document);
    if (document.IsCancellationRequested)
    {
      RetireDocumentImports(channel, import, document);
      return false;
    }
    if (channel == recognitionChannel) BeginResultAction();
    return true;
  }

  private async Task<WorkbenchState?> OpenImportedBaselineAsync(
    ImageSessionChannel channel,
    ImportChannelState import,
    Func<CancellationToken, Task<ImportedSystemContent?>> read,
    CancellationToken cancellationToken)
  {
    string requestId = Guid.NewGuid().ToString("N");
    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operations.Token);
    CancellationToken token = cancellation.Token;
    long generation = Volatile.Read(ref channel.Generation);
    lock (import)
    {
      if (import.ActiveRequestId is not null || import.Unacknowledged.Count > 0) throw new ImageImportInProgressException();
      import.ActiveRequestId = requestId;
      import.ActiveCancellation = cancellation;
      import.SessionGeneration = generation;
      if (channel == recognitionChannel && resultActions is not null)
      {
        if (!AttachImportDocument(channel, import, cancellationToken)) return null;
        if (ImportOwnsProgress) operations.Publish(ImportProgress());
      }
      else import.ActiveDocument = cancellationToken;
    }
    try
    {
      ImportedSystemContent? content = await read(token);
      token.ThrowIfCancellationRequested();
      if (generation != Volatile.Read(ref channel.Generation) || channel.SessionId is not null)
        throw new ImageImportRefusedException("workbench.error.screenshotSessionStale");
      if (content?.Images.Count > 1)
        throw new ImageImportRefusedException("workbench.error.imageImportSingleBaseline");
      if (content?.Images.FirstOrDefault() is { } image)
      {
        var input = new RecognitionInput(image.Data, image.MediaType, "import", "drop");
        // 基准文件也属于读取候选。保留原结果和取消入口直到最后一个异步步骤结束。
        var prepared = await resources.PublishBytesAsync(input.Data, input.MediaType,
          WorkbenchResourcesOwner.ExtensionForMediaType(input.MediaType), token);
        try
        {
          if (!TryAdoptImportedBaseline(channel, import, requestId, generation, input, prepared, token))
          {
            token.ThrowIfCancellationRequested();
            throw new ImageImportRefusedException("workbench.error.screenshotSessionStale");
          }
          prepared = null;
          operations.PublishTerminal(SessionState(channel, false, "recognition.session"));
          return null;
        }
        finally
        {
          if (prepared is not null) resources.ReleaseResource(prepared);
        }
      }
      if (content?.Text is not null)
        throw new ImageImportRefusedException("workbench.error.imageImportOpenFirst");
      throw new ImageImportRefusedException("workbench.error.imageImportEmpty");
    }
    catch (Exception error) when (token.IsCancellationRequested && channel == recognitionChannel &&
      !cancellationToken.IsCancellationRequested && !operations.Token.IsCancellationRequested &&
      error is OperationCanceledException or SystemImportRejectException or IOException or InvalidDataException or
        InvalidOperationException or ClipboardBusyException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
    {
      lock (import)
      {
        if (import.ActiveRequestId == requestId && generation == Volatile.Read(ref channel.Generation))
        {
          import.ActiveRequestId = null;
          import.ActiveCancellation = null;
          operations.PublishTerminal(ImportTerminalState(channel, null, "cancelled"));
        }
      }
      return null;
    }
    catch (OperationCanceledException)
    {
      throw new AnnotatedImageOperationCancelledException();
    }
    finally
    {
      lock (import)
      {
        if (import.ActiveRequestId == requestId)
        {
          import.ActiveRequestId = null;
          import.ActiveCancellation = null;
        }
        PruneDocumentRegistrations(import);
      }
    }
  }

  // 在同步方法内完成所有权交接。取消和过期回执离开锁以后再抛给异步调用方；
  // 跨线程关闭工作台时必须能够立即重新取得这把锁。
  private bool TryAdoptImportedBaseline(
    ImageSessionChannel channel, ImportChannelState import, string requestId, long generation,
    RecognitionInput input, WorkbenchResourceReference prepared, CancellationToken token)
  {
    lock (import)
    {
      if (token.IsCancellationRequested || import.ActiveRequestId != requestId ||
          generation != Volatile.Read(ref channel.Generation) || channel.SessionId is not null) return false;
      var viewModel = channel.ViewModel ??= recognitionFactory();
      import.ActiveRequestId = null;
      import.ActiveCancellation = null;
      long accepted = AdvanceImageGeneration(channel);
      if (accepted != Volatile.Read(ref channel.Generation)) return false;
      viewModel.AdoptImportedImage(input);
      if (accepted != Volatile.Read(ref channel.Generation)) return false;
      InstallImageEdit(channel, prepared);
      return true;
    }
  }

  private Task StartSystemImport(
    ImageSessionChannel channel,
    ImportChannelState import,
    Func<CancellationToken, Task<ImportedSystemContent?>> read,
    CancellationToken cancellationToken)
  {
    lock (import)
    {
      Guid sessionId = channel.SessionId ??
        throw new ImageImportRefusedException("workbench.error.imageImportOpenFirst");
      if (import.ActiveRequestId is not null || import.Unacknowledged.Count > 0) throw new ImageImportInProgressException();
      cancellationToken.ThrowIfCancellationRequested();
      string requestId = Guid.NewGuid().ToString("N");
      long revision = channel.Revision;
      long generation = Volatile.Read(ref channel.Generation);
      CancellationTokenSource cancellation =
        CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operations.Token);
      import.ActiveRequestId = requestId;
      import.ActiveCancellation = cancellation;
      import.SessionGeneration = generation;
      if (!AttachImportDocument(channel, import, cancellationToken))
      {
        cancellation.Dispose();
        return Task.CompletedTask;
      }
      Task completion = Task.CompletedTask;
      operations.Start(
        SessionState(channel, true, "recognition.running"),
        () => completion = CompleteSystemImportAsync(
          channel, import, read, requestId, sessionId, revision, generation, cancellation, cancellationToken));
      return completion;
    }
  }
  private async Task CompleteSystemImportAsync(
    ImageSessionChannel channel,
    ImportChannelState import,
    Func<CancellationToken, Task<ImportedSystemContent?>> read,
    string requestId,
    Guid sessionId,
    long revision,
    long generation,
    CancellationTokenSource cancellation,
    CancellationToken originCancellation)
  {
    List<StagedImportAsset> staged = [];
    try
    {
      ImportedSystemContent? content = await read(cancellation.Token);
      cancellation.Token.ThrowIfCancellationRequested();
      lock (import)
        if (import.ActiveRequestId != requestId) return;
      if (content is null || (content.Images.Count == 0 && content.Text is null))
        throw new SystemImportRejectException("empty", "剪贴板或拖入内容中没有可导入的图片或文本。");
      if (content.Images.Count + (content.Text is null ? 0 : 1) > InputService.MaximumImportItems)
        throw new SystemImportRejectException(
          "batch", $"单次最多导入 {InputService.MaximumImportItems} 个项目。");
      // 聚合预算：已采纳 + 待确认暂存 + 本次批次全部计入后再发布，超限整批拒绝。
      long totalPixels = 0, totalBytes = 0;
      int totalImages = 0;
      void Count(StagedImportAsset asset)
      {
        totalPixels += asset.Pixels;
        totalBytes += asset.Reference.ByteLength;
        if (asset.Pixels > 0) totalImages++;
      }
      lock (import)
      {
        foreach (StagedImportAsset asset in import.Adopted.Values) Count(asset);
        foreach (StagedImportBatch pending in import.Unacknowledged.Values)
          foreach (StagedImportAsset asset in pending.Assets) Count(asset);
      }
      foreach (SystemImportImageItem image in content.Images)
      {
        totalPixels += (long)image.PixelWidth * image.PixelHeight;
        totalBytes += image.Data.LongLength;
        totalImages++;
      }
      if (content.Text is not null) totalBytes += Encoding.UTF8.GetByteCount(content.Text);
      if (totalImages > MaximumImportAssets)
        throw new SystemImportRejectException(
          "budget", $"导入图片资产超过 {MaximumImportAssets} 个上限；请先删除不再需要的导入对象。");
      if (totalPixels > MaximumImportAggregatePixels)
        throw new SystemImportRejectException(
          "budget", "导入图片总像素超过 3200 万上限；请先删除不再需要的导入对象。");
      if (totalBytes > MaximumImportAggregateBytes)
        throw new SystemImportRejectException(
          "budget", "导入资源总体积超过 64 MiB 上限；请先删除不再需要的导入对象。");
      // 全部校验通过后才发布资源；任一项失败回收已发布项，不产生半批。
      List<ImageEditImportItem> items = [];
      foreach (SystemImportImageItem image in content.Images)
      {
        WorkbenchResourceReference reference = await resources.PublishBytesAsync(
          image.Data,
          image.MediaType,
          WorkbenchResourcesOwner.ExtensionForMediaType(image.MediaType),
          cancellation.Token);
        staged.Add(new StagedImportAsset(reference, Guid.NewGuid().ToString("N"),
          (long)image.PixelWidth * image.PixelHeight, image.PixelWidth, image.PixelHeight, originCancellation));
        items.Add(new ImageEditImportItem(
          "image", staged[^1].AssetId, reference.Url, reference.MediaType, reference.ByteLength,
          image.PixelWidth, image.PixelHeight));
      }
      if (content.Text is { } text)
      {
        WorkbenchResourceReference reference = await resources.PublishBytesAsync(
          Encoding.UTF8.GetBytes(text),
          "text/plain; charset=utf-8",
          ".txt",
          cancellation.Token);
        staged.Add(new StagedImportAsset(reference, Guid.NewGuid().ToString("N"), 0, 0, 0, originCancellation));
        items.Add(new ImageEditImportItem(
          "text", staged[^1].AssetId, reference.Url, reference.MediaType, reference.ByteLength,
          TextLength: text.Length,
          TextLines: CountImportLines(text)));
      }
      lock (import)
      {
        // 迟到拒绝：基准/会话/修订任一变化都不发布可采纳对象，旧画布不变。
        if (import.ActiveRequestId != requestId || generation != Volatile.Read(ref channel.Generation) ||
          channel.SessionId != sessionId || channel.Revision != revision)
        {
          foreach (StagedImportAsset asset in staged) resources.ReleaseResource(asset.Reference);
          return;
        }
        cancellation.Token.ThrowIfCancellationRequested();
        var descriptor = new ImageEditImportState(requestId, sessionId.ToString("N"), revision, items);
        import.Unacknowledged[requestId] = new StagedImportBatch(revision, staged, descriptor);
        Volatile.Write(ref import.PendingDescriptor, descriptor);
        import.ActiveRequestId = null;
        import.ActiveCancellation = null;
        operations.PublishTerminal(ImportTerminalState(channel, descriptor, null));
      }
    }
    catch (Exception error)
    {
      lock (import)
      {
        // 预期拒绝/IO/取消与意外异常共用同一回收入口：整批释放已发布资源并
        // 回到终态，不让导入 busy 永久滞留；旧画布保持不变。
        ForgetPendingImport(import, requestId);
        foreach (StagedImportAsset asset in staged) resources.ReleaseResource(asset.Reference);
        bool current = import.ActiveRequestId == requestId &&
          generation == Volatile.Read(ref channel.Generation) &&
          channel.SessionId == sessionId && channel.Revision == revision;
        string reason = error switch
        {
          OperationCanceledException => "cancelled",
          SystemImportRejectException rejected => rejected.Reason,
          _ => "invalid",
        };
        if (error is SystemImportRejectException or InvalidDataException or IOException or
          UnauthorizedAccessException or OperationCanceledException)
          AppLog.Warn($"Image import failed ({reason}): {error.Message}");
        else
          AppLog.Error("Image import crashed", error);
        if (current)
        {
          import.ActiveRequestId = null;
          import.ActiveCancellation = null;
          operations.PublishTerminal(ImportTerminalState(channel, null,
            originCancellation.IsCancellationRequested ? null : cancellation.IsCancellationRequested ? "cancelled" : reason));
        }
      }
    }
    finally
    {
      lock (import)
      {
        if (import.ActiveRequestId == requestId)
        {
          import.ActiveRequestId = null;
          import.ActiveCancellation = null;
        }
        PruneDocumentRegistrations(import);
      }
      cancellation.Dispose();
    }
  }

  internal static int CountImportLines(string text)
  {
    int lines = 1;
    foreach (char character in text)
      if (character == '\n')
        lines++;
    return lines;
  }

  /// <summary>
  /// 采纳/拒收共用的定位入口（调用者持有通道锁）：按定位键（会话 + 请求 id +
  /// 修订）取出唯一暂存批次并清除其投影。重复、未知或修订不符的确认返回 null
  /// 且无副作用，不得误删另一批次。
  /// </summary>
  private static StagedImportBatch? TakeStagedImport(
    ImageSessionChannel channel,
    ImportChannelState import,
    IImageImportTarget target)
  {
    if (channel.SessionId != target.SessionId ||
      !import.Unacknowledged.TryGetValue(target.RequestId, out StagedImportBatch? staged) ||
      staged.Revision != target.Revision)
      return null;
    ForgetPendingImport(import, target.RequestId);
    return staged;
  }

  /// <summary>Web 采纳确认：暂存转入会话资产集；重复/未知请求幂等无副作用。</summary>
  private WorkbenchState? AcknowledgeImport(
    ImageSessionChannel channel,
    ImportChannelState import,
    IImageImportTarget ack)
  {
    lock (import)
    {
      if (TakeStagedImport(channel, import, ack) is { } staged)
        foreach (StagedImportAsset asset in staged.Assets)
          import.Adopted[asset.Reference.Url] = asset;
      PruneDocumentRegistrations(import);
      return CurrentChannelState(channel);
    }
  }

  /// <summary>Web 拒收（过期/取消/解码失败）：精确回收该请求的暂存资源；幂等。</summary>
  private WorkbenchState? RejectImport(
    ImageSessionChannel channel,
    ImportChannelState import,
    IImageImportTarget reject)
  {
    lock (import)
    {
      if (TakeStagedImport(channel, import, reject) is { } staged)
        foreach (StagedImportAsset asset in staged.Assets)
          resources.ReleaseResource(asset.Reference);
      PruneDocumentRegistrations(import);
      return CurrentChannelState(channel);
    }
  }

  /// <summary>Web 释放不再被历史（含重做）引用的资产；只回收本会话已采纳的 owned URI。</summary>
  private WorkbenchState? ReleaseImportAssets(
    ImageSessionChannel channel,
    ImportChannelState import,
    Guid sessionId,
    IReadOnlyList<string> resourceUris)
  {
    lock (import)
    {
      if (channel.SessionId == sessionId)
      {
        foreach (string uri in resourceUris)
        {
          if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) ||
            !WorkbenchResourceBroker.IsResourceUri(parsed))
            continue;
          if (import.Adopted.Remove(uri, out StagedImportAsset? asset))
            resources.ReleaseResource(asset.Reference);
        }
      }
      PruneDocumentRegistrations(import);
      return CurrentChannelState(channel);
    }
  }

  private void InstallImageEdit(ImageSessionChannel channel, WorkbenchResourceReference input)
  {
    if (channel == recognitionChannel) ReleaseRecognitionSession();
    else
    {
      ClearScreenshotSession(channel);
      InvalidateScreenshotTextLayer(channel);
    }
    channel.SessionId = Guid.NewGuid();
    channel.Revision = 0;
    channel.SessionInput = input;
  }

  private WorkbenchState? StartImageEdit(
    ImageSessionChannel channel,
    Func<RecognitionViewModel, Task> loadImage,
    CancellationToken cancellationToken)
  {
    _ = channel.ViewModel ??= recognitionFactory();
    long generation = AdvanceImageGeneration(channel);
    return operations.Start(
      SessionState(channel, true, "recognition.running"),
      () => CompleteImageEditAsync(channel, loadImage, generation, cancellationToken));
  }

  private async Task CompleteImageEditAsync(
    ImageSessionChannel channel,
    Func<RecognitionViewModel, Task> loadImage,
    long generation,
    CancellationToken cancellationToken)
  {
    try
    {
      RecognitionViewModel viewModel = channel.ViewModel ??= recognitionFactory();
      await loadImage(viewModel);
      if (generation != Volatile.Read(ref channel.Generation)) return;
      if (viewModel.TerminalState is JobState.Cancelled or JobState.Failed)
      {
        operations.PublishTerminal(viewModel.TerminalState == JobState.Failed
          ? SessionState(channel, false, "recognition.inputFailed")
          : CurrentChannelState(channel));
        return;
      }
      if (viewModel.CurrentInput is not { } image) return;
      WorkbenchResourceReference input = await resources.PublishBytesAsync(image.Data, image.MediaType,
        WorkbenchResourcesOwner.ExtensionForMediaType(image.MediaType), cancellationToken);
      if (generation != Volatile.Read(ref channel.Generation))
      {
        resources.ReleaseResource(input);
        return;
      }
      InstallImageEdit(channel, input);
      operations.PublishTerminal(SessionState(channel, false, "recognition.session"));
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or
      OperationCanceledException)
    {
      AppLog.Error("Image edit input failed", error);
      if (generation == Volatile.Read(ref channel.Generation))
        operations.PublishTerminal(SessionState(channel, false, "recognition.inputFailed"));
    }
  }

  private RecognitionWorkbenchState ScreenshotCaptureState(bool isBusy, string statusCode) =>
    recognitionChannel.SessionId is not null
      ? SessionRecognitionState(isBusy, statusCode)
      : RecognitionState(isBusy, statusCode,
        ReferenceEquals(latestInputSource, RecognitionVm.CurrentInput) ? latestInput : null,
        ReferenceEquals(latestPlainTextSource, RecognitionVm.Result) ? latestPlainText : null,
        ReferenceEquals(latestStructuredResponse, RecognitionVm.Result) ? latestStructuredResult : null);

  private WorkbenchState? StartScreenshotSession(
    bool textSelectionRequested, CancellationToken cancellationToken, bool scrolling = false,
    ScreenshotCaptureRequest? request = null)
  {
    _ = RecognitionVm;
    // 截图单飞：任一截图入口（主窗/热键/悬浮栏/页面按钮）同时只允许一个
    // 选区会话；拒绝重复必须先于推进 generation/清会话，同步启动段故障
    // 则在此释放 guard，否则截图永久 busy。
    object captureOwner = AcquireCaptureGuard();
    CancellationTokenSource? startedDemand = null;
    bool startingRaised = false;
    try
    {
      var demand = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operations.Token);
      startedDemand = demand;
      long generation = AdvanceImageGeneration(recognitionChannel);
      recognitionChannel.CaptureDemand = demand;
      // 框选取消或失败时保留旧图、标注、结果与修订；成功捕获才替换。
      // Starting 之后若同步启动段抛错（订阅者或 busy 状态广播），后台完成不会
      // 运行：catch 里补发一次 Finished 配对，宿主的截图等待才不会泄漏。
      startingRaised = true;
      ScreenshotCaptureStarting?.Invoke();
      return operations.Start(
        ScreenshotCaptureState(true, "recognition.running"),
        () => CompleteScreenshotSessionAsync(generation, textSelectionRequested, scrolling,
          demand, captureOwner, request));
    }
    catch
    {
      if (startingRaised)
      {
        try { ScreenshotCaptureFinished?.Invoke(); }
        catch (Exception error) { AppLog.Warn($"Screenshot capture finish notification failed: {error.Message}"); }
      }
      if (startedDemand is not null)
      {
        if (ReferenceEquals(recognitionChannel.CaptureDemand, startedDemand)) recognitionChannel.CaptureDemand = null;
        startedDemand.Dispose();
      }
      ReleaseCaptureGuard(captureOwner);
      throw;
    }
  }

  private async Task CompleteScreenshotSessionAsync(
    long generation,
    bool textSelectionRequested,
    bool scrolling,
    CancellationTokenSource demand,
    object captureOwner,
    ScreenshotCaptureRequest? request = null)
  {
    CancellationToken cancellationToken = demand.Token;
    // 所有截图入口（主窗/热键/悬浮栏）统一让位：截图期间工具栏与感应条
    // 均不入画面；结束后恢复原态。无论成功、取消或失败都释放单飞 guard。
    bool publishedSession = false;
    RecognitionInput? capturedInput = null;
    try
    {
      using (shellActions?.SuspendFloatingToolbarForCapture())
      {
        // 纯截图路径：不加载 Runtime 目录（EnsureSelectionLoadedAsync）、
        // 不做 requireUsable 模式协商；Supervisor 未连接/维护中同样可完成。
        // 普通入口把宿主当前目录投影交给动作栏；专用入口保持直接确认。
        RecognitionViewModel viewModel = RecognitionVm;
        if (scrolling)
          await viewModel.CaptureScrollingScreenshotSessionAsync(cancellationToken);
        else
          await viewModel.CaptureScreenshotSessionAsync(
            textSelectionRequested ? null : BuildSelectionActions(),
            request,
            cancellationToken,
            input => capturedInput = input);
        if (generation != Volatile.Read(ref recognitionChannel.Generation))
        {
          return;
        }
        if (viewModel.TerminalState is JobState.Cancelled or JobState.Failed)
        {
          ReleaseCaptureGuard(captureOwner);
          // #245 C3：本地截图校验拒绝走稳定 captureRefused 状态码（WebAssets
          // FeatureValues 提供对应指引文案），不与 Runtime 失败混为
          // recognition.failed。
          string captureOutcome = viewModel.TerminalState is JobState.Failed
            ? viewModel.CaptureRefusalStatusCode ?? "recognition.failed"
            : "recognition.cancelled";
          operations.PublishTerminal(ScreenshotCaptureState(false, captureOutcome));
          return;
        }
        if (capturedInput is { SelectionAction: { } localAction })
        {
          // 平台等待期间仍可换图，旧快捷输出必须随截图代际取消。
          recognitionChannel.RecognitionDemand = demand;
          await CompleteScreenshotLocalOutputAsync(
            generation, capturedInput, localAction, cancellationToken, captureOwner);
          return;
        }
        if (viewModel.CurrentInput is { } captured)
        {
          capturedInput = captured;
          // 显式识别或打开设置不创建编辑会话；编辑或无意图保留现场编辑入口。
          switch (captured.SelectionAction)
          {
            case ScreenshotSelectionAction.Recognize
              when captured.SelectionRecognitionMode is { Length: > 0 } || captured.SelectionRecognitionIntent is not null:
              await CompleteScreenshotSelectionRecognitionAsync(
                generation, captured, captured.SelectionRecognitionMode, cancellationToken, captureOwner);
              return;
            case ScreenshotSelectionAction.Recognize:
              AppLog.Warn(
                $"Screenshot selection recognition arrived without a typed mode id: {captured.SelectionRecognitionMode}");
              RecognitionVm.ReleaseInput();
              capturedInput = null;
              ReleaseCaptureGuard(captureOwner);
              operations.PublishTerminal(new RecognitionWorkbenchState(false, "recognition.failed"));
              return;
            case ScreenshotSelectionAction.OpenSettings:
              // 放弃本次捕获并显式进入现有设置页；不残留会话或隐式 OCR。
              RecognitionVm.ReleaseInput();
              capturedInput = null;
              ReleaseCaptureGuard(captureOwner);
              operations.PublishTerminal(new RecognitionWorkbenchState(false, "recognition.cancelled"));
              ScreenshotSelectionSettingsRequested?.Invoke();
              return;
          }

          // 捕获被接受即冻结历史录入决定（PublishBytesAsync/编码 await 期间
          // 开关变化不追溯）：同一 key 贯穿本次录入与后续输出消费。
          bool historyAllowed = pinHistory?.IsEnabled == true;
          CapturePreparationMeasurement? measurement = CapturePreparationProbe;
          if (measurement is not null)
          {
            measurement.HistoryEnabled = historyAllowed;
            measurement.InputBytes = captured.Data.LongLength;
            measurement.InputPublishStarted = System.Diagnostics.Stopwatch.GetTimestamp();
          }
          WorkbenchResourceReference input = await resources.PublishBytesAsync(
            captured.Data,
            captured.MediaType,
            WorkbenchResourcesOwner.ExtensionForMediaType(captured.MediaType),
            cancellationToken);
          if (measurement is not null)
            measurement.InputPublished = System.Diagnostics.Stopwatch.GetTimestamp();
          // PublishBytesAsync 期间取消/新截图会推进 generation：
          // 旧捕获完成不得复活已被取代的会话。
          if (generation != Volatile.Read(ref recognitionChannel.Generation))
          {
            resources.ReleaseResource(input);
            return;
          }

          Guid captureSession = Guid.NewGuid();
          string? frozenHistoryKey = historyAllowed ? captureSession.ToString("N") : null;
          if (frozenHistoryKey is not null &&
            !await RecordCapturedHistoryAsync(frozenHistoryKey, captured, generation, cancellationToken, measurement))
          {
            resources.ReleaseResource(input);
            return;
          }
          ClearScreenshotSession(recognitionChannel);
          InvalidateScreenshotTextLayer(recognitionChannel);
          ClearResultActions();
          recognitionChannel.SessionId = captureSession;
          recognitionChannel.Revision = 0;
          recognitionChannel.TextSelectionRequested = false;
          recognitionChannel.SceneEditing = true;
          recognitionChannel.SessionInput = input;
          recognitionChannel.SessionResult = null;
          recognitionChannel.ExcludeBoxes = [];
          publishedSession = true;
          // #238 截图历史：会话确立即录入（含未钉图；捕获时未启用则不持键，
          // 之后启用也不追溯落盘）。
          recognitionChannel.HistoryCaptureKey = frozenHistoryKey;
          // 只有明确取字在成功捕获后请求服务；普通截图和自动文字层仍保持冷态。
          // 沿用识别等待的代际取消票据，让关闭/修订不会留下迟到的准备会话。
          if (textSelectionRequested && inferenceAttached?.Invoke() is false)
          {
            recognitionChannel.RecognitionDemand = demand;
            bool prepared = await selectionPolicy.EnsureSelectionLoadedForSubmitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
            if (!prepared)
            {
              ReleaseCaptureGuard(captureOwner);
              operations.PublishTerminal(SessionState(recognitionChannel, false, "recognition.cancelled"));
              return;
            }
          }
          recognitionChannel.TextSelectionRequested = textSelectionRequested;
          ReleaseCaptureGuard(captureOwner);
          operations.PublishTerminal(SessionState(recognitionChannel, false, "recognition.session"));
        }
        else
        {
          // 用户在选区界面取消：不残留会话与遮罩状态；此前的文件输入保持可见。
          ReleaseCaptureGuard(captureOwner);
          operations.PublishTerminal(recognitionChannel.SessionId is not null
            ? SessionState(recognitionChannel, false, "recognition.cancelled")
            : await CurrentRecognitionStateAsync("recognition.cancelled", cancellationToken));
        }
      }
    }
    catch (OperationCanceledException)
    {
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        operations.PublishTerminal(ScreenshotCaptureState(false, "recognition.cancelled"));
      }
    }
    catch (Exception error)
    {
      AppLog.Error("Screenshot session capture failed", error);
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        operations.PublishTerminal(ScreenshotCaptureState(false, "recognition.failed"));
      }
    }
    finally
    {
      // 迟到的 finally 只释放自己的 guard：终态回调重入的新截图不受影响。
      ReleaseCaptureGuard(captureOwner);
      try
      {
        if (publishedSession &&
            generation == Volatile.Read(ref recognitionChannel.Generation) &&
            recognitionChannel.SessionId is { } id)
          ScreenshotSessionReady?.Invoke(id, recognitionChannel.ViewModel?.CurrentInput?.CaptureBounds);
      }
      finally
      {
        capturedInput?.DisposeCaptureScene();
        if (ReferenceEquals(recognitionChannel.CaptureDemand, demand)) recognitionChannel.CaptureDemand = null;
        if (ReferenceEquals(recognitionChannel.RecognitionDemand, demand)) recognitionChannel.RecognitionDemand = null;
        demand.Dispose();
        ScreenshotCaptureFinished?.Invoke();
      }
    }
  }

  /// <summary>
  /// 普通截图动作栏投影文字和表格识别，目录就绪后再加入 VL 区域识别。
  /// 默认文字模式不可用时另提供就绪的当次选项。
  /// 纯截图不触发目录加载或安装。#270：独立公式识别已退役，不再提供
  /// 公式入口。
  /// </summary>
  private IReadOnlyList<ScreenshotRecognitionModeEntry> BuildEditorModeEntries()
  {
    RecognitionSelectionSnapshot? selection = settingsOwner.CurrentModel?.RecognitionSelection;
    return selection is null && inferenceAttached?.Invoke() is false && ensureRuntimeReady is not null
      ? BuildSelectionModeEntries(null).Select((entry, index) => entry with
      { Intent = (ScreenshotRecognitionIntent)index, Hint = "点击后启动识别服务，缺少模型时需联网下载" }).ToArray()
      : BuildSelectionModeEntries(selection, NeedsModelDownload);
  }

  private ScreenshotSelectionActions BuildSelectionActions()
  {
    _ = RecognitionVm;
    // 纯截图不触发目录加载；这里只确保 settings 实例存在并复用它当前
    // 已加载的真实目录；冷启动只保存分类意图，点击后才准备。
    RecognitionSelectionSnapshot? selection = settingsOwner.EnsureModel().RecognitionSelection;
    return new ScreenshotSelectionActions(
      selection is null && ensureRuntimeReady is not null
        ? BuildSelectionModeEntries(null).Select((entry, index) => entry with
        { Intent = (ScreenshotRecognitionIntent)index, Hint = "点击后准备运行环境并识别，缺少模型时需联网下载" }).ToArray()
        : BuildSelectionModeEntries(selection, NeedsModelDownload),
      settingsOwner.Theme,
      settingsOwner.SelectionToolbarTools)
    {
      ReadText = ReadSelectionTextAsync,
    };
  }

  /// <summary>
  /// 图标只消费 Runtime typed 目录自身的分类字段（family/pipeline），
  /// 不在桌面侧复制引擎支持表：表格取 specialized 族中
  /// TABLE_RECOGNITION 管线（Protocol v2 稳定投影值）声明的模式。
  /// 文字图标复用 <see cref="EffectiveModeIdOrDefault"/> 的
  /// 既有持久默认解析（Bound→回显 id，其余不猜默认）；解析出的默认属于
  /// 文字语义（text/document 族）才携带其 id 与目录 availability，默认
  /// 缺失、无效或不可用时保留原分类并提供目录中已就绪的当次选项。
  /// 前两个条目与冷启动分类意图对应；当次选项显式携带所选模式 id。
  /// </summary>
  internal static IReadOnlyList<ScreenshotRecognitionModeEntry> BuildSelectionModeEntries(
    RecognitionSelectionSnapshot? selection, Func<RecognitionModeOption, bool>? needsDownload = null)
  {
    RuntimeSelectionService? catalog = selection?.Catalog;
    string? defaultModeId = WorkbenchSelectionOwner.EffectiveModeIdOrDefault(
      selection, taskEngine: null, requireUsable: false);
    bool retiredDefault = RecognitionModeCatalog.IsRetiredModeId(defaultModeId);
    if (catalog?.SupportsRecognitionModes is not true || catalog.RecognitionModes.Count == 0)
    {
      // #270：独立公式识别已退役，目录不可用时也不再提供公式入口。
      return
      (ScreenshotRecognitionModeEntry[])[
        new ScreenshotRecognitionModeEntry("", "文字识别", retiredDefault ? "default_retired" : "catalog_unavailable",
          retiredDefault ? "recognition_mode_retired" : null, "textRecognition"),
        new ScreenshotRecognitionModeEntry("", "表格识别", "catalog_unavailable", null, "tableRecognition"),
      ];
    }
    IReadOnlyList<RecognitionModeOption> modes = catalog.RecognitionModes;

    RecognitionModeOption? FindMode(string? id) => id is null ? null :
      modes.FirstOrDefault(mode => string.Equals(mode.Id, id, StringComparison.Ordinal));

    List<ScreenshotRecognitionModeEntry> entries = [];
    if (FindMode(defaultModeId) is { } textMode && textMode.Family is "text" or "document")
    {
      entries.Add(new ScreenshotRecognitionModeEntry(
        textMode.Id,
        "文字识别",
        textMode.Availability,
        textMode.ReasonCode,
        "textRecognition",
        $"文字识别（当前引擎：{SettingsViewModel.DisplayName(textMode.Id)}）"));
    }
    else
    {
      // 三类语义显式区分：NotApplicable 且无解析默认=尚未配置；其余
      // （Invalid/Unread/不在目录/specialized 族默认）=当前默认不能用作
      // 文字识别。禁用条目不携带可提交的 modeId。
      string availability = retiredDefault ? "default_retired" : selection!.DefaultMode is RuntimeDefaultModeBinding.NotApplicable &&
        defaultModeId is null
          ? "default_missing"
          : "default_invalid";
      entries.Add(new ScreenshotRecognitionModeEntry(
        "", "文字识别", availability, retiredDefault ? "recognition_mode_retired" : null, "textRecognition"));
    }

    // 表格语义由 paddle_table 承载；RapidTable 已退役不再进入目录，
    // 目录真值决定指向；不读文字默认。
    static ScreenshotRecognitionModeEntry TableEntry(
      IReadOnlyList<RecognitionModeOption> modes)
    {
      const string paddlePipeline = "TABLE_RECOGNITION";
      RecognitionModeOption[] tableModes = [.. modes
        .Where(mode => mode.Family == "specialized" && mode.PipelineId == paddlePipeline)];
      RecognitionModeOption? chosen =
        tableModes.FirstOrDefault(mode => mode.Availability == "ready") ??
        tableModes.FirstOrDefault(mode => mode.Availability == "preparation_required") ??
        tableModes.FirstOrDefault();
      return chosen is { } mode
        ? new ScreenshotRecognitionModeEntry(
          mode.Id, "表格识别", mode.Availability, mode.ReasonCode, "tableRecognition")
        : new ScreenshotRecognitionModeEntry("", "表格识别", "unavailable", null, "tableRecognition");
    }
    entries.Add(TableEntry(modes));
    if (FindMode(RecognitionModeCatalog.VlRegionModeId) is { Availability: "ready" } vlMode)
    {
      string? error = selection?.VlRegion?.ValidationError(vlMode);
      entries.Add(new ScreenshotRecognitionModeEntry(
        vlMode.Id, SettingsViewModel.DisplayName(vlMode.Id), error is null ? "ready" : "unavailable",
        IconKey: "capture", Hint: error));
    }
    if (entries[0].Availability != "ready")
      entries.AddRange(modes
        .Where(mode => mode.Availability == "ready" && mode.Family is "text" or "document")
        .Select(mode => new ScreenshotRecognitionModeEntry(
          mode.Id, $"本次 · {SettingsViewModel.DisplayName(mode.Id)}", mode.Availability, IconKey: "textRecognition")));
    if (needsDownload is not null)
    {
      for (int index = 0; index < entries.Count; index++)
      {
        var entry = entries[index];
        if (entry.Availability == "ready" && FindMode(entry.ModeId) is { } mode && needsDownload(mode))
          entries[index] = entry with { Hint = $"{entry.Hint ?? entry.DisplayName}，模型未准备，首次使用需要联网下载。" };
      }
    }
    return entries;
  }

  private bool NeedsModelDownload(RecognitionModeOption mode) =>
    selectionPolicy.NeedsModelDownload(mode, selectionPolicy.TaskModelPreset);

  /// <summary>
  /// 普通截图动作栏显式识别：携带唯一 typed 意图，提交前经
  /// <see cref="EnsureSelectionLoadedForSubmitAsync"/> 取得权威目录（未
  /// attach 时等待 Supervisor 启动；环境切换窗口取消本次提交，不以空
  /// 快照提交），再按任务模式严格 resolve（显式 modeId 优先，无默认回退），
  /// 只提交一次任务；新输入取代旧截图会话，终态由主窗识别承载面显式展示。
  /// </summary>
  private async Task CompleteScreenshotSelectionRecognitionAsync(
    long generation,
    RecognitionInput input,
    string? modeId,
    CancellationToken cancellationToken,
    object captureOwner)
  {
    bool terminalVisible = false;
    // 捕获被接受即冻结是否录入与 key：方法首个 await（提交前目录/readiness
    // 等待）之前判定，等待期间启用不追溯落盘，同一 key 贯穿后续消费。
    string? selectionHistoryKey =
      pinHistory?.IsEnabled == true ? Guid.NewGuid().ToString("N") : null;
    try
    {
      // 提交前权威目录：与单次/批量/PDF 同一契约；切换窗口返回 false 时
      // 取消本次提交（沿用本方法 cancel 终态/finally 清理），不猜默认。
      if (!await selectionPolicy.EnsureSelectionLoadedForSubmitAsync(cancellationToken))
      {
        if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
        RecognitionVm.InvalidateResult();
        ClearResultActions();
        ReleaseCaptureGuard(captureOwner);
        operations.PublishTerminal(new RecognitionWorkbenchState(false, "recognition.cancelled"));
        terminalVisible = true;
        return;
      }
      if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
      if (input.SelectionRecognitionIntent is { } intent)
      {
        if (intent is ScreenshotRecognitionIntent.Formula)
        {
          // #270：独立公式识别已退役；旧入口残留的公式意图明确拒绝。
          throw new RecognitionModeUnavailableException(
            "公式识别已退役，已拒绝执行；请改用文字或表格识别。", retired: true);
        }
        ScreenshotRecognitionModeEntry resolved = BuildSelectionModeEntries(settingsOwner.CurrentModel?.RecognitionSelection)[(int)intent];
        modeId = resolved.ModeId;
      }
      // 动作栏合同：仅 ready 模式可提交；目录在菜单渲染后变化（环境切换）
      // 或需要准备的模式一律拒绝，不自动触发依赖准备/下载。
      RecognitionEngineChoice? chosen = selectionPolicy.RecognitionEngines(selectionPolicy.TaskModelPreset)?
        .FirstOrDefault(entry => entry.Engine == modeId);
      if (chosen is not { Availability: "ready" })
      {
        // #321 R3-1：目录 reason（如产品损坏）随异常贯穿终态，不落到通用
        // 准备文案；其它不可用语义不变。
        throw new RecognitionModeUnavailableException(
          $"截图识别模式 {modeId} 当前不可用（{chosen?.Availability ?? "未在目录中"}），已拒绝执行；请在设置中准备后重试。",
          reasonCode: chosen?.ReasonCode);
      }
      // typed 意图冻结为任务模式：模式缺失/不可用直接拒绝，不回退默认；
      // 新版 SynchronizeRecognitionMode 中显式 TaskEngine 优先于继承默认。
      ApplyTaskEngine(modeId!);
      SynchronizeRecognitionMode(requireUsable: true);
      // 显式识别取代旧截图会话（关闭旧 scene 编辑窗），不新建编辑会话。
      ClearScreenshotSession(recognitionChannel);
      InvalidateScreenshotTextLayer(recognitionChannel);
      ClearResultActions();
      RecognitionWorkbenchState state = await RunRecognitionAsync(
        viewModel => viewModel.RecognizeCapturedInputAsync(input, cancellationToken),
        generation,
        cancellationToken);
      // 动作栏直接识别不经过 CompleteRecognitionAsync，也须记录成功截图。
      // 选区像素已成功捕获即录入历史（OCR 失败/无结果不丢已捕获截图），
      // Result 只控制识别文本补充；用户取消经 OperationCanceledException 不录入。
      // 捕获被接受即冻结是否录入与 key（OCR await 期间启用不追溯）。
      if (!cancellationToken.IsCancellationRequested &&
        generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        recognitionChannel.HistoryCaptureKey = selectionHistoryKey;
        if (selectionHistoryKey is not null &&
          !await RecordCapturedHistoryAsync(selectionHistoryKey, input, generation, cancellationToken)) return;
        if (state.Result is not null && RecognitionVm.Result is { } recognized)
          EnrichHistoryText(recognitionChannel, recognized.RawText ?? recognized.Text);
      }
      // 历史编码与通知期间，同一代的原生拖入、校正可能已更新投影。
      // 只沿用推理结论，进度、失败提示和校正引用都以当前工作台为准。
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        ReleaseCaptureGuard(captureOwner);
        operations.PublishTerminal(CompletionAfterResultPublication(state));
        terminalVisible = true;
      }
    }
    catch (OperationCanceledException)
    {
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        ReleaseCaptureGuard(captureOwner);
        operations.PublishTerminal(new RecognitionWorkbenchState(false, "recognition.cancelled"));
        terminalVisible = true;
      }
    }
    catch (RecognitionModeUnavailableException error)
    {
      // 严格模式合同：菜单选项与目录在提交瞬间不一致（环境切换等）时
      // 可恢复地失败并指向环境，不静默回退通用文字识别。
      AppLog.Warn($"Screenshot selection mode refused: {error.Message}");
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        ReleaseCaptureGuard(captureOwner);
        operations.PublishTerminal(ModeUnavailableRecognitionState(error.IsRetired, error.ReasonCode, error.Message));
        terminalVisible = true;
      }
    }
    catch (RuntimeSelectionException error)
    {
      AppLog.Warn($"Screenshot selection mode refused: {error.Message}");
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        ReleaseCaptureGuard(captureOwner);
        operations.PublishTerminal(ModeUnavailableRecognitionState(error.Kind == RuntimeSelectionErrorKind.RecognitionModeRetired, error.ReasonCode));
        terminalVisible = true;
      }
    }
    catch (Exception error)
    {
      AppLog.Error("Screenshot selection recognition failed", error);
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        ReleaseCaptureGuard(captureOwner);
        operations.PublishTerminal(new RecognitionWorkbenchState(false, "recognition.failed"));
        terminalVisible = true;
      }
    }
    finally
    {
      if (terminalVisible) ScreenshotSelectionRecognized?.Invoke();
    }
  }

  /// <summary>
  /// 本地输出持有本次 PNG，确认成功后才结束旧会话。直接截图保存先选目标，再做
  /// PNG 编码与原子写入：选择器弹出不等待编码/上传，取消时零编码/零上传。
  /// </summary>
  private async Task CompleteScreenshotLocalOutputAsync(
    long generation,
    RecognitionInput input,
    ScreenshotSelectionAction action,
    CancellationToken cancellationToken,
    object captureOwner)
  {
    string statusCode = "recognition.ready";
    WorkbenchAnnotationLease? lease = null;
    WorkbenchAnnotationFile? annotation = null;
    Guid outputSession = Guid.NewGuid();
    // 捕获被接受即冻结是否录入与 key（编码/上传 await 期间启用不追溯）。
    string? frozenHistoryKey = pinHistory?.IsEnabled == true ? outputSession.ToString("N") : null;
    try
    {
      string? destination = null;
      if (action == ScreenshotSelectionAction.Save)
      {
        destination = await annotatedImagePlatform.PickSaveImagePathAsync(cancellationToken, input.CaptureScene?.Handle);
        if (destination is null) throw new AnnotatedImageOperationCancelledException();
        if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
      }
      cancellationToken.ThrowIfCancellationRequested();
      byte[] png = await QrCodeSavePlatform.EncodeImageAsync(
        input.Data, BitmapEncoder.PngEncoderId, cancellationToken);
      if (destination is not null)
      {
        if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
        await AnnotatedImagePlatform.WriteImageBytesAsync(png, destination, cancellationToken);
      }
      else
      {
        using var content = new MemoryStream(png);
        lease = await annotationStore.UploadPngAsync(content, cancellationToken);
        if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
        cancellationToken.ThrowIfCancellationRequested();
        annotation = annotationStore.Take(lease.ResourceUri);
        switch (action)
        {
          case ScreenshotSelectionAction.Copy:
            await annotatedImagePlatform.CopyImageAsync(annotation.Path, cancellationToken);
            break;
          case ScreenshotSelectionAction.Pin:
            if (pinScreenshot is null)
              throw new InvalidOperationException("Desktop pinning is unavailable.");
            pinScreenshot(annotation, outputSession, 0, null, []);
            annotation = null; // 钉图窗口接管文件。
            break;
        }
      }
      cancellationToken.ThrowIfCancellationRequested();
      if (frozenHistoryKey is not null && generation == Volatile.Read(ref recognitionChannel.Generation))
        RecordPinHistory(frozenHistoryKey, png);
    }
    catch (Exception error) when (error is AnnotatedImageOperationCancelledException or OperationCanceledException)
    {
      statusCode = "recognition.cancelled";
    }
    catch (Exception error)
    {
      AppLog.Error($"Screenshot selection local output failed ({action})", error);
      statusCode = "recognition.failed";
    }
    finally
    {
      annotation?.Dispose();
      // Take 前退出要撤销未消费的租约；已 Take 时 Revoke 无副作用。
      if (lease is not null) annotationStore.Revoke(lease.ResourceUri);
      // 先归还对话框所有者，再发布终态开放下一次截图。
      input.DisposeCaptureScene();
    }

    if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
    if (cancellationToken.IsCancellationRequested) statusCode = "recognition.cancelled";
    bool succeeded = statusCode == "recognition.ready";
    WorkbenchState state = succeeded
      ? CloseScreenshotSession(recognitionChannel)
      : ScreenshotCaptureState(false, statusCode);
    // 直接钉图沿用独立快照提示，供用户按钉图原图重新取字。
    if (succeeded && action == ScreenshotSelectionAction.Pin)
      ScreenshotSessionDetached?.Invoke(outputSession, 0);
    ReleaseCaptureGuard(captureOwner);
    operations.PublishTerminal(state);
  }

  private WorkbenchState NotifyScreenshotRevision(
    ImageSessionChannel channel,
    IScreenshotSessionTarget command)
  {
    RecognitionViewModel viewModel = channel.ViewModel ??= recognitionFactory();
    if (channel == pinEditChannel && Volatile.Read(ref pinSnapshotInFlight) != 0)
      throw new ImageImportInProgressException();
    if (channel.SessionId != command.SessionId ||
      command.Revision <= channel.Revision)
    {
      // 未知会话或乱序/过期通知：保留宿主权威状态，不回退修订。
      return SessionState(channel, false, SessionStatusCode(channel));
    }
    long previousRevision = channel.Revision;
    channel.Revision = command.Revision;
    // 任何内容修订都使本通道旧识别结果与文字层失效：迟到响应不得覆盖
    // 当前内容。修订只作用于所属通道：另一页的独立输入/结果不受影响。
    AdvanceImageGeneration(channel);
    viewModel.SupersedeScreenshotRevision();
    InvalidateScreenshotTextLayer(channel, previousRevision);
    if (channel == recognitionChannel) DiscardRecognitionResult();
    return SessionState(channel, false, "recognition.session");
  }

  private string SessionStatusCode(ImageSessionChannel channel) =>
    channel.SessionResult is null ? "recognition.session" : "recognition.completed";

  private async Task<WorkbenchState> CopyScreenshotImageAsync(
    ImageSessionChannel channel,
    IScreenshotSessionResource command,
    CancellationToken cancellationToken)
  {
    // 快照语义：开始时校验会话/修订并冻结本次导出的 PNG，
    // 原生异步（剪贴板重试）期间允许该快照完成；出口只回报当前投影，
    // 仅结束仍匹配本次输出的截图现场。
    ValidateScreenshotSession(channel, command.SessionId, command.Revision);
    using WorkbenchAnnotationFile annotation = TakeScreenshotAnnotation(command.ResourceUri);
    string? historyKey = channel.HistoryCaptureKey;
    await annotatedImagePlatform.CopyImageAsync(annotation.Path, cancellationToken);
    await RecordHistorySnapshotAsync(channel, annotation, historyKey, cancellationToken);
    return channel.SceneEditing && channel.SessionId == command.SessionId && channel.Revision == command.Revision
      ? CloseScreenshotSession(channel)
      : CurrentChannelState(channel);
  }

  private async Task<WorkbenchState> SaveScreenshotImageAsync(
    ImageSessionChannel channel,
    IScreenshotSessionResource command,
    CancellationToken cancellationToken)
  {
    // 与复制同一快照语义：FileSavePicker 等待期间允许冻结的导出落盘，
    // 仅结束仍匹配本次输出的截图现场，不影响后续新会话。
    ValidateScreenshotSession(channel, command.SessionId, command.Revision);
    using WorkbenchAnnotationFile annotation = TakeScreenshotAnnotation(command.ResourceUri);
    string? historyKey = channel.HistoryCaptureKey;
    if (!await annotatedImagePlatform.SaveImageAsync(annotation.Path, cancellationToken))
    {
      throw new AnnotatedImageOperationCancelledException();
    }
    await RecordHistorySnapshotAsync(channel, annotation, historyKey, cancellationToken);
    return channel.SceneEditing && channel.SessionId == command.SessionId && channel.Revision == command.Revision
      ? CloseScreenshotSession(channel)
      : CurrentChannelState(channel);
  }

  private WorkbenchState PinScreenshotImage(
    ImageSessionChannel channel,
    IScreenshotSessionExclusions command)
  {
    ValidateScreenshotSession(channel, command.SessionId, command.Revision);
    if (pinScreenshot is null)
    {
      throw new InvalidOperationException("Desktop pinning is unavailable.");
    }
    WorkbenchAnnotationFile image = TakeScreenshotAnnotation(command.ResourceUri);
    try
    {
      // 与原位行同一正面积相交策略：跨边界的行不进入钉图可选层；
      // 被完全屏蔽的文字因输入像素已覆盖本就不在层内。
      RecognitionTextLayerState? layer =
        channel.TextLayer is { Status: "textlayer.ready" } ready &&
        ready.Binding?.SessionId == command.SessionId.ToString("N") &&
        ready.Binding.Revision == command.Revision &&
        ready.ServiceInstance == (supervisorInstanceId() ?? string.Empty)
          ? FilterLayerLines(ready, command.ExcludeBoxes)
          : null;
      // Retain the successful output bytes before the annotation owner moves to the pin.
      byte[]? historyPng = channel.HistoryCaptureKey is not null ? File.ReadAllBytes(image.Path) : null;
      pinScreenshot(image, command.SessionId, command.Revision, layer, command.ExcludeBoxes);
      if (historyPng is not null) RecordPinHistory(channel.HistoryCaptureKey!, historyPng);
    }
    catch
    {
      image.Dispose();
      throw;
    }
    return CurrentChannelState(channel);
  }

  /// <summary>按归一化排除矩形丢弃正面积相交的行；无排除时原样返回。</summary>
  private static RecognitionTextLayerState? FilterLayerLines(
    RecognitionTextLayerState layer, IReadOnlyList<WorkbenchExclusionBox> boxes)
  {
    if (boxes.Count == 0 || layer.Lines is not { Count: > 0 }) return layer;
    List<RecognitionTextLayerLine> kept = [];
    foreach (RecognitionTextLayerLine line in layer.Lines)
    {
      bool intersects = boxes.Any(box =>
        WorkbenchExclusionBox.LineIntersectsBox(line, box));
      if (!intersects) kept.Add(line);
    }
    return kept.Count == layer.Lines.Count
      ? layer
      : layer with { Lines = kept };
  }

  private sealed record FrozenImageRecognitionSelection(
    string? ModeId, RecognitionSubmitSelection Parameters);

  private FrozenImageRecognitionSelection FreezeImageRecognitionSelection(
    string? modeId, bool explicitMode, ScreenshotRecognitionIntent? intent = null)
  {
    if (intent is not null)
    {
      ScreenshotRecognitionModeEntry entry = BuildSelectionModeEntries(
        settingsOwner.EnsureModel().RecognitionSelection)[(int)intent.Value];
      if (entry.Availability != "ready" || string.IsNullOrWhiteSpace(entry.ModeId))
        throw new RecognitionModeUnavailableException(
          "所选识别分类尚未就绪；请检查设置。", reasonCode: entry.ReasonCode);
      modeId = entry.ModeId;
      explicitMode = true;
    }
    if (explicitMode && (string.IsNullOrWhiteSpace(modeId) || settingsOwner.IsDeviceChanging))
      throw new RecognitionModeUnavailableException("所选识别模式无效或计算设备正在更改，请稍后重试。");
    RecognitionSelectionSnapshot? snapshot = settingsOwner.EnsureModel().RecognitionSelection;
    if (snapshot?.Catalog.SupportsRecognitionModes is true)
    {
      string? effectiveId = explicitMode ? modeId : WorkbenchSelectionOwner.EffectiveModeIdOrDefault(snapshot, modeId, requireUsable: true);
      RecognitionModeOption? mode = effectiveId is null ? null : snapshot.Catalog.SelectRecognitionMode(effectiveId);
      if (explicitMode && mode?.Id != RecognitionModeCatalog.VlDocumentModeId && mode?.Availability != "ready")
        throw new RecognitionModeUnavailableException("当前运行环境未声明所选识别模式；请检查设置。");
      return new FrozenImageRecognitionSelection(mode?.Id,
        new RecognitionSubmitSelection(mode?.PipelineId ?? "OCR", mode?.Engine,
          snapshot.MineruConfigFor(mode?.Id), selectionPolicy.GetWireOptions(mode, snapshot)));
    }
    if (explicitMode)
      throw new RecognitionModeUnavailableException("识别目录未就绪；请在设置中检查识别服务。");
    OcrEngine? engine = OcrEngineWire.Parse(modeId);
    if (modeId is not null && engine is null)
      throw new RecognitionModeUnavailableException("任务识别模式尚未绑定 Runtime catalog，已拒绝回退。");
    return new FrozenImageRecognitionSelection(null,
      new RecognitionSubmitSelection(RecognitionVm.Pipeline, engine, null, null));
  }

  private void ValidateImageRecognitionSelection(FrozenImageRecognitionSelection selection)
  {
    if (selection.ModeId is null) return;
    RuntimeSelectionService? catalog = settingsOwner.CurrentModel?.RecognitionSelection?.Catalog;
    if (catalog?.SupportsRecognitionModes is not true)
      throw new RecognitionModeUnavailableException("识别目录未就绪；请检查运行环境。");
    RecognitionModeOption mode = catalog.SelectRecognitionMode(selection.ModeId);
    if (mode.Id != RecognitionModeCatalog.VlDocumentModeId && mode.Availability != "ready")
      throw new RecognitionModeUnavailableException("所选识别模式尚未就绪；请在设置中准备后重试。");
    if (RecognitionModeCatalog.UsesVlDevice(mode.Id) &&
      selection.Parameters.Options?.TryGetValue(VlRegionPreference.DeviceKey, out var device) == true &&
      device.GetString() is "vulkan" && !VlRegionPreference.SupportsVulkan(mode))
      throw new RecognitionModeUnavailableException(
        new VlRegionPreference(Device: "vulkan").ValidationError(mode)!,
        reasonCode: mode.Id == RecognitionModeCatalog.VlDocumentModeId ? "vl_document_preference_invalid" : "vl_region_preference_invalid");
  }

  private static void ValidateImageRecognitionIntent(string? modeId, ScreenshotRecognitionIntent? intent)
  {
    if (intent is not null && (modeId is not null ||
      intent is not (ScreenshotRecognitionIntent.Text or ScreenshotRecognitionIntent.Table)))
      throw new RecognitionModeUnavailableException("识别分类无效或与模式冲突。");
  }

  private async Task<WorkbenchState?> StartScreenshotRecognitionAsync(
    ImageSessionChannel channel,
    RecognizeScreenshotImageCommand command,
    CancellationToken cancellationToken)
  {
    _ = RecognitionVm;
    ValidateScreenshotSession(channel, command.SessionId, command.Revision);
    long requestedGeneration = Volatile.Read(ref channel.Generation);
    void CheckCurrentInput()
    {
      // 未接纳新图前会话和修订仍相同，不能让旧图的异步冻结抢走新读取。
      if (requestedGeneration != Volatile.Read(ref channel.Generation) || PendingRead is not null)
        throw new ScreenshotSessionStaleException();
      ValidateScreenshotSession(channel, command.SessionId, command.Revision);
    }
    ScreenshotRecognitionIntent? intent = command.Intent;
    ValidateImageRecognitionIntent(command.ModeId, intent);
    string? requestedMode = command.ModeId ?? RecognitionVm.TaskEngine;
    // 显式按钮在消费上传租约/接管图像前严格验证，并冻结模式及选项。
    // 旧命令仅在冷目录时延迟解析，但不重读等待期间变化的任务模式。
    FrozenImageRecognitionSelection? selection = command.ModeId is not null || settingsOwner.CurrentModel?.RecognitionSelection is not null
      ? FreezeImageRecognitionSelection(requestedMode, command.ModeId is not null, intent) : null;
    using WorkbenchAnnotationFile annotation = TakeScreenshotAnnotation(command.ResourceUri);
    CheckCurrentInput();
    // 上传的是未烘焙遮罩的普通最终像素：同一份字节兼当新的显示基准，
    // 也是无遮罩时的 OCR 输入；不重复全图上传。
    byte[] normalBytes = await File.ReadAllBytesAsync(annotation.Path, cancellationToken);
    CheckCurrentInput();
    // 冻结普通显示基准：发布同字节新资源（遮罩绝不烧入）。
    WorkbenchResourceReference frozen = await resources.PublishBytesAsync(
      normalBytes, annotation.MediaType,
      WorkbenchResourcesOwner.ExtensionForMediaType(annotation.MediaType), cancellationToken);
    bool adopted = false;
    try
    {
      CheckCurrentInput();
      // OCR 输入：有遮罩时按归一化框生成白色遮罩副本，无遮罩直接同字节。
      byte[] ocrBytes = normalBytes;
      string ocrMediaType = annotation.MediaType;
      if (command.ExcludeBoxes.Count > 0)
      {
        ocrBytes = await PinnedTextMask.CreateMaskedPngBytesAsync(
          annotation.Path, command.ExcludeBoxes, cancellationToken);
        ocrMediaType = "image/png";
      }
      // 全部 await 完成后、接管权威 input 前复验：遮罩生成期间切图/换会话
      // 不得把旧 frozen 写回新会话。
      CheckCurrentInput();
      var input = new RecognitionInput(
        ocrBytes,
        ocrMediaType,
        "screenshot-session-final" + WorkbenchResourcesOwner.ExtensionForMediaType(ocrMediaType),
        "screenshot-session");
      long generation = AdvanceImageGeneration(channel);
      Guid sessionId = command.SessionId;
      long revision = command.Revision;
      DiscardRecognitionResult();
      // 旧 input 仅在 frozen 成功接管后释放。
      if (channel.SessionInput is { } previousInput) resources.ReleaseResource(previousInput);
      channel.SessionInput = frozen;
      adopted = true;
      channel.ExcludeBoxes = command.ExcludeBoxes;
      // 现场窗口关闭会取消其 bridge token；冻结后任务归主应用拥有。
      CancellationToken recognitionToken = channel.SceneEditing
        ? operations.Token : cancellationToken;
      var demand = CancellationTokenSource.CreateLinkedTokenSource(
        recognitionToken, operations.Token);
      channel.RecognitionDemand = demand;
      if (channel.SceneEditing)
      {
        // 显式识别交接：基准已冻结后再关 scene；会话与已提交任务保留，
        // 结果由主窗口识别承载面展示；失败/取消时编辑基准仍可用。
        channel.SceneEditing = false;
        ScreenshotSceneRecognitionHandoff?.Invoke(sessionId);
      }
      return operations.Start(
        SessionState(channel, true, "recognition.running"),
        () => CompleteScreenshotRecognitionAsync(
          generation,
          sessionId,
          revision,
          input,
          requestedMode, command.ModeId is not null, intent, selection,
          demand));
    }
    finally
    {
      // 未能接管（陈旧/遮罩失败/取消/发布异常）时释放 frozen，不泄漏资源。
      if (!adopted) resources.ReleaseResource(frozen);
    }
  }

  /// <summary>
  /// imageEdit 会话的显式识别交接：按 imageEdit 会话/修订校验并冻结其
  /// 显示基准与排除框，把当前图复制到 recognition 通道提交一次任务；
  /// 结果与输入副本发布在 recognition scope（识别承载面），imageEdit
  /// 会话保留可继续编辑。交接结果是独立快照：后续 imageEdit 修订/关闭
  // 不取消或清除 recognition 承载面已发布的结果。
  /// </summary>
  private async Task<WorkbenchState?> StartImageEditRecognitionAsync(
    RecognizeImageEditImageCommand command,
    CancellationToken cancellationToken)
  {
    ImageSessionChannel channel = imageEditChannel;
    _ = channel.ViewModel ??= recognitionFactory();
    ValidateScreenshotSession(channel, command.SessionId, command.Revision);
    ScreenshotRecognitionIntent? intent = command.Intent;
    ValidateImageRecognitionIntent(command.ModeId, intent);
    string? requestedMode = command.ModeId ?? RecognitionVm.TaskEngine;
    // 显式按钮在消费上传租约/接管图像前严格验证，并冻结模式及选项。
    // 旧命令仅在冷目录时延迟解析，但不重读等待期间变化的任务模式。
    FrozenImageRecognitionSelection? selection = command.ModeId is not null || settingsOwner.CurrentModel?.RecognitionSelection is not null
      ? FreezeImageRecognitionSelection(requestedMode, command.ModeId is not null, intent) : null;
    using WorkbenchAnnotationFile annotation = TakeScreenshotAnnotation(command.ResourceUri);
    // 与 recognition 会话同一快照语义：读取的是未烘焙遮罩的普通最终像素。
    byte[] normalBytes = await File.ReadAllBytesAsync(annotation.Path, cancellationToken);
    ValidateScreenshotSession(channel, command.SessionId, command.Revision);
    WorkbenchResourceReference frozen = await resources.PublishBytesAsync(
      normalBytes, annotation.MediaType,
      WorkbenchResourcesOwner.ExtensionForMediaType(annotation.MediaType), cancellationToken);
    bool adopted = false;
    try
    {
      if (channel.SessionId != command.SessionId ||
        channel.Revision != command.Revision)
      {
        throw new ScreenshotSessionStaleException();
      }
      byte[] ocrBytes = normalBytes;
      string ocrMediaType = annotation.MediaType;
      if (command.ExcludeBoxes.Count > 0)
      {
        ocrBytes = await PinnedTextMask.CreateMaskedPngBytesAsync(
          annotation.Path, command.ExcludeBoxes, cancellationToken);
        ocrMediaType = "image/png";
      }
      if (channel.SessionId != command.SessionId ||
        channel.Revision != command.Revision)
      {
        throw new ScreenshotSessionStaleException();
      }
      var input = new RecognitionInput(
        ocrBytes,
        ocrMediaType,
        "image-edit-session-final" + WorkbenchResourcesOwner.ExtensionForMediaType(ocrMediaType),
        "image-edit");
      // 交接展示副本：未烘焙遮罩的普通像素收编为 recognition 通道当前输入
      //（识别承载面展示/后续回显），与 OCR 输入分开，不移动 imageEdit 通道。
      var displayInput = new RecognitionInput(
        normalBytes,
        annotation.MediaType,
        "image-edit-handoff" + WorkbenchResourcesOwner.ExtensionForMediaType(annotation.MediaType),
        "image-edit");
      // 交接命令时刻冻结的排除框随快照携带：recognition B 会话收编后，
      // 后续识别/取字沿用同一屏蔽合同；不异步重读 imageEdit 通道可变框。
      IReadOnlyList<WorkbenchExclusionBox> exclusions = command.ExcludeBoxes;
      // 识别任务在 recognition 通道执行（同一承载面单任务语义）：复制当前
      // 图，不移动/复用 imageEdit 通道的 VM 与输入。交接取代 recognition
      // 通道旧会话：旧会话命令立即失效，B 的副本在完成时建立独立快照
      // 会话；imageEdit 通道的会话/输入不受影响。
      ClearScreenshotSession(recognitionChannel);
      InvalidateScreenshotTextLayer(recognitionChannel);
      ClearResultActions();
      long generation = AdvanceImageGeneration(recognitionChannel);
      if (channel.SessionInput is { } previousInput) resources.ReleaseResource(previousInput);
      channel.SessionInput = frozen;
      adopted = true;
      channel.ExcludeBoxes = command.ExcludeBoxes;
      var demand = CancellationTokenSource.CreateLinkedTokenSource(
        cancellationToken, operations.Token);
      recognitionChannel.RecognitionDemand = demand;
      operations.Publish(RecognitionState(true, "recognition.running"));
      return operations.Start(
        ImageEditState(false, "recognition.session"),
        () => CompleteImageEditRecognitionAsync(
          generation,
          input,
          displayInput,
          exclusions,
          requestedMode, command.ModeId is not null, intent, selection,
          demand));
    }
    finally
    {
      if (!adopted) resources.ReleaseResource(frozen);
    }
  }

  private async Task CompleteImageEditRecognitionAsync(
    long generation,
    RecognitionInput input,
    RecognitionInput displayInput,
    IReadOnlyList<WorkbenchExclusionBox> exclusions,
    string? requestedMode,
    bool explicitMode,
    ScreenshotRecognitionIntent? intent,
    FrozenImageRecognitionSelection? selection,
    CancellationTokenSource demand)
  {
    CancellationToken cancellationToken = demand.Token;
    try
    {
      // 提交前取得权威目录并严格协商可用模式（与单次/批量/PDF 同一契约）；
      // 环境切换窗口取消本次提交，不以空快照提交。
      if (!await selectionPolicy.EnsureSelectionLoadedForSubmitAsync(cancellationToken))
      {
        if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
        RecognitionVm.InvalidateResult();
        ClearResultActions();
        operations.PublishTerminal(new RecognitionWorkbenchState(false, "recognition.cancelled"));
        return;
      }
      if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
      selection ??= FreezeImageRecognitionSelection(requestedMode, explicitMode, intent);
      // 旧命令同样按冻结时解析出的模式复验，不读取等待期间的新任务选择。
      ValidateImageRecognitionSelection(selection);
      RecognitionVm.AdoptInput(displayInput);
      RecognitionWorkbenchState state = await RunRecognitionAsync(
        viewModel => viewModel.RecognizeCapturedInputAsync(input, cancellationToken, selection.Parameters),
        generation,
        cancellationToken);
      // B 的副本建立 recognition 自身独立快照会话：后续回显（任务模式/
      // 复制结果）携带 B 的会话与输入，不再附着旧 A 会话；代际失配
      //（交接被取代/取消）时不建。交接命令冻结的排除框随快照收编，
      // 编辑器据此重建屏蔽标记，后续识别/取字提交同一屏蔽合同。
      state = AdoptSessionForRecognitionInput(state, generation, exclusions);
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        operations.PublishTerminal(state);
      }
    }
    catch (OperationCanceledException)
    {
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        operations.PublishTerminal(new RecognitionWorkbenchState(false, "recognition.cancelled"));
      }
    }
    catch (RecognitionModeUnavailableException error)
    {
      AppLog.Warn($"Image edit recognition mode refused: {error.Message}");
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        operations.PublishTerminal(ModeUnavailableRecognitionState(error.IsRetired, error.ReasonCode, error.Message));
      }
    }
    catch (RuntimeSelectionException error)
    {
      AppLog.Warn($"Image edit recognition selection refused: {error.Message}");
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        operations.PublishTerminal(ModeUnavailableRecognitionState(error.Kind == RuntimeSelectionErrorKind.RecognitionModeRetired, error.ReasonCode));
      }
    }
    catch (Exception error)
    {
      AppLog.Error("Image edit recognition handoff failed", error);
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        operations.PublishTerminal(new RecognitionWorkbenchState(false, "recognition.failed"));
      }
    }
    finally
    {
      if (ReferenceEquals(recognitionChannel.RecognitionDemand, demand))
        recognitionChannel.RecognitionDemand = null;
      demand.Dispose();
    }
  }

  private async Task CompleteScreenshotRecognitionAsync(
    long generation,
    Guid sessionId,
    long revision,
    RecognitionInput input,
    string? requestedMode,
    bool explicitMode,
    ScreenshotRecognitionIntent? intent,
    FrozenImageRecognitionSelection? selection,
    CancellationTokenSource demand)
  {
    CancellationToken cancellationToken = demand.Token;
    void PublishTerminal(RecognitionWorkbenchState state)
    {
      lock (recognitionImport)
      {
        if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
        if (ImportOwnsProgress)
        {
          recognitionImport.RecognitionOutcome = (state.StatusCode, state.StatusMessage);
          state = ImportProgress();
        }
        operations.PublishTerminal(state);
      }
    }

    try
    {
      // 只有显式识别才同步 Runtime 目录并做 requireUsable 模式协商。
      // 输入（会话导出图）已就绪：未 attach 时等待权威目录；环境切换窗口
      // 取消本次提交，不以空快照提交（Rapid 回退）。
      bool selectionUnavailable =
        !await selectionPolicy.EnsureSelectionLoadedForSubmitAsync(cancellationToken);
      // 目录加载期间编辑/关闭/换图会推进 generation：
      // 提交前复查，不把旧图发送给 Runtime。
      if (generation != Volatile.Read(ref recognitionChannel.Generation))
      {
        return;
      }
      if (selectionUnavailable)
      {
        RecognitionVm.InvalidateResult();
        ClearResultActions();
        PublishTerminal(SessionRecognitionState(false, "recognition.cancelled"));
        return;
      }
      selection ??= FreezeImageRecognitionSelection(requestedMode, explicitMode, intent);
      // 旧命令同样按冻结时解析出的模式复验，不读取等待期间的新任务选择。
      ValidateImageRecognitionSelection(selection);
      RecognitionViewModel viewModel = RecognitionVm;
      await WithModelProgressAsync(viewModel, generation, cancellationToken,
        () => viewModel.RecognizeCapturedInputAsync(input, cancellationToken, selection.Parameters));
      if (generation != Volatile.Read(ref recognitionChannel.Generation))
      {
        return;
      }
      if (recognitionChannel.SessionId == sessionId &&
        recognitionChannel.Revision == revision)
      {
        RecognizeResponse? response = viewModel.Result;
        (WorkbenchResourceReference? result, WorkbenchResourceReference? structured, WorkbenchResourceReference? image) =
          await PublishRecognitionResultAsync(viewModel, response, viewModel.ResultInput,
            cancellationToken.IsCancellationRequested ? operations.Token : cancellationToken);
        // 结果资源发布期间编辑/换图/维护会推进 generation：丢弃迟到结果。
        if (generation != Volatile.Read(ref recognitionChannel.Generation) ||
          recognitionChannel.SessionId != sessionId ||
          recognitionChannel.Revision != revision || !ReferenceEquals(response, viewModel.Result))
        {
          ReleaseIfFresh(result);
          ReleaseIfFresh(structured);
          ReleaseIfFresh(image);
          return;
        }
        resultActions = response is null ? null : viewModel.CreateResultActions(resultActionPlatform);
        SetStructuredResult(structured, response);
        SetResultImage(image, response, viewModel.ResultInput);
        recognitionChannel.SessionResult = result;
        recognitionChannel.SessionStructuredResult = structured;
        if (response is not null) EnrichHistoryText(recognitionChannel, response.RawText ?? response.Text);
        PublishTerminal(SessionRecognitionState(
          false,
          RecognitionStatusCode(viewModel)));
      }
      else
      {
        // 会话或内容修订已变更：迟到结果丢弃，不覆盖新会话。
        viewModel.InvalidateResult();
        DiscardRecognitionResult();
        PublishTerminal(SessionRecognitionState(false, "recognition.expired"));
      }
    }
    catch (OperationCanceledException)
    {
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        PublishTerminal(SessionRecognitionState(false, "recognition.cancelled"));
      }
    }
    catch (RecognitionModeUnavailableException error)
    {
      AppLog.Warn($"Screenshot recognition mode refused: {error.Message}");
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        PublishTerminal(ModeUnavailableRecognitionState(error.IsRetired, error.ReasonCode, error.Message));
      }
    }
    catch (RuntimeSelectionException error)
    {
      AppLog.Warn($"Screenshot recognition selection refused: {error.Message}");
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        PublishTerminal(ModeUnavailableRecognitionState(error.Kind == RuntimeSelectionErrorKind.RecognitionModeRetired, error.ReasonCode));
      }
    }
    catch (Exception error)
    {
      AppLog.Error("Screenshot session recognition failed", error);
      if (generation == Volatile.Read(ref recognitionChannel.Generation))
      {
        PublishTerminal(SessionRecognitionState(false, "recognition.failed"));
      }
    }
    finally
    {
      if (ReferenceEquals(recognitionChannel.RecognitionDemand, demand))
        recognitionChannel.RecognitionDemand = null;
      demand.Dispose();
    }
  }

  private WorkbenchState CloseScreenshotSession(ImageSessionChannel channel)
  {
    RecognitionViewModel viewModel = channel.ViewModel ??= recognitionFactory();
    AdvanceImageGeneration(channel);
    viewModel.Cancel();
    viewModel.InvalidateResult();
    viewModel.ReleaseInput();
    if (channel == recognitionChannel)
    {
      ClearResultActions();
    }
    InvalidateScreenshotTextLayer(channel);
    ClearScreenshotSession(channel);
    return SessionState(channel, false, "recognition.ready");
  }

  /// <summary>
  /// 准备原位选字文字层：只消费编辑器导出的最终 PNG，且只在目录中存在
  /// ready 的本地轻量文字模式时提交；同一绑定已在准备/已就绪时不重复
  /// 提交任务。提交固定使用轻量文字配置（OCR 管线 + 所选模式引擎 +
  /// 空选项/空 mineru），不继承用户任务级 OCR 选项；不会触发依赖安装、
  /// 远端或重型文档管线。
  /// </summary>
  private async Task<WorkbenchState?> PrepareScreenshotTextLayerAsync(
    ImageSessionChannel channel, IScreenshotSessionResource command,
    CancellationToken cancellationToken, byte[]? pinnedPng = null,
    string pinnedMediaType = "image/png")
  {
    _ = channel.ViewModel ??= recognitionFactory();
    ValidateScreenshotSession(channel, command.SessionId, command.Revision);
    if (channel.TextLayer?.Status == "textlayer.cancelling")
      return SessionState(channel, false, SessionStatusCode(channel));
    if (TextLayerSelectionMatches(channel.TextSelection) && channel.TextLayer?.Binding is { } existing &&
        existing.SessionId == command.SessionId.ToString("N") && existing.Revision == command.Revision &&
        channel.TextLayer.Status is "textlayer.preparing" or "textlayer.ready")
      return SessionState(channel, false, SessionStatusCode(channel));
    if (inferenceAttached?.Invoke() != false)
    {
      long beforeLoad = Volatile.Read(ref channel.TextGeneration);
      await selectionPolicy.EnsureSelectionLoadedAsync(cancellationToken);
      // 目录首次加载时可能已经换图、修订，或有同一修订的请求先完成登记。
      // 在修改通道代次或发布状态前，重新验证这条命令仍属于当前内容。
      ValidateScreenshotSession(channel, command.SessionId, command.Revision);
      if (beforeLoad != Volatile.Read(ref channel.TextGeneration))
        return SessionState(channel, false, SessionStatusCode(channel));
    }
    if (inferenceAttached?.Invoke() == false || FindReadyLocalTextMode(out _) is null)
    {
      _ = FindReadyLocalTextMode(out string? reason);
      InvalidateScreenshotTextLayer(channel);
      channel.TextLayer = new RecognitionTextLayerState("textlayer.unavailable",
        inferenceAttached?.Invoke() == false ? "textlayer.serviceUnavailable" : reason,
        new RecognitionScreenshotSessionState(command.SessionId.ToString("N"), command.Revision),
        null, supervisorInstanceId(), null);
      return SessionState(channel, false, SessionStatusCode(channel));
    }
    if (!TextLayerSelectionMatches(channel.TextSelection)) InvalidateScreenshotTextLayer(channel);
    channel.TextSelection = FreezeTextLayerSelection(FindReadyLocalTextMode(out _));
    var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operations.Token);
    channel.TextPreparation = preparation;
    long generation = Interlocked.Increment(ref channel.TextGeneration);
    channel.TextLayer = new RecognitionTextLayerState("textlayer.preparing", null,
      new RecognitionScreenshotSessionState(command.SessionId.ToString("N"), command.Revision),
      null, null, null);
    return operations.Start(
      SessionState(channel, false, SessionStatusCode(channel)),
      () => PrepareScreenshotTextLayerCoreAsync(channel, command, generation, preparation, pinnedPng, pinnedMediaType));
  }

  private async Task PrepareScreenshotTextLayerCoreAsync(
    ImageSessionChannel channel, IScreenshotSessionResource command, long generation,
    CancellationTokenSource preparation, byte[]? pinnedPng, string mediaType)
  {
    CancellationToken ct = preparation.Token;
    try
    {
      byte[] png;
      if (pinnedPng is null)
      {
        using WorkbenchAnnotationFile annotation = TakeScreenshotAnnotation(command.ResourceUri);
        png = await File.ReadAllBytesAsync(annotation.Path, ct);
        mediaType = annotation.MediaType;
      }
      else png = pinnedPng;
      // 自动文字层只使用已连接服务；不能借提交入口安装或启动运行环境。
      bool selectionLoaded = await selectionPolicy.EnsureSelectionLoadedAsync(ct);
      ct.ThrowIfCancellationRequested();
      if (!selectionLoaded)
      {
        if (generation == Volatile.Read(ref channel.TextGeneration))
          PublishTextLayerState(channel, "textlayer.unavailable", "textlayer.serviceUnavailable");
        return;
      }
      if (generation != Volatile.Read(ref channel.TextGeneration)) return;
      ValidateScreenshotSession(channel, command.SessionId, command.Revision);
      RecognitionModeOption? mode = FindReadyLocalTextMode(out string? reason);
      if (mode is null || !TextLayerSelectionMatches(channel.TextSelection))
      {
        PublishTextLayerState(channel, "textlayer.unavailable", reason ?? "textlayer.selectionChanged");
        return;
      }
      string instance = supervisorInstanceId() ?? string.Empty;
      channel.TextLayer = channel.TextLayer! with { ModeId = mode.Id, ServiceInstance = instance };
      await CompleteScreenshotTextLayerAsync(channel, generation, command.SessionId, command.Revision,
        mode.Id, instance, new RecognitionInput(png, mediaType,
          "screenshot-text-layer" + WorkbenchResourcesOwner.ExtensionForMediaType(mediaType), "screenshot-text"), ct);
    }
    catch (OperationCanceledException)
    {
      if (generation == Volatile.Read(ref channel.TextGeneration)) PublishTextLayerState(channel, "textlayer.cancelled", null);
    }
    catch (Exception error)
    {
      AppLog.Error("Screenshot text layer preparation failed", error);
      if (generation == Volatile.Read(ref channel.TextGeneration)) PublishTextLayerState(channel, "textlayer.failed", null);
    }
    finally
    {
      if (ReferenceEquals(channel.TextPreparation, preparation)) channel.TextPreparation = null;
      preparation.Dispose();
    }
  }

  private async Task<IReadOnlyList<RecognitionTextLayerLine>?> ReadSelectionTextAsync(
    byte[] bmp, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    if (inferenceAttached?.Invoke() == false ||
        FindReadyLocalTextMode(out _) is not { } mode || NeedsModelDownload(mode)) return null;
    var input = new RecognitionInput(bmp, "image/bmp", "selection.bmp", "screenshot-text");
    return await ReadFrozenTextAsync(mode, input, cancellationToken);
  }

  /// <summary>
  /// An active pin joins the editor's task. Once its session is gone, explicit
  /// pin text recognition uses only that pin's frozen PNG and never publishes
  /// a result into the current editor session.
  /// </summary>
  public async Task<RecognitionTextLayerState?> PreparePinnedTextLayerAsync(
    Guid sessionId, long revision, string imagePath,
    CancellationToken cancellationToken = default)
  {
    // 钉图会话可能属于任一通道：按 sessionId 路由到持有它的通道。
    ImageSessionChannel channel =
      recognitionChannel.SessionId == sessionId ? recognitionChannel :
      imageEditChannel.SessionId == sessionId ? imageEditChannel :
      pinEditChannel.SessionId == sessionId ? pinEditChannel :
      recognitionChannel;
    if (channel.SessionId == sessionId && channel.Revision == revision)
    {
      if (TextLayerSelectionMatches(channel.TextSelection) && channel.TextLayer?.Binding is { } binding &&
        binding.SessionId == sessionId.ToString("N") &&
        binding.Revision == revision &&
      channel.TextLayer.Status is "textlayer.preparing" or "textlayer.cancelling" or "textlayer.ready") return null;
      // 钉图菜单是显式用户动作，保留准备 Runtime 的既有行为。
      if (!await selectionPolicy.EnsureSelectionLoadedForSubmitAsync(cancellationToken))
        throw new PinnedTextPreparationException("本地识别服务尚未就绪。");
      byte[] activePng = await File.ReadAllBytesAsync(imagePath, cancellationToken);
      WorkbenchState? started = await PrepareScreenshotTextLayerAsync(
        channel,
        new PrepareScreenshotTextLayerCommand(string.Empty, sessionId, revision),
        CancellationToken.None,
        activePng, Path.GetExtension(imagePath) == ".jpg" ? "image/jpeg" : "image/png");
      if (started is not null) operations.Publish(started);
      return null;
    }

    // No session-dependent generation or result cache is read below. The pin
    // retains its own final PNG lease even after close/new capture/redaction.
    if (!await selectionPolicy.EnsureSelectionLoadedForSubmitAsync(cancellationToken))
      throw new PinnedTextPreparationException("本地识别服务尚未就绪。");
    RecognitionModeOption mode = FindReadyLocalTextMode(out _) ??
      throw new PinnedTextPreparationException("没有已就绪的本地轻量文字引擎，请先在设置中准备。");
    byte[] png = await File.ReadAllBytesAsync(imagePath, cancellationToken);
    string extension = Path.GetExtension(imagePath);
    var input = new RecognitionInput(png, extension == ".jpg" ? "image/jpeg" : "image/png",
      "pinned-text-layer" + extension, "screenshot-text");
    string serviceInstance = supervisorInstanceId() ?? string.Empty;
    var lines = await ReadFrozenTextAsync(mode, input, cancellationToken);
    return new RecognitionTextLayerState(
      "textlayer.ready", null,
      new RecognitionScreenshotSessionState(sessionId.ToString("N"), revision),
      mode.Id, serviceInstance, null, lines);
  }

  private async Task<IReadOnlyList<RecognitionTextLayerLine>> ReadFrozenTextAsync(
    RecognitionModeOption mode, RecognitionInput input, CancellationToken cancellationToken)
  {
    string serviceInstance = supervisorInstanceId() ?? string.Empty;
    RecognitionViewModel viewModel = textLayerRecognitionFactory();
    TextLayerSelection? frozen = FreezeTextLayerSelection(mode);
    viewModel.SetRecognitionMode(mode);
    await viewModel.RecognizeCapturedInputAsync(
      input,
      cancellationToken, TextLayerSubmitSelection(mode, frozen));
    cancellationToken.ThrowIfCancellationRequested();
    if ((supervisorInstanceId() ?? string.Empty) != serviceInstance ||
        inferenceAttached?.Invoke() == false ||
        FindReadyLocalTextMode(out _)?.Id != mode.Id || !TextLayerSelectionMatches(frozen))
      throw new PinnedTextPreparationException("本地识别服务或引擎已变化，请重新取字。");
    if (viewModel.Result is null)
      throw new PinnedTextPreparationException(viewModel.ModelPreparationFailure ?? "钉图取字未完成，请重试。");
    IReadOnlyList<RecognitionTextLayerLine>? lines =
      ProjectTextLayerLines(viewModel.Result.RawBlocks, out string? lineError, out _);
    if (lines is null)
      throw new PinnedTextPreparationException(lineError == "textlayer.tooLarge"
        ? "文字内容过大，无法安全显示为钉图文字层。"
        : "钉图中没有可选择的文字。");
    return lines;
  }

  private async Task CompleteScreenshotTextLayerAsync(
    ImageSessionChannel channel,
    long generation,
    Guid sessionId,
    long revision,
    string modeId,
    string serviceInstance,
    RecognitionInput input,
    CancellationToken cancellationToken)
  {
    try
    {
      bool deferredSelection = !await selectionPolicy.EnsureSelectionLoadedAsync(cancellationToken);
      cancellationToken.ThrowIfCancellationRequested();
      if (generation != Volatile.Read(ref channel.TextGeneration))
      {
        return;
      }
      RecognitionModeOption? mode = FindReadyLocalTextMode(out _);
      if (mode?.Id != modeId || !TextLayerSelectionMatches(channel.TextSelection))
      {
        // 目录变化（模式不再 ready）：不静默换引擎冒充同一次准备。
        PublishTextLayerState(channel, "textlayer.unavailable", "textlayer.modeNotReady");
        return;
      }
      RecognitionViewModel viewModel = channel.TextLayerViewModel ??=
        textLayerRecognitionFactory();
      // 独立提交通道：不读写用户任务级 TaskEngine/SetRecognitionMode。
      TextLayerSelection? frozen = channel.TextSelection;
      viewModel.SetRecognitionMode(mode);
      await viewModel.RecognizeCapturedInputAsync(input, cancellationToken,
        TextLayerSubmitSelection(mode, frozen));
      if (deferredSelection && !cancellationToken.IsCancellationRequested)
      {
        try
        {
          await selectionPolicy.EnsureSelectionLoadedAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
          throw;
        }
        catch (Exception catalogError)
        {
          // 仅覆盖目录补载（影响引擎列表），不覆盖识别本身；失败记录在案。
          AppLog.Warn($"Text layer catalog reload failed: {catalogError.Message}");
        }
      }
      if (generation != Volatile.Read(ref channel.TextGeneration))
      {
        return;
      }
      if (viewModel.JobOwnershipIssue is { } issue)
      {
        PublishTextLayerState(channel, "textlayer.ownershipUnknown", null, issue);
        return;
      }
      if (channel.SessionId != sessionId || channel.Revision != revision ||
        (supervisorInstanceId() ?? string.Empty) != serviceInstance || !TextLayerSelectionMatches(frozen))
      {
        viewModel.InvalidateResult();
        PublishTextLayerState(channel, "textlayer.expired", null);
        return;
      }
      if (viewModel.Result is null)
      {
        PublishTextLayerState(
          channel,
          viewModel.TerminalState is JobState.Cancelled
            ? "textlayer.cancelled"
            : frozen?.Options is not null ? "textlayer.unavailable" : "textlayer.failed",
          frozen?.Options is not null ? "textlayer.ortUnavailable" : null,
          viewModel.ModelPreparationFailure);
        return;
      }
      IReadOnlyList<RecognitionTextLayerLine>? lines =
        ProjectTextLayerLines(viewModel.Result.RawBlocks, out string? lineError, out var historyLines);
      if (lines is null)
      {
        PublishTextLayerState(channel,
          lineError is null ? "textlayer.empty" : "textlayer.failed",
          lineError ?? "textlayer.noLines");
        return;
      }
      // 展示资源就是识别输入的同一最终 PNG 字节。
      // 仅在大列表会挤占状态帧时单独发布。原生贴图和历史仍消费全量行。
      cancellationToken.ThrowIfCancellationRequested();
      WorkbenchResourceReference image = await resources.PublishBytesAsync(
        input.Data,
        input.MediaType,
        WorkbenchResourcesOwner.ExtensionForMediaType(input.MediaType),
        cancellationToken);
      WorkbenchResourceReference? linesResource = null;
      try
      {
        if (WorkbenchBridgeCodec.ExternalTextLayerLines(lines) is { } json)
          linesResource = await resources.PublishBytesAsync(json, "application/json", ".json", cancellationToken);
      }
      catch
      {
        resources.ReleaseResource(image);
        throw;
      }
      var ready = new RecognitionTextLayerState(
        "textlayer.ready",
        null,
        new RecognitionScreenshotSessionState(sessionId.ToString("N"), revision),
        modeId,
        serviceInstance,
        image,
        lines,
        LinesResource: linesResource);
      if (generation != Volatile.Read(ref channel.TextGeneration) ||
        channel.SessionId != sessionId || channel.Revision != revision)
      {
        ReleaseTextLayerResources(ready);
        return;
      }
      if ((supervisorInstanceId() ?? string.Empty) != serviceInstance || !TextLayerSelectionMatches(frozen))
      {
        ReleaseTextLayerResources(ready);
        PublishTextLayerState(channel, "textlayer.unavailable", "textlayer.selectionChanged");
        return;
      }
      // 取消也可能发生在文件已写好、最后一次租约登记返回前。
      if (cancellationToken.IsCancellationRequested)
      {
        ReleaseTextLayerResources(ready);
        PublishTextLayerState(channel, "textlayer.cancelled", null);
        return;
      }
      channel.TextLayer = ready;
      EnrichHistoryText(channel, string.Join("\n", historyLines.Select(line => line.Text)));
      ScreenshotTextLayerChanged?.Invoke(channel.TextLayer);
      operations.PublishTerminal(SessionState(channel, false, SessionStatusCode(channel)));
    }
    catch (OperationCanceledException)
    {
      if (generation == Volatile.Read(ref channel.TextGeneration))
      {
        PublishTextLayerState(channel, "textlayer.cancelled", null);
      }
    }
    catch (Exception error)
    {
      AppLog.Error("Screenshot text layer preparation failed", error);
      if (generation == Volatile.Read(ref channel.TextGeneration))
      {
        PublishTextLayerState(channel, "textlayer.failed", null);
      }
    }
  }

  private void PublishTextLayerState(
    ImageSessionChannel channel, string status, string? reason, string? message = null)
  {
    ReleaseTextLayerResources(channel.TextLayer);
    RecognitionScreenshotSessionState? binding = channel.SessionId is { } id
      ? new RecognitionScreenshotSessionState(id.ToString("N"), channel.Revision)
      : null;
    channel.TextLayer = new RecognitionTextLayerState(
      status,
      reason,
      binding,
      channel.TextLayer?.ModeId,
      channel.TextLayer?.ServiceInstance,
      null,
      StatusMessage: message);
    ScreenshotTextLayerChanged?.Invoke(channel.TextLayer);
    operations.PublishTerminal(SessionState(channel, false, SessionStatusCode(channel)));
  }

  private WorkbenchState? CancelScreenshotTextLayer(
    ImageSessionChannel channel, IScreenshotSessionTarget command)
  {
    _ = channel.ViewModel ??= recognitionFactory();
    ValidateScreenshotSession(channel, command.SessionId, command.Revision);
    if (channel.TextLayer is { Status: "textlayer.preparing" } textLayer)
    {
      channel.TextLayer = textLayer with { Status = "textlayer.cancelling" };
      ScreenshotTextLayerChanged?.Invoke(channel.TextLayer);
      operations.Publish(SessionState(channel, false, SessionStatusCode(channel)));
      if (channel.TextPreparation is { } preparation) preparation.Cancel();
      else channel.TextLayerViewModel?.Cancel();
      return null;
    }
    // 首次读目录时尚无 preparing 状态，只让尚未登记的旧请求失效。
    // 已在取消中的任务仍须按原代次接收终态。
    if (channel.TextLayer is not { Status: "textlayer.cancelling" })
      Interlocked.Increment(ref channel.TextGeneration);
    return SessionState(channel, false, SessionStatusCode(channel));
  }

  private async Task<WorkbenchState> CopyScreenshotSelectionAsync(
    ImageSessionChannel channel,
    IScreenshotSessionSelectionText command,
    CancellationToken cancellationToken)
  {
    ValidateScreenshotSession(channel, command.SessionId, command.Revision);
    // 复制必须来自当前就绪文字层：旧层/准备中一律 fail closed。
    if (channel.TextLayer?.Binding is not { } binding ||
      binding.SessionId != command.SessionId.ToString("N") ||
      binding.Revision != command.Revision ||
      channel.TextLayer.Status != "textlayer.ready" ||
      channel.TextLayer.ServiceInstance != (supervisorInstanceId() ?? string.Empty))
    {
      throw new ScreenshotSessionStaleException();
    }
    await annotatedImagePlatform.CopyTextAsync(command.Text, cancellationToken);
    return CurrentChannelState(channel);
  }

  /// <summary>
  /// 快速取字模式选择：仅目录内 ready 的本地轻量文字模式（base_runtime/
  /// operating_system）；用户已选的模式若恰好可用则优先。preparation_
  /// required/unavailable/advanced_component 一律不用于自动准备。
  /// </summary>
  private RecognitionModeOption? FindReadyLocalTextMode(out string? reason)
  {
    reason = null;
    RuntimeSelectionService? selection = settingsOwner.CurrentModel?.RecognitionSelection?.Catalog;
    if (selection?.SupportsRecognitionModes is not true)
    {
      reason = "textlayer.noCatalog";
      return null;
    }
    string? effective = WorkbenchSelectionOwner.EffectiveModeIdOrDefault(
      settingsOwner.CurrentModel?.RecognitionSelection, recognitionChannel.ViewModel?.TaskEngine, false);
    RecognitionModeOption? ort = selection.RecognitionModes.FirstOrDefault(mode =>
      mode.Id == effective && mode.Id == "paddle_text" && mode.Availability == "ready" &&
      mode.SupportedOptions.Contains("model_preset", StringComparer.Ordinal));
    if (ort is not null) return ort;
    RecognitionModeOption? preferred = null;
    RecognitionModeOption? fallback = null;
    bool anyTextMode = false;
    foreach (RecognitionModeOption mode in selection.RecognitionModes)
    {
      if (mode.Family != "text" || mode.PipelineId != "OCR")
      {
        continue;
      }
      anyTextMode = true;
      if (mode.Provisioning is not ("base_runtime" or "operating_system"))
      {
        continue;
      }
      if (mode.Availability != "ready")
      {
        continue;
      }
      if (recognitionChannel.ViewModel?.TaskEngine == mode.Id)
      {
        preferred ??= mode;
      }
      fallback ??= mode;
    }
    if (preferred is not null || fallback is not null)
    {
      return preferred ?? fallback;
    }
    reason = anyTextMode ? "textlayer.modeNotReady" : "textlayer.noLocalMode";
    return null;
  }

  private const int MaximumTextLayerLines = 2000;
  private const int MaximumTextLayerCharacters = 100_000;

  /// <summary>把 OCR text_blocks 投影为行级几何；越界/退化框整行丢弃。</summary>
  internal static IReadOnlyList<RecognitionTextLayerLine>? ProjectTextLayerLines(
    JsonElement[]? blocks, out string? error, out IReadOnlyList<RecognitionTextLayerLine> historyLines)
  {
    historyLines = [];
    error = null;
    if (blocks is null || blocks.Length == 0)
    {
      return null;
    }
    List<RecognitionTextLayerLine> lines = [];
    int characterCount = 0;
    foreach (JsonElement block in blocks)
    {
      if (lines.Count >= MaximumTextLayerLines)
      {
        error = "textlayer.tooLarge";
        return null;
      }
      if (block.ValueKind != JsonValueKind.Object ||
        !block.TryGetProperty("text", out JsonElement textElement) ||
        textElement.ValueKind != JsonValueKind.String)
      {
        continue;
      }
      string? text = textElement.GetString();
      if (string.IsNullOrWhiteSpace(text))
      {
        continue;
      }
      if (text.Length > MaximumTextLayerCharacters - characterCount)
      {
        error = "textlayer.tooLarge";
        return null;
      }
      if (!block.TryGetProperty("bbox", out JsonElement bboxElement) ||
        bboxElement.ValueKind != JsonValueKind.Array ||
        bboxElement.GetArrayLength() != 4)
      {
        continue;
      }
      double[] bbox = new double[4];
      bool valid = true;
      for (int index = 0; index < 4; index++)
      {
        JsonElement value = bboxElement[index];
        if (value.ValueKind != JsonValueKind.Number ||
          !value.TryGetDouble(out double coordinate) ||
          !double.IsFinite(coordinate))
        {
          valid = false;
          break;
        }
        bbox[index] = coordinate;
      }
      if (!valid ||
        bbox[0] < 0 || bbox[1] < 0 ||
        bbox[2] > 1000 || bbox[3] > 1000 ||
        bbox[0] >= bbox[2] || bbox[1] >= bbox[3])
      {
        continue;
      }
      int? order = null;
      if (block.TryGetProperty("order", out JsonElement orderElement) &&
        orderElement.ValueKind == JsonValueKind.Number &&
        orderElement.TryGetInt32(out int orderValue) &&
        orderValue >= 0)
      {
        order = orderValue;
      }
      double? score = block.TryGetProperty("score", out JsonElement confidence) &&
        confidence.ValueKind == JsonValueKind.Number && confidence.TryGetDouble(out double number) &&
        double.IsFinite(number) && number is >= 0 and <= 1 ? number : null;
      lines.Add(new RecognitionTextLayerLine(
        text, bbox[0], bbox[1], bbox[2], bbox[3], order, score));
      characterCount += text.Length;
    }
    if (lines.Count == 0) return null;
    bool ordered = lines.All(line => line.Order is not null);
    RecognitionTextLayerLine[] original = ordered
      ? [.. lines.OrderBy(line => line.Order).ThenBy(line => line.Y1).ThenBy(line => line.X1)]
      : [.. lines.OrderBy(line => line.Y1).ThenBy(line => line.X1)];
    // 历史首次落盘的摘要和搜索文本沿用原顺序。只对取字表面调整同排字段。
    historyLines = original;
    return ordered ? original : OrderTextRows(original);
  }

  private static RecognitionTextLayerLine[] OrderTextRows(RecognitionTextLayerLine[] original)
  {
    // 引擎未提供完整读序时，先按上沿找出可能同排的字段。与编号、金额
    // 同时起始的跨排框也要一起判断，不能任由它把本排拆成两组。
    RecognitionTextLayerLine[] result = [.. original];
    RecognitionTextLayerLine[]? above = null;
    for (int start = 0, end; start < result.Length; start = end)
    {
      double top = result[start].Y1;
      List<RecognitionTextLayerLine>? following = null;
      var parallel = above is null ? null : ParallelRow(result, start, above, out following);
      above = null;
      end = start + 1;
      double shortest = result[start].Y2 - top;
      if (parallel is not null)
      {
        end = start + parallel.Length;
        shortest = parallel.Min(line => line.Y2 - line.Y1);
      }
      else
      {
        for (; end < result.Length; end++)
        {
          var candidate = result[end];
          double height = candidate.Y2 - candidate.Y1;
          // 初选以当前排已知的行高为界。较晚出现的短框也可能跨到
          // 下一排，先交由下方的跨排判定，再决定能否横向重排。
          if (candidate.Y1 - top > shortest / 2) break;
          shortest = Math.Min(shortest, height);
        }
      }
      if (end - start < 2) continue;
      var row = parallel ?? result[start..end];
      // 上排只提供列位，不保证本排不存在跨行框。每一排都用剩余的行框
      // 核对，确认后才把顺序写回，避免前一排改变本排的跨行判断。
      var below = parallel is not null && following is { Count: > 0 }
        ? following.Concat(result.Skip(end + following.Count))
        : result.Skip(end);
      var boundary = NextRowBoundary(below, row);
      bool Spanning(RecognitionTextLayerLine line) =>
        line.Y2 >= boundary.Center && line.Y2 - line.Y1 > Math.Min(shortest, boundary.Height) &&
        !HasSeparateCellBelow(below, line, boundary, row, top);

      double bottom = row.Max(line => line.Y2);
      bool level = bottom - row.Min(line => line.Y2) <= shortest / 2 && bottom - top < shortest * 2;
      var fields = parallel ?? SeparateColumns(row);
      // 同一排可能有不同字号。遇到下沿明显不齐或碰到下一排的高框，
      // 先核对每列的实际行间距，再决定是否把某一格单独提到排首。
      bool paired = fields is not null && parallel is null && (!level || double.IsFinite(boundary.Center)) &&
        ParallelRow(result, end, fields, out _, verifyGaps: true) is not null;
      if (!paired && row.Any(Spanning))
      {
        if (parallel is not null)
        {
          // 放弃沿用列位，从未改写的原始顺序重新分离高框。
          end = start;
          continue;
        }
        // 跨行字段独立于各行，放在该组之前。保留它们之间的原始顺序。
        int offset = start;
        foreach (var field in row)
          if (Spanning(field)) result[offset++] = field;
        end = offset;
        foreach (var field in row)
          if (!Spanning(field)) result[offset++] = field;
        continue;
      }

      above = paired || level || parallel is not null ? fields : null;
      above?.CopyTo(result, start);
      if (parallel is not null) following?.CopyTo(result, end);
    }
    return result;
  }

  private static bool SameColumn(RecognitionTextLayerLine left, RecognitionTextLayerLine right) =>
    Math.Min(left.X2, right.X2) - Math.Max(left.X1, right.X1) >=
      Math.Min(left.X2 - left.X1, right.X2 - right.X1) / 2;

  private static RecognitionTextLayerLine[]? SeparateColumns(RecognitionTextLayerLine[] row)
  {
    var fields = row.OrderBy(field => field.X1).ToArray();
    for (int i = 1; i < fields.Length; i++)
      if (SameColumn(fields[i - 1], fields[i])) return null;
    return fields;
  }

  // 斜拍时，小字下排两端的高度差可能超过半行。按上一排的列位各取
  // 一格，核对行距再沿用其方向。缺格、跨排或无法定位新栏时保守回退。
  private static RecognitionTextLayerLine[]? ParallelRow(RecognitionTextLayerLine[] lines, int start,
    RecognitionTextLayerLine[] above, out List<RecognitionTextLayerLine>? following,
    bool verifyGaps = false)
  {
    following = null;
    if (start + above.Length > lines.Length) return null;
    var row = new RecognitionTextLayerLine[above.Length];
    double top = lines[start].Y1;
    double bottom = lines[start].Y2;
    double height = bottom - top;
    List<RecognitionTextLayerLine>? extra = null;
    double first = double.PositiveInfinity, last = double.NegativeInfinity;
    double near = double.PositiveInfinity, far = double.NegativeInfinity;
    for (int i = start; i < lines.Length && lines[i].Y1 < bottom; i++)
    {
      var field = lines[i];
      int column = Array.FindIndex(above, upper => SameColumn(upper, field));
      if (column < 0)
      {
        // 已凑齐与上排对齐的一整排，且新栏已在这排上沿半行以外。
        // 后续小计不属于本排，也不应妨碍两端金额与编号配对。
        if (field.Y1 - top > height / 2 && row.All(cell => cell is not null && field.Y1 > cell.Y1)) break;
        if (field.X1 <= above[0].X1 || field.X1 >= above[^1].X1) return null;
        (extra ??= []).Add(field);
        continue;
      }
      if (row[column] is { } previous)
      {
        // 紧排时，下一排左端可能早于本排右端。只留下同列上下分明的
        // 后续格，保持它们之间的原始顺序，不能吞掉第三栏。
        if (!SameColumn(previous, field) || !SeparateRows(previous, field)) return null;
        (following ??= []).Add(field);
        continue;
      }
      var upper = above[column];
      if (!SeparateRows(upper, field)) return null;
      row[column] = field;
      height = Math.Min(height, field.Y2 - field.Y1);
      bottom = Math.Min(bottom, field.Y2);
      // 不同字号的相邻格上沿未必等距，但实际行间空隙可以一致。
      double spacing = field.Y1 - upper.Y1;
      first = Math.Min(first, spacing);
      last = Math.Max(last, spacing);
      double gap = field.Y1 - upper.Y2;
      near = Math.Min(near, gap);
      far = Math.Max(far, gap);
    }
    if (row.Any(field => field is null)) return null;
    double spread = Math.Min(last - first, far - near);
    double shared = bottom - row.Max(cell => cell.Y1);
    if (spread > height / 2 ||
        (spread >= shared && row.Any(field => field.Y2 - field.Y1 - height > height / 2))) return null;
    for (int i = 1; i < row.Length; i++)
      if (SameColumn(row[i - 1], row[i])) return null;
    if (verifyGaps)
    {
      // 行间距的变化量必须小于下排实际共用的高度，否则更靠下的一格
      // 可能是合并栏之后的小计，不能把它算进原本空缺的这一排。
      if (extra is not null || far - near >= shared) return null;
      if (shared < height / 2 && FollowsNextRow(lines, start, row, top, height)) return null;
      return row;
    }
    if (extra is not null)
    {
      // 跨行标题结束后，中间可以重新有一格。其上沿必须位于已经确认的
      // 两端之间，且字号、列位也与它们兼容。
      double min = row.Min(cell => cell.Y1), max = row.Max(cell => cell.Y1);
      if (extra.Any(cell => cell.Y1 < min || cell.Y1 > max ||
          Math.Abs(cell.Y2 - cell.Y1 - height) > height / 2)) return null;
      var complete = SeparateColumns([.. row, .. extra]);
      if (complete is null) return null;
      row = complete;
    }
    if (row.Max(field => field.Y1) - top >= height / 2)
    {
      // 留白拖选也要遵守同一次判断。只为不能靠半行交叠判定的斜排
      // 附加当批位置，保留引擎 Order 与历史原值。
      for (int i = 0; i < row.Length; i++) row[i] = row[i] with { ParallelRow = start };
    }
    return row;
  }

  // 高框下的第一格可能是再下一排的小计，也可能只是同排另一端的细字。
  // 仅在两列轻微交叠时，沿各自的列向下核对。若它和下一排行框对齐且
  // 直到最后都少了一格，不能用小计补齐上排。完整斜排仍按原列位配对。
  private static bool FollowsNextRow(RecognitionTextLayerLine[] lines, int start,
    RecognitionTextLayerLine[] row, double top, double height)
  {
    RecognitionTextLayerLine? Next(RecognitionTextLayerLine cell, ref int index)
    {
      while (index < lines.Length && lines[index].Y1 < cell.Y2 + height)
      {
        var field = lines[index++];
        if (SameColumn(cell, field) && SeparateRows(cell, field)) return field;
      }
      return null;
    }

    foreach (var late in row)
    {
      if (late.Y1 - top <= height / 2) continue;
      foreach (var early in row)
      {
        if (!SeparateRows(early, late)) continue;
        int left = start, right = start;
        var cell = late;
        var other = early;
        while (Next(other, ref left) is { } next &&
            !SeparateRows(next, cell) && !SeparateRows(cell, next))
        {
          if (Next(cell, ref right) is not { } below) return true;
          // 与上一组同样，只有轻微交叠时要验证两列仍按同样的步长延伸。
          // 只在边缘相擦、字号却突变的独立合计不能补齐上面的空缺。
          double overlap = Math.Min(next.Y2, below.Y2) - Math.Max(next.Y1, below.Y1);
          if (Math.Abs(next.Y1 - other.Y1 - (below.Y1 - cell.Y1)) >= overlap ||
              Math.Abs(next.Y2 - other.Y2 - (below.Y2 - cell.Y2)) >= overlap) return true;
          other = next;
          cell = below;
        }
      }
    }
    return false;
  }

  private static bool SeparateRows(RecognitionTextLayerLine upper, RecognitionTextLayerLine lower) =>
    upper.Y2 - lower.Y1 < Math.Min(upper.Y2 - upper.Y1, lower.Y2 - lower.Y1) / 2;

  // 照片中两列可能一起倾斜。金额抵达下一排编号的中线，但若同列的
  // 下一格与它上下分明，则不能把它当成跨排标题移到本排编号之前。
  private static bool HasSeparateCellBelow(IEnumerable<RecognitionTextLayerLine> lines,
    RecognitionTextLayerLine field, (double Center, double Height) nextRow,
    RecognitionTextLayerLine[] row, double top)
  {
    // 对中间栏，取左右紧邻列各自第一格的实际中心。若这一格的下沿
    // 已覆盖两侧下排中心，则不能用更晚的一行支持本排倾斜。
    double offset = field.Y1 - top;
    if (offset > 0 && row.Length >= 3)
    {
      RecognitionTextLayerLine? left = null, right = null;
      foreach (var n in row)
      {
        if (SameColumn(n, field)) continue;
        if (n.X1 < field.X1 && (left is null || n.X1 > left.X1)) left = n;
        if (n.X1 > field.X1 && (right is null || n.X1 < right.X1)) right = n;
      }
      if (left is not null && right is not null)
      {
        double CenterBelow(RecognitionTextLayerLine above)
        {
          foreach (var n in lines)
          {
            if (n.Y1 >= nextRow.Center + nextRow.Height / 2) break;
            if (SameColumn(above, n) && SeparateRows(above, n)) return (n.Y1 + n.Y2) / 2;
          }
          return nextRow.Center;
        }
        double last = Math.Max(CenterBelow(left), CenterBelow(right));
        offset = field.Y2 >= last ? 0 : Math.Min(offset, last - nextRow.Center);
      }
    }
    foreach (var next in lines)
    {
      // 字号不同时，下一格不一定覆盖按上沿差推算的单个点。核对实际
      // 下排中线到斜排预期中线之间的区间，并仍要求同列上下分明。
      // 已越过下排行框的同列文字属于更后面的行，不能参与本排判断。
      if (next.Y1 >= nextRow.Center + nextRow.Height / 2 || next.Y1 > nextRow.Center + offset) break;
      if (next.Y2 < nextRow.Center || !SeparateRows(field, next)) continue;
      if (SameColumn(next, field)) return true;
    }
    return false;
  }

  // 若本排有字段和下排纵向分明，覆盖下排中心的高框不参与横排排序。
  // 与两排中的较小字号比较。等高的斜排不因此切开，小字号下排也不被穿插。
  private static (double Center, double Height) NextRowBoundary(IEnumerable<RecognitionTextLayerLine> remaining,
    RecognitionTextLayerLine[] row)
  {
    double bottom = row.Max(line => line.Y2);
    double boundary = double.PositiveInfinity;
    double height = double.PositiveInfinity;
    foreach (var next in remaining)
    {
      if (next.Y1 >= bottom) break;
      double center = (next.Y1 + next.Y2) / 2;
      if (center > bottom || center >= boundary) continue;
      foreach (var field in row)
      {
        if (!SeparateRows(field, next)) continue;
        boundary = center;
        height = next.Y2 - next.Y1;
        break;
      }
    }
    return (boundary, height);
  }

  private void ClearScreenshotSession(ImageSessionChannel channel, bool notifyDetached = true)
  {
    // 会话被关闭/替换：导入暂存与会话资产随会话整体回收，不残留 owned 文件。
    ReleaseChannelImports(ImportStateFor(channel));
    if (ReferenceEquals(channel, recognitionChannel)) ClearResultActions();
    if (notifyDetached && channel.SessionId is { } id)
      ScreenshotSessionDetached?.Invoke(id, channel.Revision);
    if (channel.SessionInput is { } input)
      resources.ReleaseResource(input);
    if (channel.SessionResult is { } result) resources.ReleaseResource(result);
    if (channel.SessionStructuredResult is { } structured) resources.ReleaseResource(structured);
    channel.SessionStructuredResult = null;
    channel.SessionId = null;
    channel.HistoryCaptureKey = null;
    channel.Revision = 0;
    channel.TextSelectionRequested = false;
    channel.SceneEditing = false;
    channel.SessionInput = null;
    channel.SessionResult = null;
    channel.ExcludeBoxes = [];
  }

  private void ReleaseRecognitionSession()
  {
    ClearScreenshotSession(recognitionChannel);
    InvalidateScreenshotTextLayer(recognitionChannel);
    AdoptInputReference(null, null);
    AdoptPlainText(null, null);
  }

  private bool ReadingObjects => (recognitionChannel.SessionId is not null || resultActions is not null) &&
    recognitionImport.ActiveRequestId is not null &&
    recognitionImport.SessionGeneration == Volatile.Read(ref recognitionChannel.Generation);

  // 选图或粘贴未决时取消的是读取，否则正在导入的对象优先于后台识别。
  private bool ImportOwnsProgress => ReadingObjects && PendingRead is null;

  private RecognitionWorkbenchState ImportProgress() =>
    recognitionImport.ActiveCancellation?.IsCancellationRequested == true
      ? ScreenshotCaptureState(true, "recognition.cancelling") with { StatusMessage = "正在取消导入…" }
      : ScreenshotCaptureState(true, "recognition.running") with { StatusMessage = "正在导入图片或文字…" };

  private RecognitionWorkbenchState? ActiveRecognitionState(bool includeImport = true)
  {
    var read = CurrentRead;
    // 对象导入也在读取图片。文字层可以先返回，但不能让尚未导入的画布可识别。
    if (includeImport && ImportOwnsProgress) return ImportProgress();
    if (read is { Outcome: { } finished, NoticeDismissed: false })
      return PreservedInputState(finished.Code, finished.Message);
    if (recognitionChannel.RecognitionDemand is not { } demand) return null;
    if (read is null && !ReferenceEquals(loadingInputCatalog, demand) &&
      recognitionChannel.ViewModel?.IsBusy is not true) return null;
    if (demand.IsCancellationRequested) return CancellingRecognitionState();
    var running = ScreenshotCaptureState(true, "recognition.running");
    return read is null ? running : running with { StatusMessage = "正在读取新图片…" };
  }

  // 推理结束后，保存历史或补载目录仍可能让出执行权。投影由两个
  // 入口共享，只复用原任务结论，进度、校正与资源引用须取当前值。
  private RecognitionWorkbenchState CompletionAfterResultPublication(RecognitionWorkbenchState completed) =>
    ActiveRecognitionState() ?? ScreenshotCaptureState(completed.IsBusy, completed.StatusCode);

  private RecognitionWorkbenchState? StartRecognition(
    Func<RecognitionViewModel, CancellationToken, Action?, Task> action,
    CancellationToken cancellationToken)
  {
    _ = RecognitionVm;
    // 选图、剪贴板与拖入都可能没有可用的新输入。保留已有结果及编辑会话，
    // 直到读到新图才撤销旧资源。尚未识别的截图会话仍按原约定立即退出。
    long generation = AdvanceImageGeneration(recognitionChannel);
    bool keepResult = resultActions is not null && RecognitionVm.Result is { } response &&
      (recognitionChannel.SessionId is not null
        ? recognitionChannel.SessionResult is not null
        : latestPlainText is not null && ReferenceEquals(latestPlainTextSource, response));
    if (!keepResult) ReleaseRecognitionSession();
    var demand = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operations.Token);
    recognitionChannel.RecognitionDemand = demand;
    readingReplacement = keepResult ? new ReplacementRead(generation) : null;
    loadingInputCatalog = demand;
    return operations.Start(
      ActiveRecognitionState() ?? RecognitionState(true, "recognition.running"),
      () => CompleteRecognitionAsync(action, generation, demand));
  }

  internal RecognitionWorkbenchState RecognitionState(
    bool isBusy,
    string statusCode,
    WorkbenchResourceReference? input = null,
    WorkbenchResourceReference? result = null,
    WorkbenchResourceReference? structured = null)
  {
    SynchronizeRecognitionMode();
    return new(
      isBusy,
      statusCode,
      input,
      result,
      selectionPolicy.RecognitionEngines(selectionPolicy.TaskModelPreset),
      recognitionChannel.ViewModel?.TaskEngine,
      CurrentScreenshotSession(recognitionChannel),
      StructuredResult: structured,
      ResultImage: result is null ? null : resultImage,
      Import: Volatile.Read(ref recognitionImport.PendingDescriptor),
      RecognitionModes: BuildEditorModeEntries(),
      StatusMessage: RecognitionStatusMessage(statusCode),
      CanEditTableCells: CanEditTableCells,
      CanEditTableRanges: CanEditTableRanges,
      CanExportNumericTables: CanExportNumericTables,
      ResultEditOrigin: resultEditOrigin,
      ImportError: recognitionImportError,
      ExportWarning: exportWarning);
  }

  private async Task CompleteRecognitionAsync(
    Func<RecognitionViewModel, CancellationToken, Action?, Task> action,
    long generation,
    CancellationTokenSource demand)
  {
    CancellationToken cancellationToken = demand.Token;
    void PublishTerminal(RecognitionWorkbenchState state)
    {
      if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
      if (PendingRead is { } read)
      {
        // 读取期间仍可校正。按最后一次成功提交的结果回显，不创建新的编辑会话。
        if (cancellationToken.IsCancellationRequested)
          state = new RecognitionWorkbenchState(false, "recognition.cancelled");
        read.Outcome = (state.StatusCode, state.StatusMessage);
        state = ReadingObjects ? ImportProgress() : PreservedInputState(state.StatusCode, state.StatusMessage);
      }
      else if (recognitionChannel.SessionResult is not null)
      {
        state = CompletionAfterResultPublication(state);
      }
      if (ReferenceEquals(recognitionChannel.RecognitionDemand, demand))
        recognitionChannel.RecognitionDemand = null;
      operations.PublishTerminal(state);
    }

    void AcceptInput()
    {
      if (generation != Volatile.Read(ref recognitionChannel.Generation)) return;
      readingReplacement = null;
      ReleaseRecognitionSession();
      operations.Publish(RecognitionState(true, "recognition.running"));
    }

    try
    {
      // 首次读取目录时 ViewModel 还没进入忙态。拖入被拒绝也不能提前
      // 结束选图进度，旧读取退出时不撤销下一次请求的标记。
      bool deferredSelection;
      try { deferredSelection = !await selectionPolicy.EnsureSelectionLoadedAsync(cancellationToken); }
      finally { Interlocked.CompareExchange(ref loadingInputCatalog, null, demand); }
      cancellationToken.ThrowIfCancellationRequested();
      SynchronizeRecognitionMode(requireUsable: true);
      RecognitionWorkbenchState state =
        await RunRecognitionAsync(vm => action(vm, cancellationToken, PendingRead is null ? null : AcceptInput),
          generation, cancellationToken);
      // 普通识别输入（选图/粘贴/拖放）完成后建立 recognition 自身编辑
      // 会话：编辑器获得 sessionId/修订合同，去水印/旋转/屏蔽等后处理
      // 之后可显式识别当前图；不改变“选图即识别”的既有自动语义。
      // 代际在 adoption 内部先行校验：结果发布 await 期间被取消/新输入
      // 取代时不建会话、不覆盖新状态。
      if (PendingRead is null) state = AdoptSessionForRecognitionInput(state, generation);
      if (deferredSelection && !cancellationToken.IsCancellationRequested)
      {
        // The run started before the Supervisor attached; its submit already
        // waited for readiness, so the authoritative catalog can load now and
        // the completion state carries the engine list.
        try
        {
          await selectionPolicy.EnsureSelectionLoadedAsync(cancellationToken);
          state = state with { Engines = selectionPolicy.RecognitionEngines(selectionPolicy.TaskModelPreset) };
        }
        catch (OperationCanceledException)
        {
          throw;
        }
        catch (Exception)
        {
          // 本次识别已完成；目录补载失败只影响引擎列表，不推翻结果。
        }
      }
      PublishTerminal(state);
    }
    catch (OperationCanceledException)
    {
      PublishTerminal(new RecognitionWorkbenchState(false, "recognition.cancelled"));
    }
    catch (RecognitionModeUnavailableException error)
    {
      // 严格模式合同：模式不可用时保留引擎目录与用户选择，指向环境修复。
      AppLog.Warn($"Recognition mode override refused: {error.Message}");
      PublishTerminal(ModeUnavailableRecognitionState(error.IsRetired, error.ReasonCode, error.Message));
    }
    catch (RuntimeSelectionException error)
    {
      AppLog.Warn($"Recognition mode selection refused: {error.Message}");
      PublishTerminal(ModeUnavailableRecognitionState(error.Kind == RuntimeSelectionErrorKind.RecognitionModeRetired, error.ReasonCode));
    }
    catch (Exception error)
    {
      AppLog.Error("Recognition workbench operation failed", error);
      PublishTerminal(new RecognitionWorkbenchState(false, "recognition.failed"));
    }
    finally
    {
      if (ReferenceEquals(recognitionChannel.RecognitionDemand, demand))
        recognitionChannel.RecognitionDemand = null;
      demand.Dispose();
    }
  }

  private async Task<(WorkbenchResourceReference? Result, WorkbenchResourceReference? Structured,
    WorkbenchResourceReference? Image)> PublishRecognitionResultAsync(
    RecognitionViewModel viewModel, RecognizeResponse? response, RecognitionInput? source,
    CancellationToken cancellationToken)
  {
    WorkbenchResourceReference? result = null, structured = null, image = null;
    try
    {
      if (response is null) return (null, null, null);
      cancellationToken.ThrowIfCancellationRequested();
      // 权威资源复用：同一响应/输入未变化时不重复发布/重编码。
      result = latestPlainText is not null && ReferenceEquals(latestPlainTextSource, response)
        ? latestPlainText
        : resources.LeasePreviewText(response.Text);
      structured = latestStructuredResult is not null && ReferenceEquals(latestStructuredResponse, response)
        ? latestStructuredResult
        : await resources.PublishStructuredResultAsync(response, viewModel.FetchResultAssetAsync, cancellationToken, deferImages: true);
      image = resultImage is not null && ReferenceEquals(resultImageResponse, response) &&
        ReferenceEquals(resultImageInput, source)
          ? resultImage
          : LeaseReferenceImage(response, source, viewModel.FetchResultAssetAsync);
      return (result, structured, image);
    }
    catch
    {
      ReleaseIfFresh(result);
      ReleaseIfFresh(structured);
      ReleaseIfFresh(image);
      throw;
    }
  }

  /// <summary>
  /// 参考图决策：优先 payload reference_image（Runtime 预处理图，与行框
  /// bbox 同一像素空间；经既有 job/item 授权资产通道拉取后原样发布，不
  /// 二次归一/猜旋转；显式 unavailable 或拉取失败不回退原图，保留文本）。
  /// 字段缺省时仅 preproc_angle 为 0/null 且 lines 投影含有效行框才用
  /// EXIF 规范化原图；content_list（表格/公式/MinerU）与无框结果不发布。
  /// </summary>
  private WorkbenchResourceReference? LeaseReferenceImage(
    RecognizeResponse response,
    RecognitionInput? source,
    Func<string, string, string, CancellationToken, Task<byte[]>> fetchAsset)
  {
    // 门控：无有效行框投影（content_list/表格/MinerU/无框纯文本）不发布
    // 任何参考图，显式资产也不例。
    if (!HasProjectableLineBBox(response)) return null;
    if (response.ReferenceImage is { } reference)
    {
      // 字段存在但 null/畸形：不发布也不回退原图（去畸变可 angle0）。
      if (reference.ValueKind is not JsonValueKind.Object) return null;
      if (reference.TryGetProperty("available", out JsonElement availability) &&
        availability.ValueKind is JsonValueKind.False)
        return null;
      if (reference.TryGetProperty("job_id", out JsonElement job) && job.ValueKind == JsonValueKind.String &&
        reference.TryGetProperty("item_id", out JsonElement item) && item.ValueKind == JsonValueKind.String &&
        reference.TryGetProperty("asset_id", out JsonElement identity) && identity.ValueKind == JsonValueKind.String)
      {
        string mediaType = reference.TryGetProperty("media_type", out JsonElement media) &&
          media.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(media.GetString())
            ? media.GetString()! : "image/png";
        return resources.LeasePreviewImage(
          token => fetchAsset(job.GetString()!, item.GetString()!, identity.GetString()!, token),
          mediaType);
      }
      return null;
    }
    if (source is null || response.PreprocAngle is not (null or 0)) return null;
    // 参考图统一重编码为无方向 PNG，与引擎存储像素坐标系一致；失败不发布。
    return resources.LeasePreviewImage(async token =>
      (await WorkbenchResultReferenceImage.NormalizeAsync(source.Data, token))?.Data ??
        throw new IOException("结果参考图不可解码。"),
      "image/png", fromRuntime: false);
  }

  /// <summary>结构化 lines 投影（与前端同源 RecognitionLinesBlock.Build）含有效行框才可投影。</summary>
  private static bool HasProjectableLineBBox(RecognizeResponse response) =>
    response.ContentBlocks is not { Length: > 0 } &&
    RecognitionLinesBlock.Build(response.RawBlocks ?? Array.Empty<JsonElement>()) is { Count: > 0 } lines &&
    lines.Any(line => line is System.Text.Json.Nodes.JsonObject lineObject && lineObject.ContainsKey("bbox"));

  // 成功读取输入时 AcceptInput 已撤销旧会话。未接纳新图时不重发资源，
  // 保留当前修订和撤销来源，避免将过期的引用重新登记成有效资源。
  private RecognitionWorkbenchState PreservedInputState(string statusCode, string? statusMessage)
  {
    var current = ScreenshotCaptureState(false, statusCode);
    return current with
    {
      StatusMessage = statusMessage ?? statusCode switch
      {
        "recognition.cancelled" => "已取消选择，仍显示原图和识别结果。",
        "recognition.failed" => "未能读取新图片，仍显示原图和识别结果。请检查图片或剪贴板后重试。",
        _ => current.StatusMessage,
      },
    };
  }

  /// <summary>
  /// 在 recognition 通道上执行一次识别并发布终态投影。结果资源发布的
  /// await 窗口后先核对调用者代际：过期则释放本次 input/result/structured
  /// 资源，不改共享 resultActions/通道状态；未过期才收编共享字段。
  /// </summary>
  private async Task<RecognitionWorkbenchState> RunRecognitionAsync(
    Func<RecognitionViewModel, Task> action,
    long generation,
    CancellationToken cancellationToken)
  {
    RecognitionViewModel viewModel = RecognitionVm;
    await WithModelProgressAsync(viewModel, generation, cancellationToken, () => action(viewModel));
    if (generation != Volatile.Read(ref recognitionChannel.Generation))
      return RecognitionState(viewModel.IsBusy, RecognitionStatusCode(viewModel));
    if (PendingRead is not null) return new RecognitionWorkbenchState(false, RecognitionStatusCode(viewModel));
    if (viewModel.JobOwnershipIssue is not null || viewModel.TerminalState == JobState.Cancelled)
    {
      ClearResultActions();
      return RecognitionState(false, RecognitionStatusCode(viewModel));
    }
    // Recognition is already settled. The run token only governs the RPCs.
    if (cancellationToken.IsCancellationRequested) cancellationToken = operations.Token;
    RecognizeResponse? response = viewModel.Result;
    RecognitionInput? source = viewModel.ResultInput;
    WorkbenchResourceReference? input = null;
    bool inputReused = false;
    if (viewModel.CurrentInput is not null)
      (input, inputReused) = await PublishInputAsync(viewModel.CurrentInput, cancellationToken);
    WorkbenchResourceReference? result, structured, image;
    try
    {
      (result, structured, image) = await PublishRecognitionResultAsync(viewModel, response, source, cancellationToken);
    }
    catch
    {
      if (input is not null && !inputReused) resources.ReleaseResource(input);
      throw;
    }
    bool CurrentResult() => generation == Volatile.Read(ref recognitionChannel.Generation) &&
      ReferenceEquals(response, viewModel.Result);
    // 推理时从空画布开始的拖入不能转交给新结果，包括不建立编辑会话的截图直接识别。
    // 撤回导入时可能同步运行取消回调，交接前须重新确认结果仍归本次请求所有。
    if (response is not null && recognitionChannel.SessionId is null && CurrentResult())
      ReleaseChannelImports(recognitionImport);
    if (!CurrentResult())
    {
      // 本次运行已被取代（取消/新输入/新交接）：仅回收本次新发布候选，
      // 复用命中的权威资源与共享字段不被撤销。
      if (input is not null && !inputReused) resources.ReleaseResource(input);
      ReleaseIfFresh(result);
      ReleaseIfFresh(structured);
      ReleaseIfFresh(image);
      return RecognitionState(
        viewModel.IsBusy,
        RecognitionStatusCode(viewModel));
    }
    SetResultImage(image, response, source);
    SetStructuredResult(structured, response);
    AdoptPlainText(result, response);
    if (input is not null && !inputReused) AdoptInputReference(input, viewModel.CurrentInput);
    if (response is not null)
    {
      resultActions = viewModel.CreateResultActions(
        resultActionPlatform);
    }
    return RecognitionState(
      viewModel.IsBusy,
      RecognitionStatusCode(viewModel),
      input,
      result,
      structured: structured);
  }

  /// <summary>
  /// 为普通识别输入建立 recognition 自身编辑会话：输入/结果资源直接收编
  /// 为会话基准（不重发布 URL，编辑器历史稳定），修订/关闭/显式识别沿用
  /// 既有会话命令。仅在真实完成（有结果）且代际未变（结果发布 await 期间
  /// 未被取消/新输入取代）时建立：失败/取消终态保持既有无会话可见性合同，
  /// 迟到的旧回调不得覆盖新输入状态；无输入或已有会话时不建。交接调用
  // 可随快照携带命令时刻冻结的排除框（不异步重读可变通道状态）。
  /// </summary>
  private RecognitionWorkbenchState AdoptSessionForRecognitionInput(
    RecognitionWorkbenchState state,
    long generation,
    IReadOnlyList<WorkbenchExclusionBox>? excludeBoxes = null)
  {
    if (state.Result is null ||
      generation != Volatile.Read(ref recognitionChannel.Generation) ||
      recognitionChannel.SessionId is not null ||
      recognitionChannel.ViewModel?.CurrentInput is null)
    {
      return state;
    }
    recognitionChannel.SessionId = Guid.NewGuid();
    recognitionChannel.Revision = 0;
    recognitionChannel.TextSelectionRequested = false;
    recognitionChannel.SceneEditing = false;
    recognitionChannel.SessionInput = state.Input;
    recognitionChannel.SessionResult = state.Result;
    recognitionChannel.SessionStructuredResult = state.StructuredResult;
    recognitionChannel.ExcludeBoxes = excludeBoxes ?? [];
    // 会话收编后 input/result/structured 生命周期归通道；非会话缓存让位
    //（不重复回收，通道自身路径负责释放）。
    latestInput = null;
    latestInputSource = null;
    latestPlainText = null;
    latestPlainTextSource = null;
    SetStructuredResult(state.StructuredResult);
    return SessionRecognitionState(state.IsBusy, state.StatusCode);
  }

  private RecognitionWorkbenchState CancellingRecognitionState()
  {
    var cancelling = ScreenshotCaptureState(true, "recognition.cancelling");
    return PendingRead is null ? cancelling : cancelling with { StatusMessage = "正在取消读取…" };
  }

  private RecognitionWorkbenchState? CancelRecognition()
  {
    RecognitionViewModel viewModel = RecognitionVm;
    CancellationTokenSource? demand = recognitionChannel.RecognitionDemand ?? recognitionChannel.CaptureDemand;
    lock (recognitionImport)
    {
      if (ImportOwnsProgress && recognitionImport.ActiveCancellation is { } import)
      {
        if (!import.IsCancellationRequested)
        {
          operations.Publish(ScreenshotCaptureState(true, "recognition.cancelling") with
          {
            StatusMessage = "正在取消导入…",
          });
          import.Cancel();
        }
        return null;
      }
    }
    if (demand is null && !viewModel.IsBusy)
    {
      if (viewModel.JobOwnershipIssue is not null) return CurrentRecognitionState();
      AdvanceImageGeneration(recognitionChannel);
      viewModel.InvalidateResult();
      DiscardRecognitionResult();
      return ScreenshotCaptureState(false, "recognition.cancelled");
    }
    if (demand?.IsCancellationRequested == true) return null;
    // Publish before signaling the owned operation. Its terminal event can arrive
    // synchronously, so a later command echo would be able to overwrite it.
    operations.Publish(CancellingRecognitionState());
    if (demand is not null) demand.Cancel();
    else viewModel.Cancel();
    return null;
  }

  private async Task<RecognitionWorkbenchState?> CopyRecognitionAsync(
    CopyRecognitionResultCommand command,
    CancellationToken cancellationToken)
  {
    ResultActions actions = resultActions ??
      throw new InvalidOperationException("No recognition result is available.");
    BeginResultAction();
    ResultCopyFormat format = command.Format switch
    {
      "rich" => ResultCopyFormat.Rich,
      "markdown" => ResultCopyFormat.Markdown,
      _ => ResultCopyFormat.Plain,
    };
    await actions.CopyAsync(format, cancellationToken);
    if (!ReferenceEquals(resultActions, actions)) return null;
    return await CurrentRecognitionStateAsync("recognition.copied", cancellationToken);
  }

  /// <summary>
  /// 结构化区块的原生剪贴板复制：Web 只提交宿主发布过的 opaque 资源 URI、
  /// 区块序号与格式；宿主重读权威文件构建 TSV/HTML/LaTeX 负载并经平台
  /// 剪贴板写入（含 busy 重试）。未知资源/越界序号/类型不符一律拒绝，
  /// 不把任意网页文本写入系统剪贴板。
  /// </summary>
  private async Task<RecognitionWorkbenchState?> CopyStructuredResultAsync(
    CopyStructuredResultCommand command,
    CancellationToken cancellationToken)
  {
    if (!resources.TryGetStructuredFile(command.ResourceUri, out string? path) ||
      !File.Exists(path))
    {
      throw new InvalidOperationException(
        "The structured result resource is no longer available.");
    }
    await using WorkbenchResourceResponse resource = await resourceBroker.OpenAsync(
      new Uri(command.ResourceUri), cancellationToken);
    JsonDocument document;
    try
    {
      document = await JsonDocument.ParseAsync(resource.Content, cancellationToken: cancellationToken);
    }
    catch (Exception error) when (error is JsonException or ArgumentException)
    {
      throw new InvalidOperationException(
        "The structured result resource is no longer readable.",
        error);
    }
    using (document)
    {
      JsonElement root = document.RootElement;
      if (root.ValueKind != JsonValueKind.Array ||
        command.BlockIndex >= root.GetArrayLength())
      {
        throw new InvalidOperationException("The structured block is no longer available.");
      }
      JsonElement block = root[command.BlockIndex];
      if (command.Format == "table")
      {
        if (!StructuredResultClipboard.TryBuildTable(block, out string? tsv, out string? html))
        {
          throw new InvalidOperationException("The structured block is not a valid table.");
        }
        await structuredClipboard.WriteTableAsync(tsv!, html!, cancellationToken);
      }
      else if (!StructuredResultClipboard.TryGetFormulaText(block, out string? latex) ||
        string.IsNullOrWhiteSpace(latex))
      {
        throw new InvalidOperationException("The structured block is not a valid formula.");
      }
      else
      {
        await structuredClipboard.WriteTextAsync(latex!, cancellationToken);
      }
    }
    return null;
  }

  /// <summary>读取宿主发布的结构化资源并解析为 JSON；缺失/不可解析一律拒绝。</summary>
  private async Task<JsonDocument> OpenStructuredDocumentAsync(
    string resourceUri,
    CancellationToken cancellationToken)
  {
    if (!resources.TryGetStructuredFile(resourceUri, out string? path) ||
      !File.Exists(path))
    {
      throw new InvalidOperationException(
        "The structured result resource is no longer available.");
    }
    await using WorkbenchResourceResponse resource = await resourceBroker.OpenAsync(
      new Uri(resourceUri), cancellationToken);
    try
    {
      return await JsonDocument.ParseAsync(resource.Content, cancellationToken: cancellationToken);
    }
    catch (Exception error) when (error is JsonException or ArgumentException)
    {
      throw new InvalidOperationException(
        "The structured result resource is no longer readable.",
        error);
    }
  }

  /// <summary>
  /// 按模式复制纯文本行结果：宿主重读权威结构化资源里的预计算 modes 文本
  /// 写入平台剪贴板（raw = Runtime raw_text 原样）；资源必须是当前结果
  /// 发布的结构化资源（新结果/编辑后旧 URI 即过期，fail closed）。
  /// </summary>
  private async Task<RecognitionWorkbenchState?> CopyRecognitionLinesAsync(
    CopyRecognitionLinesCommand command,
    CancellationToken cancellationToken)
  {
    EnsureCurrentStructuredResource(command.ResourceUri);
    using JsonDocument document = await OpenStructuredDocumentAsync(
      command.ResourceUri, cancellationToken);
    EnsureCurrentStructuredResource(command.ResourceUri);
    JsonElement root = document.RootElement;
    if (root.ValueKind != JsonValueKind.Array)
    {
      throw new InvalidOperationException(
        "The structured result resource is no longer available.");
    }
    foreach (JsonElement block in root.EnumerateArray())
    {
      if (block.ValueKind != JsonValueKind.Object ||
        !block.TryGetProperty("type", out JsonElement type) ||
        type.ValueKind != JsonValueKind.String ||
        type.GetString() != "lines" ||
        !block.TryGetProperty("modes", out JsonElement modes) ||
        modes.ValueKind != JsonValueKind.Object ||
        !modes.TryGetProperty(command.Mode, out JsonElement modeText) ||
        modeText.ValueKind != JsonValueKind.String)
      {
        continue;
      }
      string text = modeText.GetString()!;
      // 模式存在即写入（含合法空字符串）；仅缺失模式才拒绝。
      await structuredClipboard.WriteTextAsync(text, cancellationToken);
      return null;
    }
    throw new InvalidOperationException(
      "The structured result does not contain copyable lines.");
  }

  private async Task<RecognitionWorkbenchState?> CopyMatchingLinesAsync(
    CopyMatchingRecognitionLinesCommand command,
    CancellationToken cancellationToken)
  {
    EnsureCurrentStructuredResource(command.ResourceUri);
    using JsonDocument document = await OpenStructuredDocumentAsync(
      command.ResourceUri, cancellationToken);
    string text = RecognitionLinesBlock.MatchingText(document.RootElement, command.LineIndexes)
      ?? throw new InvalidOperationException("The matching lines are no longer available.");
    await structuredClipboard.WriteCurrentTextAsync(
      text, () => EnsureCurrentStructuredResource(command.ResourceUri), cancellationToken);
    return null;
  }

  /// <summary>表格子范围的原生复制：合并单元格裁剪到范围边界，Word/Excel 语义一致。</summary>
  private async Task<RecognitionWorkbenchState?> CopyStructuredCellsAsync(
    CopyStructuredCellsCommand command,
    CancellationToken cancellationToken)
  {
    EnsureCurrentStructuredResource(command.ResourceUri);
    using JsonDocument document = await OpenStructuredDocumentAsync(
      command.ResourceUri, cancellationToken);
    EnsureCurrentStructuredResource(command.ResourceUri);
    JsonElement root = document.RootElement;
    if (root.ValueKind != JsonValueKind.Array ||
      command.BlockIndex >= root.GetArrayLength())
    {
      throw new InvalidOperationException("The structured block is no longer available.");
    }
    JsonElement block = root[command.BlockIndex];
    if (!StructuredResultClipboard.TryBuildTableRange(
      block,
      command.RowStart,
      command.RowEnd,
      command.ColumnStart,
      command.ColumnEnd,
      out string? tsv,
      out string? html))
    {
      throw new InvalidOperationException("The structured block is not a valid table.");
    }
    await structuredClipboard.WriteTableAsync(tsv!, html!, cancellationToken);
    return null;
  }

  private bool CanExportNumericTables => resultActions?.HasTable is true &&
    settingsOwner.CurrentModel?.RecognitionSelection?.Catalog.SupportsNumericTableExport is true &&
    latestStructuredResult is { } current && resources.IsResourceActive(current);
  private bool CanEditTableRanges => settingsOwner.CurrentModel?.RecognitionSelection?.Catalog.SupportsTableRangeEdit is true;
  private bool CanEditTableCells => settingsOwner.CurrentModel?.RecognitionSelection?.Catalog.SupportsTableCellEdit is true;

  /// <summary>先发布候选资源，复核当前结果后同步提交；失败或过期时回收候选。</summary>
  private async Task<RecognitionWorkbenchState> EditRecognitionResultAsync(
    EditRecognitionResultCommand command, CancellationToken cancellationToken)
  {
    EnsureCurrentStructuredResource(command.ResourceUri);
    RecognitionViewModel viewModel = RecognitionVm;
    RecognizeResponse expected = viewModel.Result ?? throw new InvalidOperationException("No result is available.");
    long generation = Volatile.Read(ref recognitionChannel.Generation);
    BeginResultAction();
    RecognizeResponse updated = command switch
    {
      UpdateRecognitionLineCommand line => viewModel.TryPrepareLineEdit(
        line.LineIndex, line.ExpectedOldText, line.NewText, out var editedLine, out string? error)
        ? editedLine! : throw new InvalidOperationException(error),
      UpdateRecognitionTableCellCommand cell when CanEditTableCells =>
        await viewModel.PrepareTableEditAsync(expected, cell.BlockIndex,
          new[] { new VibeOCR.Runtime.Contracts.Generated.Wire.TableCellChange {
            Row = cell.Row, Column = cell.Column, ExpectedOldText = cell.ExpectedOldText, NewText = cell.NewText,
          } }, range: false, cancellationToken),
      UpdateRecognitionTableCellsCommand range when CanEditTableRanges =>
        await viewModel.PrepareTableEditAsync(expected, range.BlockIndex, range.Edits, range: true, cancellationToken),
      _ => throw new InvalidOperationException("当前运行时不支持表格编辑。"),
    };
    EnsureCurrentStructuredResource(command.ResourceUri);
    ResultActions updatedActions = viewModel.CreateResultActions(resultActionPlatform);
    updatedActions.SetResult(updated, command is EditRecognitionTableCommand ? updated.Pipeline : null);
    WorkbenchResourceReference? input = null, result = null, structured = null;
    bool inputReused = false;
    bool committed = false;
    try
    {
      if (recognitionChannel.SessionId is null && viewModel.CurrentInput is not null)
        (input, inputReused) = await PublishInputAsync(viewModel.CurrentInput, cancellationToken);
      result = resources.LeasePreviewText(updated.Text);
      structured = command is EditRecognitionTableCommand tableEdit
        ? await resources.PublishEditedTableAsync(command.ResourceUri, tableEdit.BlockIndex,
            updated.ContentBlocks![tableEdit.BlockIndex], cancellationToken)
        : await resources.PublishStructuredResultAsync(updated, viewModel.FetchResultAssetAsync, cancellationToken);
      cancellationToken.ThrowIfCancellationRequested();
      EnsureCurrentStructuredResource(command.ResourceUri);
      if (generation != Volatile.Read(ref recognitionChannel.Generation) ||
        !viewModel.TryCommitResultEdit(expected, updated))
        throw new InvalidOperationException("识别结果已更新或失效，请刷新后重试。");
      WorkbenchResourceReference? previousResult = recognitionChannel.SessionResult;
      WorkbenchResourceReference? previousStructured = recognitionChannel.SessionStructuredResult;
      resultActions = updatedActions;
      SetStructuredResult(structured, updated, edited: true);
      if (recognitionChannel.SessionId is not null)
      {
        recognitionChannel.SessionResult = result;
        recognitionChannel.SessionStructuredResult = structured;
      }
      committed = true;
      // 旧权威资源仅在提交成功后撤销；失败/过期路径不碰旧资源。
      if (previousResult is not null) resources.ReleaseResource(previousResult);
      if (previousStructured is not null) resources.ReleaseResource(previousStructured);
      if (recognitionChannel.SessionId is null)
      {
        AdoptPlainText(result, updated);
        if (input is not null && !inputReused)
          AdoptInputReference(input, viewModel.CurrentInput);
      }
      // 文本校对不改变几何：承接原参考图并重绑到新响应，避免后续刷新重复取图/重编码。
      if (resultImage is not null) resultImageResponse = viewModel.Result;
      return ActiveRecognitionState() ?? ScreenshotCaptureState(false, "recognition.completed");
    }
    finally
    {
      if (!committed)
      {
        // 失败/过期只回收本次新发布候选；复用命中与旧权威资源保持存活。
        if (input is not null && !inputReused) resources.ReleaseResource(input);
        ReleaseIfFresh(result);
        ReleaseIfFresh(structured);
      }
    }
  }

  /// <summary>
  /// 当前置换守卫：被复制/编辑的资源必须是当前结果发布的结构化资源，
  /// 且权威剪贴板动作仍在（新结果/取消/会话关闭后旧 URI 过期）。
  /// </summary>
  private void EnsureCurrentStructuredResource(string resourceUri)
  {
    if (latestStructuredResult is not { } current ||
      !resources.IsResourceActive(current) || resultActions is null ||
      !string.Equals(latestStructuredUri, resourceUri, StringComparison.Ordinal))
    {
      throw new InvalidOperationException(
        "识别结果已更新或失效，请刷新后重试。");
    }
  }

  private async Task<RecognitionWorkbenchState?> ExportRecognitionAsync(
    ExportRecognitionResultCommand command,
    CancellationToken cancellationToken)
  {
    // 权威快照：选择器 await 期间结果被替换/编辑时拒绝导出旧内容。
    ResultActions actions = resultActions ??
      throw new InvalidOperationException("No recognition result is available.");
    // 同一张图的校正会更新 actions 和资源地址，仍须告知已写入文件的缺图情况。
    string? exportOrigin = resultEditOrigin ?? latestStructuredResult?.DisplayKey ?? latestStructuredUri;
    BeginResultAction();
    if (command.Format == "xlsx_numeric")
    {
      if (!CanExportNumericTables || command.ResourceUri is null || command.TextMode is not null)
        throw new InvalidOperationException("当前结果不支持导出 Excel 数值副表。");
      EnsureCurrentStructuredResource(command.ResourceUri);
    }
    ResultExportFormat format = command.Format switch
    {
      "docx" => ResultExportFormat.Docx,
      "html" => ResultExportFormat.Html,
      "markdown" => ResultExportFormat.Markdown,
      "xlsx" => ResultExportFormat.Xlsx,
      "xlsx_numeric" => ResultExportFormat.XlsxNumeric,
      _ => ResultExportFormat.Text,
    };
    // 模式化导出：仅对 lines 结果生效（结构化结果保留原 raw_text）。
    string? rawOverride = null;
    if (command.TextMode is { } mode && mode != StructuredResultClipboard.LineModeRaw)
    {
      RecognizeResponse? response = RecognitionVm.Result;
      if (response is not null &&
        response.ContentBlocks is not { Length: > 0 } &&
        response.RawBlocks is { Length: > 0 } blocks)
      {
        JsonObject? linesBlock = RecognitionLinesBlock.BuildBlock(
          blocks, response.RawText ?? response.Text);
        if (linesBlock is not null &&
          linesBlock["modes"]?[mode] is JsonValue text &&
          text.TryGetValue<string>(out string? modeText) &&
          modeText is { Length: > 0 })
        {
          rawOverride = modeText;
        }
      }
    }
    ExportResult? export = await actions.ExportAsync(
      format,
      cancellationToken,
      rawOverride,
      rawOverride,
      // 选择器 await 期间结果被替换/编辑时，写盘前拒绝导出旧内容。
      () => ReferenceEquals(resultActions, actions) &&
        (format != ResultExportFormat.XlsxNumeric ||
          (CanExportNumericTables && latestStructuredUri == command.ResourceUri)));
    bool revised = !ReferenceEquals(resultActions, actions);
    if (revised && (export is null || resultActions is null || exportOrigin is null || resultEditOrigin != exportOrigin))
      return null;
    if (export is not null)
      exportWarning = export.Incomplete ? "上次导出的文件有图片缺失或格式不支持图片，请检查文件。" : null;
    // 同图校正后仍需更新上次文件的缺图提示，但不能声称更新后的内容已导出。
    if (revised) return CurrentRecognitionState();
    return await CurrentRecognitionStateAsync(
      export is null ? "recognition.exportCancelled" : export.Incomplete ? "recognition.exportedIncomplete" : "recognition.exported",
      cancellationToken);
  }

  private async Task<RecognitionWorkbenchState> CurrentRecognitionStateAsync(
    string statusCode,
    CancellationToken cancellationToken)
  {
    if (ActiveRecognitionState() is { } pending) return pending;
    if (recognitionChannel.SessionId is not null)
    {
      // 会话模式复用缓存资源：重发布新 URL 会重置编辑器历史。
      return SessionRecognitionState(false, statusCode);
    }
    RecognitionViewModel viewModel = recognitionChannel.ViewModel ??
      throw new InvalidOperationException("Recognition is unavailable.");
    RecognizeResponse? response = viewModel.Result;
    long generation = Volatile.Read(ref recognitionChannel.Generation);
    (WorkbenchResourceReference? input, bool inputReused) = await PublishInputAsync(
      viewModel.CurrentInput, cancellationToken);
    WorkbenchResourceReference? result, structured, image;
    try
    {
      (result, structured, image) = await PublishRecognitionResultAsync(viewModel, response, viewModel.ResultInput, cancellationToken);
    }
    catch
    {
      if (input is not null && !inputReused) resources.ReleaseResource(input);
      throw;
    }
    if (generation != Volatile.Read(ref recognitionChannel.Generation) || !ReferenceEquals(response, viewModel.Result))
    {
      if (input is not null && !inputReused) resources.ReleaseResource(input);
      ReleaseIfFresh(result);
      ReleaseIfFresh(structured);
      ReleaseIfFresh(image);
      return CurrentRecognitionState();
    }
    SetStructuredResult(structured, response);
    SetResultImage(image, response, viewModel.ResultInput);
    AdoptPlainText(result, response);
    if (input is not null && !inputReused) AdoptInputReference(input, viewModel.CurrentInput);
    return RecognitionState(false, statusCode, input, result, structured);
  }

  private RecognitionWorkbenchState SetRecognitionOptions(SetRecognitionOptionsCommand command)
  {
    settingsOwner.EnsureModel();
    RecognitionModeOption mode = settingsOwner.EnsureModel().RecognitionSelection?.Catalog.FindRecognitionMode(command.ModeId)
      ?? throw new InvalidOperationException("Recognition mode is absent from this environment.");
    command.Options.ToWire(mode);
    if (optionsLayout is not null) command.Options.Save(optionsLayout, mode.Id);
    selectionPolicy.SetModeOptions(mode.Id, command.Options);
    SynchronizeRecognitionMode();
    InvalidateChangedOrtTextLayers();
    synchronizeBatchMode();
    return CurrentRecognitionState();
  }

  /// <summary>
  /// 任务级模式/引擎严格 resolve：不可用即抛出，不回退默认；普通截图
  /// 动作栏的显式 typed 意图与设置页任务模式选择共用同一语义。
  /// </summary>
  private void ApplyTaskEngine(string? engine)
  {
    settingsOwner.EnsureModel();
    RecognitionSelectionSnapshot? snapshot = settingsOwner.EnsureModel().RecognitionSelection;
    RuntimeSelectionService? selection = snapshot?.Catalog;
    if (string.IsNullOrWhiteSpace(engine)) RecognitionVm.TaskEngine = null;
    else if (snapshot is not null && selection?.SupportsRecognitionModes is true)
    {
      RecognitionModeOption mode = selection.SelectRecognitionMode(engine);
      snapshot.MineruConfigFor(mode.Id);
      RecognitionVm.TaskEngine = mode.Id;
    }
    else if (selection?.SupportsEngineSelection is true && OcrEngineWire.Parse(engine) is OcrEngine engineValue)
    {
      selection.SelectEngine(engineValue);
      RecognitionVm.TaskEngine = OcrEngineWire.Format(engineValue);
    }
    else throw new RuntimeSelectionException(RuntimeSelectionErrorKind.CapabilityMissing,
      "The runtime does not provide a recognition selection catalog.");
  }

  private RecognitionWorkbenchState SetTaskModelPreset(SetTaskModelPresetCommand command)
  {
    WorkbenchSelectionOwner.ValidateTaskModelPreset(command.Preset);
    selectionPolicy.TaskModelPreset = command.Preset;
    SynchronizeRecognitionMode();
    InvalidateChangedOrtTextLayers();
    return CurrentRecognitionState();
  }

  private RecognitionWorkbenchState SetTaskEngine(SetTaskEngineCommand command)
  {
    _ = RecognitionVm;
    ApplyTaskEngine(command.Engine);
    InvalidateChangedOrtTextLayers();
    if (ActiveRecognitionState() is { } pending) return pending;
    return recognitionChannel.SessionId is not null
      ? SessionRecognitionState(RecognitionVm.IsBusy, SessionStatusCode(recognitionChannel))
      : ScreenshotCaptureState(false, RecognitionStatusCode(RecognitionVm));
  }

  private void SynchronizeRecognitionMode(bool requireUsable = false)
  {
    RecognitionSelectionSnapshot? snapshot = settingsOwner.CurrentModel?.RecognitionSelection;
    RecognitionViewModel? viewModel = recognitionChannel.ViewModel;
    if (viewModel is null || snapshot?.Catalog.SupportsRecognitionModes is not true)
    {
      if (requireUsable) WorkbenchSelectionOwner.EnsureUsableModeOverrideOrThrow(snapshot?.Catalog, viewModel?.TaskEngine);
      viewModel?.SetRecognitionMode(null);
      return;
    }
    RuntimeSelectionService selection = snapshot.Catalog;
    string? effectiveId = WorkbenchSelectionOwner.EffectiveModeIdOrDefault(
      snapshot, viewModel.TaskEngine, requireUsable);
    RecognitionModeOption? Resolve(string? id) => string.IsNullOrWhiteSpace(id)
      ? null
      : requireUsable
        ? selection.SelectRecognitionMode(id)
        : WorkbenchSelectionOwner.TryFindRecognitionMode(selection, id);
    RecognitionModeOption? mode = Resolve(effectiveId);
    // mineru_document 任务携带类型化 MinerU 4 配置：全局偏好经快照入口
    // 解析（无偏好/无效偏好按快照语义 fail closed 或回退目录默认）。
    MineruConfig? config = requireUsable
      ? snapshot.MineruConfigFor(mode?.Id)
      : WorkbenchSelectionOwner.TryProjectMineruConfig(snapshot, mode?.Id, out MineruConfig? projected)
        ? projected : null;
    VlRegionPreference? vlPreference = mode is not null && RecognitionModeCatalog.UsesVlDevice(mode.Id)
      ? requireUsable ? WorkbenchSelectionOwner.GetVlPreferenceForSubmit(mode, snapshot) : snapshot.VlRegion
      : null;
    viewModel.SetRecognitionMode(mode, config, selectionPolicy.GetTaskModeOptions(mode, selectionPolicy.TaskModelPreset), vlPreference);
  }

  private async Task WithModelProgressAsync(
    RecognitionViewModel model, long generation, CancellationToken token, Func<Task> action)
  {
    bool receivedProgress = false;
    void Publish(string message)
    {
      if (generation != Volatile.Read(ref recognitionChannel.Generation) || token.IsCancellationRequested) return;
      receivedProgress = true;
      if (!ImportOwnsProgress)
        operations.Publish(ScreenshotCaptureState(true, "recognition.running") with { StatusMessage = message });
    }

    model.ModelProgress += Publish;
    try { await action(); }
    finally { model.ModelProgress -= Publish; }
    if (generation == Volatile.Read(ref recognitionChannel.Generation) && !token.IsCancellationRequested
      && settingsOwner.CurrentModel is { } settings && (receivedProgress || settings.HasMissingPaddleModels))
      await settings.RefreshPaddleCacheAsync(token);
  }

  private string RecognitionStatusCode(
    RecognitionViewModel viewModel, bool? isBusy = null) =>
    (isBusy ?? viewModel.IsBusy)
      ? recognitionChannel.RecognitionDemand is { IsCancellationRequested: true } ||
          recognitionChannel.CaptureDemand is { IsCancellationRequested: true }
        ? "recognition.cancelling" : "recognition.running"
      : viewModel.JobOwnershipIssue is not null
        ? "recognition.ownershipUnknown"
      // 最近一次失败或取消来自换图，不属于正在继续校对的结果。
      // 用户处理过这条提示后，设置与目录刷新不能再显示旧读取状态。
      : CurrentRead is { NoticeDismissed: true } && viewModel.HasResult
        ? "recognition.completed"
      : viewModel.TerminalState switch
      {
        JobState.Failed => "recognition.failed",
        JobState.Cancelled => "recognition.cancelled",
        _ => viewModel.HasResult ? "recognition.completed" : "recognition.ready",
      };

  private string? RecognitionStatusMessage(string statusCode) => statusCode switch
  {
    "recognition.ownershipUnknown" => recognitionChannel.ViewModel?.JobOwnershipIssue,
    "recognition.failed" => recognitionChannel.ViewModel?.ModelPreparationFailure,
    _ => null,
  };

  internal sealed class AnnotatedImageOperationCancelledException : Exception
  {
  }

  internal sealed class ScreenshotSessionStaleException : Exception
  {
  }

  /// <summary>另一个截图/选区会话仍在进行；命令层单飞 guard 拒绝重入。</summary>
  internal sealed class CaptureInProgressException : Exception
  {
  }
  internal async Task RefreshCatalogStateAsync(CancellationToken cancellationToken)
  {
    RecognitionViewModel viewModel = RecognitionVm;
    SynchronizeRecognitionMode();
    InvalidateChangedOrtTextLayers();
    RecognitionWorkbenchState current = await CurrentRecognitionStateAsync(
      "recognition.ready", cancellationToken);
    bool isBusy = viewModel.IsBusy;
    string statusCode = RecognitionStatusCode(viewModel, isBusy);
    operations.Publish(CurrentImageEditState() with { IsBusy = imageEditChannel.ViewModel?.IsBusy ?? false });
    operations.Publish(ActiveRecognitionState() ?? current with
    {
      StatusCode = statusCode,
      StatusMessage = RecognitionStatusMessage(statusCode),
      IsBusy = isBusy,
      Engines = selectionPolicy.RecognitionEngines(selectionPolicy.TaskModelPreset),
      TaskEngine = viewModel.TaskEngine,
    });
  }
  internal void Stop()
  {
    AdvanceImageGeneration(recognitionChannel); AdvanceImageGeneration(imageEditChannel);
    foreach (ImageSessionChannel channel in new[] { recognitionChannel, imageEditChannel, pinEditChannel })
    {
      channel.ViewModel?.Cancel(); channel.TextPreparation?.Cancel(); channel.CaptureDemand?.Cancel();
      channel.TextLayerViewModel?.Cancel();
    }
    AdvanceImageGeneration(pinEditChannel);
    ClosePinHistoryText();
    ClearPinProjectRestore();
    ReleaseProjectOpen();
  }
}
