using VibeOCR.App.Features.Batch;
using VibeOCR.App.Features.Pdf;
using VibeOCR.App.Features.QrCode;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Features.Settings;
using VibeOCR.App.Features.Shell;
using VibeOCR.App.Features.Update;
using VibeOCR.App.Inference;
using VibeOCR.App.Services;
using VibeOCR.App.Web;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using Windows.Storage.Pickers;

namespace VibeOCR.App.Workbench;

public sealed class DesktopWorkbenchCommandHandler :
  IWorkbenchCommandHandler,
  IWorkbenchStateSource,
  IWorkbenchBootstrapSource,
  IAsyncDisposable
{
  internal WorkbenchSelectionOwner Selection { get; }
  internal WorkbenchResourcesOwner Resources { get; }
  internal WorkbenchPdfOwner Pdf { get; }
  internal WorkbenchImageOwner Image { get; }
  internal WorkbenchBatchOwner Batch { get; }
  internal WorkbenchImageConversionOwner ImageConversion { get; }
  internal WorkbenchSettingsOwner Settings { get; }
  internal WorkbenchQrCodeOwner QrCode { get; }
  internal WorkbenchSystemOwner System { get; }

  public static IReadOnlySet<string> Capabilities { get; } = new HashSet<string>(
    (string[])[
      "recognition.file",
      "recognition.clipboard",
      "recognition.capture",
      "recognition.screenshotSession",
      "recognition.scrollCapture",
      "recognition.results",
      "recognition.renewText",
    "recognition.renewResult",
      "recognition.annotation",
      "imageConversion.convert",
      "imageConversion.createPdf",
      "batch.add",
      "batch.export",
      "batch.run",
      "pdf.open",
      "pdf.rotate",
      "pdf.edit",
      "pdf.save",
      "qrcode.generate",
      "qrcode.decode",
      "qrcode.clipboard",
      "qrcode.save",
      "qrcode.copyImage",
      "qrcode.openUrl",
      "about.openProject",
      "runtime.refresh",
      "settings.recognition-device",
      "settings.shell",
      "settings.tray",
      "settings.hotkeys",
      "settings.floatingToolbar",
      "settings.selection",
      "recognition.engine",
      "recognition.options",
      "update.check",
      "update.install",
      "update.selectSource",
      "diagnostics.refresh",
      "diagnostics.export",
      "diagnostics.copy",
    ],
    StringComparer.Ordinal);

  private readonly WorkbenchOperations operations = new();
  private readonly Func<bool>? inferenceAttached;
  private readonly Func<string?> supervisorInstanceId;
  private readonly object catalogRefreshGate = new();
  private (string? Instance, Task Work)? catalogRefresh;

  internal DesktopWorkbenchCommandHandler(
    Func<RecognitionViewModel> recognitionFactory,
    Func<BatchViewModel> batchFactory,
    Func<QrCodeViewModel> qrCodeFactory,
    Func<PdfViewModel> pdfFactory,
    Func<SettingsViewModel> settingsFactory,
    Func<ShellViewModel> shellFactory,
    Func<UpdateViewModel> updateFactory,
    VibeOCR.App.ViewModels.DiagnosticsViewModel diagnostics,
    WorkbenchResourceBroker resourceBroker,
    string resourceRoot,
    Func<nint> windowHandle,
    WorkbenchAnnotationStore annotationStore,
    IAnnotatedImagePlatform? annotatedImagePlatform = null,
    Func<bool>? inferenceAttached = null,
    Func<string?>? supervisorInstanceId = null,
    Func<RecognitionViewModel>? textLayerRecognitionFactory = null,
    Action<WorkbenchAnnotationFile, Guid, long, RecognitionTextLayerState?,
      IReadOnlyList<WorkbenchExclusionBox>>? pinScreenshot = null,
    ShellActionDispatcher? shellActions = null,
    PortableLayout? optionsLayout = null,
    IStructuredClipboardPlatform? structuredClipboard = null,
    Func<PdfDocumentEntry, Task<PdfCloseDecision>>? confirmPdfClose = null,
    Func<Task<string?>>? pickPdfSavePath = null, Func<Task<string?>>? pickExportFolder = null,
    Func<string, Task<bool>>? flushPdfPreview = null,
    Func<CancellationToken, Task>? ensureRuntimeReady = null,
    IResultActionPlatform? resultActionPlatform = null,
    ISystemImportReader? systemImportReader = null,
    VibeOCR.App.Web.WorkbenchProjectStore? projectStore = null,
    Func<CancellationToken, Task<string?>>? projectSavePicker = null,
    Func<CancellationToken, Task<string?>>? projectOpenPicker = null,
    IPinSnapshotWriter? pinSnapshotWriter = null,
    IPinHistoryRecorder? pinHistory = null)
  {

    recognitionFactory = recognitionFactory ??
      throw new ArgumentNullException(nameof(recognitionFactory));
    batchFactory = batchFactory ?? throw new ArgumentNullException(nameof(batchFactory));
    qrCodeFactory = qrCodeFactory ??
      throw new ArgumentNullException(nameof(qrCodeFactory));
    pdfFactory = pdfFactory ?? throw new ArgumentNullException(nameof(pdfFactory));
    settingsFactory = settingsFactory ??
      throw new ArgumentNullException(nameof(settingsFactory));
    ArgumentNullException.ThrowIfNull(shellFactory);
    ArgumentNullException.ThrowIfNull(updateFactory);
    var shell = new RecoverableLazy<ShellViewModel>(shellFactory);
    diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
    resourceBroker = resourceBroker ??
      throw new ArgumentNullException(nameof(resourceBroker));
    resourceRoot = Path.GetFullPath(resourceRoot);
    windowHandle = windowHandle ?? throw new ArgumentNullException(nameof(windowHandle));
    annotationStore = annotationStore ??
      throw new ArgumentNullException(nameof(annotationStore));
    annotatedImagePlatform = annotatedImagePlatform ??
      new AnnotatedImagePlatform(windowHandle);
    structuredClipboard = structuredClipboard ??
      new WindowsStructuredClipboardPlatform();
    resultActionPlatform ??= new WindowsResultActionPlatform(windowHandle);
    supervisorInstanceId = supervisorInstanceId ?? (() => null);
    this.supervisorInstanceId = supervisorInstanceId;
    this.inferenceAttached = inferenceAttached;
    textLayerRecognitionFactory = textLayerRecognitionFactory ?? recognitionFactory;
    confirmPdfClose = confirmPdfClose ?? (_ => Task.FromResult(PdfCloseDecision.Cancel));

    Resources = new WorkbenchResourcesOwner(resourceBroker, resourceRoot, operations);
    Settings = new WorkbenchSettingsOwner(ensureRuntimeReady, inferenceAttached, settingsFactory, shell, shellActions, supervisorInstanceId, operations, RefreshFeatureCatalogStatesAsync, optionsLayout, windowHandle);
    Selection = new WorkbenchSelectionOwner(ensureRuntimeReady, inferenceAttached, optionsLayout, Settings, GetRecognitionTaskEngine);
    Image = new WorkbenchImageOwner(annotatedImagePlatform, annotationStore, ensureRuntimeReady, inferenceAttached, optionsLayout, pinScreenshot, recognitionFactory, resourceBroker, shellActions, structuredClipboard, supervisorInstanceId, textLayerRecognitionFactory, resultActionPlatform, Settings, Resources, Selection, operations, SynchronizeBatchMode, systemImportReader, projectStore, projectSavePicker, projectOpenPicker, pinSnapshotWriter, pinHistory);
    // 工程打开事务终止（取消/超时/替换）经既有状态邮箱发布终态，不触碰 UI 线程。
    Image.ProjectOpenTerminated += Image.OnProjectOpenTerminated;
    Settings.PinnedTextEnvironmentChanged += Image.InvalidateChangedTextEnvironment;
    pickExportFolder ??= async () =>
    {
      var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
      picker.FileTypeFilter.Add("*");
      WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle());
      return (await picker.PickSingleFolderAsync())?.Path;
    };
    ImageConversion = new WorkbenchImageConversionOwner(windowHandle, Settings, pickExportFolder,
      () => pdfFactory().Inference, ensureRuntimeReady, operations);
    Batch = new WorkbenchBatchOwner(batchFactory, pickExportFolder, Settings, Resources, Selection, operations);
    Pdf = new WorkbenchPdfOwner(confirmPdfClose, flushPdfPreview, optionsLayout, pdfFactory, pickExportFolder, pickPdfSavePath, windowHandle, Settings, Resources, Selection, operations, resultActionPlatform);
    QrCode = new WorkbenchQrCodeOwner(annotatedImagePlatform, qrCodeFactory, windowHandle, Resources, operations);
    System = new WorkbenchSystemOwner(diagnostics, resourceRoot, shell, structuredClipboard, updateFactory, operations, ct => Settings.EnsureModel().ReadWorkerResidencyAsync(ct));
    diagnostics.PropertyChanged += System.OnDiagnosticsPropertyChanged;
    if (shellActions is not null) shellActions.ToolbarStateChanged += Settings.OnToolbarStateChanged;

  }

  public IReadOnlyList<WorkbenchState> InitialStates =>
  (WorkbenchState[])[
    Image.RecognitionState(false, "recognition.ready"),
    Image.ImageEditState(false, "recognition.ready"),
    Image.PinEditState(false, "pinEdit.ready"),
    Batch.CurrentBatchState(),
    ImageConversion.CurrentState(),
    Pdf.EmptyPdfState(),
    new QrCodeWorkbenchState(false, "qrcode.ready", [], null),
    Settings.CurrentState(),
    // 初始更新状态必须如实呈现“未检查”，不得谎称已是最新；
    // 不依赖更新 VM 接线时序。
    System.InitialUpdateState(),
    System.AboutState(),
    System.DiagnosticsState(),
  ];

  public event Action<WorkbenchState>? StateChanged { add => operations.StateChanged += value; remove => operations.StateChanged -= value; }
  public event Action<RecognitionTextLayerState?>? ScreenshotTextLayerChanged { add => Image.ScreenshotTextLayerChanged += value; remove => Image.ScreenshotTextLayerChanged -= value; }
  public event Action<Guid, long>? ScreenshotTextLayerInvalidated { add => Image.ScreenshotTextLayerInvalidated += value; remove => Image.ScreenshotTextLayerInvalidated -= value; }
  public event Action<Guid, long>? ScreenshotSessionDetached { add => Image.ScreenshotSessionDetached += value; remove => Image.ScreenshotSessionDetached -= value; }
  public event Action? PinnedTextEnvironmentChanged { add => Settings.PinnedTextEnvironmentChanged += value; remove => Settings.PinnedTextEnvironmentChanged -= value; }
  public event Action<Guid, VibeOCR.Platform.Windows.PhysicalRectangle?>? ScreenshotSessionReady { add => Image.ScreenshotSessionReady += value; remove => Image.ScreenshotSessionReady -= value; }
  internal event Action? ScreenshotCaptureStarting { add => Image.ScreenshotCaptureStarting += value; remove => Image.ScreenshotCaptureStarting -= value; }
  internal event Action? ScreenshotCaptureFinished { add => Image.ScreenshotCaptureFinished += value; remove => Image.ScreenshotCaptureFinished -= value; }
  /// <summary>scene 会话显式提交识别后的内部交接：宿主关闭 scene 编辑窗并导航主窗口；会话与任务保留。</summary>
  internal event Action<Guid>? ScreenshotSceneRecognitionHandoff { add => Image.ScreenshotSceneRecognitionHandoff += value; remove => Image.ScreenshotSceneRecognitionHandoff -= value; }
  /// <summary>
  /// 普通截图动作栏显式识别终态：宿主显示主窗并导航识别承载面（明确
  /// 分支）。仅识别任务终态允许触发；本地输出失败/取消不借用。
  /// </summary>
  internal event Action? ScreenshotSelectionRecognized { add => Image.ScreenshotSelectionRecognized += value; remove => Image.ScreenshotSelectionRecognized -= value; }
  /// <summary>普通截图动作栏“打开设置”意图：放弃本次截图并显式进入现有设置页。</summary>
  internal event Action? ScreenshotSelectionSettingsRequested { add => Image.ScreenshotSelectionSettingsRequested += value; remove => Image.ScreenshotSelectionSettingsRequested -= value; }
  private static readonly TimeSpan CatalogRefreshTimeout = TimeSpan.FromSeconds(5);

  public ValueTask PrepareBootstrapAsync(CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    _ = StartCatalogRefresh();
    return ValueTask.CompletedTask;
  }

  private Task StartCatalogRefresh()
  {
    lock (catalogRefreshGate)
    {
      if (operations.IsDisposed || inferenceAttached?.Invoke() != true) return Task.CompletedTask;
      string? instance = supervisorInstanceId();
      if (catalogRefresh is { } current && current.Instance == instance &&
          !current.Work.IsCompleted)
        return current.Work;
      if (Settings.HasCatalogForCurrentInstance) return Task.CompletedTask;
      Task refresh = LoadCatalogInBackgroundAsync(operations.Token);
      catalogRefresh = (instance, refresh);
      operations.Track(refresh);
      return refresh;
    }
  }

  private async Task LoadCatalogInBackgroundAsync(CancellationToken lifetime)
  {
    // 让本地快照先返回，同时保留原生状态通知所用的 UI 上下文。
    await Task.Yield();
    using var bound = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    bound.CancelAfter(CatalogRefreshTimeout);
    try
    {
      bound.Token.ThrowIfCancellationRequested();
      await Settings.RefreshRecognitionCatalogAsync(bound.Token, forceReload: false);
    }
    catch (InferenceClientNotAttachedException)
    {
      // 下一次连接或显式请求经同一设置门读取权威目录。
    }
    catch (OperationCanceledException) when (bound.IsCancellationRequested)
    {
      if (!lifetime.IsCancellationRequested) AppLog.Warn("Workbench background catalog refresh timed out.");
    }
    catch (Exception error)
    {
      AppLog.Warn($"Workbench background catalog refresh failed: {error.GetType().Name}: {error.Message}");
    }
  }

  public async ValueTask<WorkbenchCommandOutcome> ExecuteAsync(
    WorkbenchCommand command,
    CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(command);
    PdfDocumentEntry? previousContext = Pdf.CaptureContext();
    // 入口门在既有 try/catch 错误边界内执行：预期操作冲突（关闭/切换/修订/
    // 退出确认）按既有 WorkbenchCommandOutcome 回执拒绝，不再穿透桥接层
    // 触发全局 WebView 恢复；finally 同步恢复 pdfContext。
    try
    {
      command = Pdf.BindCommand(command);
      cancellationToken.ThrowIfCancellationRequested();
      WorkbenchState? state = command switch
      {
        _ when Image.Handles(command) => await Image.ExecuteAsync(command, cancellationToken),
        _ when ImageConversion.Handles(command) => await ImageConversion.ExecuteAsync(command, cancellationToken),
        _ when Batch.Handles(command) => await Batch.ExecuteAsync(command, cancellationToken),
        _ when Pdf.Handles(command) => await Pdf.ExecuteAsync(command, cancellationToken),
        _ when QrCode.Handles(command) => await QrCode.ExecuteAsync(command, cancellationToken),
        _ when System.Handles(command) => await System.ExecuteAsync(command, cancellationToken),
        _ when Settings.Handles(command) => await Settings.ExecuteAsync(command, cancellationToken),
        _ => throw new InvalidOperationException("Unsupported desktop workbench command."),
      };
      state = Pdf.NormalizeOutcome(state);
      if (command is SetRecognitionOptionsCommand)
      {
        // 识别页的投影属于保存这一刻。先发布，避免等待 PDF 缩略图后，
        // 把期间已经结束的读取、新图或校正覆盖成旧的忙状态。
        if (state is not null)
        {
          operations.Publish(state);
          state = null;
        }
        operations.Publish(Batch.CurrentBatchState());
        await Pdf.RefreshCatalogStateAsync(cancellationToken);
      }
      // A null state was already published before its background operation started.
      return new WorkbenchCommandOutcome(state is null ? [] : (WorkbenchState[])[state], null);
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (WorkbenchImageConversionCodec.DecodeUnavailableException error)
    {
      AppLog.Warn($"Image conversion decode unavailable: {error.InnerException?.Message}");
      return new WorkbenchCommandOutcome([], new WorkbenchProblem(
        "image_conversion_decode_unavailable", WorkbenchProblemCategory.Unavailable,
        false, "workbench.error.desktopCommandFailed"));
    }
    catch (WorkbenchImageConversionOwner.RetiredException)
    {
      return new WorkbenchCommandOutcome([], new WorkbenchProblem(
        "image_conversion_retired", WorkbenchProblemCategory.Unavailable,
        true, "workbench.error.desktopCommandFailed"));
    }
    catch (RecognitionModeUnavailableException error)
    {
      AppLog.Warn($"Recognition mode override refused: {error.Message}");
      bool productDamaged = error.ReasonCode ==
          VibeOCR.Platform.Inference.InferenceClientException.ProductRuntimeDamagedReason;
      return new WorkbenchCommandOutcome([], new WorkbenchProblem(
        productDamaged ? "recognition_mode_product_runtime_damaged"
          : error.IsRetired ? "recognition_mode_retired" : "recognition_mode_unavailable",
        WorkbenchProblemCategory.Unavailable, true,
        productDamaged ? "workbench.error.recognitionModeProductRuntimeDamaged"
          : error.IsRetired ? "workbench.error.recognitionModeRetired" : "workbench.error.recognitionModeUnavailable"));
    }
    catch (RuntimeSelectionException error)
    {
      AppLog.Warn($"Recognition mode selection refused: {error.Message}");
      bool productDamaged = error.ReasonCode ==
          VibeOCR.Platform.Inference.InferenceClientException.ProductRuntimeDamagedReason;
      (string code, string messageKey) = productDamaged
          ? ("recognition_mode_product_runtime_damaged", "workbench.error.recognitionModeProductRuntimeDamaged")
          : error.Kind switch
      {
        RuntimeSelectionErrorKind.RecognitionModeRetired => ("recognition_mode_retired", "workbench.error.recognitionModeRetired"),
        RuntimeSelectionErrorKind.UnknownEngine => ("recognition_mode_unknown", "workbench.error.recognitionModeUnknown"),
        _ => ("recognition_mode_unavailable", "workbench.error.recognitionModeUnavailable"),
      };
      return new WorkbenchCommandOutcome([], new WorkbenchProblem(
        code, WorkbenchProblemCategory.Unavailable, true, messageKey));
    }
    catch (ArgumentException) when (command is SetBatchItemPageRangeCommand)
    {
      return new WorkbenchCommandOutcome([], new WorkbenchProblem(
        "batch_page_range_invalid", WorkbenchProblemCategory.InvalidCommand, false,
        "workbench.error.batchPageRangeInvalid"));
    }
    catch (ArgumentException) when (command is SetRecognitionOptionsCommand)
    {
      return new WorkbenchCommandOutcome([], new WorkbenchProblem(
        "recognition_options_invalid", WorkbenchProblemCategory.InvalidCommand, false,
        "workbench.error.invalidCommand"));
    }
    catch (WorkbenchImageOwner.AnnotatedImageOperationCancelledException)
    {
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "annotation_operation_cancelled",
          WorkbenchProblemCategory.Conflict,
          false,
          "workbench.error.annotationOperationCancelled"));
    }
    catch (VibeOCR.App.Features.Update.UpdateSourceBusyException)
    {
      // 更新操作进行中拒绝切源：避免检查/下载与所选源不一致。
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "update_source_busy",
          WorkbenchProblemCategory.Conflict,
          false,
          "workbench.error.updateSourceBusy"));
    }
    catch (InvalidDataException) when (command is SetUpdateSourceCommand)
    {
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "update_source_invalid",
          WorkbenchProblemCategory.InvalidCommand,
          false,
          "workbench.error.updateSourceInvalid"));
    }
    catch (NotSupportedException) when (command is SetUpdateSourceCommand)
    {
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "update_source_unavailable",
          WorkbenchProblemCategory.Unavailable,
          false,
          "workbench.error.updateSourceUnavailable"));
    }
    catch (WorkbenchImageOwner.ScreenshotSessionStaleException)
    {
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "screenshot_session_stale",
          WorkbenchProblemCategory.Conflict,
          false,
          "workbench.error.screenshotSessionStale"));
    }
    catch (PinLimitReachedException)
    {
      // #238 C6：4 张钉图上限专属回执文案（宿主仍防竞态，预检只是前置 UX）。
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "pin_limit_reached",
          WorkbenchProblemCategory.Conflict,
          false,
          "workbench.error.pinLimitReached"));
    }
    catch (WorkbenchImageOwner.CaptureInProgressException)
    {
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "capture_in_progress",
          WorkbenchProblemCategory.Conflict,
          false,
          "workbench.error.captureInProgress"));
    }
    catch (WorkbenchImageOwner.ImageImportInProgressException)
    {
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "image_import_in_progress",
          WorkbenchProblemCategory.Conflict,
          false,
          "workbench.error.imageImportInProgress"));
    }
    catch (WorkbenchImageOwner.ImageImportRefusedException error)
    {
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "image_import_refused",
          WorkbenchProblemCategory.InvalidCommand,
          false,
          error.MessageKey));
    }
    catch (WorkbenchProjectOpenConflictException)
    {
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "project_open_conflict",
          WorkbenchProblemCategory.Conflict,
          false,
          "workbench.error.screenshotSessionStale"));
    }
    catch (VibpProjectFormatException)
    {
      // 损坏/版本/资源/解压超限：明确拒绝且不触发全局 WebView 恢复。
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "project_format_invalid",
          WorkbenchProblemCategory.InvalidCommand,
          false,
          "workbench.error.desktopCommandFailed"));
    }
    catch (SystemImportRejectException error)
    {
      // 同步读取阶段即被拒绝（超限/坏格式/无内容）：明确回执，不触碰画布。
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "image_import_refused",
          WorkbenchProblemCategory.InvalidCommand,
          false,
          error.Reason switch
          {
            "oversize" => "workbench.error.imageImportOversize",
            "invalid" => "workbench.error.imageImportInvalid",
            "batch" => "workbench.error.imageImportRefused",
            "empty" => "workbench.error.imageImportEmpty",
            _ => "workbench.error.imageImportRefused",
          }));
    }
    catch (System.Runtime.InteropServices.COMException) when (command is
      PasteImageEditSystemContentCommand or PasteScreenshotSystemContentCommand or
      ImportDroppedImageEditContentCommand or ImportDroppedScreenshotContentCommand)
    {
      return new WorkbenchCommandOutcome([], new WorkbenchProblem(
        "image_import_refused", WorkbenchProblemCategory.Unavailable,
        false, "workbench.error.imageImportInvalid"));
    }
    catch (ClipboardBusyException)
    {
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "clipboard_busy",
          WorkbenchProblemCategory.Unavailable,
          true,
          "workbench.error.clipboardBusy"));
    }
    catch (Exception error) when (
      command is (AddDroppedImageConversionFilesCommand or StartImageConversionCommand or SavePresetImageCommand or ConvertImageItemCommand or PickImageOutputDirectoryCommand or SetEditorPreferencesCommand) &&
      error is (InvalidDataException or global::System.Text.Json.JsonException or global::System.Runtime.InteropServices.COMException))
    {
      return new WorkbenchCommandOutcome([], new WorkbenchProblem(
        "image_output_refused", WorkbenchProblemCategory.InvalidCommand,
        true, "workbench.error.desktopCommandFailed"));
    }
    catch (Exception error) when (
      error is IOException or UnauthorizedAccessException or InvalidOperationException or
        WorkbenchAnnotationAccessException or WorkbenchResourceAccessException)
    {
      if (command is SetFloatingToolbarPreferencesCommand)
        AppLog.Error("Floating toolbar preferences failed", error);
      return new WorkbenchCommandOutcome(
        [],
        new WorkbenchProblem(
          "desktop_command_failed",
          WorkbenchProblemCategory.Unavailable,
          true,
          "workbench.error.desktopCommandFailed"));
    }
    finally { Pdf.RestoreContext(previousContext); }
  }

  internal static string Truncate(string value, int maximumLength) =>
    value.Length <= maximumLength
      ? value
      : string.Concat(value.AsSpan(0, maximumLength - 1), "…");

  internal static int ClampWindowStart(int requested, int count, int windowSize)
  {
    if (count <= 0) return 0;
    int maximumStart = ((count - 1) / windowSize) * windowSize;
    return Math.Clamp(requested, 0, maximumStart);
  }

  public async ValueTask DisposeAsync()
  {
    if (!operations.BeginDispose()) return;
    // 与可能已进入 StartCatalogRefresh 的调用同步，保证先入账再排空。
    lock (catalogRefreshGate) catalogRefresh = null;
    Settings.PinnedTextEnvironmentChanged -= Image.InvalidateChangedTextEnvironment;
    Image.Stop(); Batch.Stop(); Pdf.Stop(); QrCode.Stop(); System.Stop();
    await Task.WhenAll(ImageConversion.StopAsync(), operations.DrainAsync()).ConfigureAwait(false);
    Settings.Stop();
    Pdf.Release(); Resources.Release(); Batch.Release(); operations.Release();
  }

  private string? GetRecognitionTaskEngine() => Image.TaskEngine;
  private void SynchronizeBatchMode() => Batch.SynchronizeBatchMode();

  private async Task RefreshFeatureCatalogStatesAsync(CancellationToken cancellationToken)
  {
    await Image.RefreshCatalogStateAsync(cancellationToken);
    operations.Publish(Batch.CurrentBatchState());
    await Pdf.RefreshCatalogStateAsync(cancellationToken);
  }

  public IReadOnlyList<PdfDocumentEntry> PdfDocuments => Pdf.PdfDocuments;
  internal Guid? CurrentImageSessionId => Image.CurrentImageSessionId;
  /// <summary>当前 pending 工程打开描述符（接线测试/Web 阶段状态投影消费）。</summary>
  internal WorkbenchImageOwner.ProjectOpenDescriptor? CurrentProjectOpen => Image.CurrentProjectOpen;
  internal ScreenshotCaptureScene? PendingScreenshotCaptureScene => Image.PendingScreenshotCaptureScene;
  internal ScreenshotCaptureScene? TakeScreenshotCaptureScene(Guid sessionId) => Image.TakeScreenshotCaptureScene(sessionId);
  public Task<RecognitionTextLayerState?> PreparePinnedTextLayerAsync(Guid sessionId, long revision, string imagePath, CancellationToken cancellationToken = default) => Image.PreparePinnedTextLayerAsync(sessionId, revision, imagePath, cancellationToken);
  /// <summary>#238 pinEdit：单编辑槽会话建立与宿主事件转发。</summary>
  internal Task<Guid?> TryOpenPinEditSessionAsync(Guid pinId, byte[] png, CancellationToken cancellationToken = default,
    IReadOnlyList<WorkbenchExclusionBox>? excludeBoxes = null) => Image.TryOpenPinEditSessionAsync(pinId, png, cancellationToken, excludeBoxes);
  internal void PublishPinHistory() => Image.PublishPinHistory();
  internal event Action<Guid, long, Guid>? PinSnapshotApplied
  {
    add => Image.PinSnapshotApplied += value;
    remove => Image.PinSnapshotApplied -= value;
  }
  internal event Action<Guid>? PinEditSessionClosed
  {
    add => Image.PinEditSessionClosed += value;
    remove => Image.PinEditSessionClosed -= value;
  }
  internal event Action? PinManagerRequested
  { add => Image.PinManagerRequested += value; remove => Image.PinManagerRequested -= value; }

  internal event Func<PinHistoryImage, Task>? PinHistoryReopenRequested
  {
    add => Image.PinHistoryReopenRequested += value;
    remove => Image.PinHistoryReopenRequested -= value;
  }
  internal static IReadOnlyList<ScreenshotRecognitionModeEntry> BuildSelectionModeEntries(RecognitionSelectionSnapshot? selection) => WorkbenchImageOwner.BuildSelectionModeEntries(selection);
  internal static string? EffectiveModeIdOrDefault(RecognitionSelectionSnapshot? snapshot, string? taskEngine, bool requireUsable) => WorkbenchSelectionOwner.EffectiveModeIdOrDefault(snapshot, taskEngine, requireUsable);
  public Task<bool> RequestCloseAllPdfAsync() => Pdf.RequestCloseAllPdfAsync();
  internal void EndHotkeyRecording() => Settings.EndHotkeyRecording();
  internal Task RefreshRecognitionCatalogAsync(CancellationToken cancellationToken, bool forceReload = true) =>
    forceReload ? Settings.RefreshRecognitionCatalogAsync(cancellationToken)
      : StartCatalogRefresh().WaitAsync(cancellationToken);
}


internal sealed class PinnedTextPreparationException(string message) : Exception(message);

/// <summary>#238 4 张钉图同时上限：专属 problem（C6 用户可见文案）。</summary>
internal sealed class PinLimitReachedException : InvalidOperationException
{
  public PinLimitReachedException() : base("最多同时打开四张钉图，请先关闭一张。") { }
}
