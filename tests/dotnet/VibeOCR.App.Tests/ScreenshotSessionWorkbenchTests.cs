using System.Text.Json;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using VibeOCR.App.Features.Pdf;
using VibeOCR.App.Features.QrCode;
using VibeOCR.App.Features.Pins;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Features.Settings;
using VibeOCR.App.Features.Shell;
using VibeOCR.App.Inference;
using VibeOCR.App.ViewModels;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Xunit;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;

namespace VibeOCR.App.Tests;

/// <summary>
/// #106 纯截图会话契约：捕获零 OCR、内容修订失效、旧 revision/旧会话拒绝、
/// 显式识别只消费编辑器导出的最终 PNG、迟到响应不覆盖新会话。
/// </summary>
public sealed class ScreenshotSessionWorkbenchTests
{
  [Theory]
  [InlineData("data:text/html;charset=utf-8;base64,PGI+dGVzdDwvYj4=", true)]
  [InlineData("data:text/html,<script>alert(1)</script>", false)]
  [InlineData("https://example.invalid", false)]
  [InlineData("about:blank", false)]
  public void PinnedNavigationAcceptsOnlyTheHostGeneratedDocument(string uri, bool allowed)
  {
    const string expected = "data:text/html;charset=utf-8;base64,PGI+dGVzdDwvYj4=";
    Assert.Equal(allowed, PinnedImageWindow.IsDocumentNavigationAllowed(uri, expected));
    Assert.False(PinnedImageWindow.IsDocumentNavigationAllowed(uri, null));
  }

  private static readonly byte[] AnnotationPng = Convert.FromBase64String(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
  private static readonly byte[] CaptureBytes = [9, 8, 7, 6, 5];

  private sealed class FixedCaptureInput : IInputService
  {
    public int CaptureCalls;
    public bool CancelCapture;
    public bool FailCapture;
    public ScreenshotSelectionAction? SelectionAction;
    public byte[] Data = CaptureBytes;
    public byte[] FileData = CaptureBytes;
    public TaskCompletionSource? CaptureGate;
    public Task<RecognitionInput?>? ClipboardRead { get; init; }

    public Task<RecognitionInput?> PickFileAsync(CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(new RecognitionInput(FileData, "image/png", "capture.png", "file"));

    public Task<RecognitionInput?> ReadClipboardAsync(CancellationToken cancellationToken) =>
      ClipboardRead ?? Task.FromResult<RecognitionInput?>(null);

    public async Task<RecognitionInput?> CaptureScreenAsync(CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref CaptureCalls);
      if (FailCapture) throw new IOException("Synthetic capture failed.");
      if (CancelCapture) return null;
      if (CaptureGate is { } gate) await gate.Task;
      return new RecognitionInput(Data, "image/bmp", "screenshot.bmp", "screenshot")
      {
        SelectionAction = SelectionAction,
      };
    }

    public Task<RecognitionInput?> CaptureScrollingScreenAsync(CancellationToken cancellationToken) =>
      CaptureScreenAsync(cancellationToken);

    public Task<RecognitionInput?> ReadDroppedFileAsync(
      string path, CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(null);
  }

  /// <summary>Records submitted uploads; every submit completes with raw text.</summary>
  private class RecordingRecognitionClient : InferenceClientStub
  {
    public List<IReadOnlyList<byte>> UploadedContent { get; } = [];
    public List<string?> UploadedMediaTypes { get; } = [];

    /// <summary>成功 outcome 的 payload；子类可覆盖以模拟空文本/纯结构化结果。</summary>
    protected virtual Dictionary<string, JsonElement> OutcomePayload() => new()
    {
      ["raw_text"] = JsonSerializer.SerializeToElement("session text"),
    };

    public override Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken)
    {
      UploadedContent.AddRange(uploads.Values.Select(upload => upload.Content));
      UploadedMediaTypes.AddRange(uploads.Values.Select(upload => upload.ContentType));
      return Task.FromResult(new JobRef
      {
        JobId = "job-session",
        Items =
        (JobItem[])[
          new JobItem
          {
            ItemId = "it-0",
            ClientItemKey = request.Items[0].ClientItemKey,
            Ordinal = 0,
            DisplayName = request.Items[0].DisplayName,
            State = ItemState.Queued,
          },
        ],
      });
    }

    public override Task<JobUpdate> ObserveAsync(
      string jobId,
      int afterSequence,
      CancellationToken cancellationToken) => Task.FromResult(new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Interactive,
          State = JobState.Completed,
        },
        Events = Array.Empty<StageEvent>(),
        Outcomes =
        (ItemOutcome[])[
          new ItemOutcome
          {
            ItemId = "it-0",
            State = ItemState.Succeeded,
            Attempt = 1,
            PayloadType = "ocr.v1",
            Payload = OutcomePayload(),
          },
        ],
        ThroughSequence = afterSequence,
      });
  }

  /// <summary>#110：真实成功但 raw_text 为空（如公式零输出）。</summary>
  private sealed class EmptyTextRecognitionClient : RecordingRecognitionClient
  {
    protected override Dictionary<string, JsonElement> OutcomePayload() => new()
    {
      ["raw_text"] = JsonSerializer.SerializeToElement(""),
    };
  }

  /// <summary>#110：空文本且仅有非文本结构化区块（公式）。</summary>
  private sealed class EmptyTextStructuredRecognitionClient : RecordingRecognitionClient
  {
    protected override Dictionary<string, JsonElement> OutcomePayload() => new()
    {
      ["raw_text"] = JsonSerializer.SerializeToElement(""),
      ["content_list"] = JsonSerializer.SerializeToElement(new object[]
      {
        new { type = "formula", text = "a+b", bbox = (int[]?)null, block_id = "formula-0" },
      }),
    };
  }

  private sealed class SubmitBlockingRecognitionClient : RecordingRecognitionClient
  {
    private readonly TaskCompletionSource completion = new(
      TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Completion => completion.Task;
    public TaskCompletionSource Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<JobCommand> SettledCancellation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Complete() => completion.TrySetResult();

    public override async Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken)
    {
      _ = await base.SubmitAsync(request, uploads, cancellationToken);
      Accepted.TrySetResult();
      await completion.Task.WaitAsync(cancellationToken);
      return new JobRef
      {
        JobId = "job-session",
        Items =
        (JobItem[])[
          new JobItem
          {
            ItemId = "it-0",
            ClientItemKey = request.Items[0].ClientItemKey,
            Ordinal = 0,
            DisplayName = request.Items[0].DisplayName,
            State = ItemState.Queued,
          },
        ],
      };
    }

    public override Task<JobCommandResult> CommandAsync(JobCommand command, CancellationToken cancellationToken)
    {
      SettledCancellation.TrySetResult(command);
      return Task.FromException<JobCommandResult>(new InferenceClientException(
        HttpV2ErrorCode.JobNotCancellable, "Synthetic job already completed", retryable: false));
    }
  }

  private sealed class HandoffSelectionClient : RecordingRecognitionClient
  {
    public bool BlockSelection;
    public bool SelectionCancelled;
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken)
    {
      if (!BlockSelection) return await base.GetHealthAsync(cancellationToken);
      Started.TrySetResult();
      try { await Released.Task.WaitAsync(cancellationToken); }
      catch (OperationCanceledException) { SelectionCancelled = true; throw; }
      throw new NotSupportedException("Legacy catalog test fixture.");
    }
  }

  private static WorkbenchAnnotationLease UploadAnnotation(
    WorkbenchAnnotationStore store,
    byte[] png) =>
    store.UploadPngAsync(
        new MemoryStream(png),
        TestContext.Current.CancellationToken)
      .GetAwaiter().GetResult();

  private static DesktopWorkbenchCommandHandler CreateHandler(
    RecognitionViewModel recognition,
    string resourceRoot,
    WorkbenchResourceBroker broker,
    WorkbenchAnnotationStore annotationStore,
    SettingsViewModel? settings = null,
    IAnnotatedImagePlatform? platform = null,
    Func<bool>? inferenceAttached = null,
    Func<string?>? supervisorInstanceId = null,
    Func<RecognitionViewModel>? textLayerRecognitionFactory = null,
    Action<WorkbenchAnnotationFile, Guid, long, RecognitionTextLayerState?,
      IReadOnlyList<WorkbenchExclusionBox>>? pinScreenshot = null,
    Func<CancellationToken, Task>? ensureRuntimeReady = null,
    IPinHistoryRecorder? pinHistory = null,
    ISystemImportReader? systemImportReader = null,
    PdfViewModel? pdf = null) => new(
      () => recognition,
      static () => throw new InvalidOperationException(),
      static () => throw new InvalidOperationException(),
      () => pdf ?? throw new InvalidOperationException(),
      settings is null
        ? static () => throw new InvalidOperationException()
        : () => settings,
      () => new ShellViewModel(new StubHotkeyRegistrar(), new StubStartupRegistrar()),
      static () => throw new InvalidOperationException(),
      new DiagnosticsViewModel("test", new PrerequisiteReport([])),
      broker,
      resourceRoot,
      static () => 0,
      annotationStore,
      platform,
      inferenceAttached,
      supervisorInstanceId,
      textLayerRecognitionFactory,
      pinScreenshot, ensureRuntimeReady: ensureRuntimeReady, pinHistory: pinHistory, systemImportReader: systemImportReader);

  private class CompletedImageSelectionClient : SelectionSubmitClient
  {
    protected override Dictionary<string, JsonElement> OutcomePayload()
    {
      Dictionary<string, JsonElement> payload = base.OutcomePayload();
      string pipeline = Requests[^1].Pipeline.PipelineId;
      if (pipeline is "TABLE_RECOGNITION" or "paddle_table")
        payload["content_list"] = JsonSerializer.SerializeToElement(new[]
        {
          new { type = "table", html = "<table><tr><td>selection text</td></tr></table>" },
        });
      else if (pipeline == "FORMULA_RECOGNITION")
        payload["content_list"] = JsonSerializer.SerializeToElement(new[] { new { type = "formula", text = "x+y" } });
      else
        payload["text_blocks"] = JsonSerializer.SerializeToElement(new[]
        {
          new { text = "selection text", bbox = new[] { 0, 0, 1000, 1000 } },
        });
      return payload;
    }
  }

  /// <summary>paddle_table 目录声明 device 选项的识别提交客户端。</summary>
  private sealed class PaddleTableDeviceClient : CompletedImageSelectionClient
  {
    public override async Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken)
    {
      Wire.Health health = await base.GetHealthAsync(cancellationToken);
      Wire.RecognitionModeCatalog catalog = health.CapabilityDescriptors!
        .Single(descriptor => descriptor.RecognitionModeCatalog is not null)
        .RecognitionModeCatalog!;
      return health with
      {
        CapabilityDescriptors = (VibeOCR.Runtime.Contracts.Generated.Wire.CapabilityDescriptor[])[.. health.CapabilityDescriptors!.Select(descriptor =>
          descriptor.RecognitionModeCatalog is null ? descriptor : descriptor with
          {
            RecognitionModeCatalog = catalog with
            {
              Modes = (VibeOCR.Runtime.Contracts.Generated.Wire.RecognitionModeDescriptor[])[.. catalog.Modes.Select(mode =>
                mode.Id == Wire.RecognitionModeId.PaddleTable
                  ? mode with { SupportedOptions = (string[])["device"] }
                  : mode)],
            },
          })],
      };
    }
  }

  private sealed class RefreshingImageSelectionClient : SelectionSubmitClient
  {
    public bool RemoveModeCapability;
    public bool TableUnavailable;
    public bool TableProductDamaged;
    public string DefaultMode = "paddle_table";

    public override async Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken)
    {
      Wire.Health health = await base.GetHealthAsync(cancellationToken);
      if (RemoveModeCapability) return health with { Capabilities = [], CapabilityDescriptors = [] };
      health = health with
      {
        Capabilities = (string[])[.. health.Capabilities!, RuntimeSelectionService.DefaultRecognitionModeCapability],
      };
      if (!TableUnavailable && !TableProductDamaged) return health;
      Wire.CapabilityDescriptor descriptor = health.CapabilityDescriptors!.Single();
      Wire.RecognitionModeCatalog catalog = descriptor.RecognitionModeCatalog!;
      return health with
      {
        CapabilityDescriptors = (VibeOCR.Runtime.Contracts.Generated.Wire.CapabilityDescriptor[])[descriptor with
        {
          RecognitionModeCatalog = catalog with
          {
            Modes = (VibeOCR.Runtime.Contracts.Generated.Wire.RecognitionModeDescriptor[])[.. catalog.Modes.Select(mode => mode.Id == Wire.RecognitionModeId.PaddleTable
              ? mode with {
                  Availability = Wire.RecognitionModeAvailability.Unavailable,
                  ReasonCode = TableProductDamaged ? "product_runtime_damaged" : mode.ReasonCode,
                } : mode)],
          },
        }],
      };
    }

    public override Task<SettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken) =>
      Task.FromResult(new SettingsSnapshot
      {
        Extra = new Dictionary<string, JsonElement>
        {
          ["default_recognition_mode"] = JsonSerializer.SerializeToElement(DefaultMode),
        },
      });
  }

  [Theory]
  [InlineData("recognition", true)]
  [InlineData("recognition", false)]
  [InlineData("imageEdit", true)]
  [InlineData("imageEdit", false)]
  public async Task CompletedImageLegacyModeRefusesCatalogLossAfterReadiness(
    string scope, bool removeModeCapability)
  {
    string root = TemporaryRoot();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    try
    {
      var inference = new RefreshingImageSelectionClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations, settings,
        inferenceAttached: () => true, ensureRuntimeReady: async ct =>
        {
          entered.TrySetResult();
          await release.Task.WaitAsync(ct);
        });
      await handler.ExecuteAsync(new SetThemeCommand(WorkbenchTheme.Light), TestContext.Current.CancellationToken);
      var captured = new TaskCompletionSource<RecognitionScreenshotSessionState>(TaskCreationOptions.RunContinuationsAsynchronously);
      handler.StateChanged += state =>
      {
        RecognitionScreenshotSessionState? session = state switch
        {
          RecognitionWorkbenchState r when scope == "recognition" && !r.IsBusy => r.ScreenshotSession,
          ImageEditWorkbenchState e when scope == "imageEdit" && !e.IsBusy => e.ScreenshotSession,
          _ => null,
        };
        if (session is not null) captured.TrySetResult(session);
      };
      await handler.ExecuteAsync(scope == "recognition"
        ? new OpenRecognitionImageForEditCommand() : new SelectImageEditFileCommand(),
        TestContext.Current.CancellationToken);
      RecognitionScreenshotSessionState session = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      // 同时覆盖旧命令的显式任务覆盖与继承默认；两者都必须保留解析后的模式身份。
      await handler.ExecuteAsync(new SetTaskEngineCommand(removeModeCapability ? "paddle_table" : null),
        TestContext.Current.CancellationToken);
      WorkbenchAnnotationLease lease = UploadAnnotation(annotations, AnnotationPng);
      using var terminal = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && (state.StatusCode == "recognition.modeUnavailable" || state.Result is not null));
      WorkbenchCommand command = scope == "recognition"
        ? new RecognizeScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, Guid.Parse(session.SessionId), session.Revision, [])
        : new RecognizeImageEditImageCommand(lease.ResourceUri.AbsoluteUri, Guid.Parse(session.SessionId), session.Revision, []);
      Assert.Null((await handler.ExecuteAsync(command, TestContext.Current.CancellationToken)).Error);
      await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      Assert.Null((await handler.ExecuteAsync(new SetTaskEngineCommand("paddle_text"), TestContext.Current.CancellationToken)).Error);
      inference.RemoveModeCapability = removeModeCapability;
      inference.TableUnavailable = !removeModeCapability;
      // 普通目录刷新，不触发maintenance或会话代际失效。
      Assert.True(await settings.RefreshSelectionAsync(TestContext.Current.CancellationToken));
      release.TrySetResult();
      RecognitionWorkbenchState result = await terminal.Task;
      Assert.Empty(inference.Requests);
      Assert.Empty(inference.UploadedContent);
      Assert.Equal("recognition.modeUnavailable", result.StatusCode);
    }
    finally { release.TrySetResult(); Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData("recognition")]
  [InlineData("imageEdit")]
  public async Task ProductDamagedDefaultModeSurfacesDedicatedTerminalStatus(string scope)
  {
    // 准备期间目录变为产品损坏时，拒绝已接受的操作且不提交推理请求。
    string root = TemporaryRoot();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    try
    {
      var inference = new RefreshingImageSelectionClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations, settings,
        inferenceAttached: () => true, ensureRuntimeReady: async ct =>
        {
          entered.TrySetResult();
          await release.Task.WaitAsync(ct);
        });
      await handler.ExecuteAsync(new SetThemeCommand(WorkbenchTheme.Light), TestContext.Current.CancellationToken);
      var captured = new TaskCompletionSource<RecognitionScreenshotSessionState>(TaskCreationOptions.RunContinuationsAsynchronously);
      handler.StateChanged += state =>
      {
        RecognitionScreenshotSessionState? session = state switch
        {
          RecognitionWorkbenchState r when scope == "recognition" && !r.IsBusy => r.ScreenshotSession,
          ImageEditWorkbenchState e when scope == "imageEdit" && !e.IsBusy => e.ScreenshotSession,
          _ => null,
        };
        if (session is not null) captured.TrySetResult(session);
      };
      await handler.ExecuteAsync(scope == "recognition"
        ? new OpenRecognitionImageForEditCommand() : new SelectImageEditFileCommand(),
        TestContext.Current.CancellationToken);
      RecognitionScreenshotSessionState session = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      WorkbenchAnnotationLease lease = UploadAnnotation(annotations, AnnotationPng);
      using var terminal = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.productRuntimeDamaged");
      WorkbenchCommand command = scope == "recognition"
        ? new RecognizeScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, Guid.Parse(session.SessionId), session.Revision, [])
        : new RecognizeImageEditImageCommand(lease.ResourceUri.AbsoluteUri, Guid.Parse(session.SessionId), session.Revision, []);
      Assert.Null((await handler.ExecuteAsync(command, TestContext.Current.CancellationToken)).Error);
      await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      inference.TableProductDamaged = true;
      Assert.True(await settings.RefreshSelectionAsync(TestContext.Current.CancellationToken));
      release.TrySetResult();
      RecognitionWorkbenchState result = await terminal.Task;
      Assert.Empty(inference.Requests);
      Assert.Empty(inference.UploadedContent);
      Assert.Equal("recognition.productRuntimeDamaged", result.StatusCode);
    }
    finally { release.TrySetResult(); Directory.Delete(root, recursive: true); }
  }

  private static WorkbenchCommand ParseImageRecognitionCommand(
    string scope, Guid sessionId, long revision, string resourceUri, object? modeId)
  {
    Guid bridgeSession = Guid.NewGuid();
    return WorkbenchBridgeCodec.ParseCommand(JsonSerializer.Serialize(new
    {
      version = 2, kind = "request", id = Guid.NewGuid(), type = "app.command",
      payload = new
      {
        sessionId = bridgeSession,
        command = new
        {
          scope, action = "recognizeScreenshotImage",
          arguments = new { resourceUri, sessionId, revision, excludeBoxes = Array.Empty<object>(), modeId },
        },
      },
    }), bridgeSession).Command;
  }

  [Theory]
  [InlineData("recognition", "paddle_text", "OCR", true)]
  [InlineData("recognition", "paddle_table", "TABLE_RECOGNITION", true)]
  [InlineData("imageEdit", "paddle_text", "OCR", true)]
  [InlineData("imageEdit", "paddle_table", "TABLE_RECOGNITION", true)]
  [InlineData("recognition", "paddle_table", "TABLE_RECOGNITION", false)]
  [InlineData("imageEdit", "paddle_table", "TABLE_RECOGNITION", false)]
  public async Task CompletedImageExplicitModeKeepsFrozenPixelsAndModeDuringReadiness(
    string scope, string modeId, string pipeline, bool explicitMode)
  {
    string root = TemporaryRoot();
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    try
    {
      var inference = new CompletedImageSelectionClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations, settings,
        inferenceAttached: () => true, ensureRuntimeReady: async ct =>
        {
          ready.TrySetResult();
          await release.Task.WaitAsync(ct);
        });
      var captured = new TaskCompletionSource<RecognitionScreenshotSessionState>(TaskCreationOptions.RunContinuationsAsynchronously);
      handler.StateChanged += state =>
      {
        RecognitionScreenshotSessionState? session = state switch
        {
          RecognitionWorkbenchState r when scope == "recognition" && !r.IsBusy => r.ScreenshotSession,
          ImageEditWorkbenchState e when scope == "imageEdit" && !e.IsBusy => e.ScreenshotSession,
          _ => null,
        };
        if (session is not null) captured.TrySetResult(session);
      };
      await handler.ExecuteAsync(scope == "recognition"
        ? new OpenRecognitionImageForEditCommand() : new SelectImageEditFileCommand(),
        TestContext.Current.CancellationToken);
      RecognitionScreenshotSessionState session = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      WorkbenchAnnotationLease lease = UploadAnnotation(annotations, AnnotationPng);
      if (!explicitMode) await handler.ExecuteAsync(new SetTaskEngineCommand(modeId), TestContext.Current.CancellationToken);
      using var completed = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.Result is not null);
      WorkbenchCommand command = explicitMode
        ? ParseImageRecognitionCommand(scope, Guid.Parse(session.SessionId), session.Revision, lease.ResourceUri.AbsoluteUri, modeId)
        : scope == "recognition"
          ? new RecognizeScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, Guid.Parse(session.SessionId), session.Revision, [])
          : new RecognizeImageEditImageCommand(lease.ResourceUri.AbsoluteUri, Guid.Parse(session.SessionId), session.Revision, []);
      WorkbenchCommandOutcome outcome = await handler.ExecuteAsync(command, TestContext.Current.CancellationToken);
      Assert.Null(outcome.Error);
      await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      await handler.ExecuteAsync(new SetTaskEngineCommand("paddle_text"), TestContext.Current.CancellationToken);
      release.TrySetResult();
      RecognitionWorkbenchState result = await completed.Task;
      Assert.Equal(pipeline, Assert.Single(inference.Requests).Pipeline.PipelineId);
      Assert.Equal(AnnotationPng, Assert.Single(inference.UploadedContent));
      Assert.Equal(recognition.ResultInput!.Data, Assert.Single(inference.UploadedContent));
      Assert.NotNull(result.StructuredResult);
      if (pipeline == "OCR") Assert.NotNull(result.ResultImage);
      else Assert.Null(result.ResultImage); // 表格/公式不把输入图伪装成文字行框参考图。
      using JsonDocument wire = JsonDocument.Parse(WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
        new WorkbenchStateEnvelope(1, "recognition", WorkbenchStateChange.Replace, result)));
      JsonElement modes = wire.RootElement.GetProperty("payload").GetProperty("state").GetProperty("recognitionModes");
      // 两个分类入口保持原有顺序，缺少默认文字模式时另有显式当次选项。
      Assert.Equal("文字识别", modes[0].GetProperty("displayName").GetString());
      Assert.Equal("paddle_table", modes[1].GetProperty("modeId").GetString());
      Assert.Contains(modes.EnumerateArray(), mode =>
        mode.GetProperty("modeId").GetString() == modeId &&
        mode.GetProperty("availability").GetString() == "ready");
      Assert.Equal(AnnotationPng.LongLength, result.Input!.ByteLength);
    }
    finally { release.TrySetResult(); Directory.Delete(root, recursive: true); }
  }

  // 首次打开缺一张缩略图。保存模式选项时会在 PDF 兼容路径再次读取。
  private sealed class DelayedThumbnailClient : InferenceClientStub, IPdfFileSource
  {
    public bool Hold { get; set; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<byte[]> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string?> PickFileAsync(CancellationToken ct) => throw new NotSupportedException();
    public override Task<Wire.Health> GetHealthAsync(CancellationToken ct) => throw new NotSupportedException();
    public override Task<PdfSessionOpenResult> OpenPdfSessionAsync(string path, string? password, CancellationToken ct) =>
      Task.FromResult(new PdfSessionOpenResult("compat", 1, path));
    public override Task ClosePdfSessionAsync(string sessionId, CancellationToken ct) => Task.CompletedTask;
    public override Task<byte[]> RenderPdfPageAsync(string sessionId, int page, int size, CancellationToken ct)
    {
      if (size != 160 || !Hold) return Task.FromResult(Array.Empty<byte>());
      Started.TrySetResult();
      return Release.Task.WaitAsync(ct);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task SavingOptionsCannotReplayAnAbandonedReadAfterPdfRendering(bool replace)
  {
    var ct = TestContext.Current.CancellationToken;
    string root = TemporaryRoot();
    var read = new TaskCompletionSource<RecognitionInput?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var pdfClient = new DelayedThumbnailClient();
    try
    {
      var client = new PaddleTableDeviceClient();
      var settings = new SettingsViewModel(client);
      await settings.LoadSelectionAsync(ct);
      var inputs = new FixedCaptureInput { ClipboardRead = read.Task };
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var pdf = new PdfViewModel(pdfClient, pdfClient);
      await using var handler = CreateHandler(new RecognitionViewModel(client, inputs), root, broker,
        annotations, settings, inferenceAttached: () => true, pdf: pdf);
      await using var app = new WorkbenchApplication([], WorkbenchRoute.Recognition, handler);
      async Task Run(WorkbenchCommand command) =>
        Assert.Null((await app.ExecuteAsync(new WorkbenchCommandEnvelope(Guid.NewGuid(), command), ct)).Error);
      async Task<RecognitionWorkbenchState> Snapshot() =>
        Assert.IsType<RecognitionWorkbenchState>((await app.BootstrapAsync(ct)).States
          .Single(state => state.Scope == "recognition").State);
      await Run(new OpenDroppedPdfCommand(Path.Combine(root, "compat.pdf")));
      Assert.True(pdf.HasSession);
      Assert.False(pdf.CanDemandPages);
      using var initial = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.Result is not null);
      await Run(new SelectRecognitionImageCommand());
      var original = await initial.Task;
      await Run(new UpdateRecognitionLineCommand(original.StructuredResult!.Url, 0, "selection text", "金额 1120.30"));
      var edited = await Snapshot();
      await Run(new ReadRecognitionClipboardCommand());
      Assert.True((await Snapshot()).IsBusy);
      pdfClient.Hold = true;
      var save = Run(new SetRecognitionOptionsCommand("paddle_table", new PaddleModeOptions { Device = "directml" }));
      try
      {
        await pdfClient.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        using var settled = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
        if (replace) read.SetResult(new RecognitionInput(AnnotationPng, "image/png", "next.png", "clipboard"));
        else read.SetException(new InvalidDataException());
        var current = await settled.Task;
        Assert.Equal(replace ? "recognition.completed" : "recognition.failed", current.StatusCode);
        pdfClient.Release.SetResult(AnnotationPng);
        await save;
        var after = await Snapshot();
        Assert.False(after.IsBusy);
        Assert.Equal(current.StatusCode, after.StatusCode);
        Assert.Equal(current.StructuredResult, after.StructuredResult);
        Assert.Equal(!replace, edited.StructuredResult == after.StructuredResult);
        await Run(new UpdateRecognitionLineCommand(after.StructuredResult!.Url, 0,
          replace ? "selection text" : "金额 1120.30", "已复核"));
        Assert.Equal(replace ? 2 : 1, client.Requests.Count);
      }
      finally
      {
        read.TrySetResult(null);
        pdfClient.Release.TrySetResult(AnnotationPng);
        await save;
      }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task PaddleTableDeviceOptionFailsClosedPersistsAndSubmitsOnTheWire()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new PaddleTableDeviceClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations, settings,
        inferenceAttached: () => true);

      // 目录未声明 device 的模式 fail closed 拒绝；#270 后 paddle_formula
      // 本身已退役，落在 mode_unavailable 拒绝路径上（可改选恢复）。
      WorkbenchCommandOutcome refused = await handler.ExecuteAsync(
        new SetRecognitionOptionsCommand("paddle_formula", new PaddleModeOptions { Device = "directml" }),
        TestContext.Current.CancellationToken);
      Assert.Equal("recognition_mode_retired", refused.Error?.Code);
      Assert.Empty(inference.Requests);

      Assert.Null((await handler.ExecuteAsync(
        new SetRecognitionOptionsCommand("paddle_table", new PaddleModeOptions { Device = "directml" }),
        TestContext.Current.CancellationToken)).Error);

      using var captured = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new OpenRecognitionImageForEditCommand(), TestContext.Current.CancellationToken);
      RecognitionWorkbenchState session = await captured.Task;
      WorkbenchAnnotationLease lease = UploadAnnotation(annotations, AnnotationPng);
      using var completed = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.Result is not null);
      Assert.Null((await handler.ExecuteAsync(ParseImageRecognitionCommand("recognition",
        Guid.Parse(session.ScreenshotSession!.SessionId), session.ScreenshotSession.Revision, lease.ResourceUri.AbsoluteUri, "paddle_table"),
        TestContext.Current.CancellationToken)).Error);
      RecognitionWorkbenchState result = await completed.Task;
      SubmitRequest request = Assert.Single(inference.Requests);
      Assert.Equal("TABLE_RECOGNITION", request.Pipeline.PipelineId);
      Assert.Equal("directml", request.Pipeline.Options["device"].GetString());
      Assert.Null(request.Pipeline.Engine);
      Assert.NotNull(result.StructuredResult);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData("paddle_text")]
  [InlineData("missing_mode")]
  public async Task CompletedImageUnavailableModePreservesInputAndUploadLease(string modeId)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new SelectionSubmitClient(textReady: false);
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations, settings,
        inferenceAttached: () => true);
      using var captured = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new OpenRecognitionImageForEditCommand(), TestContext.Current.CancellationToken);
      RecognitionWorkbenchState before = await captured.Task;
      RecognitionInput original = recognition.CurrentInput!;
      WorkbenchAnnotationLease lease = UploadAnnotation(annotations, AnnotationPng);
      WorkbenchCommandOutcome refused = await handler.ExecuteAsync(ParseImageRecognitionCommand("recognition",
        Guid.Parse(before.ScreenshotSession!.SessionId), 0, lease.ResourceUri.AbsoluteUri, modeId),
        TestContext.Current.CancellationToken);
      Assert.Equal(modeId == "missing_mode" ? "recognition_mode_unknown" : "recognition_mode_unavailable", refused.Error?.Code);
      Assert.Empty(inference.Requests);
      Assert.Same(original, recognition.CurrentInput);
      // 模式拒绝必须发生在消费上传或改变会话基准之前，用户可修复后重试。
      using WorkbenchAnnotationFile retained = annotations.Take(lease.ResourceUri);
      Assert.True(File.Exists(retained.Path));
      WorkbenchCommandOutcome unchanged = await handler.ExecuteAsync(new SetTaskEngineCommand("paddle_table"),
        TestContext.Current.CancellationToken);
      RecognitionWorkbenchState after = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(unchanged.States));
      Assert.Equal(before.Input, after.Input);
      Assert.Equal(before.ScreenshotSession, after.ScreenshotSession);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData("recognition")]
  [InlineData("imageEdit")]
  public void CompletedImageBridgeRejectsMalformedExplicitMode(string scope)
  {
    foreach (object? value in new object?[] { null, "", " ", 1, new string('a', 65) })
      Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseImageRecognitionCommand(
        scope, Guid.NewGuid(), 0,
        "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef", value));
  }

  [Fact]
  public void BridgeParsesPinExclusionBoxesWithLegacyShapeAndStrictValidation()
  {
    Guid sessionId = Guid.NewGuid();
    string ResourceArguments(string? boxesJson) =>
      "{\"resourceUri\":\"https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef\"," +
      $"\"sessionId\":\"{sessionId}\",\"revision\":0{boxesJson}}}";
    WorkbenchCommandEnvelope Parse(string argumentsJson) =>
      VibeOCR.App.Web.WorkbenchBridgeCodec.ParseCommand(
        JsonSerializer.Serialize(new
        {
          version = 2,
          kind = "request",
          id = Guid.NewGuid(),
          type = "app.command",
          payload = new
          {
            sessionId,
            command = new
            {
              scope = "recognition",
              action = "pinScreenshotImage",
              arguments = JsonDocument.Parse(argumentsJson).RootElement,
            },
          },
        }),
        sessionId);

    // 真实 ParseCommand：带合法归一化盒子的新形状。
    PinScreenshotImageCommand parsed = Assert.IsType<PinScreenshotImageCommand>(
      Parse(ResourceArguments(
        ""","excludeBoxes":[{"x":1.5,"y":2,"width":3,"height":4}]"""))
      .Command);
    WorkbenchExclusionBox box = Assert.Single(parsed.ExcludeBoxes);
    Assert.Equal(new WorkbenchExclusionBox(1.5, 2, 3, 4), box);

    // 旧形状（无 excludeBoxes 字段）保持兼容：空排除区。
    PinScreenshotImageCommand legacy = Assert.IsType<PinScreenshotImageCommand>(
      Parse(ResourceArguments(null)).Command);
    Assert.Empty(legacy.ExcludeBoxes);

    // 非数组、非对象盒子、未知/缺失字段、越界、退化、非有限值、65 盒
    // 全部整体拒绝，不静默截断。
    string overflow = string.Join(",",
      Enumerable.Range(0, 65).Select(_ => "{\"x\":1,\"y\":1,\"width\":1,\"height\":1}"));
    string[] invalid =
    [
      ResourceArguments(""","excludeBoxes":{}"""),
      ResourceArguments(""","excludeBoxes":[{"x":1,"y":1}]"""),
      ResourceArguments(
        ""","excludeBoxes":[{"x":1,"y":1,"width":1,"height":1,"z":0}]"""),
      ResourceArguments(
        ""","excludeBoxes":[{"x":900,"y":1,"width":200,"height":1}]"""),
      ResourceArguments(
        ""","excludeBoxes":[{"x":1,"y":1,"width":0,"height":1}]"""),
      ResourceArguments(
        ""","excludeBoxes":[{"x":1,"y":1,"width":1e999,"height":1}]"""),
      ResourceArguments($""","excludeBoxes":[{overflow}]"""),
    ];
    foreach (string argumentsJson in invalid)
    {
      Assert.Throws<WorkbenchBridgeProtocolException>(() => Parse(argumentsJson));
    }
  }

  [Fact]
  public async Task PinDropsLinesIntersectingExclusionBoxesFromReadyLayer()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var textRecognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      RecognitionTextLayerState? pinnedLayer = null;
      IReadOnlyList<WorkbenchExclusionBox>? pinnedBoxes = null;
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true,
        supervisorInstanceId: () => "sup-pin-filter",
        textLayerRecognitionFactory: () => textRecognition,
        pinScreenshot: (file, _, _, layer, boxes) =>
        {
          file.Dispose();
          pinnedLayer = layer;
          pinnedBoxes = boxes;
        });
      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler, state => state.ScreenshotSession is not null && !state.IsBusy))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        Guid sessionId = Guid.Parse((await capturedAwaiter.Task).ScreenshotSession!.SessionId);

        // 合成结果：行“你好”[10,20,300,60] 与“world”[10,80,300,120]。
        using (var readyAwaiter = new RecognitionStateAwaiter(
          handler, state => state.TextLayer?.Status == "textlayer.ready"))
        {
          WorkbenchAnnotationLease prepareLease = UploadAnnotation(annotationStore, AnnotationPng);
          await handler.ExecuteAsync(new PrepareScreenshotTextLayerCommand(
            prepareLease.ResourceUri.AbsoluteUri, sessionId, 0),
            TestContext.Current.CancellationToken);
          RecognitionWorkbenchState ready = await readyAwaiter.Task;
          Assert.NotNull(ready.TextLayer?.Lines);
          Assert.Equal(2, ready.TextLayer.Lines.Count);
        }

        // 排除矩形 [5,75]-[305,125] 与“world”正面积相交，与“你好”仅隔离。
        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
        Assert.Null((await handler.ExecuteAsync(new PinScreenshotImageCommand(
          lease.ResourceUri.AbsoluteUri, sessionId, 0,
          (WorkbenchExclusionBox[])[new WorkbenchExclusionBox(5, 75, 300, 50)]),
          TestContext.Current.CancellationToken)).Error);
        Assert.NotNull(pinnedLayer);
        Assert.NotNull(pinnedLayer!.Lines);
        RecognitionTextLayerLine line = Assert.Single(pinnedLayer.Lines);
        Assert.Equal("你好", line.Text);
        Assert.Single(pinnedBoxes!);

        // 无排除矩形时保持旧行为：完整层传入。
        WorkbenchAnnotationLease plainLease = UploadAnnotation(annotationStore, AnnotationPng);
        Assert.Null((await handler.ExecuteAsync(new PinScreenshotImageCommand(
          plainLease.ResourceUri.AbsoluteUri, sessionId, 0, []),
          TestContext.Current.CancellationToken)).Error);
        Assert.NotNull(pinnedLayer!.Lines);
        Assert.Equal(2, pinnedLayer.Lines.Count);
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task TwoPinsOwnIndependentImagesAndShareOneExplicitTextTask(bool initiallyAttached)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var textRecognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      var pins = new List<WorkbenchAnnotationFile>();
      bool attached = initiallyAttached;
      int preparations = 0;
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => attached,
        supervisorInstanceId: () => "sup-pin",
        textLayerRecognitionFactory: () => textRecognition,
        pinScreenshot: (file, _, _, _, _) => pins.Add(file),
        ensureRuntimeReady: _ =>
        {
          preparations++;
          attached = true;
          return Task.CompletedTask;
        });
      try
      {
        using var capturedAwaiter = new RecognitionStateAwaiter(
          handler, state => state.ScreenshotSession is not null && !state.IsBusy);
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        Guid sessionId = Guid.Parse((await capturedAwaiter.Task).ScreenshotSession!.SessionId);

        for (int index = 0; index < 2; index++)
        {
          WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
          WorkbenchCommandOutcome result = await handler.ExecuteAsync(
            new PinScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0, []),
            TestContext.Current.CancellationToken);
          Assert.Null(result.Error);
        }
        Assert.Equal(2, pins.Count);
        Assert.NotEqual(pins[0].Path, pins[1].Path);
        Assert.Empty(inference.Requests); // pure pin never starts OCR

        using (var readyAwaiter = new RecognitionStateAwaiter(
          handler, state => state.TextLayer?.Status == "textlayer.ready"))
        {
          await handler.PreparePinnedTextLayerAsync(sessionId, 0, pins[0].Path,
            TestContext.Current.CancellationToken);
          Assert.Equal("windows_text", (await readyAwaiter.Task).TextLayer?.ModeId);
        }
        await handler.PreparePinnedTextLayerAsync(sessionId, 0, pins[1].Path,
          TestContext.Current.CancellationToken);
        Assert.Single(inference.Requests);
        Assert.Equal(1, preparations);

        string secondPath = pins[1].Path;
        pins[0].Dispose();
        Assert.True(File.Exists(secondPath));
        await handler.ExecuteAsync(
          new NotifyScreenshotSessionRevisionCommand(sessionId, 1),
          TestContext.Current.CancellationToken);
        Assert.Null(handler.InitialStates.OfType<RecognitionWorkbenchState>()
          .Single().TextLayer);
      }
      finally
      {
        foreach (WorkbenchAnnotationFile pin in pins) pin.Dispose();
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task ClosedSessionPinRecognizesItsFrozenPngWithoutRestoringOldEditorLayer()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      WorkbenchAnnotationFile? pin = null;
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true,
        supervisorInstanceId: () => "sup-pin",
        textLayerRecognitionFactory: () => new RecognitionViewModel(inference, inputs),
        pinScreenshot: (file, _, _, _, _) => pin = file);
      var invalidated = new List<(Guid SessionId, long Revision)>();
      var detachedSessions = new List<(Guid SessionId, long Revision)>();
      handler.ScreenshotTextLayerInvalidated += (id, revision) =>
        invalidated.Add((id, revision));
      handler.ScreenshotSessionDetached += (id, revision) =>
        detachedSessions.Add((id, revision));
      try
      {
        using var firstAwaiter = new RecognitionStateAwaiter(
          handler, state => state.ScreenshotSession is not null && !state.IsBusy);
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        Guid firstSession = Guid.Parse((await firstAwaiter.Task).ScreenshotSession!.SessionId);
        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
        Assert.Null((await handler.ExecuteAsync(
          new PinScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, firstSession, 0, []),
          TestContext.Current.CancellationToken)).Error);
        Assert.NotNull(pin);
        Assert.Empty(inference.Requests);

        await handler.ExecuteAsync(new CloseScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        Assert.Empty(invalidated);
        Assert.Contains((firstSession, 0L), detachedSessions);
        using var nextAwaiter = new RecognitionStateAwaiter(
          handler, state => state.ScreenshotSession is not null && !state.IsBusy);
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        Guid nextSession = Guid.Parse((await nextAwaiter.Task).ScreenshotSession!.SessionId);
        Assert.NotEqual(firstSession, nextSession);
        Assert.Empty(invalidated);

        RecognitionTextLayerState detached = Assert.IsType<RecognitionTextLayerState>(
          await handler.PreparePinnedTextLayerAsync(
            firstSession, 0, pin.Path, TestContext.Current.CancellationToken));
        Assert.Equal("textlayer.ready", detached.Status);
        Assert.Equal(firstSession.ToString("N"), detached.Binding?.SessionId);
        Assert.Equal(AnnotationPng, Assert.Single(inference.UploadedContent));
        Assert.Null(handler.InitialStates.OfType<RecognitionWorkbenchState>()
          .Single().TextLayer);
        Assert.Equal(nextSession.ToString("N"), handler.InitialStates
          .OfType<RecognitionWorkbenchState>().Single().ScreenshotSession?.SessionId);
        await handler.ExecuteAsync(new NotifyScreenshotSessionRevisionCommand(nextSession, 1),
          TestContext.Current.CancellationToken);
        Assert.Equal((nextSession, 0L), invalidated[^1]);
        Assert.DoesNotContain(invalidated, binding => binding.SessionId == firstSession);
      }
      finally { pin?.Dispose(); }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  private static string TemporaryRoot()
  {
    string root = Path.Combine(
      Path.GetTempPath(),
      $"vibeocr-session-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    return root;
  }

  /// <summary>状态广播与宿主事件之间只保证最终一致：短暂轮询等待。</summary>
  private static async Task UntilAsync(Func<bool> condition)
  {
    for (int attempt = 0; !condition(); attempt++)
    {
      if (attempt >= 150) throw new TimeoutException("Expected host event did not arrive.");
      await Task.Delay(20, TestContext.Current.CancellationToken);
    }
  }

  private sealed class RecognitionStateAwaiter : IDisposable
  {
    private readonly DesktopWorkbenchCommandHandler handler;
    private readonly Func<RecognitionWorkbenchState, bool> predicate;
    private readonly TaskCompletionSource<RecognitionWorkbenchState> ready =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RecognitionStateAwaiter(
      DesktopWorkbenchCommandHandler handler,
      Func<RecognitionWorkbenchState, bool> predicate)
    {
      this.handler = handler;
      this.predicate = predicate;
      handler.StateChanged += OnStateChanged;
    }

    public Task<RecognitionWorkbenchState> Task => ready.Task.WaitAsync(
      TimeSpan.FromSeconds(5),
      TestContext.Current.CancellationToken);

    private void OnStateChanged(WorkbenchState state)
    {
      if (state is RecognitionWorkbenchState recognition && predicate(recognition))
      {
        ready.TrySetResult(recognition);
      }
    }

    public void Dispose() => handler.StateChanged -= OnStateChanged;
  }

  [Fact]
  public async Task SceneRecognitionSurvivesEditorBridgeCancellationDuringHandoff()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new RecordingRecognitionClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference));
      using var captured = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
        TestContext.Current.CancellationToken);
      RecognitionWorkbenchState scene = await captured.Task;
      Assert.True(scene.ScreenshotSession!.SceneEditing);
      Guid sessionId = Guid.Parse(scene.ScreenshotSession.SessionId);
      WorkbenchAnnotationLease exported = UploadAnnotation(annotations, AnnotationPng);
      using var editorBridge = new CancellationTokenSource();
      int handoffs = 0;
      handler.ScreenshotSceneRecognitionHandoff += id =>
      {
        Assert.Equal(sessionId, id);
        handoffs++;
        editorBridge.Cancel();
      };
      using var terminal = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
      Assert.Null((await handler.ExecuteAsync(new RecognizeScreenshotImageCommand(
        exported.ResourceUri.AbsoluteUri, sessionId, 0, []), editorBridge.Token)).Error);
      RecognitionWorkbenchState completed = await terminal.Task;
      Assert.Equal(1, handoffs);
      Assert.True(editorBridge.IsCancellationRequested);
      Assert.NotNull(completed.Result);
      Assert.Equal(AnnotationPng, Assert.Single(inference.UploadedContent));
      Assert.False(completed.ScreenshotSession!.SceneEditing);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task HandedOffSceneStillHonorsUserCancellationAndApplicationDisposal(bool dispose)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new HandoffSelectionClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference));
      using var captured = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
        TestContext.Current.CancellationToken);
      Guid sessionId = Guid.Parse((await captured.Task).ScreenshotSession!.SessionId);
      WorkbenchAnnotationLease exported = UploadAnnotation(annotations, AnnotationPng);
      using var editorBridge = new CancellationTokenSource();
      handler.ScreenshotSceneRecognitionHandoff += _ => editorBridge.Cancel();
      inference.BlockSelection = true;
      Assert.Null((await handler.ExecuteAsync(new RecognizeScreenshotImageCommand(
        exported.ResourceUri.AbsoluteUri, sessionId, 0, []), editorBridge.Token)).Error);
      await inference.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      if (!dispose)
      {
        using var settled = new RecognitionStateAwaiter(handler,
          state => state.IsTerminal && state.StatusCode == "recognition.cancelled");
        Assert.Null((await handler.ExecuteAsync(new CancelRecognitionCommand(),
          TestContext.Current.CancellationToken)).Error);
        Assert.False((await settled.Task).IsBusy);
        await UntilAsync(() => inference.SelectionCancelled);
        inference.BlockSelection = false;
        inference.Released.TrySetResult();
        WorkbenchAnnotationLease retry = UploadAnnotation(annotations, AnnotationPng);
        using var completed = new RecognitionStateAwaiter(handler,
          state => !state.IsBusy && state.Result is not null);
        Assert.Null((await handler.ExecuteAsync(new RecognizeScreenshotImageCommand(
          retry.ResourceUri.AbsoluteUri, sessionId, 0, []),
          TestContext.Current.CancellationToken)).Error);
        Assert.NotNull((await completed.Task).Result);
        Assert.Equal(AnnotationPng, Assert.Single(inference.UploadedContent));
      }
      await handler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5),
        TestContext.Current.CancellationToken);
      if (dispose)
      {
        Assert.True(inference.SelectionCancelled);
        Assert.Empty(inference.UploadedContent);
        Assert.Null(recognition.Result);
      }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData("cancel")]
  [InlineData("revision")]
  [InlineData("close")]
  [InlineData("replace")]
  [InlineData("dispose")]
  public async Task ColdSceneHandoffCancelsOwnedReadinessWait(string action)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new RecordingRecognitionClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var readinessCleanup = new CancellationTokenSource();
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), inferenceAttached: () => false,
        ensureRuntimeReady: async ct =>
        {
          using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, readinessCleanup.Token);
          using var registration = ct.Register(() => cancelled.TrySetResult());
          entered.TrySetResult();
          await Task.Delay(Timeout.Infinite, wait.Token);
        });
      try
      {
        using var captured = new RecognitionStateAwaiter(handler,
          state => !state.IsBusy && state.ScreenshotSession is not null);
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState original = await captured.Task;
        Guid id = Guid.Parse(original.ScreenshotSession!.SessionId);
        WorkbenchAnnotationLease image = UploadAnnotation(annotations, AnnotationPng);
        using var sceneBridge = new CancellationTokenSource();
        handler.ScreenshotSceneRecognitionHandoff += _ => sceneBridge.Cancel();
        Assert.Null((await handler.ExecuteAsync(new RecognizeScreenshotImageCommand(
          image.ResourceUri.AbsoluteUri, id, 0, []), sceneBridge.Token)).Error);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(sceneBridge.IsCancellationRequested);
        Assert.False(cancelled.Task.IsCompleted);
        using var settled = new RecognitionStateAwaiter(handler,
          state => state.IsTerminal && state.StatusCode == "recognition.cancelled");
        WorkbenchCommandOutcome? outcome = null;
        switch (action)
        {
          case "cancel":
            outcome = await handler.ExecuteAsync(new CancelRecognitionCommand(),
              TestContext.Current.CancellationToken);
            break;
          case "revision":
            outcome = await handler.ExecuteAsync(new NotifyScreenshotSessionRevisionCommand(id, 1),
              TestContext.Current.CancellationToken);
            break;
          case "close":
            await handler.ExecuteAsync(new CloseScreenshotSessionCommand(),
              TestContext.Current.CancellationToken);
            break;
          case "replace":
            await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
              TestContext.Current.CancellationToken);
            break;
          case "dispose":
            await handler.DisposeAsync();
            break;
        }
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Empty(inference.UploadedContent);
        if (outcome is not null)
        {
          RecognitionWorkbenchState state = action == "cancel"
            ? await settled.Task
            : Assert.IsType<RecognitionWorkbenchState>(Assert.Single(outcome.States));
          Assert.Equal(original.ScreenshotSession.SessionId, state.ScreenshotSession!.SessionId);
          Assert.NotNull(state.Input);
          Assert.False(state.IsBusy);
        }
      }
      finally { readinessCleanup.Cancel(); }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ExplicitTextCapturePreparesRuntimeAfterCapture(bool preparationFails)
  {
    string root = TemporaryRoot();
    var inference = new CompletedImageSelectionClient();
    var inputs = new FixedCaptureInput();
    var recognition = new RecognitionViewModel(inference, inputs);
    bool attached = false;
    int preparations = 0;
    using var broker = new WorkbenchResourceBroker(root);
    using var annotations = new WorkbenchAnnotationStore(root);
    await using var handler = CreateHandler(recognition, root, broker, annotations,
      new SettingsViewModel(inference), inferenceAttached: () => attached,
      ensureRuntimeReady: _ =>
      {
        Assert.Equal(1, inputs.CaptureCalls);
        Assert.NotNull(recognition.CurrentInput);
        preparations++;
        if (preparationFails) throw new IOException("Synthetic preparation failed.");
        attached = true;
        return Task.CompletedTask;
      });
    using var completed = new RecognitionStateAwaiter(handler,
      state => !state.IsBusy && state.ScreenshotSession is not null);
    Assert.Null((await handler.ExecuteAsync(new CaptureScreenshotTextSessionCommand(),
      TestContext.Current.CancellationToken)).Error);
    RecognitionWorkbenchState state = await completed.Task;
    Assert.Equal(1, preparations);
    Assert.Equal(preparationFails ? "recognition.failed" : "recognition.session", state.StatusCode);
    Assert.Equal(!preparationFails, state.ScreenshotSession!.TextSelectionRequested);
    Assert.NotNull(state.Input);
    Assert.Empty(inference.Requests);
  }

  [Fact]
  public async Task FailedTextPreparationKeepsCapturedHistoryOwnership()
  {
    string root = TemporaryRoot();
    var inference = new CompletedImageSelectionClient();
    var recognition = new RecognitionViewModel(inference, new FixedCaptureInput
    { Data = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8) });
    using var broker = new WorkbenchResourceBroker(root);
    using var annotations = new WorkbenchAnnotationStore(root);
    var history = new PinHistoryStore(root);
    history.SetEnabled(true);
    bool preparationFails = true;
    await using var handler = CreateHandler(recognition, root, broker, annotations,
      new SettingsViewModel(inference), inferenceAttached: () => !preparationFails,
      pinHistory: history, ensureRuntimeReady: _ => preparationFails
        ? throw new IOException("Synthetic preparation failed.") : Task.CompletedTask);
    using var failed = new RecognitionStateAwaiter(handler,
      state => !state.IsBusy && state.StatusCode == "recognition.failed");
    await handler.ExecuteAsync(new CaptureScreenshotTextSessionCommand(), TestContext.Current.CancellationToken);
    RecognitionWorkbenchState state = await failed.Task;
    PinHistoryEntryState original = Assert.Single(history.Projection(null).Entries);
    preparationFails = false;
    WorkbenchAnnotationLease edited = UploadAnnotation(annotations, AnnotationPng);
    using var completed = new RecognitionStateAwaiter(handler,
      value => !value.IsBusy && value.Result is not null);
    Assert.Null((await handler.ExecuteAsync(new RecognizeScreenshotImageCommand(
      edited.ResourceUri.AbsoluteUri, Guid.Parse(state.ScreenshotSession!.SessionId), 0, []),
      TestContext.Current.CancellationToken)).Error);
    await completed.Task;
    PinHistoryEntryState updated = Assert.Single(history.Projection("selection").Entries);
    Assert.Equal(original.EntryId, updated.EntryId);
    Assert.NotEmpty(updated.RecognizedText!);
    Assert.Single(inference.Requests);
    await AssertHistoryImageAsync(history, HistoryPixels);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RejectedExplicitTextCaptureDoesNotPrepareRuntime(bool failed)
  {
    string root = TemporaryRoot();
    var inference = new CompletedImageSelectionClient();
    var inputs = new FixedCaptureInput { FailCapture = failed, CancelCapture = !failed };
    var recognition = new RecognitionViewModel(inference, inputs);
    int preparations = 0;
    using var broker = new WorkbenchResourceBroker(root);
    using var annotations = new WorkbenchAnnotationStore(root);
    await using var handler = CreateHandler(recognition, root, broker, annotations,
      new SettingsViewModel(inference), inferenceAttached: () => false,
      ensureRuntimeReady: _ => { preparations++; return Task.CompletedTask; });
    using var completed = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
    await handler.ExecuteAsync(new CaptureScreenshotTextSessionCommand(), TestContext.Current.CancellationToken);
    Assert.Null((await completed.Task).ScreenshotSession);
    Assert.Equal(0, preparations);
    Assert.Empty(inference.Requests);
  }

  [Theory]
  [InlineData("cancel")]
  [InlineData("close")]
  [InlineData("dispose")]
  public async Task ExplicitTextCaptureCancelsOwnedPreparation(string action)
  {
    string root = TemporaryRoot();
    var inference = new CompletedImageSelectionClient();
    var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var cleanup = new CancellationTokenSource();
    using var broker = new WorkbenchResourceBroker(root);
    using var annotations = new WorkbenchAnnotationStore(root);
    await using var handler = CreateHandler(recognition, root, broker, annotations,
      new SettingsViewModel(inference), inferenceAttached: () => false,
      ensureRuntimeReady: async ct =>
      {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, cleanup.Token);
        using var registration = ct.Register(() => cancelled.TrySetResult());
        entered.TrySetResult();
        await Task.Delay(Timeout.Infinite, wait.Token);
      });
    try
    {
      await handler.ExecuteAsync(new CaptureScreenshotTextSessionCommand(), TestContext.Current.CancellationToken);
      await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      if (action == "dispose") await handler.DisposeAsync();
      else
      {
        using var settled = new RecognitionStateAwaiter(handler,
          state => state.IsTerminal && state.StatusCode == "recognition.cancelled");
        WorkbenchCommand command = action == "close"
          ? new CloseScreenshotSessionCommand() : new CancelRecognitionCommand();
        WorkbenchCommandOutcome outcome = await handler.ExecuteAsync(command, TestContext.Current.CancellationToken);
        Assert.Null(outcome.Error);
        RecognitionWorkbenchState state = action == "cancel"
          ? await settled.Task
          : Assert.IsType<RecognitionWorkbenchState>(Assert.Single(outcome.States));
        if (action == "close") Assert.Null(state.ScreenshotSession);
        else
        {
          Assert.NotNull(state.Input);
          Assert.False(state.ScreenshotSession!.TextSelectionRequested);
        }
      }
      await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      Assert.Empty(inference.Requests);
    }
    finally { cleanup.Cancel(); }
  }

  [Fact]
  public async Task TextCaptureIntentDoesNotLeakIntoNextNativePureCapture()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new ThrowingSubmitClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore,
        settings: new SettingsViewModel(inference),
        inferenceAttached: () => true);

      using (var textAwaiter = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession?.TextSelectionRequested == true))
      {
        await handler.ExecuteAsync(new CaptureScreenshotTextSessionCommand(),
          TestContext.Current.CancellationToken);
        Assert.True((await textAwaiter.Task).ScreenshotSession!.TextSelectionRequested);
      }
      using (var pureAwaiter = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is
        { TextSelectionRequested: false }))
      {
        // The tray/hotkey route calls this command without visiting the page.
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        Assert.False((await pureAwaiter.Task).ScreenshotSession!.TextSelectionRequested);
      }
      Assert.Equal(2, inputs.CaptureCalls);
      Assert.Equal(0, inference.SubmitCalls);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public async Task RejectedCapturePreservesPreviousSessionAndItsInput(bool scrolling, bool failed)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new ThrowingSubmitClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotationStore,
        settings: new SettingsViewModel(inference), inferenceAttached: () => false);
      RecognitionScreenshotSessionState previousSession;
      WorkbenchResourceReference previousInput;
      using (var first = new RecognitionStateAwaiter(handler, state => !state.IsBusy))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState previousState = await first.Task;
        previousSession = Assert.IsType<RecognitionScreenshotSessionState>(previousState.ScreenshotSession);
        previousInput = Assert.IsType<WorkbenchResourceReference>(previousState.Input);
      }
      RecognitionInput? previous = recognition.CurrentInput;
      inputs.CancelCapture = !failed;
      inputs.FailCapture = failed;
      using var rejected = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
      WorkbenchCommand command = scrolling
        ? new CaptureScrollingScreenshotCommand()
        : new CaptureScreenshotSessionCommand();
      await handler.ExecuteAsync(command, TestContext.Current.CancellationToken);
      RecognitionWorkbenchState state = await rejected.Task;
      Assert.Equal(previousSession, state.ScreenshotSession);
      Assert.Equal(previousInput, state.Input);
      Assert.Equal(failed ? "recognition.failed" : "recognition.cancelled", state.StatusCode);
      Assert.Same(previous, recognition.CurrentInput);
      Assert.Equal(0, inference.SubmitCalls);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task CaptureScreenshotSessionPublishesSessionWithoutAnyOcrSubmit()
  {
    string root = TemporaryRoot();
    try
    {
      // 任何推理提交都会让捕获失败：纯截图必须零 OCR/零安装请求。
      var inference = new ThrowingSubmitClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      int runtimeReadyCalls = 0;
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings: new SettingsViewModel(inference),
        inferenceAttached: () => false,
        ensureRuntimeReady: _ => { Interlocked.Increment(ref runtimeReadyCalls); return Task.CompletedTask; });

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        WorkbenchCommandOutcome started = await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        Assert.Null(started.Error);

        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Assert.Equal("recognition.session", captured.StatusCode);
        Assert.Equal(0, captured.ScreenshotSession!.Revision);
        Assert.False(captured.ScreenshotSession.TextSelectionRequested);
        Assert.NotNull(captured.Input);
        Assert.Null(captured.Result);
        Assert.Equal(1, inputs.CaptureCalls);
        Assert.False(recognition.IsBusy);
        Assert.Equal(0, inference.SubmitCalls);
        Assert.Equal(0, runtimeReadyCalls);
        WorkbenchCommandOutcome modeChanged = await handler.ExecuteAsync(
          new SetTaskEngineCommand(null), TestContext.Current.CancellationToken);
        Assert.Null(modeChanged.Error);
        RecognitionWorkbenchState changed = Assert.IsType<RecognitionWorkbenchState>(
          Assert.Single(modeChanged.States));
        Assert.Equal(captured.Input, changed.Input);
        Assert.Equal(captured.ScreenshotSession, changed.ScreenshotSession);
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private sealed class ThrowingSubmitClient : InferenceClientStub
  {
    public int SubmitCalls;

    public override Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref SubmitCalls);
      throw new InvalidOperationException("pure capture must not submit OCR");
    }
  }

  [Fact]
  public async Task JpegCopyAndRecognitionConsumeTheSameEncodedSnapshot()
  {
    string root = TemporaryRoot();
    try
    {
      using var encoded = new InMemoryRandomAccessStream();
      BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, encoded);
      encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
        2, 1, 96, 96, [0, 0, 255, 255, 0, 255, 0, 255]);
      await encoder.FlushAsync();
      encoded.Seek(0);
      using var stream = encoded.AsStreamForRead();
      using var bytes = new MemoryStream();
      await stream.CopyToAsync(bytes, TestContext.Current.CancellationToken);
      byte[] jpeg = bytes.ToArray();
      var inference = new RecordingRecognitionClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      var platform = new RecordingAnnotatedImagePlatform();
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), platform);
      Guid sessionId;
      using (var ready = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(new OpenRecognitionImageForEditCommand(), TestContext.Current.CancellationToken);
        sessionId = Guid.Parse((await ready.Task).ScreenshotSession!.SessionId);
      }
      WorkbenchAnnotationLease copy = await annotations.UploadImageAsync(new MemoryStream(jpeg),
        "image/jpeg", TestContext.Current.CancellationToken);
      Assert.Null((await handler.ExecuteAsync(new CopyScreenshotImageCommand(copy.ResourceUri.AbsoluteUri,
        sessionId, 0), TestContext.Current.CancellationToken)).Error);
      Assert.Equal(jpeg, platform.CopiedBytes);
      WorkbenchAnnotationLease ocr = await annotations.UploadImageAsync(new MemoryStream(jpeg),
        "image/jpeg", TestContext.Current.CancellationToken);
      using var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.Result is not null);
      Assert.Null((await handler.ExecuteAsync(new RecognizeScreenshotImageCommand(ocr.ResourceUri.AbsoluteUri,
        sessionId, 0, []), TestContext.Current.CancellationToken)).Error);
      await completed.Task;
      Assert.Equal(jpeg, Assert.Single(inference.UploadedContent));
      Assert.Equal("image/jpeg", Assert.Single(inference.UploadedMediaTypes));
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task TwentyEditorCyclesReleaseInputAndAnnotationLeasesWithoutStartingOcr()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new ThrowingSubmitClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      var platform = new RecordingAnnotatedImagePlatform();
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        platform: platform, inferenceAttached: () => false);
      for (int cycle = 0; cycle < 20; cycle++)
      {
        RecognitionWorkbenchState opened;
        using (var ready = new RecognitionStateAwaiter(handler,
          state => !state.IsBusy && state.ScreenshotSession is not null))
        {
          await handler.ExecuteAsync(new OpenRecognitionImageForEditCommand(), TestContext.Current.CancellationToken);
          opened = await ready.Task;
        }
        Guid sessionId = Guid.Parse(opened.ScreenshotSession!.SessionId);
        Uri inputUri = new(opened.Input!.Url);
        await handler.ExecuteAsync(new NotifyScreenshotSessionRevisionCommand(sessionId, 1),
          TestContext.Current.CancellationToken);
        WorkbenchAnnotationLease exported = UploadAnnotation(annotations, AnnotationPng);
        Assert.Null((await handler.ExecuteAsync(new CopyScreenshotImageCommand(
          exported.ResourceUri.AbsoluteUri, sessionId, 1), TestContext.Current.CancellationToken)).Error);
        Assert.Equal(AnnotationPng, platform.CopiedBytes);
        Assert.Throws<WorkbenchAnnotationAccessException>(() => annotations.Take(exported.ResourceUri));
        await handler.ExecuteAsync(new CloseScreenshotSessionCommand(), TestContext.Current.CancellationToken);
        Assert.Null(recognition.CurrentInput);
        Assert.Null(handler.CurrentImageSessionId);
        await Assert.ThrowsAsync<WorkbenchResourceAccessException>(async () =>
          await broker.OpenAsync(inputUri, TestContext.Current.CancellationToken));
        // 枚举曾返回随即已消失的目录项；物理删除最多等待一秒，永久残留仍失败。
        long deadline = Environment.TickCount64 + 1000;
        string[] remaining;
        while ((remaining = Directory.GetFiles(root, "*", SearchOption.AllDirectories)).Length > 0 &&
          Environment.TickCount64 < deadline)
          await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(remaining.Length == 0, string.Join(Environment.NewLine, remaining));
        Assert.Equal(0, broker.ActiveResourceCount);
        Assert.Equal((0, 0, 0), annotations.ActiveCounts);
      }
      Assert.Equal(0, inference.SubmitCalls);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task FileEditorUsesTheSameRevisionContractWithoutOpeningCaptureScene()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new RecordingRecognitionClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations);
      int scenes = 0;
      handler.ScreenshotSessionReady += (_, _) => scenes++;
      using var ready = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new OpenRecognitionImageForEditCommand(),
        TestContext.Current.CancellationToken);
      RecognitionWorkbenchState state = await ready.Task;
      Assert.False(state.ScreenshotSession!.SceneEditing);
      Assert.NotNull(state.Input);
      Assert.Empty(inference.UploadedContent);
      Assert.Equal(0, scenes);
      Guid sessionId = Guid.Parse(state.ScreenshotSession.SessionId);
      var changed = await handler.ExecuteAsync(new NotifyScreenshotSessionRevisionCommand(sessionId, 1),
        TestContext.Current.CancellationToken);
      Assert.Equal(1, Assert.IsType<RecognitionWorkbenchState>(Assert.Single(changed.States)).ScreenshotSession!.Revision);
      await handler.ExecuteAsync(new CloseScreenshotSessionCommand(),
        TestContext.Current.CancellationToken);
      Assert.Null(recognition.CurrentInput);
      Assert.Null(handler.CurrentImageSessionId);
      var late = await handler.ExecuteAsync(new NotifyScreenshotSessionRevisionCommand(sessionId, 2),
        TestContext.Current.CancellationToken);
      Assert.Null(Assert.IsType<RecognitionWorkbenchState>(Assert.Single(late.States)).ScreenshotSession);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task RevisionNotifyInvalidatesResultAndRejectsStaleSessionCommands()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new RecordingRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var platform = new RecordingAnnotatedImagePlatform();
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings: new SettingsViewModel(inference),
        platform);

      Guid sessionId;
      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);
        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);

        using (var completedAwaiter = new RecognitionStateAwaiter(
          handler,
          state => !state.IsBusy && state.Result is not null))
        {
          WorkbenchCommandOutcome recognized = await handler.ExecuteAsync(
            new RecognizeScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0, []),
            TestContext.Current.CancellationToken);
          Assert.Null(recognized.Error);
          RecognitionWorkbenchState completed = await completedAwaiter.Task;
          Assert.Equal("recognition.completed", completed.StatusCode);
          Assert.NotNull(completed.Result);
        }
      }

      // 内容修订使旧结果失效（包括宿主持有的 resultActions）。
      WorkbenchCommandOutcome notify = await handler.ExecuteAsync(
        new NotifyScreenshotSessionRevisionCommand(sessionId, 1),
        TestContext.Current.CancellationToken);
      RecognitionWorkbenchState notified = Assert.IsType<RecognitionWorkbenchState>(
        Assert.Single(notify.States));
      Assert.Equal(1, notified.ScreenshotSession?.Revision);
      Assert.Null(notified.Result);
      Assert.False(recognition.HasResult);
      // 结果动作随修订一并失效：复制旧结果必须失败。
      WorkbenchCommandOutcome copyStaleResult = await handler.ExecuteAsync(
        new CopyRecognitionResultCommand("plain"),
        TestContext.Current.CancellationToken);
      Assert.Equal("desktop_command_failed", copyStaleResult.Error?.Code);

      // 旧 revision / 未知会话的识别与复制一律拒绝。
      WorkbenchAnnotationLease staleLease = UploadAnnotation(annotationStore, AnnotationPng);
      Assert.Equal("screenshot_session_stale", (await handler.ExecuteAsync(
        new RecognizeScreenshotImageCommand(staleLease.ResourceUri.AbsoluteUri, sessionId, 0, []),
        TestContext.Current.CancellationToken)).Error?.Code);
      Assert.Equal("screenshot_session_stale", (await handler.ExecuteAsync(
        new RecognizeScreenshotImageCommand(
          staleLease.ResourceUri.AbsoluteUri, Guid.NewGuid(), 1, []),
        TestContext.Current.CancellationToken)).Error?.Code);
      WorkbenchAnnotationLease copyLease = UploadAnnotation(annotationStore, AnnotationPng);
      Assert.Equal("screenshot_session_stale", (await handler.ExecuteAsync(
        new CopyScreenshotImageCommand(copyLease.ResourceUri.AbsoluteUri, sessionId, 0),
        TestContext.Current.CancellationToken)).Error?.Code);

      // 当前 revision 的复制仍走原生 clipboard 并消费一次性租约。
      WorkbenchCommandOutcome copied = await handler.ExecuteAsync(
        new CopyScreenshotImageCommand(copyLease.ResourceUri.AbsoluteUri, sessionId, 1),
        TestContext.Current.CancellationToken);
      Assert.Null(copied.Error);
      Assert.Equal(AnnotationPng, platform.CopiedBytes);
      Assert.Throws<WorkbenchAnnotationAccessException>(() =>
        annotationStore.Take(copyLease.ResourceUri));
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private sealed class RecordingAnnotatedImagePlatform : IAnnotatedImagePlatform
  {
    public byte[]? CopiedBytes { get; private set; }
    private byte[]? savedBytes;
    private string? pickedSavePath;
    /// <summary>保存产物；直接截图保存从已选目标读取一次后即清理测试文件。</summary>
    public byte[]? SavedBytes
    {
      get
      {
        if (savedBytes is null && pickedSavePath is { } path && File.Exists(path))
        {
          savedBytes = File.ReadAllBytes(path);
          DeletePickedSaveFile(path);
        }
        return savedBytes;
      }
      private set => savedBytes = value;
    }
    /// <summary>直接截图保存的已选目标：宿主在用户选定后才编码并原子写入。</summary>
    public string? PickedSavePath => pickedSavePath;
    public int PickSavePathCalls { get; private set; }
    public bool SaveAccepted { get; set; } = true;
    public bool FailSave { get; set; }
    public string? SaveSourcePath { get; private set; }
    public TaskCompletionSource? OutputStarted;
    public TaskCompletionSource? OutputGate;

    public async Task<string?> PickSaveImagePathAsync(CancellationToken cancellationToken, nint? pickerOwner = null)
    {
      PickSavePathCalls++;
      OutputStarted?.TrySetResult();
      if (OutputGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
      if (!SaveAccepted) return null;
      // 失败用例：目标目录不存在，宿主的原子写入必然失败且不留半成品。
      pickedSavePath = FailSave
        ? Path.Combine(Path.GetTempPath(), $"vibeocr-missing-{Guid.NewGuid():N}", "save.png")
        : Path.Combine(CreateSaveDirectory(), "save.png");
      return pickedSavePath;
    }

    private static string CreateSaveDirectory()
    {
      string directory = Path.Combine(Path.GetTempPath(), $"vibeocr-save-{Guid.NewGuid():N}");
      Directory.CreateDirectory(directory);
      return directory;
    }

    private static void DeletePickedSaveFile(string path)
    {
      try
      {
        File.Delete(path);
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: false);
      }
      catch (IOException) { }
      catch (UnauthorizedAccessException) { }
    }

    public async Task CopyImageAsync(string sourcePath, CancellationToken cancellationToken)
    {
      // 复制先进入平台等待（剪贴板打开/重试），门未放开前不触碰模拟剪贴板。
      OutputStarted?.TrySetResult();
      if (OutputGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
      CopiedBytes = await File.ReadAllBytesAsync(sourcePath, cancellationToken);
    }

    public async Task<bool> SaveImageAsync(string sourcePath, CancellationToken cancellationToken, nint? pickerOwner = null)
    {
      SaveSourcePath = sourcePath;
      SavedBytes = await File.ReadAllBytesAsync(sourcePath, cancellationToken);
      OutputStarted?.TrySetResult();
      if (OutputGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
      if (FailSave) throw new IOException("Synthetic save failure.");
      return SaveAccepted;
    }

    public string? CopiedText { get; private set; }
    public bool TextClipboardBusy { get; set; }

    public Task CopyTextAsync(string text, CancellationToken cancellationToken)
    {
      if (TextClipboardBusy) throw new ClipboardBusyException();
      CopiedText = text;
      return Task.CompletedTask;
    }
  }

  [Fact]
  public async Task RecognizeFreezesOrdinaryBaselineAndMasksOcrInputWithRealPng()
  {
    byte[] png = await EncodeRealPngAsync();
    string root = TemporaryRoot();
    try
    {
      var inference = new RecordingRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore,
        settings: new SettingsViewModel(inference),
        inferenceAttached: () => false);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler, state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);
        await handler.ExecuteAsync(
          new NotifyScreenshotSessionRevisionCommand(sessionId, 1),
          TestContext.Current.CancellationToken);

        // 左半（0..500‰）为排除框：OCR 输入应烘培不透明白，右半保持绿色。
        var box = new WorkbenchExclusionBox(0, 0, 500, 1000);
        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, png);
        using (var completedAwaiter = new RecognitionStateAwaiter(
          handler, state => !state.IsBusy && state.Result is not null))
        {
          await handler.ExecuteAsync(
            new RecognizeScreenshotImageCommand(
              lease.ResourceUri.AbsoluteUri, sessionId, 1, (WorkbenchExclusionBox[])[box]),
            TestContext.Current.CancellationToken);
          RecognitionWorkbenchState completed = await completedAwaiter.Task;

          // 恰好一次提交；OCR 输入是宿主生成的遮罩副本。
          IReadOnlyList<byte> ocrBytes = Assert.Single(inference.UploadedContent);
          (byte[] ocrPixels, uint ocrWidth, uint ocrHeight) =
            await DecodePngAsync(ocrBytes.ToArray());
          Assert.Equal(8u, ocrWidth);
          Assert.Equal(4u, ocrHeight);
          Assert.Equal([255, 255, 255, 255], Pixel(ocrPixels, ocrWidth, 1, 1));
          Assert.Equal([255, 255, 255, 255], Pixel(ocrPixels, ocrWidth, 3, 2));
          Assert.Equal([10, 160, 90, 255], Pixel(ocrPixels, ocrWidth, 6, 2));

          // 会话显示基准是未烘焙普通图：字节与上传完全一致（未重编码）。
          Assert.Equal(png.LongLength, completed.Input?.ByteLength);
          Assert.Equal(
            png,
            await ReadResourceAsync(broker, completed.Input!.Url));
          Assert.NotNull(completed.ScreenshotSession);
          WorkbenchExclusionBox echoed =
            Assert.Single(completed.ScreenshotSession.ExcludeBoxes ?? []);
          Assert.Equal(500, echoed.Width);
        }
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task FailedRecognitionKeepsFrozenOrdinaryBaselineAndBoxesForRetry()
  {
    byte[] png = await EncodeRealPngAsync();
    string root = TemporaryRoot();
    try
    {
      var inference = new FailingSubmitClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore,
        settings: new SettingsViewModel(inference),
        inferenceAttached: () => false);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler, state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);
        await handler.ExecuteAsync(
          new NotifyScreenshotSessionRevisionCommand(sessionId, 1),
          TestContext.Current.CancellationToken);

        var box = new WorkbenchExclusionBox(0, 0, 500, 1000);
        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, png);
        using (var failedAwaiter = new RecognitionStateAwaiter(
          handler, state => !state.IsBusy &&
            state.StatusCode == "recognition.failed"))
        {
          await handler.ExecuteAsync(
            new RecognizeScreenshotImageCommand(
              lease.ResourceUri.AbsoluteUri, sessionId, 1, (WorkbenchExclusionBox[])[box]),
            TestContext.Current.CancellationToken);
          RecognitionWorkbenchState failed = await failedAwaiter.Task;

          // 失败后：已编辑普通基准与排除框保留，可重试；仅提交一次。
          Assert.Equal(1, inference.SubmitCalls);
          Assert.Equal(png.LongLength, failed.Input?.ByteLength);
          Assert.Equal(
            png, await ReadResourceAsync(broker, failed.Input!.Url));
          WorkbenchExclusionBox retained =
            Assert.Single(failed.ScreenshotSession?.ExcludeBoxes ?? []);
          Assert.Equal(500, retained.Width);
        }
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private sealed class FailingSubmitClient : InferenceClientStub
  {
    public int SubmitCalls => submitCalls;

    private int submitCalls;
    public override Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref submitCalls);
      throw new InvalidOperationException("simulated submit failure");
    }
  }

  private static byte[] Pixel(byte[] bgra, uint width, int x, int y)
  {
    int offset = (int)((y * width + x) * 4);
    return [bgra[offset], bgra[offset + 1], bgra[offset + 2], bgra[offset + 3]];
  }

  private static async Task<byte[]> ReadResourceAsync(
    WorkbenchResourceBroker broker, string url)
  {
    await using WorkbenchResourceResponse response =
      await broker.OpenAsync(new Uri(url));
    using Stream stream = response.Content;
    using var memory = new MemoryStream();
    await stream.CopyToAsync(memory, TestContext.Current.CancellationToken);
    return memory.ToArray();
  }

  /// <summary>8×4 真实 PNG：左半红、右半绿（不透明），供 WIC 解码与遮罩断言。</summary>
  private static async Task<byte[]> EncodeRealPngAsync()
  {
    const uint width = 8;
    const uint height = 4;
    byte[] pixels = new byte[width * height * 4];
    for (int y = 0; y < height; y++)
    {
      for (int x = 0; x < width; x++)
      {
        int offset = (int)((y * width + x) * 4);
        bool red = x < 4;
        pixels[offset] = red ? (byte)224 : (byte)10;
        pixels[offset + 1] = red ? (byte)32 : (byte)160;
        pixels[offset + 2] = red ? (byte)32 : (byte)90;
        pixels[offset + 3] = 0xff;
      }
    }
    using var stream = new InMemoryRandomAccessStream();
    BitmapEncoder encoder = await BitmapEncoder.CreateAsync(
      BitmapEncoder.PngEncoderId, stream);
    encoder.SetPixelData(
      BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
      width, height, 96, 96, pixels);
    await encoder.FlushAsync();
    using IInputStream read = stream.GetInputStreamAt(0);
    using Stream content = read.AsStreamForRead();
    using var memory = new MemoryStream();
    await content.CopyToAsync(memory, 81920, TestContext.Current.CancellationToken);
    return memory.ToArray();
  }

  private static async Task<(byte[] Pixels, uint Width, uint Height)> DecodePngAsync(
    byte[] png)
  {
    using var stream = new InMemoryRandomAccessStream();
    using (var writer = new DataWriter(stream))
    {
      writer.WriteBytes(png);
      await writer.StoreAsync();
      writer.DetachStream();
    }
    stream.Seek(0);
    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
    byte[] pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,
      BitmapAlphaMode.Straight, new BitmapTransform(),
      ExifOrientationMode.IgnoreExifOrientation,
      ColorManagementMode.DoNotColorManage)).DetachPixelData();
    return (pixels, decoder.PixelWidth, decoder.PixelHeight);
  }

  [Fact]
  public async Task RecognizeSubmitsOnlyTheAnnotatedFinalPng()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new RecordingRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings: new SettingsViewModel(inference),
        inferenceAttached: () => false);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);
        await handler.ExecuteAsync(
          new NotifyScreenshotSessionRevisionCommand(sessionId, 1),
          TestContext.Current.CancellationToken);

        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
        using (var completedAwaiter = new RecognitionStateAwaiter(
          handler,
          state => !state.IsBusy && state.Result is not null))
        {
          await handler.ExecuteAsync(
            new RecognizeScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, sessionId, 1, []),
            TestContext.Current.CancellationToken);
          RecognitionWorkbenchState completed = await completedAwaiter.Task;

          // OCR 输入只能是编辑器导出的最终普通像素，不得回退未编辑基准图。
          Assert.Equal(AnnotationPng, Assert.Single(inference.UploadedContent));
          // 显示基准冻结为同一份已编辑普通像素（无遮罩时同字节，不烧掩膜）。
          Assert.Equal(AnnotationPng.LongLength, completed.Input?.ByteLength);
          Assert.NotNull(completed.ScreenshotSession);
          Assert.Equal(1, completed.ScreenshotSession.Revision);
        }
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task CompletedSessionRecognitionWithEmptyTextStaysTerminalWithoutFabricatedContent()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new EmptyTextRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings: new SettingsViewModel(inference),
        inferenceAttached: () => false);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);

        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
        using (var completedAwaiter = new RecognitionStateAwaiter(
          handler,
          state => !state.IsBusy && state.Result is not null))
        {
          await handler.ExecuteAsync(
            new RecognizeScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0, []),
            TestContext.Current.CancellationToken);
          RecognitionWorkbenchState completed = await completedAwaiter.Task;
          Assert.Equal("recognition.completed", completed.StatusCode);
          // 结果资源承载真实空文本：不造文本，也不得丢失终态可见性。
          Assert.Equal(0, completed.Result!.ByteLength);
          Assert.Null(completed.StructuredResult);
        }

        // 重算投影（命令出口的 SessionStatusCode）同样必须看到完成，
        // 不得退回 recognition.session 伪装仍在会话编辑中。
        WorkbenchCommandOutcome refreshed = await handler.ExecuteAsync(
          new SetTaskEngineCommand(null), TestContext.Current.CancellationToken);
        RecognitionWorkbenchState projected = Assert.IsType<RecognitionWorkbenchState>(
          Assert.Single(refreshed.States));
        Assert.Equal("recognition.completed", projected.StatusCode);
        Assert.NotNull(projected.Result);
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task SessionStructuredBlocksSurviveEmptyTextResult()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new EmptyTextStructuredRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings: new SettingsViewModel(inference),
        inferenceAttached: () => false);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);

        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
        using (var completedAwaiter = new RecognitionStateAwaiter(
          handler,
          state => !state.IsBusy && state.Result is not null))
        {
          await handler.ExecuteAsync(
            new RecognizeScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0, []),
            TestContext.Current.CancellationToken);
          RecognitionWorkbenchState completed = await completedAwaiter.Task;
          Assert.Equal("recognition.completed", completed.StatusCode);
          // 空文本不得抑制非文本结构化区块（公式 LaTeX 区块）。
          Assert.NotNull(completed.StructuredResult);
          Assert.True(completed.StructuredResult!.ByteLength > 0);
          string structuredJson = await File.ReadAllTextAsync(
            Directory.EnumerateFiles(Path.Combine(root, "session"), "*.json").Single(),
            TestContext.Current.CancellationToken);
          using JsonDocument blocks = JsonDocument.Parse(structuredJson);
          Assert.Equal("a+b", blocks.RootElement[0].GetProperty("text").GetString());
        }
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task LateRecognitionAfterRevisionChangeIsDropped()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new SubmitBlockingRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings: new SettingsViewModel(inference),
        inferenceAttached: () => false);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);
        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);

        using (var busyAwaiter = new RecognitionStateAwaiter(
          handler,
          state => state.IsBusy))
        {
          await handler.ExecuteAsync(
            new RecognizeScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0, []),
            TestContext.Current.CancellationToken);
          await busyAwaiter.Task;
        }

        // 识别在途时内容修订：旧响应不得覆盖新内容。
        CancellationToken ct = TestContext.Current.CancellationToken;
        await inference.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        WorkbenchCommandOutcome notify = await handler.ExecuteAsync(
          new NotifyScreenshotSessionRevisionCommand(sessionId, 1),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState notified = Assert.IsType<RecognitionWorkbenchState>(
          Assert.Single(notify.States));
        Assert.Equal(1, notified.ScreenshotSession?.Revision);
        Assert.False(recognition.IsBusy);
        var published = new List<RecognitionWorkbenchState>();
        void OnStateChanged(WorkbenchState state)
        {
          if (state is RecognitionWorkbenchState recognitionState)
            published.Add(recognitionState);
        }
        handler.StateChanged += OnStateChanged;
        try
        {
          RecognitionWorkbenchState restated = Assert.IsType<RecognitionWorkbenchState>(
            Assert.Single((await handler.ExecuteAsync(new SetTaskModelPresetCommand("small"), ct)).States));
          Assert.Equal(1, restated.ScreenshotSession?.Revision);
          Assert.Equal("recognition.session", restated.StatusCode);
          Assert.False(restated.IsBusy);

          inference.Complete();
          JobCommand cancel = await inference.SettledCancellation.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
          Assert.Equal(JobCommandKind.Cancel, cancel.Kind);
          Assert.Equal("job-session", cancel.JobId);
          await handler.DisposeAsync();
        }
        finally
        {
          inference.Complete();
          handler.StateChanged -= OnStateChanged;
        }
        Assert.DoesNotContain(published, state => state.Result is not null);
        Assert.DoesNotContain(published, state => state.ScreenshotSession is null);
        Assert.False(recognition.HasResult);
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task FileRecognitionSupersedesScreenshotSession()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new RecordingRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings: new SettingsViewModel(inference),
        inferenceAttached: () => false);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);

        // 新输入（文件识别）取代旧会话：旧会话命令立即失效，并为新输入
        // 建立新的 recognition 自身编辑会话（后处理可显式识别）。
        using (var fileAwaiter = new RecognitionStateAwaiter(
          handler,
          state => !state.IsBusy && state.Result is not null &&
            state.ScreenshotSession is { } session &&
            session.SessionId != captured.ScreenshotSession!.SessionId))
        {
          await handler.ExecuteAsync(
            new SelectRecognitionImageCommand(),
            TestContext.Current.CancellationToken);
          RecognitionWorkbenchState fileCompleted = await fileAwaiter.Task;
          Assert.False(fileCompleted.ScreenshotSession!.SceneEditing);
        }

        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
        WorkbenchCommandOutcome stale = await handler.ExecuteAsync(
          new RecognizeScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0, []),
          TestContext.Current.CancellationToken);
        Assert.Equal("screenshot_session_stale", stale.Error?.Code);
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task InitialReadySupervisorInstanceDoesNotInvalidatePinnedText()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new MaintenanceHealthClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      // Supervisor 在 handler 创建前已 ready：拆分前构造函数即捕获基线，
      // 首次 Settings 通知不得把同一实例误判为更换而清空钉图取字。
      string serviceInstance = "sup-initial";
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true,
        supervisorInstanceId: () => serviceInstance);
      int invalidated = 0;
      handler.PinnedTextEnvironmentChanged += () => invalidated++;

      // 首次 Settings 通知：设置页真实加载路径 + 显式状态通知。
      Assert.Null((await handler.ExecuteAsync(
        new RefreshRuntimeCommand(),
        TestContext.Current.CancellationToken)).Error);
      handler.Settings.OnSettingsChanged();

      Assert.Equal(0, invalidated);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task RealSupervisorInstanceChangeStillInvalidatesPinnedText()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new MaintenanceHealthClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      string serviceInstance = "sup-initial";
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true,
        supervisorInstanceId: () => serviceInstance);
      Assert.Null((await handler.ExecuteAsync(
        new RefreshRuntimeCommand(),
        TestContext.Current.CancellationToken)).Error);
      int invalidated = 0;
      handler.PinnedTextEnvironmentChanged += () => invalidated++;

      // 真实后续实例更换（切换/维护停止/崩溃恢复）仍须失效钉图取字。
      serviceInstance = "sup-next";
      handler.Settings.OnSettingsChanged();

      Assert.Equal(1, invalidated);
      Assert.Contains("服务实例已更换", settings.Status);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task PrepareScreenshotTextLayerRunsFixedLightweightLocalMode()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var textRecognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings,
        inferenceAttached: () => true,
        supervisorInstanceId: () => "sup-text",
        textLayerRecognitionFactory: () => textRecognition,
        ensureRuntimeReady: _ => throw new Xunit.Sdk.XunitException("自动文字层不得安装或启动 Runtime"));

      Guid sessionId;
      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);

        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
        using (var readyAwaiter = new RecognitionStateAwaiter(
          handler,
          state => state.TextLayer?.Status == "textlayer.ready"))
        {
          await handler.ExecuteAsync(
            new PrepareScreenshotTextLayerCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0),
            TestContext.Current.CancellationToken);
          RecognitionWorkbenchState ready = await readyAwaiter.Task;

          RecognitionTextLayerState layer = ready.TextLayer!;
          Assert.Equal("windows_text", layer.ModeId);
          Assert.Equal("sup-text", layer.ServiceInstance);
          Assert.NotNull(layer.Image);
          Assert.Equal(AnnotationPng.Length, layer.Image!.ByteLength);
          RecognitionTextLayerLine[] lines = [.. layer.Lines!];
          Assert.Equal(2, lines.Length);
          Assert.Equal("你好", lines[0].Text);
          Assert.Equal(10, lines[0].X1);
          Assert.Equal(60, lines[0].Y2);
          Assert.Equal(1, lines[1].Order);
        }
      }

      // 固定轻量配置：OCR 管线、windows 引擎、空选项/空 mineru；
      // 输入只能是编辑器导出的最终 PNG。
      SubmitRequest submit = Assert.Single(inference.Requests);
      Assert.Equal(JobKind.Recognition, submit.Kind);
      Assert.Equal(JobPriority.Interactive, submit.Priority);
      Assert.Equal("OCR", submit.Pipeline.PipelineId);
      Assert.Empty(submit.Pipeline.Options);
      Assert.Equal(OcrEngine.Windows, submit.Pipeline.Engine);
      Assert.Equal(AnnotationPng, Assert.Single(inference.UploadedContent));
      // 独立提交通道：用户任务级 TaskEngine 不被污染。
      Assert.Null(recognition.TaskEngine);
      Assert.False(recognition.HasResult);
      Assert.True(textRecognition.HasResult);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task OrtTextLayerUsesFrozenTaskPresetLocalModelsAndInvalidatesWhenPresetChanges()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient { OrtTextReady = true };
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations, settings,
        inferenceAttached: () => true, supervisorInstanceId: () => "sup-ort",
        textLayerRecognitionFactory: () => new RecognitionViewModel(inference, inputs),
        ensureRuntimeReady: _ => throw new Xunit.Sdk.XunitException("Automatic ORT text must not install or start an environment"));
      Assert.Null((await handler.ExecuteAsync(new SetTaskEngineCommand("paddle_text"), TestContext.Current.CancellationToken)).Error);
      Assert.Null((await handler.ExecuteAsync(new SetRecognitionOptionsCommand("paddle_text",
        new PaddleModeOptions { ModelPreset = "medium", Device = "cpu", UseDocUnwarping = false }), TestContext.Current.CancellationToken)).Error);
      await handler.ExecuteAsync(new SetTaskModelPresetCommand("tiny"), TestContext.Current.CancellationToken);
      Guid id;
      using (var captured = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
        id = Guid.Parse((await captured.Task).ScreenshotSession!.SessionId);
      }
      async Task Prepare()
      {
        WorkbenchAnnotationLease upload = UploadAnnotation(annotations, AnnotationPng);
        using var ready = new RecognitionStateAwaiter(handler, state => state.TextLayer?.Status == "textlayer.ready");
        Assert.Null((await handler.ExecuteAsync(new PrepareScreenshotTextLayerCommand(upload.ResourceUri.AbsoluteUri, id, 0), TestContext.Current.CancellationToken)).Error);
        Assert.Equal("paddle_text", (await ready.Task).TextLayer!.ModeId);
      }
      await Prepare();
      SubmitRequest first = Assert.Single(inference.Requests);
      Assert.Equal("tiny", first.Pipeline.Options["model_preset"].GetString());
      Assert.Equal("cpu", first.Pipeline.Options["device"].GetString());
      Assert.True(first.Pipeline.Options["local_models_only"].GetBoolean());
      Assert.False(first.Pipeline.Options["use_doc_unwarping"].GetBoolean());
      Assert.False(recognition.HasResult);
      WorkbenchCommandOutcome changed = await handler.ExecuteAsync(new SetTaskModelPresetCommand("small"), TestContext.Current.CancellationToken);
      Assert.Equal("textlayer.unavailable", Assert.IsType<RecognitionWorkbenchState>(Assert.Single(changed.States)).TextLayer!.Status);
      Assert.Single(inference.Requests);
      await Prepare();
      Assert.Equal(2, inference.Requests.Count);
      Assert.Equal("small", inference.Requests[1].Pipeline.Options["model_preset"].GetString());
      Assert.Equal("tiny", first.Pipeline.Options["model_preset"].GetString());
      Assert.Equal("paddle_text", recognition.TaskEngine);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task TextLayerPrefersUserTaskEngineAndIgnoresUserChangesAfterReady()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var textRecognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings,
        inferenceAttached: () => true,
        textLayerRecognitionFactory: () => textRecognition);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);

        // 目录加载是任务级偏好写入的前置（纯截图捕获不加载目录）。
        await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
        // 用户偏好 windows_text：合法的 ready 本地文字模式，优先采用。
        WorkbenchCommandOutcome taskEngineSet = await handler.ExecuteAsync(
          new SetTaskEngineCommand("windows_text"),
          TestContext.Current.CancellationToken);
        Assert.Null(taskEngineSet.Error);
        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
        using (var readyAwaiter = new RecognitionStateAwaiter(
          handler,
          state => state.TextLayer?.Status == "textlayer.ready"))
        {
          await handler.ExecuteAsync(
            new PrepareScreenshotTextLayerCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0),
            TestContext.Current.CancellationToken);
          RecognitionWorkbenchState ready = await readyAwaiter.Task;
          Assert.Equal("windows_text", ready.TextLayer?.ModeId);
        }
        Assert.Equal(OcrEngine.Windows, Assert.Single(inference.Requests).Pipeline.Engine);

        // 准备后改用户任务级选项：既不重跑文字层也不使已就绪层失效（配置固定）。
        WorkbenchCommandOutcome changed = await handler.ExecuteAsync(
          new SetTaskEngineCommand("paddle_text"),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState afterChange = Assert.IsType<RecognitionWorkbenchState>(
          Assert.Single(changed.States));
        Assert.Equal("textlayer.ready", afterChange.TextLayer?.Status);
        Assert.Equal("windows_text", afterChange.TextLayer?.ModeId);
        Assert.Single(inference.Requests);
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task PrepareTextLayerWithoutReadyLocalModeReportsUnavailable(bool attached)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient(textReady: !attached, windowsReady: !attached);
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings,
        inferenceAttached: () => attached,
        ensureRuntimeReady: _ => throw new Xunit.Sdk.XunitException("自动文字层不得安装或启动 Runtime"));

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);

        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
        WorkbenchCommandOutcome prepared = await handler.ExecuteAsync(
          new PrepareScreenshotTextLayerCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState unavailable = Assert.IsType<RecognitionWorkbenchState>(
          Assert.Single(prepared.States));
        Assert.Equal("textlayer.unavailable", unavailable.TextLayer?.Status);
        Assert.Equal(attached ? "textlayer.modeNotReady" : "textlayer.serviceUnavailable", unavailable.TextLayer?.Reason);
        Assert.Null(unavailable.TextLayer?.Image);
        Assert.Equal(0, inference.SubmitCalls);
        // 不可用时不消费上传租约，也不隐式准备依赖。
        Assert.NotNull(annotationStore.Take(lease.ResourceUri));
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task EmptyLocalOcrReportsNoSelectableTextForEditorAndDetachedPin()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient(noText: true);
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true,
        textLayerRecognitionFactory: () => new RecognitionViewModel(inference, inputs));
      using var capturedAwaiter = new RecognitionStateAwaiter(
        handler, state => state.ScreenshotSession is not null && !state.IsBusy);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
        TestContext.Current.CancellationToken);
      Guid sessionId = Guid.Parse((await capturedAwaiter.Task).ScreenshotSession!.SessionId);
      WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
      using var emptyAwaiter = new RecognitionStateAwaiter(
        handler, state => state.TextLayer?.Status == "textlayer.empty");
      await handler.ExecuteAsync(
        new PrepareScreenshotTextLayerCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0),
        TestContext.Current.CancellationToken);
      RecognitionTextLayerState empty = (await emptyAwaiter.Task).TextLayer!;
      Assert.Equal("textlayer.noLines", empty.Reason);
      Assert.Null(empty.Lines);

      await handler.ExecuteAsync(new CloseScreenshotSessionCommand(),
        TestContext.Current.CancellationToken);
      string imagePath = Path.Combine(root, "empty-pin.png");
      await File.WriteAllBytesAsync(imagePath, AnnotationPng,
        TestContext.Current.CancellationToken);
      PinnedTextPreparationException error = await Assert.ThrowsAsync<PinnedTextPreparationException>(
        () => handler.PreparePinnedTextLayerAsync(
          sessionId, 0, imagePath, TestContext.Current.CancellationToken));
      Assert.Equal("钉图中没有可选择的文字。", error.Message);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData("revision")]
  [InlineData("close")]
  [InlineData("replace")]
  public async Task ExpiringTextLayerReleasesItsFileAndLeaseWithoutReleasingTheCurrentInput(string action)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), inferenceAttached: () => true,
        textLayerRecognitionFactory: () => new RecognitionViewModel(inference, inputs));
      RecognitionWorkbenchState captured;
      using (var capture = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
        captured = await capture.Task;
      }
      Guid id = Guid.Parse(captured.ScreenshotSession!.SessionId);
      WorkbenchAnnotationLease upload = UploadAnnotation(annotations, AnnotationPng);
      RecognitionWorkbenchState ready;
      using (var layer = new RecognitionStateAwaiter(handler, state => state.TextLayer?.Status == "textlayer.ready"))
      {
        await handler.ExecuteAsync(new PrepareScreenshotTextLayerCommand(upload.ResourceUri.AbsoluteUri, id, 0),
          TestContext.Current.CancellationToken);
        ready = await layer.Task;
      }
      WorkbenchResourceReference image = ready.TextLayer!.Image!;
      Assert.NotEqual(captured.Input!.Url, image.Url);
      string layerPath = Directory.GetFiles(Path.Combine(root, "session"), "*.png").Single();
      await using WorkbenchResourceResponse inFlight = await broker.OpenAsync(new Uri(image.Url),
        TestContext.Current.CancellationToken);
      RecognitionWorkbenchState current;
      if (action == "replace")
      {
        using var replacement = new RecognitionStateAwaiter(handler,
          state => !state.IsBusy && state.ScreenshotSession is { } session &&
            session.SessionId != captured.ScreenshotSession.SessionId);
        await handler.ExecuteAsync(new OpenRecognitionImageForEditCommand(), TestContext.Current.CancellationToken);
        current = await replacement.Task;
      }
      else
      {
        WorkbenchCommand command = action == "close" ? new CloseScreenshotSessionCommand()
          : new NotifyScreenshotSessionRevisionCommand(id, 1);
        var outcome = await handler.ExecuteAsync(command, TestContext.Current.CancellationToken);
        current = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(outcome.States));
      }
      Assert.Null(current.TextLayer);
      await Assert.ThrowsAsync<WorkbenchResourceAccessException>(async () =>
        await broker.OpenAsync(new Uri(image.Url), TestContext.Current.CancellationToken));
      using var oldBytes = new MemoryStream();
      await inFlight.Content.CopyToAsync(oldBytes, TestContext.Current.CancellationToken);
      Assert.Equal(AnnotationPng, oldBytes.ToArray());
      await inFlight.DisposeAsync();
      Assert.False(File.Exists(layerPath));
      if (action != "close")
      {
        Assert.NotNull(current.Input);
        if (action == "revision") Assert.Equal(captured.Input.Url, current.Input!.Url);
        await using var input = await broker.OpenAsync(new Uri(current.Input!.Url),
          TestContext.Current.CancellationToken);
        using var currentBytes = new MemoryStream();
        await input.Content.CopyToAsync(currentBytes, TestContext.Current.CancellationToken);
        Assert.Equal(CaptureBytes, currentBytes.ToArray());
      }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  /// <summary>
  /// #487：840 行文字层内联投影超过 64 KiB 桥预算。C# 行完整保留供原生贴图，
  /// 真实 app.state 帧改为引用本地 JSON 资源并满足预算，经 broker 独立读回
  /// 逐行校验；修订失效或关闭会话后旧资源不可再读。
  /// </summary>
  [Theory]
  [InlineData("revision")]
  [InlineData("close")]
  [InlineData("replace")]
  [InlineData("service")]
  public async Task DenseTextLayerDeliversLinesThroughBrokerResourceAndReleasesItOnExpiry(string action)
  {
    string root = TemporaryRoot();
    try
    {
      string service = "local-A";
      var inference = new DenseTextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), inferenceAttached: () => true, supervisorInstanceId: () => service,
        textLayerRecognitionFactory: () => new RecognitionViewModel(inference, inputs));
      RecognitionWorkbenchState captured;
      using (var capture = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
        captured = await capture.Task;
      }
      Guid id = Guid.Parse(captured.ScreenshotSession!.SessionId);
      RecognitionWorkbenchState ready;
      using (var layer = new RecognitionStateAwaiter(handler, state => state.TextLayer?.Status == "textlayer.ready"))
      {
        WorkbenchAnnotationLease upload = UploadAnnotation(annotations, AnnotationPng);
        await handler.ExecuteAsync(new PrepareScreenshotTextLayerCommand(upload.ResourceUri.AbsoluteUri, id, 0),
          TestContext.Current.CancellationToken);
        ready = await layer.Task;
      }

      // 原生贴图仍拿到完整 C# 行：首末特别行与中间重复值的非整数坐标/置信度原样保留。
      IReadOnlyList<RecognitionTextLayerLine> lines = ready.TextLayer!.Lines!;
      Assert.Equal(DenseTextLayerRecognitionClient.DenseLineCount, lines.Count);
      Assert.Equal(new RecognitionTextLayerLine("首行·标题", 1.5, 2.25, 998.75, 9.5, 0, 0.984375), lines[0]);
      Assert.Equal(new RecognitionTextLayerLine("合成重复值文字 1", 0.75, 2.75, 999.625, 4.25, 1, 0.515625), lines[1]);
      Assert.Equal(new RecognitionTextLayerLine("末行·页脚", 0.75, 990.5, 999.25, 999.875,
        DenseTextLayerRecognitionClient.DenseLineCount - 1, 0.5), lines[^1]);

      // 真实 app.state 帧（WebWorkbenchHost 的同一序列化入口）：旧实现在此抛超限。
      string frame = WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
        new WorkbenchStateEnvelope(1, "recognition", WorkbenchStateChange.Replace, ready));
      Assert.True(System.Text.Encoding.UTF8.GetByteCount(frame) <= WorkbenchBridgeCodec.MaxMessageBytes);
      using JsonDocument document = JsonDocument.Parse(frame);
      JsonElement projected = document.RootElement.GetProperty("payload").GetProperty("state").GetProperty("textLayer");
      Assert.Equal("textlayer.ready", projected.GetProperty("status").GetString());
      Assert.Empty(projected.GetProperty("lines").EnumerateArray());
      Assert.Equal(lines.Count, projected.GetProperty("lineCount").GetInt32());
      JsonElement linesResource = projected.GetProperty("linesResource");
      string linesUrl = linesResource.GetProperty("url").GetString()!;
      Assert.StartsWith("https://app.vibeocr/__resource/", linesUrl);
      Assert.Equal("application/json", linesResource.GetProperty("mediaType").GetString());
      long byteLength = linesResource.GetProperty("byteLength").GetInt64();
      Assert.True(byteLength > WorkbenchBridgeCodec.MaxMessageBytes);

      // 经 broker 独立读回：JSON 数组逐行等于 C# 行，字段仅为原始行的驼峰字段。
      byte[] json;
      await using (WorkbenchResourceResponse response = await broker.OpenAsync(new Uri(linesUrl),
        TestContext.Current.CancellationToken))
      {
        Assert.Equal("application/json", response.ContentType);
        Assert.Equal(byteLength, response.ContentLength);
        using var buffered = new MemoryStream();
        await response.Content.CopyToAsync(buffered, TestContext.Current.CancellationToken);
        json = buffered.ToArray();
      }
      using JsonDocument delivered = JsonDocument.Parse(json);
      Assert.Equal(JsonValueKind.Array, delivered.RootElement.ValueKind);
      JsonElement[] deliveredLines = [.. delivered.RootElement.EnumerateArray()];
      string[] camelCaseFields = ["text", "x1", "y1", "x2", "y2", "order", "score"];
      Assert.Equal(lines.Count, deliveredLines.Length);
      for (int index = 0; index < lines.Count; index++)
      {
        JsonElement line = deliveredLines[index];
        Assert.Equal(camelCaseFields.Order(StringComparer.Ordinal),
          line.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(lines[index], new RecognitionTextLayerLine(
          line.GetProperty("text").GetString()!, line.GetProperty("x1").GetDouble(),
          line.GetProperty("y1").GetDouble(), line.GetProperty("x2").GetDouble(),
          line.GetProperty("y2").GetDouble(), line.GetProperty("order").GetInt32(),
          line.GetProperty("score").GetDouble()));
      }

      // 每次失效都要撤销旧会话的两项资源。
      if (action == "service")
      {
        using var invalidated = new RecognitionStateAwaiter(handler,
          state => state.TextLayer?.Status == "textlayer.unavailable");
        service = "local-B";
        handler.Settings.OnSettingsChanged();
        RecognitionTextLayerState layer = (await invalidated.Task).TextLayer!;
        Assert.Null(layer.Lines);
        Assert.Null(layer.LinesResource);
        Assert.Null(layer.Image);
      }
      else if (action == "replace")
      {
        using var replacement = new RecognitionStateAwaiter(handler,
          state => !state.IsBusy && state.ScreenshotSession is { } session &&
            session.SessionId != captured.ScreenshotSession.SessionId);
        await handler.ExecuteAsync(new OpenRecognitionImageForEditCommand(), TestContext.Current.CancellationToken);
        Assert.Null((await replacement.Task).TextLayer);
      }
      else
      {
        WorkbenchCommand expire = action == "close"
          ? new CloseScreenshotSessionCommand() : new NotifyScreenshotSessionRevisionCommand(id, 1);
        WorkbenchCommandOutcome expired = await handler.ExecuteAsync(expire, TestContext.Current.CancellationToken);
        Assert.Null(Assert.IsType<RecognitionWorkbenchState>(Assert.Single(expired.States)).TextLayer);
      }
      await Assert.ThrowsAsync<WorkbenchResourceAccessException>(async () =>
        await broker.OpenAsync(new Uri(ready.TextLayer.Image!.Url), TestContext.Current.CancellationToken));
      await Assert.ThrowsAsync<WorkbenchResourceAccessException>(async () =>
        await broker.OpenAsync(new Uri(linesUrl), TestContext.Current.CancellationToken));
      Assert.Single(inference.Requests);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  private sealed class LeaseClock : TimeProvider
  {
    public Action? BeforeLease;
    public override DateTimeOffset GetUtcNow()
    {
      Action? callback = Interlocked.Exchange(ref BeforeLease, null);
      callback?.Invoke();
      return DateTimeOffset.UtcNow;
    }
  }

  [Theory]
  [InlineData("cancelled", "textlayer.cancelled")]
  [InlineData("failed", "textlayer.failed")]
  [InlineData("cancelCommand", "textlayer.cancelled")]
  [InlineData("oldCommand", "textlayer.ready")]
  [InlineData("changeDevice", "textlayer.unavailable")]
  public async Task TextLinePublicationHonorsCancellationAndEnvironmentForTheCurrentRevision(string action, string status)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new DenseTextLayerRecognitionClient { OrtTextReady = action == "changeDevice" };
      var inputs = new FixedCaptureInput();
      var settings = new SettingsViewModel(inference);
      if (action == "changeDevice") await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      var clock = new LeaseClock();
      using var broker = new WorkbenchResourceBroker(root, clock);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(new RecognitionViewModel(inference, inputs),
        root, broker, annotations, settings, inferenceAttached: () => true,
        textLayerRecognitionFactory: () => new RecognitionViewModel(inference, inputs));
      CancellationToken ct = TestContext.Current.CancellationToken;
      if (action == "changeDevice")
      {
        Assert.Null((await handler.ExecuteAsync(new SetTaskEngineCommand("paddle_text"), ct)).Error);
        Assert.Null((await handler.ExecuteAsync(new SetRecognitionOptionsCommand("paddle_text",
          new PaddleModeOptions { ModelPreset = "medium", Device = "cpu", UseDocUnwarping = false }), ct)).Error);
        Assert.Null((await handler.ExecuteAsync(new SetTaskModelPresetCommand("tiny"), ct)).Error);
      }
      RecognitionWorkbenchState captured;
      using (var capture = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
        captured = await capture.Task;
      }
      Guid id = Guid.Parse(captured.ScreenshotSession!.SessionId);
      await handler.ExecuteAsync(new NotifyScreenshotSessionRevisionCommand(id, 1), ct);
      // 切换设备可能在命令返回前同步发布 unavailable，分别等待终态和命令回执。
      var interruption = new TaskCompletionSource<WorkbenchCommandOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
      string folder = Path.Combine(root, "session");
      string[] before = Directory.GetFiles(folder);
      int leases = broker.ActiveResourceCount;
      using var finished = new RecognitionStateAwaiter(handler,
        state => state.TextLayer?.Status is "textlayer.ready" or "textlayer.failed" or "textlayer.cancelled" or "textlayer.unavailable");
      // 第一笔是已识别图片，第二笔是大行集。在两份文件都写完、第二笔登记之前中断。
      bool sawBoth = false;
      clock.BeforeLease = () => clock.BeforeLease = () =>
      {
        sawBoth = Directory.GetFiles(folder, "*.png").Length == 1 &&
          Directory.GetFiles(folder, "*.json").Length == 1;
        if (action == "cancelled") throw new OperationCanceledException();
        if (action == "failed") throw new IOException("Synthetic line resource failure");
        WorkbenchCommand command = action == "changeDevice"
          ? new SetRecognitionDeviceCommand("directml")
          : new CancelScreenshotTextLayerCommand(id, action == "oldCommand" ? 0 : 1);
        interruption.SetResult(handler.ExecuteAsync(command, ct).GetAwaiter().GetResult());
      };
      WorkbenchAnnotationLease upload = UploadAnnotation(annotations, AnnotationPng);
      await handler.ExecuteAsync(new PrepareScreenshotTextLayerCommand(upload.ResourceUri.AbsoluteUri, id, 1), ct);
      RecognitionTextLayerState layer = (await finished.Task).TextLayer!;
      WorkbenchCommandOutcome? interrupt = action is "failed" or "cancelled"
        ? null
        : await interruption.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.True(sawBoth);
      Assert.Equal(status, layer.Status);
      if (action == "oldCommand")
      {
        Assert.Equal("screenshot_session_stale", interrupt?.Error?.Code);
        Assert.Equal(DenseTextLayerRecognitionClient.DenseLineCount, layer.Lines?.Count);
        Assert.NotNull(layer.LinesResource);
        return;
      }
      if (action is "cancelCommand" or "changeDevice")
      {
        Assert.NotNull(interrupt);
        Assert.Null(interrupt.Error);
      }
      Assert.Null(layer.Image);
      Assert.Null(layer.LinesResource);
      Assert.Null(layer.Lines);
      if (action == "changeDevice")
        await UntilAsync(() => broker.ActiveResourceCount == leases && !Directory.EnumerateFiles(folder, "*.json").Any());
      Assert.Equal(leases, broker.ActiveResourceCount);
      Assert.Equal(before.Order(StringComparer.Ordinal), Directory.GetFiles(folder).Order(StringComparer.Ordinal));
      await using var baseline = await broker.OpenAsync(new Uri(captured.Input!.Url),
        TestContext.Current.CancellationToken);
      Assert.Equal(CaptureBytes.Length, baseline.ContentLength);
      if (action == "changeDevice")
      {
        using var retry = new RecognitionStateAwaiter(handler, state => state.TextLayer?.Status == "textlayer.ready");
        WorkbenchAnnotationLease next = UploadAnnotation(annotations, AnnotationPng);
        await handler.ExecuteAsync(new PrepareScreenshotTextLayerCommand(next.ResourceUri.AbsoluteUri, id, 1), ct);
        Assert.NotNull((await retry.Task).TextLayer!.LinesResource);
      }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task RevisionChangingDuringTextImagePublicationDeletesTheLateFile()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var clock = new LeaseClock();
      using var broker = new WorkbenchResourceBroker(root, clock);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(new RecognitionViewModel(inference, inputs),
        root, broker, annotations, new SettingsViewModel(inference), inferenceAttached: () => true,
        textLayerRecognitionFactory: () => new RecognitionViewModel(inference, inputs));
      RecognitionWorkbenchState captured;
      using (var capture = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
        captured = await capture.Task;
      }
      Guid id = Guid.Parse(captured.ScreenshotSession!.SessionId);
      using var watcher = new FileSystemWatcher(Path.Combine(root, "session"), "*.png");
      var deleted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
      watcher.Deleted += (_, args) => deleted.TrySetResult(args.FullPath);
      watcher.EnableRaisingEvents = true;
      clock.BeforeLease = () => handler.ExecuteAsync(new NotifyScreenshotSessionRevisionCommand(id, 1),
        TestContext.Current.CancellationToken).GetAwaiter().GetResult();
      WorkbenchAnnotationLease upload = UploadAnnotation(annotations, AnnotationPng);
      await handler.ExecuteAsync(new PrepareScreenshotTextLayerCommand(upload.ResourceUri.AbsoluteUri, id, 0),
        TestContext.Current.CancellationToken);
      string staleFile = await deleted.Task.WaitAsync(TimeSpan.FromSeconds(5),
        TestContext.Current.CancellationToken);
      Assert.False(File.Exists(staleFile));
      Assert.Empty(Directory.GetFiles(Path.Combine(root, "session"), "*.png"));
      await using var baseline = await broker.OpenAsync(new Uri(captured.Input!.Url),
        TestContext.Current.CancellationToken);
      Assert.Equal(CaptureBytes.Length, baseline.ContentLength);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task PreparingTextLayerRechecksRevisionAndCancellationAfterLoadingTheCatalog(bool cancel)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new DenseTextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(new RecognitionViewModel(inference, inputs),
        root, broker, annotations, settings, inferenceAttached: () => true,
        textLayerRecognitionFactory: () => new RecognitionViewModel(inference, inputs));
      RecognitionWorkbenchState captured;
      using (var capture = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
        captured = await capture.Task;
      }
      Guid id = Guid.Parse(captured.ScreenshotSession!.SessionId);
      CancellationToken ct = TestContext.Current.CancellationToken;
      var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      settings.SmokeBeforeSelectionRead = token =>
      {
        entered.TrySetResult();
        return release.Task.WaitAsync(token);
      };
      WorkbenchAnnotationLease first = UploadAnnotation(annotations, AnnotationPng);
      var stale = handler.ExecuteAsync(new PrepareScreenshotTextLayerCommand(first.ResourceUri.AbsoluteUri, id, 0), ct);
      try
      {
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        WorkbenchCommand interrupt = cancel
          ? new CancelScreenshotTextLayerCommand(id, 0)
          : new NotifyScreenshotSessionRevisionCommand(id, 1);
        Assert.Null((await handler.ExecuteAsync(interrupt, ct)).Error);
      }
      finally { release.TrySetResult(); }
      WorkbenchCommandOutcome outcome = await stale;
      if (cancel)
      {
        Assert.Null(outcome.Error);
        RecognitionWorkbenchState state = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(outcome.States));
        Assert.Null(state.TextLayer);
      }
      else Assert.Equal("screenshot_session_stale", outcome.Error?.Code);
      Assert.Equal(0, inference.SubmitCalls);
      using var finished = new RecognitionStateAwaiter(handler, state => state.TextLayer?.Status == "textlayer.ready");
      WorkbenchAnnotationLease next = UploadAnnotation(annotations, AnnotationPng);
      int revision = cancel ? 0 : 1;
      await handler.ExecuteAsync(new PrepareScreenshotTextLayerCommand(next.ResourceUri.AbsoluteUri, id, revision), ct);
      RecognitionTextLayerState layer = (await finished.Task).TextLayer!;
      Assert.Equal(revision, layer.Binding?.Revision);
      Assert.NotNull(layer.LinesResource);
      Assert.Equal(1, inference.SubmitCalls);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task TextLayerReadingOrderLeavesTheCaptureHistoryPreviewUnchanged()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient
      {
        TextBlocks = JsonSerializer.SerializeToElement(new[]
        {
          new { text = "金额16", bbox = new[] { 520, 110, 810, 150 } },
          new { text = "编号007", bbox = new[] { 60, 112, 360, 152 } },
        }),
      };
      var inputs = new FixedCaptureInput { Data = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8) };
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root);
      history.SetEnabled(true);
      await using var handler = CreateHandler(new RecognitionViewModel(inference, inputs),
        root, broker, annotations, new SettingsViewModel(inference), inferenceAttached: () => true,
        textLayerRecognitionFactory: () => new RecognitionViewModel(inference, inputs), pinHistory: history);
      CancellationToken ct = TestContext.Current.CancellationToken;
      using var captured = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), ct);
      Guid id = Guid.Parse((await captured.Task).ScreenshotSession!.SessionId);
      using var ready = new RecognitionStateAwaiter(handler, state => state.TextLayer?.Status == "textlayer.ready");
      WorkbenchAnnotationLease upload = UploadAnnotation(annotations, AnnotationPng);
      await handler.ExecuteAsync(new PrepareScreenshotTextLayerCommand(upload.ResourceUri.AbsoluteUri, id, 0), ct);
      var lines = (await ready.Task).TextLayer!.Lines!;
      Assert.Equal((string[])["编号007", "金额16"], lines.Select(line => line.Text));
      var saved = Assert.Single(history.Projection(null).Entries);
      Assert.Equal("金额16\n编号007", saved.RecognizedText);

      // 现场按画面读序选字，历史仍须打开首次记录的原文。
      history.SetEnabled(false);
      Assert.Null((await handler.ExecuteAsync(new ListPinHistoryCommand("编号007"), ct)).Error);
      var result = await handler.ExecuteAsync(new PreviewPinHistoryTextCommand(saved.EntryId), ct);
      Assert.Null(result.Error);
      var state = Assert.IsType<PinEditWorkbenchState>(Assert.Single(result.States));
      var preview = Assert.IsType<PinHistoryTextPreview>(state.History!.TextPreview);
      Assert.Equal("编号007", preview.Match);
      await using var response = await broker.OpenAsync(new Uri(preview.Resource.Url), ct);
      using var reader = new StreamReader(response.Content);
      Assert.Equal("金额16\n编号007", await reader.ReadToEndAsync(ct));
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task PrepareTextLayerDeduplicatesSameRevision()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var textRecognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings,
        inferenceAttached: () => true,
        textLayerRecognitionFactory: () => textRecognition);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);

        WorkbenchAnnotationLease first = UploadAnnotation(annotationStore, AnnotationPng);
        using (var readyAwaiter = new RecognitionStateAwaiter(
          handler,
          state => state.TextLayer?.Status == "textlayer.ready"))
        {
          await handler.ExecuteAsync(
            new PrepareScreenshotTextLayerCommand(first.ResourceUri.AbsoluteUri, sessionId, 0),
            TestContext.Current.CancellationToken);
          await readyAwaiter.Task;
        }

        WorkbenchAnnotationLease second = UploadAnnotation(annotationStore, AnnotationPng);
        WorkbenchCommandOutcome again = await handler.ExecuteAsync(
          new PrepareScreenshotTextLayerCommand(second.ResourceUri.AbsoluteUri, sessionId, 0),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState deduped = Assert.IsType<RecognitionWorkbenchState>(
          Assert.Single(again.States));
        Assert.Equal("textlayer.ready", deduped.TextLayer?.Status);
        Assert.Equal(1, inference.SubmitCalls);
        // 去重发生在消费租约之前：第二次上传未被消费。
        Assert.NotNull(annotationStore.Take(second.ResourceUri));
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public async Task WorkbenchCancellationWaitsForTerminalAndProjectsUnknown(
    bool textLayer, bool confirmed)
  {
    string root = TemporaryRoot();
    var client = new CancellationGatedTextLayerClient();
    try
    {
      CancellationToken ct = TestContext.Current.CancellationToken;
      var inputs = new FixedCaptureInput();
      var model = new RecognitionViewModel(client, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(model, root, broker, annotations,
        new SettingsViewModel(client), inferenceAttached: () => true,
        textLayerRecognitionFactory: () => new RecognitionViewModel(client, inputs));
      Guid sessionId = Guid.Empty;
      WorkbenchCommand start = new SelectRecognitionImageCommand();
      if (textLayer)
      {
        using var captured = new RecognitionStateAwaiter(handler,
          state => !state.IsBusy && state.ScreenshotSession is not null);
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), ct);
        sessionId = Guid.Parse((await captured.Task).ScreenshotSession!.SessionId);
        WorkbenchAnnotationLease image = UploadAnnotation(annotations, AnnotationPng);
        start = new PrepareScreenshotTextLayerCommand(image.ResourceUri.AbsoluteUri, sessionId, 0);
      }

      using var terminal = new RecognitionStateAwaiter(handler, state => state.IsTerminal &&
        (textLayer
          ? state.TextLayer?.Status is "textlayer.cancelled" or "textlayer.ownershipUnknown"
          : state.StatusCode is "recognition.cancelled" or "recognition.ownershipUnknown"));
      using var pending = new RecognitionStateAwaiter(handler, state => textLayer
        ? state.TextLayer?.Status == "textlayer.cancelling"
        : state.StatusCode == "recognition.cancelling");
      try
      {
        Assert.Null((await handler.ExecuteAsync(start, ct)).Error);
        await client.Submitted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        WorkbenchCommand cancel = textLayer
          ? new CancelScreenshotTextLayerCommand(sessionId, 0)
          : new CancelRecognitionCommand();
        WorkbenchCommandOutcome cancellation = await handler.ExecuteAsync(cancel, ct);
        Assert.Null(cancellation.Error);
        Assert.Empty(cancellation.States);
        Assert.Equal(!textLayer, (await pending.Task).IsBusy);
        Assert.False(terminal.Task.IsCompleted);
        client.Receipt.SetResult();
        await client.ObservedAfterCancel.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(terminal.Task.IsCompleted);
      }
      finally { client.Receipt.TrySetResult(); client.Stopped.TrySetResult(confirmed); }

      RecognitionWorkbenchState settled = await terminal.Task;
      Assert.False(settled.IsBusy);
      Assert.Equal(textLayer
          ? confirmed ? "textlayer.cancelled" : "textlayer.ownershipUnknown"
          : confirmed ? "recognition.cancelled" : "recognition.ownershipUnknown",
        textLayer ? settled.TextLayer?.Status : settled.StatusCode);
      if (!confirmed)
      {
        string? message = textLayer ? settled.TextLayer?.StatusMessage : settled.StatusMessage;
        Assert.Contains(Assert.Single(client.Requests).RequestId, message);
        Assert.Contains("job-text", message);
      }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task LateTextLayerAfterRevisionChangeIsDropped()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new SubmitBlockingTextLayerClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var textRecognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings,
        inferenceAttached: () => true,
        textLayerRecognitionFactory: () => textRecognition);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);
        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);

        using (var preparingAwaiter = new RecognitionStateAwaiter(
          handler,
          state => state.TextLayer?.Status == "textlayer.preparing"))
        {
          await handler.ExecuteAsync(
            new PrepareScreenshotTextLayerCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0),
            TestContext.Current.CancellationToken);
          await preparingAwaiter.Task;
        }

        // 编辑推进修订：旧层立即清除，在途准备不得回填旧结果。
        await handler.ExecuteAsync(
          new NotifyScreenshotSessionRevisionCommand(sessionId, 1),
          TestContext.Current.CancellationToken);

        var published = new List<RecognitionWorkbenchState>();
        void OnStateChanged(WorkbenchState state)
        {
          if (state is RecognitionWorkbenchState recognitionState)
            published.Add(recognitionState);
        }
        handler.StateChanged += OnStateChanged;
        try
        {
          inference.Release();
          await handler.DisposeAsync();
        }
        finally
        {
          handler.StateChanged -= OnStateChanged;
        }
        Assert.DoesNotContain(published, state => state.TextLayer?.Status == "textlayer.ready");
        Assert.DoesNotContain(published, state => state.TextLayer?.Lines is not null);
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task CopyScreenshotSelectionRequiresReadyLayerForCurrentRevision()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new TextLayerRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var textRecognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      var platform = new RecordingAnnotatedImagePlatform();
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition,
        root,
        broker,
        annotationStore,
        settings,
        platform,
        inferenceAttached: () => true,
        textLayerRecognitionFactory: () => textRecognition);

      using (var capturedAwaiter = new RecognitionStateAwaiter(
        handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        RecognitionWorkbenchState captured = await capturedAwaiter.Task;
        Guid sessionId = Guid.Parse(captured.ScreenshotSession!.SessionId);

        // 未就绪时复制选区 fail closed。
        WorkbenchCommandOutcome tooEarly = await handler.ExecuteAsync(
          new CopyScreenshotSelectionCommand(sessionId, 0, "旧"),
          TestContext.Current.CancellationToken);
        Assert.Equal("screenshot_session_stale", tooEarly.Error?.Code);

        WorkbenchAnnotationLease lease = UploadAnnotation(annotationStore, AnnotationPng);
        using (var readyAwaiter = new RecognitionStateAwaiter(
          handler,
          state => state.TextLayer?.Status == "textlayer.ready"))
        {
          await handler.ExecuteAsync(
            new PrepareScreenshotTextLayerCommand(lease.ResourceUri.AbsoluteUri, sessionId, 0),
            TestContext.Current.CancellationToken);
          await readyAwaiter.Task;
        }

        WorkbenchCommandOutcome copied = await handler.ExecuteAsync(
          new CopyScreenshotSelectionCommand(sessionId, 0, "好世"),
          TestContext.Current.CancellationToken);
        Assert.Null(copied.Error);
        Assert.Equal("好世", platform.CopiedText);
        platform.TextClipboardBusy = true;
        WorkbenchCommandOutcome busy = await handler.ExecuteAsync(
          new CopyScreenshotSelectionCommand(sessionId, 0, "好世"),
          TestContext.Current.CancellationToken);
        Assert.Equal("clipboard_busy", busy.Error?.Code);
        Assert.Equal("workbench.error.clipboardBusy", busy.Error?.MessageKey);
        platform.TextClipboardBusy = false;

        // 修订前进后：旧 revision 与新 revision 都不能复制旧层内容。
        await handler.ExecuteAsync(
          new NotifyScreenshotSessionRevisionCommand(sessionId, 1),
          TestContext.Current.CancellationToken);
        Assert.Equal("screenshot_session_stale", (await handler.ExecuteAsync(
          new CopyScreenshotSelectionCommand(sessionId, 0, "旧"),
          TestContext.Current.CancellationToken)).Error?.Code);
        Assert.Equal("screenshot_session_stale", (await handler.ExecuteAsync(
          new CopyScreenshotSelectionCommand(sessionId, 1, "旧"),
          TestContext.Current.CancellationToken)).Error?.Code);
        Assert.Equal("好世", platform.CopiedText);
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private class TextModeHealthClient(
      bool textReady = true, bool windowsReady = true, bool mineruConfig = false)
    : InferenceClientStub
  {
    public override Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken) =>
      throw new InvalidOperationException("health-only client must not submit");

    public override Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken)
    {
      Wire.Health health = new()
      {
        SchemaVersion = 2,
        InstanceId = "sup-text",
        ProtocolVersion = 2,
        Ready = true,
        Draining = false,
        Capabilities = (string[])[RuntimeSelectionService.RecognitionModesCapability],
        CapabilityDescriptors =
        (VibeOCR.Runtime.Contracts.Generated.Wire.CapabilityDescriptor[])[
          new Wire.CapabilityDescriptor
          {
            Name = RuntimeSelectionService.RecognitionModesCapability,
            Lifecycle = "active",
            IntroducedIn = "2.9.0",
            DeprecatedIn = null,
            SunsetAt = null,
            Replacement = null,
            RecognitionModeCatalog = new Wire.RecognitionModeCatalog
            {
              Modes =
              (VibeOCR.Runtime.Contracts.Generated.Wire.RecognitionModeDescriptor[])[
                TextMode(Wire.RecognitionModeId.WindowsText,
                  windowsReady
                    ? Wire.RecognitionModeAvailability.Ready
                    : Wire.RecognitionModeAvailability.Unavailable,
                  null),
                TextMode(Wire.RecognitionModeId.PaddleText,
                  textReady
                    ? Wire.RecognitionModeAvailability.Ready
                    : Wire.RecognitionModeAvailability.PreparationRequired,
                  "paddleocr-ort-cpu"),
                TextMode(Wire.RecognitionModeId.PaddleStructure,
                  Wire.RecognitionModeAvailability.Ready,
                  null),
                TextMode(Wire.RecognitionModeId.MineruDocument,
                  Wire.RecognitionModeAvailability.Ready,
                  null),
                TextMode(Wire.RecognitionModeId.PaddleTable,
                  Wire.RecognitionModeAvailability.Ready,
                  null),
              ],
            },
          },
        ],
      };
      if (mineruConfig)
      {
        // 可选声明类型化 MinerU 4 配置目录：默认 tier Basic/ch，供
        // mineru_document 提交断言目录派生配置，其余模式不受影响。
        health = health with
        {
          Capabilities = (string[])[.. health.Capabilities,
            RuntimeSelectionService.MineruConfigCapability],
          CapabilityDescriptors =
          (VibeOCR.Runtime.Contracts.Generated.Wire.CapabilityDescriptor[])[
            .. health.CapabilityDescriptors!,
            new Wire.CapabilityDescriptor
            {
              Name = RuntimeSelectionService.MineruConfigCapability,
              Lifecycle = "active",
              IntroducedIn = "2.9.0",
              DeprecatedIn = null,
              SunsetAt = null,
              Replacement = null,
              MineruConfigCatalog = new Wire.MineruConfigCatalog
              {
                DefaultTier = Wire.MineruTierId.Basic,
                Tiers =
                (VibeOCR.Runtime.Contracts.Generated.Wire.MineruTierDescriptor[])[
                  new Wire.MineruTierDescriptor
                  {
                    Id = Wire.MineruTierId.Basic,
                    Availability = Wire.MineruTierAvailability.Ready,
                    ReasonCode = null,
                  },
                ],
                Languages = (string[])["ch"],
              },
            },
          ],
        };
      }
      return Task.FromResult(health);
    }

    public override Task<SettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken) =>
      Task.FromResult(new SettingsSnapshot());

    private static Wire.RecognitionModeDescriptor TextMode(
      Wire.RecognitionModeId id,
      Wire.RecognitionModeAvailability availability,
      string? requiredComponent)
    {
      var (family, pipeline, engine, provisioning, lifecycle) = id switch
      {
        Wire.RecognitionModeId.WindowsText => (Wire.RecognitionModeFamily.Text,
          Wire.ExecutionPipelineId.OCR, (Wire.OcrEngineId?)Wire.OcrEngineId.Windows,
          Wire.RecognitionModeProvisioning.OperatingSystem,
          Wire.RecognitionModeLifecycleKind.Unmanaged),
        Wire.RecognitionModeId.PaddleText => (Wire.RecognitionModeFamily.Text,
          Wire.ExecutionPipelineId.OCR, (Wire.OcrEngineId?)Wire.OcrEngineId.Paddleocr,
          Wire.RecognitionModeProvisioning.BaseRuntime,
          Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
        Wire.RecognitionModeId.PaddleStructure => (Wire.RecognitionModeFamily.Document,
          Wire.ExecutionPipelineId.PPStructureV3, (Wire.OcrEngineId?)null,
          Wire.RecognitionModeProvisioning.AdvancedComponent,
          Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
        Wire.RecognitionModeId.MineruDocument => (Wire.RecognitionModeFamily.Document,
          Wire.ExecutionPipelineId.MinerU, (Wire.OcrEngineId?)null,
          Wire.RecognitionModeProvisioning.AdvancedComponent,
          Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
        Wire.RecognitionModeId.PaddleTable => (Wire.RecognitionModeFamily.Specialized,
          Wire.ExecutionPipelineId.TABLERECOGNITION, (Wire.OcrEngineId?)null,
          Wire.RecognitionModeProvisioning.AdvancedComponent,
          Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
        _ => throw new ArgumentOutOfRangeException(nameof(id)),
      };
      return new Wire.RecognitionModeDescriptor
      {
        Id = id,
        Family = family,
        PipelineId = pipeline,
        Engine = engine,
        Provisioning = provisioning,
        Availability = availability,
        ReasonCode = availability == Wire.RecognitionModeAvailability.PreparationRequired
          ? "runtime_component_missing"
          : null,
        RequiredComponent = requiredComponent,
        SupportedOptions = [],
        Lifecycle = new Wire.RecognitionModeLifecycle
        {
          Kind = lifecycle,
          SupportsPreload = false,
          SupportsTtl = false,
          SupportsPinning = false,
          SupportsRelease = false,
        },
      };
    }
  }

  /// <summary>
  /// 目录 + 默认识别类型能力的可配置客户端：defaultMode 非空时回显
  /// extra.default_recognition_mode；defaultCapability=false 模拟旧
  /// Backend 未声明能力（NotApplicable）。
  /// </summary>
  private sealed class SelectionCatalogClient(
      bool textReady = true, string? defaultMode = null, bool defaultCapability = true)
    : TextModeHealthClient(textReady)
  {
    public override async Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken)
    {
      Wire.Health health = await base.GetHealthAsync(cancellationToken);
      return defaultCapability
        ? health with
        {
          Capabilities =
          (string[])[
            .. health.Capabilities!,
            RuntimeSelectionService.DefaultRecognitionModeCapability,
          ],
        }
        : health;
    }

    public override Task<SettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken) =>
      Task.FromResult(new SettingsSnapshot
      {
        Extra = defaultMode is null
          ? new Dictionary<string, JsonElement>()
          : new Dictionary<string, JsonElement>
          {
            ["default_recognition_mode"] = JsonSerializer.SerializeToElement(defaultMode),
          },
      });
  }

  /// <summary>Records submissions; outcomes carry real text_blocks geometry.</summary>
  private class TextLayerRecognitionClient(
    bool textReady = true, bool windowsReady = true, bool noText = false)
    : TextModeHealthClient(textReady, windowsReady)
  {
    public bool OrtTextReady { get; init; }
    public JsonElement? TextBlocks { get; init; }

    public override async Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken)
    {
      Wire.Health health = await base.GetHealthAsync(cancellationToken);
      if (!OrtTextReady) return health;
      return health with
      {
        CapabilityDescriptors = (VibeOCR.Runtime.Contracts.Generated.Wire.CapabilityDescriptor[])[.. health.CapabilityDescriptors!.Select(descriptor =>
          descriptor.RecognitionModeCatalog is { } catalog ? descriptor with
          {
            RecognitionModeCatalog = catalog with
            {
              Modes = (VibeOCR.Runtime.Contracts.Generated.Wire.RecognitionModeDescriptor[])[.. catalog.Modes.Select(mode => mode.Id == Wire.RecognitionModeId.PaddleText
                ? mode with { SupportedOptions = (string[])["model_preset", "device", "local_models_only", "use_doc_orientation_classify", "use_doc_unwarping", "use_textline_orientation"] }
                : mode)],
            },
          } : descriptor)],
      };
    }

    public List<SubmitRequest> Requests { get; } = [];
    public List<IReadOnlyList<byte>> UploadedContent { get; } = [];
    public List<string?> UploadedMediaTypes { get; } = [];
    private int submitCalls;

    public int SubmitCalls => submitCalls;

    public override Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref submitCalls);
      Requests.Add(request);
      UploadedContent.AddRange(uploads.Values.Select(upload => upload.Content));
      UploadedMediaTypes.AddRange(uploads.Values.Select(upload => upload.ContentType));
      return Task.FromResult(new JobRef
      {
        JobId = "job-text",
        Items =
        (JobItem[])[
          new JobItem
          {
            ItemId = "it-0",
            ClientItemKey = request.Items[0].ClientItemKey,
            Ordinal = 0,
            DisplayName = request.Items[0].DisplayName,
            State = ItemState.Queued,
          },
        ],
      });
    }

    public override Task<JobUpdate> ObserveAsync(
      string jobId,
      int afterSequence,
      CancellationToken cancellationToken) => Task.FromResult(new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Interactive,
          State = JobState.Completed,
        },
        Events = Array.Empty<StageEvent>(),
        Outcomes =
        (ItemOutcome[])[
          new ItemOutcome
          {
            ItemId = "it-0",
            State = ItemState.Succeeded,
            Attempt = 1,
            PayloadType = "ocr.v1",
            Payload = new Dictionary<string, JsonElement>
            {
              ["raw_text"] = JsonSerializer.SerializeToElement(noText ? "" : "你好\nworld"),
              ["text_blocks"] = TextBlocks ?? (noText
                ? JsonSerializer.SerializeToElement(Array.Empty<object>())
                : JsonSerializer.SerializeToElement(
                  JsonSerializer.Deserialize<JsonElement>(""""
                  [
                    { "text": "你好", "bbox": [10, 20, 300, 60], "order": 0 },
                    { "text": "world", "bbox": [10, 80, 300, 120], "order": 1 },
                    { "text": "越界框", "bbox": [0, 0, 2000, 100], "order": 2 },
                    { "text": "退化框", "bbox": [10, 10, 10, 50], "order": 3 }
                  ]
                  """"))),
            },
          },
        ],
        ThroughSequence = afterSequence,
      });
  }

  private sealed class CancellationGatedTextLayerClient : TextLayerRecognitionClient
  {
    private bool cancelling;
    public TaskCompletionSource Submitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Receipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ObservedAfterCancel { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async Task<JobRef> SubmitAsync(SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads, CancellationToken cancellationToken)
    {
      JobRef job = await base.SubmitAsync(request, uploads, cancellationToken);
      Submitted.TrySetResult();
      return job;
    }

    public override async Task<JobCommandResult> CommandAsync(JobCommand command, CancellationToken cancellationToken)
    {
      Assert.Equal(JobCommandKind.Cancel, command.Kind);
      Assert.Equal("job-text", command.JobId);
      Volatile.Write(ref cancelling, true);
      await Receipt.Task.WaitAsync(cancellationToken);
      return new(command.CommandId, command.Kind, CancelMode.Cooperative, null);
    }

    public override async Task<JobUpdate> ObserveAsync(string jobId, int afterSequence,
      CancellationToken cancellationToken)
    {
      if (!Volatile.Read(ref cancelling)) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
      ObservedAfterCancel.TrySetResult();
      if (!await Stopped.Task.WaitAsync(cancellationToken))
        throw new IOException("Synthetic terminal observation lost");
      JobUpdate done = await base.ObserveAsync(jobId, afterSequence, cancellationToken);
      return done with
      {
        Snapshot = done.Snapshot with { State = JobState.Cancelled },
        Outcomes = (ItemOutcome[])[new ItemOutcome { ItemId = "it-0", State = ItemState.Cancelled, Attempt = 1 }],
      };
    }
  }

  private sealed class SubmitBlockingTextLayerClient : TextLayerRecognitionClient
  {
    private readonly TaskCompletionSource completion = new(
      TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Completion => completion.Task;

    public void Release() => completion.TrySetResult();

    public override async Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken)
    {
      JobRef submitted = await base.SubmitAsync(request, uploads, cancellationToken);
      await completion.Task.WaitAsync(cancellationToken);
      return submitted;
    }
  }

  /// <summary>
  /// #487：约 840 行重复值夹首末特别行、非整数坐标与置信度的文字层结果；
  /// 内联投影必然超过 64 KiB 桥预算。二进制小数保证 JSON 往返后逐位相等。
  /// </summary>
  private sealed class DenseTextLayerRecognitionClient : TextLayerRecognitionClient
  {
    public const int DenseLineCount = 840;

    public override Task<SettingsSnapshot> UpdateSettingsAsync(
      SettingsSnapshot settings, CancellationToken cancellationToken) => Task.FromResult(settings);

    public override async Task<JobUpdate> ObserveAsync(
      string jobId,
      int afterSequence,
      CancellationToken cancellationToken)
    {
      JobUpdate done = await base.ObserveAsync(jobId, afterSequence, cancellationToken);
      Dictionary<string, JsonElement> payload = new(done.Outcomes[0].Payload!);
      payload["text_blocks"] = JsonSerializer.SerializeToElement(
        Enumerable.Range(0, DenseLineCount).Select(index => index == 0
          ? (object)new { text = "首行·标题", bbox = new[] { 1.5, 2.25, 998.75, 9.5 }, order = 0, score = 0.984375 }
          : index == DenseLineCount - 1
            ? (object)new { text = "末行·页脚", bbox = new[] { 0.75, 990.5, 999.25, 999.875 }, order = index, score = 0.5 }
            : (object)new
            {
              text = $"合成重复值文字 {index % 8}",
              bbox = new[]
              {
                0.5 + (index % 5) * 0.25, (index % 400) * 2.5 + 0.25,
                999.75 - (index % 3) * 0.125, (index % 400) * 2.5 + 1.75,
              },
              order = index,
              score = 0.5 + (index % 16) / 64.0,
            }).ToArray());
      return done with
      {
        Outcomes = (ItemOutcome[])[done.Outcomes[0] with { Payload = payload }],
      };
    }
  }

  private sealed class StubHotkeyRegistrar : IHotkeyRegistrar
  {
    public bool Register(string hotkey, out string? conflict)
    {
      conflict = null;
      return true;
    }

    public void Unregister() { }
  }

  private sealed class StubStartupRegistrar : IStartupRegistrar
  {
    public bool IsEnabled => false;
    public bool SetEnabled(bool enabled) => true;
  }

  /// <summary>Health/settings for the maintenance path; jobs never run here.</summary>
  private sealed class MaintenanceHealthClient : InferenceClientStub
  {
    public override Task<ResidencyStatus> GetResidencyAsync(CancellationToken cancellationToken) =>
      Task.FromResult(new ResidencyStatus());

    public Task<RuntimeStatusSnapshot> GetRuntimeStatusAsync(CancellationToken cancellationToken) =>
      Task.FromResult(new RuntimeStatusSnapshot
      {
        InstanceId = "sup-session",
        ServiceState = RuntimeServiceState.Ready,
        BackendVersion = "0.14.0",
        Profile = new RuntimeProfileStatus
        {
          ProfileId = "win-x64-cpu",
          Accelerator = RuntimeAccelerator.Cpu,
          Components = [],
        },
      });

    public override Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken) =>
      Task.FromResult(new Wire.Health
      {
        SchemaVersion = 2,
        InstanceId = "sup-session",
        ProtocolVersion = 2,
        Ready = true,
        Draining = false,
        Capabilities =
        (string[])[
          RuntimeSelectionService.DownloadSourceCapability,
          RuntimeSelectionService.ComponentSelectionCapability,
        ],
        CapabilityDescriptors =
        (VibeOCR.Runtime.Contracts.Generated.Wire.CapabilityDescriptor[])[
          new Wire.CapabilityDescriptor
          {
            Name = RuntimeSelectionService.DownloadSourceCapability,
            Lifecycle = "active",
            IntroducedIn = "2.7.0",
            DeprecatedIn = null,
            SunsetAt = null,
            Replacement = null,
            DownloadSourceCatalog = new Wire.DownloadSourceCatalog
            {
              Sources =
              (VibeOCR.Runtime.Contracts.Generated.Wire.DownloadSourceDescriptor[])[
                new Wire.DownloadSourceDescriptor
                {
                  Kind = "package_index",
                  Id = "tuna-pypi",
                  Endpoint = "https://mirrors.tuna.example/pypi/simple",
                },
              ],
            },
          },
          new Wire.CapabilityDescriptor
          {
            Name = RuntimeSelectionService.ComponentSelectionCapability,
            Lifecycle = "active",
            IntroducedIn = "2.7.0",
            DeprecatedIn = null,
            SunsetAt = null,
            Replacement = null,
            ComponentVariantCatalog = new Wire.ComponentVariantCatalog
            {
              Variants =
              (VibeOCR.Runtime.Contracts.Generated.Wire.ComponentVariantDescriptor[])[
                new Wire.ComponentVariantDescriptor
                {
                  FeatureId = "document_parsing",
                  Accelerator = "cpu",
                  ComponentId = "document_parsing",
                },
              ],
            },
          },
        ],
      });

    public override Task<SettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken) =>
      Task.FromResult(new SettingsSnapshot());
  }

  // #187 普通截图选区动作：动作栏意图沿 selection/input 承载到宿主；编辑/
  // 识别/复制/保存/钉图/打开设置各自的单次提交、会话/编辑器与恢复契约。

  /// <summary>普通入口桩：记录动作栏目录投影并返回显式意图捕获。</summary>
  private sealed class SelectionActionCaptureInput(
      ScreenshotSelectionAction? action,
      string? modeId = null,
      byte[]? data = null, ScreenshotRecognitionIntent? intent = null) : IInputService
  {
    private readonly byte[] captureData = data ?? CaptureBytes;
    public ScreenshotSelectionActions? ReceivedActions { get; private set; }
    public int CaptureCalls;
    public bool EmptyClipboard { get; init; }

    public Task<RecognitionInput?> PickFileAsync(CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(null);

    public Task<RecognitionInput?> ReadClipboardAsync(CancellationToken cancellationToken) =>
      EmptyClipboard ? throw new InvalidDataException("No bitmap.") : Task.FromResult<RecognitionInput?>(null);

    public Task<RecognitionInput?> CaptureScreenAsync(CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(
        new RecognitionInput(captureData, "image/bmp", "screenshot.bmp", "screenshot"));

    public Task<RecognitionInput?> CaptureScreenWithActionsAsync(
      ScreenshotSelectionActions? actions,
      CancellationToken cancellationToken)
    {
      ReceivedActions = actions;
      Interlocked.Increment(ref CaptureCalls);
      return Task.FromResult<RecognitionInput?>(
        new RecognitionInput(captureData, "image/bmp", "screenshot.bmp", "screenshot")
        {
          SelectionAction = action,
          SelectionRecognitionMode = modeId,
          SelectionRecognitionIntent = intent,
        });
    }

    public Task<RecognitionInput?> CaptureScrollingScreenAsync(CancellationToken cancellationToken) =>
      CaptureScreenAsync(cancellationToken);

    public Task<RecognitionInput?> ReadDroppedFileAsync(
      string path, CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(null);
  }

  /// <summary>真实 typed 目录 + 记录识别提交请求/上传；可派生改写终态。</summary>
  private sealed class SelectionFailureClient : SelectionSubmitClient
  {
    public override Task<JobUpdate> ObserveAsync(
      string jobId,
      int afterSequence,
      CancellationToken cancellationToken) => Task.FromResult(new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Interactive,
          State = JobState.Completed,
        },
        Events = Array.Empty<StageEvent>(),
        Outcomes =
        (ItemOutcome[])[
          new ItemOutcome
          {
            ItemId = "it-0",
            State = ItemState.Failed,
            Attempt = 1,
            PayloadType = "ocr.v1",
            Payload = new Dictionary<string, JsonElement>(),
          },
        ],
        ThroughSequence = afterSequence,
      });
  }

  private class SelectionSubmitClient(bool textReady = true, bool mineruConfig = false)
    : TextModeHealthClient(textReady, mineruConfig: mineruConfig)
  {
    protected virtual Dictionary<string, JsonElement> OutcomePayload() => new()
    {
      ["raw_text"] = JsonSerializer.SerializeToElement("selection text"),
    };

    public List<SubmitRequest> Requests { get; } = [];
    public List<IReadOnlyList<byte>> UploadedContent { get; } = [];
    public TaskCompletionSource? SubmitGate { get; set; }

    public override async Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken)
    {
      Requests.Add(request);
      UploadedContent.AddRange(uploads.Values.Select(upload => upload.Content));
      if (SubmitGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
      return new JobRef
      {
        JobId = "job-selection",
        Items =
        (JobItem[])[
          new JobItem
          {
            ItemId = "it-0",
            ClientItemKey = request.Items[0].ClientItemKey,
            Ordinal = 0,
            DisplayName = request.Items[0].DisplayName,
            State = ItemState.Queued,
          },
        ],
      };
    }

    public override Task<JobUpdate> ObserveAsync(
      string jobId,
      int afterSequence,
      CancellationToken cancellationToken) => Task.FromResult(new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Interactive,
          State = JobState.Completed,
        },
        Events = Array.Empty<StageEvent>(),
        Outcomes =
        (ItemOutcome[])[
          new ItemOutcome
          {
            ItemId = "it-0",
            State = ItemState.Succeeded,
            Attempt = 1,
            PayloadType = "ocr.v1",
            Payload = OutcomePayload(),
          },
        ],
        ThroughSequence = afterSequence,
      });
  }

  [Fact]
  public async Task StableSelectionUsesLocalModelsWithoutReplacingTheWorkbenchResult()
  {
    string root = TemporaryRoot();
    try
    {
      var token = TestContext.Current.CancellationToken;
      var inference = new TextLayerRecognitionClient { OrtTextReady = true };
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Edit);
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(token);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations, settings,
        inferenceAttached: () => true, supervisorInstanceId: () => "selection",
        textLayerRecognitionFactory: () => new RecognitionViewModel(inference, inputs),
        ensureRuntimeReady: _ => throw new Xunit.Sdk.XunitException("Unexpected runtime startup"));
      await handler.ExecuteAsync(new SetTaskEngineCommand("paddle_text"), token);
      using var captured = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), token);
      await captured.Task;
      var read = inputs.ReceivedActions!.ReadText!;
      var lines = await read(CaptureBytes, token);
      Assert.Equal((string[])["你好", "world"], lines!.Select(line => line.Text));
      Assert.True(Assert.Single(inference.Requests).Pipeline.Options["local_models_only"].GetBoolean());
      Assert.Equal("image/bmp", Assert.Single(inference.UploadedMediaTypes));
      Assert.False(recognition.HasResult);
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read(CaptureBytes, new CancellationToken(true)));
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task OrdinaryCaptureSendsLoadedHostCatalogProjectionToSelectionActions()
  {
    string root = TemporaryRoot();
    try
    {
      // 目录真实加载且默认能力已声明、已提交 windows_text：文字图标绑定
      // 设置选择的持久默认引擎，表格/公式按 typed 目录分类投影。
      var inference = new SelectionCatalogClient(
        textReady: false, defaultMode: "windows_text");
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Edit);
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true);

      await handler.ExecuteAsync(new SetThemeCommand(WorkbenchTheme.Light), TestContext.Current.CancellationToken);
      using (var captured = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        await captured.Task;
      }

      // 识别区固定两类语义图标：文字（设置默认引擎，名称固定“文字识别”、
      // 引擎名仅进 Hint/Tooltip）、表格；只消费宿主已加载的真实
      // typed 目录投影（availability/reason 原样透传），不额外复制引擎表。
      Assert.NotNull(inputs.ReceivedActions);
      Assert.Equal(WorkbenchTheme.Light, inputs.ReceivedActions.Theme);
      ScreenshotRecognitionModeEntry[] entries = [.. inputs.ReceivedActions!.Modes];
      Assert.Equal(2, entries.Length);
      Assert.All(entries, entry => Assert.False(string.IsNullOrWhiteSpace(entry.DisplayName)));
      Assert.Contains(entries, entry =>
        entry.ModeId == "windows_text" && entry.Availability == "ready" &&
        entry.DisplayName == "文字识别" && entry.IconKey == "textRecognition" &&
        entry.Hint!.Contains("Windows OCR（系统内置）", StringComparison.Ordinal));
      Assert.Contains(entries, entry =>
        entry.ModeId == "paddle_table" && entry.DisplayName == "表格识别" &&
        entry.Availability == "ready" && entry.IconKey == "tableRecognition" && entry.Hint is null);
      // #270：独立公式识别已退役，不再出现公式入口。
      Assert.DoesNotContain(entries, entry => entry.IconKey == "formulaRecognition");
      // 纯截图零目录加载/零推理提交（submit 会直接抛错）。
      Assert.Equal(1, inputs.CaptureCalls);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task OrdinaryCaptureWithoutLoadedCatalogSendsDisabledThreeCategoryProjection()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new ThrowingSubmitClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Edit);
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore,
        settings: new SettingsViewModel(inference),
        inferenceAttached: () => false);

      using (var captured = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        await captured.Task;
      }
      // 无 Runtime 时本地截图仍可用；两类图标固定呈现并统一禁用指引
      // （catalog_unavailable→设置），不破块、不臆造引擎表。
      Assert.NotNull(inputs.ReceivedActions);
      ScreenshotRecognitionModeEntry[] entries = [.. inputs.ReceivedActions!.Modes];
      // #270：公式入口退役后固定两类。
      Assert.Equal(2, entries.Length);
      Assert.Equal("文字识别", entries[0].DisplayName);
      Assert.Equal("表格识别", entries[1].DisplayName);
      Assert.All(entries, entry =>
      {
        Assert.Equal("", entry.ModeId);
        Assert.Equal("catalog_unavailable", entry.Availability);
      });
      Assert.Equal(0, inference.SubmitCalls);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task SelectionMenuProjectionBindsCommittedDefaultOnlyForTextSemantics()
  {
    // 已提交默认属于文字/文档语义：文字图标携带该 id（复用既有持久默认
    // 解析），控件名称固定“文字识别”、引擎名仅进 Hint；表格按
    // specialized 族 pipeline 分类；availability 原样透传。
    foreach (string defaultId in new[] { "paddle_text", "mineru_document" })
    {
      var settings = new SettingsViewModel(new SelectionCatalogClient(defaultMode: defaultId));
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      ScreenshotRecognitionModeEntry[] entries =
        [.. DesktopWorkbenchCommandHandler.BuildSelectionModeEntries(settings.RecognitionSelection)];
      ScreenshotRecognitionModeEntry text = entries[0];
      Assert.Equal(defaultId, text.ModeId);
      Assert.Equal("ready", text.Availability);
      Assert.Equal("文字识别", text.DisplayName);
      Assert.Contains(SettingsViewModel.DisplayName(defaultId), text.Hint!, StringComparison.Ordinal);
      Assert.Equal(("paddle_table", "表格识别", "tableRecognition"),
        (entries[1].ModeId, entries[1].DisplayName, entries[1].IconKey));
      // #270：公式入口退役后仅有两类。
      Assert.Equal(2, entries.Length);
    }
  }

  [Fact]
  public async Task SelectionMenuProjectionKeepsUnavailableDefaultExplicitlyDisabled()
  {
    // 默认引擎需要准备：文字图标透传 preparation_required（禁用+原因），
    // 仅通过独立的当次选项才能使用其他就绪模式。
    var settings = new SettingsViewModel(
      new SelectionCatalogClient(textReady: false, defaultMode: "paddle_text"));
    await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
    ScreenshotRecognitionModeEntry[] entries =
      [.. DesktopWorkbenchCommandHandler.BuildSelectionModeEntries(settings.RecognitionSelection)];
    ScreenshotRecognitionModeEntry text = entries[0];
    Assert.Equal("paddle_text", text.ModeId);
    Assert.Equal("preparation_required", text.Availability);
    Assert.Equal("runtime_component_missing", text.ReasonCode);
    Assert.All(entries[1..], entry => Assert.Equal("ready", entry.Availability));
    Assert.Equal((string[])["windows_text", "paddle_structure", "mineru_document"],
      entries[2..].Select(entry => entry.ModeId));
  }

  [Fact]
  public async Task SelectionMenuProjectionNeverSubstitutesTableEngineForText()
  {
    // 已提交默认是表格引擎：文字图标显式禁用（空 modeId + default_invalid
    // 稳定词汇），绝不把表格引擎冒充文字，也不静默改选其他文字引擎。
    var settings = new SettingsViewModel(new SelectionCatalogClient(defaultMode: "paddle_table"));
    await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
    ScreenshotRecognitionModeEntry[] entries =
      [.. DesktopWorkbenchCommandHandler.BuildSelectionModeEntries(settings.RecognitionSelection)];
    ScreenshotRecognitionModeEntry text = entries[0];
    Assert.Equal("", text.ModeId);
    Assert.Equal("default_invalid", text.Availability);
    Assert.Equal("文字识别", text.DisplayName);
    // 表格图标照常按目录分类可用（表格语义由 paddle_table 承载）。
    Assert.Equal("paddle_table", entries[1].ModeId);
    Assert.Equal("ready", entries[1].Availability);
    Assert.Equal((string[])["windows_text", "paddle_text", "paddle_structure", "mineru_document"],
      entries[2..].Select(entry => entry.ModeId));
    Assert.All(entries[2..], entry =>
    {
      Assert.Equal("ready", entry.Availability);
      Assert.Null(entry.Intent);
    });
  }

  [Fact]
  public async Task SelectionMenuTableEntryFollowsCatalogAvailability()
  {
    // 表格图标路由只消费目录真值（RapidTable 已退役，表格语义统一由
    // paddle_table 承载）：目录状态原样透传，绝不读取文字默认。
    ScreenshotRecognitionModeEntry TableEntry(
      Wire.RecognitionModeAvailability availability)
    {
      Wire.Health health = new SelectionCatalogClient().GetHealthAsync(
        TestContext.Current.CancellationToken).GetAwaiter().GetResult();
      Wire.RecognitionModeCatalog catalog = health.CapabilityDescriptors!
        .Single(descriptor => descriptor.RecognitionModeCatalog is not null)
        .RecognitionModeCatalog!;
      Wire.RecognitionModeCatalog mutated = catalog with
      {
        Modes = (VibeOCR.Runtime.Contracts.Generated.Wire.RecognitionModeDescriptor[])[.. catalog.Modes.Select(mode => mode.Id switch
        {
          Wire.RecognitionModeId.PaddleTable => mode with { Availability = availability },
          _ => mode,
        })],
      };
      RuntimeSelectionService selection = new(health with
      {
        CapabilityDescriptors = (VibeOCR.Runtime.Contracts.Generated.Wire.CapabilityDescriptor[])[.. health.CapabilityDescriptors!.Select(descriptor =>
          descriptor.RecognitionModeCatalog is null
            ? descriptor
            : descriptor with { RecognitionModeCatalog = mutated })],
      });
      return DesktopWorkbenchCommandHandler.BuildSelectionModeEntries(
        new RecognitionSelectionSnapshot(selection, RuntimeDefaultModeBinding.Bound, "paddle_text"))[1];
    }

    Assert.Equal(("paddle_table", "ready"),
      (TableEntry(Wire.RecognitionModeAvailability.Ready).ModeId,
       TableEntry(Wire.RecognitionModeAvailability.Ready).Availability));
    Assert.Equal(("paddle_table", "preparation_required"),
      (TableEntry(Wire.RecognitionModeAvailability.PreparationRequired).ModeId,
       TableEntry(Wire.RecognitionModeAvailability.PreparationRequired).Availability));
    Assert.Equal(("paddle_table", "unavailable"),
      (TableEntry(Wire.RecognitionModeAvailability.Unavailable).ModeId,
       TableEntry(Wire.RecognitionModeAvailability.Unavailable).Availability));
  }

  [Fact]
  public async Task SelectionMenuProjectionDistinguishesMissingBrokenAndUnknownDefaults()
  {
    // 能力未声明（旧 Backend）=尚未配置；能力已声明但未回显/持久值无效/
    // 不在当前目录=不能用作文字识别；一律禁用且不携带可提交 id。
    var unsupported = new SettingsViewModel(new SelectionCatalogClient(defaultCapability: false));
    await unsupported.LoadSelectionAsync(TestContext.Current.CancellationToken);
    ScreenshotRecognitionModeEntry unsupportedText =
      DesktopWorkbenchCommandHandler.BuildSelectionModeEntries(unsupported.RecognitionSelection)[0];
    Assert.Equal(("", "default_missing"), (unsupportedText.ModeId, unsupportedText.Availability));

    var unread = new SettingsViewModel(new SelectionCatalogClient(defaultMode: null));
    await unread.LoadSelectionAsync(TestContext.Current.CancellationToken);
    ScreenshotRecognitionModeEntry unreadText =
      DesktopWorkbenchCommandHandler.BuildSelectionModeEntries(unread.RecognitionSelection)[0];
    Assert.Equal(("", "default_invalid"), (unreadText.ModeId, unreadText.Availability));

    RuntimeSelectionService catalog = new(await new SelectionCatalogClient().GetHealthAsync(
      TestContext.Current.CancellationToken));
    foreach (RecognitionSelectionSnapshot broken in new[]
             {
               new RecognitionSelectionSnapshot(catalog, RuntimeDefaultModeBinding.Invalid),
               new RecognitionSelectionSnapshot(catalog, RuntimeDefaultModeBinding.Bound, "not_a_mode"),
             })
    {
      ScreenshotRecognitionModeEntry text =
        DesktopWorkbenchCommandHandler.BuildSelectionModeEntries(broken)[0];
      Assert.Equal("", text.ModeId);
      Assert.Equal("default_invalid", text.Availability);
    }
  }

  [Fact]
  public void SelectionMenuProjectionWithoutTypedModeCatalogKeepsDisabledIcons()
  {
    // 无 Runtime/目录未加载：两类图标固定呈现并统一禁用指引，
    // 不臆造可用引擎、也不退回单个泛“未就绪”条目。#270 后无公式入口。
    ScreenshotRecognitionModeEntry[] unloaded =
      [.. DesktopWorkbenchCommandHandler.BuildSelectionModeEntries(null)];
    Assert.Equal(2, unloaded.Length);
    Assert.Equal("文字识别", unloaded[0].DisplayName);
    Assert.Equal("表格识别", unloaded[1].DisplayName);
    Assert.All(unloaded, entry =>
    {
      Assert.Equal("", entry.ModeId);
      Assert.Equal("catalog_unavailable", entry.Availability);
    });

    var settings = new SettingsViewModel(new SelectionCatalogClient(defaultCapability: false));
    Assert.Null(settings.RecognitionSelection);
    ScreenshotRecognitionModeEntry[] noCatalog =
      [.. DesktopWorkbenchCommandHandler.BuildSelectionModeEntries(
        settings.RecognitionSelection)];
    Assert.Equal(2, noCatalog.Length);
    Assert.All(noCatalog, entry => Assert.Equal("catalog_unavailable", entry.Availability));
  }

  /// <summary>
  /// 共用图标目录契约（Web 编辑器工具栏/浮动工具栏消费；原生选区动作栏
  /// 已按用户要求改为纯中文文字，不再渲染图标）：目录键全部解析为共用的
  /// 24×24 矢量路径；易混淆组（文字/表格/公式、马赛克/模糊、画笔/荧光笔）
  /// 必须互不相同，不靠颜色区分。路径来源见
  /// <see cref="ScreenshotToolbarIcons"/>（与 Web 共用同一图标源）。
  /// </summary>
  [Fact]
  public void SelectionToolbarIconCatalogResolvesDistinctVectorPaths()
  {
    string[] toolbarKeys =
    [
      "rectangle", "ellipse", "arrow", "pen", "highlighter", "text",
      "numbering", "mosaic", "blur", "exclude", "inpaint", "textSelect",
      "textRecognition", "tableRecognition", "formulaRecognition",
      "scrollCapture", "settings", "copy", "save", "pin",
      "reselect", "exit", "magnifier", "confirm", "undo", "redo",
    ];
    Assert.All(toolbarKeys, key =>
      Assert.True(ScreenshotToolbarIcons.HasIcon(key), $"缺失图标：{key}"));
    // 矢量路径必须是合法的 mini-language 开头（运行时经 XamlReader
    // 解析；渲染由原生 e2e/真实使用验证）。
    Assert.All(
      toolbarKeys,
      key => Assert.True(
        System.Text.RegularExpressions.Regex.IsMatch(
          ScreenshotToolbarIcons.TryGetPath(key)!, @"^(F[01] )?M[0-9,\.\-+ a-zA-Z]+$"),
        $"矢量路径非法：{key}"));
    foreach (string[] group in new string[][]
             {
               ["textRecognition", "tableRecognition", "formulaRecognition"],
               ["mosaic", "blur"],
               ["pen", "highlighter"],
             })
    {
      // 同组内形状必须可区分：不同键不得解析到同一路径。
      Assert.Equal(
        group.Length,
        group.Select(ScreenshotToolbarIcons.TryGetPath).ToHashSet().Count);
    }
  }

  /// <summary>
  /// 选区动作栏改为纯中文文字：主排编辑工具的 initialTool 词汇与 Web
  /// ImageCanvasEditor 工具 id 一致（未知 id 会被 Web 静默回退到选择工具，
  /// 原生改名必须在同一变更中同步两侧）；按钮 label/tooltip 必须非空。
  /// </summary>
  [Fact]
  public void SelectionToolbarMatchesWebEditorToolVocabulary()
  {
    string[] expectedTools =
    [
      "rectangle", "ellipse", "arrow", "pen", "highlighter", "text",
      "numbering", "mosaic", "blur", "exclude", "inpaint",
    ];
    Assert.Equal(expectedTools, ScreenRegionPicker.SelectionEditToolRow.Select(entry => entry.Tool));
    Assert.All(ScreenRegionPicker.SelectionEditToolRow, entry =>
    {
      Assert.False(string.IsNullOrWhiteSpace(entry.Label));
      Assert.False(string.IsNullOrWhiteSpace(entry.Tip));
    });
    // 动作栏默认仅展示高频子集，其余工具（画笔/模糊/屏蔽/去水印）经
    // 编辑现场族菜单可达；默认序列必须是词汇表的无重有序子集。
    Assert.Equal(
      ScreenRegionPicker.DefaultSelectionTools.Distinct().Count(),
      ScreenRegionPicker.DefaultSelectionTools.Length);
    Assert.All(ScreenRegionPicker.DefaultSelectionTools, toolId =>
      Assert.Contains(ScreenRegionPicker.SelectionEditToolRow, entry => entry.Tool == toolId));
    // 上排固定动作（识别两类/长截图/复制/保存/钉图）与直接入口
    // （确认/撤销/重做）在 picker 内以中文文字内联创建，无图标键。
    // 重选/退出/放大镜开关已移除按钮：右键重选、Esc 退出、M 切换放大镜
    // 保留，可发现性由四角快捷键角标承接。
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task EditorProjectionOffersPreparationOnlyBeforeRuntimeAttach(bool attached)
  {
    string root = TemporaryRoot();
    var inference = new SelectionSubmitClient();
    var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
    var settings = new SettingsViewModel(inference);
    int preparations = 0;
    using var broker = new WorkbenchResourceBroker(root);
    using var annotations = new WorkbenchAnnotationStore(root);
    await using var handler = CreateHandler(recognition, root, broker, annotations, settings,
      inferenceAttached: () => attached, ensureRuntimeReady: _ =>
      {
        preparations++;
        return Task.CompletedTask;
      });
    var modes = handler.InitialStates.OfType<RecognitionWorkbenchState>().Single().RecognitionModes!;
    Assert.Equal(2, modes.Count);
    for (int index = 0; index < modes.Count; index++)
      Assert.Equal(attached ? null : (ScreenshotRecognitionIntent?)index, modes[index].Intent);
    using JsonDocument projection = JsonDocument.Parse(WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
      new WorkbenchStateEnvelope(1, "recognition", WorkbenchStateChange.Replace,
        new RecognitionWorkbenchState(false, "recognition.session", RecognitionModes: modes))));
    JsonElement projected = projection.RootElement.GetProperty("payload").GetProperty("state").GetProperty("recognitionModes");
    Assert.Equal(attached ? JsonValueKind.Null : JsonValueKind.Number, projected[0].GetProperty("intent").ValueKind);
    if (!attached) Assert.Equal(0, projected[0].GetProperty("intent").GetInt32());
    Assert.Equal(0, preparations);
    Assert.Empty(inference.Requests);
  }

  [Theory]
  [InlineData("recognition", false, ScreenshotRecognitionIntent.Table, false)]
  [InlineData("imageEdit", false, ScreenshotRecognitionIntent.Table, false)]
  [InlineData("recognition", true, ScreenshotRecognitionIntent.Table, false)]
  [InlineData("imageEdit", true, ScreenshotRecognitionIntent.Table, false)]
  [InlineData("recognition", false, ScreenshotRecognitionIntent.Text, false)]
  [InlineData("imageEdit", false, ScreenshotRecognitionIntent.Text, false)]
  [InlineData("recognition", true, ScreenshotRecognitionIntent.Table, true)]
  [InlineData("imageEdit", true, ScreenshotRecognitionIntent.Table, true)]
  public async Task ColdEditorIntentSurvivesPreparationAndRefusesUnavailableCatalog(
    string scope, bool unavailable, ScreenshotRecognitionIntent intent, bool productDamaged)
  {
    string root = TemporaryRoot();
    var inference = new RefreshingImageSelectionClient { DefaultMode = "paddle_text" };
    var recognition = new RecognitionViewModel(inference, new FixedCaptureInput());
    var settings = new SettingsViewModel(inference);
    bool attached = false;
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var broker = new WorkbenchResourceBroker(root);
    using var annotations = new WorkbenchAnnotationStore(root);
    await using var handler = CreateHandler(recognition, root, broker, annotations, settings,
      inferenceAttached: () => attached, ensureRuntimeReady: async ct =>
      {
        entered.TrySetResult();
        await release.Task.WaitAsync(ct);
        attached = true;
      });
    var captured = new TaskCompletionSource<RecognitionScreenshotSessionState>(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.StateChanged += state =>
    {
      RecognitionScreenshotSessionState? session = state switch
      {
        RecognitionWorkbenchState r when scope == "recognition" && !r.IsBusy => r.ScreenshotSession,
        ImageEditWorkbenchState e when scope == "imageEdit" && !e.IsBusy => e.ScreenshotSession,
        _ => null,
      };
      if (session is not null) captured.TrySetResult(session);
    };
    await handler.ExecuteAsync(scope == "recognition"
      ? new OpenRecognitionImageForEditCommand() : new SelectImageEditFileCommand(), TestContext.Current.CancellationToken);
    var session = await captured.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    Assert.False(entered.Task.IsCompleted);
    WorkbenchAnnotationLease lease = UploadAnnotation(annotations, AnnotationPng);
    using var terminal = new RecognitionStateAwaiter(handler,
      state => !state.IsBusy && (state.StatusCode is "recognition.modeUnavailable" or "recognition.productRuntimeDamaged" || state.Result is not null));
    WorkbenchCommand command = scope == "recognition"
      ? new RecognizeScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, Guid.Parse(session.SessionId), session.Revision, [], Intent: intent)
      : new RecognizeImageEditImageCommand(lease.ResourceUri.AbsoluteUri, Guid.Parse(session.SessionId), session.Revision, [], Intent: intent);
    Assert.Null((await handler.ExecuteAsync(command, TestContext.Current.CancellationToken)).Error);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    await handler.ExecuteAsync(new SetTaskEngineCommand("paddle_text"), TestContext.Current.CancellationToken);
    inference.TableUnavailable = unavailable;
    inference.TableProductDamaged = productDamaged;
    release.TrySetResult();
    RecognitionWorkbenchState result = await terminal.Task;
    if (unavailable)
    {
      Assert.Equal(productDamaged ? "recognition.productRuntimeDamaged" : "recognition.modeUnavailable", result.StatusCode);
      Assert.Empty(inference.Requests);
    }
    else Assert.Equal(intent == ScreenshotRecognitionIntent.Text ? "OCR" : "TABLE_RECOGNITION", Assert.Single(inference.Requests).Pipeline.PipelineId);
  }

  [Theory]
  [InlineData(ScreenshotRecognitionIntent.Table, "TABLE_RECOGNITION")]
  // #270：Formula 意图已随独立公式识别退役，不再解析到任何管线。
  public async Task ColdScreenshotCategoryResolvesOnlyAfterExplicitPreparation(
    ScreenshotRecognitionIntent intent, string pipeline)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new SelectionSubmitClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, intent: intent);
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      bool attached = false;
      int preparations = 0;
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations, settings,
        inferenceAttached: () => attached, ensureRuntimeReady: _ =>
        {
          preparations++;
          attached = true;
          return Task.CompletedTask;
        });
      using var completed = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.Result is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      await completed.Task;
      Assert.Equal(1, preparations);
      Assert.All(inputs.ReceivedActions!.Modes, entry => Assert.NotNull(entry.Intent));
      Assert.Equal(pipeline, Assert.Single(inference.Requests).Pipeline.PipelineId);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task FailedOrCancelledColdScreenshotKeepsCapturedInput(bool cancel)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new SelectionSubmitClient();
      var recognition = new RecognitionViewModel(inference,
        new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, intent: ScreenshotRecognitionIntent.Text));
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), inferenceAttached: () => false,
        ensureRuntimeReady: ct => Task.FromException(cancel
          ? new OperationCanceledException(ct) : new InvalidOperationException("preparation failed")));
      using var completed = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      RecognitionWorkbenchState terminal = await completed.Task;
      Assert.Equal(cancel ? "recognition.cancelled" : "recognition.failed", terminal.StatusCode);
      Assert.Equal(CaptureBytes, recognition.CurrentInput!.Data);
      Assert.Empty(inference.Requests);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData("windows_text", "OCR", "windows")]
  [InlineData("paddle_text", "OCR", "paddleocr")]
  [InlineData("paddle_structure", "PP-StructureV3", null)]
  [InlineData("mineru_document", "MinerU", null)]
  [InlineData("paddle_table", "TABLE_RECOGNITION", null)]
  public async Task OrdinaryRecognizeIntentSubmitsOnceWithTypedModeWithoutEditorSession(
    string modeId,
    string pipelineId,
    string? engineId)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new SelectionSubmitClient(mineruConfig: true);
      var inputs = new SelectionActionCaptureInput(
        ScreenshotSelectionAction.Recognize, modeId);
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true);
      int sessionReady = 0;
      handler.ScreenshotSessionReady += (_, _) => sessionReady++;
      int terminalShown = 0;
      handler.ScreenshotSelectionRecognized += () => terminalShown++;
      int settingsRequested = 0;
      handler.ScreenshotSelectionSettingsRequested += () => settingsRequested++;

      RecognitionWorkbenchState done;
      using (var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.Result is not null && state.ScreenshotSession is null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        done = await completed.Task;
      }

      // 携带唯一 typed 意图只提交一次：真实 SubmitRequest 实参按目录
      // 契约逐模式断言（pipeline/engine/MinerU 配置），零会话/编辑器。
      Assert.Contains(inputs.ReceivedActions!.Modes,
        entry => entry.ModeId == modeId && entry.Availability == "ready");
      SubmitRequest request = Assert.Single(inference.Requests);
      Assert.Equal(
        modeId == "mineru_document" ? JobKind.MineruParse : JobKind.Recognition,
        request.Kind);
      Assert.Equal(JobPriority.Interactive, request.Priority);
      Assert.Equal(pipelineId, request.Pipeline.PipelineId);
      if (engineId is null)
      {
        Assert.Null(request.Pipeline.Engine);
      }
      else
      {
        Assert.Equal(OcrEngineWire.Parse(engineId), request.Pipeline.Engine);
      }
      if (modeId == "mineru_document")
      {
        // 类型化 MinerU 4 配置来自目录默认 tier：Basic/ch + 生效值，
        // 不携带任何遗留 engine 选项。
        Assert.Equal(MineruTier.Basic, request.Pipeline.Mineru!.Tier);
        Assert.Equal(MineruOcrMode.Auto, request.Pipeline.Mineru.OcrMode);
        Assert.Equal(MineruConfig.AllPages, request.Pipeline.Mineru.PageRange);
        Assert.Equal(MineruConfig.DefaultLanguage, request.Pipeline.Mineru.Language);
      }
      else
      {
        Assert.Null(request.Pipeline.Mineru);
      }
      Assert.Empty(request.Pipeline.Options);
      Assert.Equal(CaptureBytes, Assert.Single(inference.UploadedContent));
      Assert.Equal(modeId, recognition.TaskEngine);
      Assert.Null(handler.CurrentImageSessionId);
      Assert.Equal(0, sessionReady);
      await UntilAsync(() => terminalShown == 1);
      Assert.Equal(0, settingsRequested);
      Assert.Equal("recognition.completed", done.StatusCode);
      Assert.NotNull(done.Result);
      Assert.NotNull(done.Input);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task AbandonedReplacementKeepsTheCorrectedScreenshotAcrossModeChanges(bool emptyClipboard)
  {
    var ct = TestContext.Current.CancellationToken;
    string root = TemporaryRoot();
    try
    {
      var client = new CompletedImageSelectionClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text")
      {
        EmptyClipboard = emptyClipboard,
      };
      var settings = new SettingsViewModel(client);
      await settings.LoadSelectionAsync(ct);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(new RecognitionViewModel(client, inputs), root, broker,
        annotations, settings, inferenceAttached: () => true);

      using var captured = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.Result is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), ct);
      var initial = await captured.Task;
      Assert.Null(initial.ScreenshotSession);
      var edit = await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
        initial.StructuredResult!.Url, 0, "selection text", "金额 1120.30"), ct);
      var edited = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
      using var cancelled = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
      await handler.ExecuteAsync(emptyClipboard
        ? new ReadRecognitionClipboardCommand()
        : new SelectRecognitionImageCommand(), ct);
      var state = await cancelled.Task;
      Assert.Equal(emptyClipboard ? "recognition.failed" : "recognition.cancelled", state.StatusCode);
      var beforeEdit = await handler.ExecuteAsync(new SetTaskEngineCommand(null), ct);
      var notice = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(beforeEdit.States));
      Assert.Equal(state.StatusCode, notice.StatusCode);
      Assert.Equal(state.StatusMessage, notice.StatusMessage);
      Assert.Null(state.ScreenshotSession);
      Assert.Equal(edited.Input, state.Input);
      Assert.Equal(edited.Result, state.Result);
      Assert.Equal(edited.ResultImage, state.ResultImage);
      Assert.Equal(edited.StructuredResult, state.StructuredResult);
      Assert.Equal(edited.ResultEditOrigin, state.ResultEditOrigin);
      await using var resource = await broker.OpenAsync(new Uri(state.Result!.Url), ct);
      using var reader = new StreamReader(resource.Content);
      Assert.Contains("金额 1120.30", await reader.ReadToEndAsync(ct));
      var revision = await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
        state.StructuredResult!.Url, 0, "金额 1120.30", "已复核"), ct);
      Assert.Null(revision.Error);
      var revised = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(revision.States));
      foreach (var command in new WorkbenchCommand[] { new SetTaskEngineCommand(null), new SetTaskModelPresetCommand("small") })
      {
        var changed = await handler.ExecuteAsync(command, ct);
        var projected = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(changed.States));
        Assert.Equal("recognition.completed", projected.StatusCode);
        Assert.Null(projected.ScreenshotSession);
        Assert.Equal(revised.Input, projected.Input);
        Assert.Equal(revised.Result, projected.Result);
        Assert.Equal(revised.ResultImage, projected.ResultImage);
        Assert.Equal(revised.StructuredResult, projected.StructuredResult);
        Assert.Equal(revised.ResultEditOrigin, projected.ResultEditOrigin);
      }
      Assert.Single(client.Requests);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }


  private sealed class BaselineReader : ISystemImportReader
  {
    public TaskCompletionSource<ImportedSystemContent?> Next { get; set; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<ImportedSystemContent?> ReadClipboardForImportAsync(CancellationToken cancellationToken) =>
      Next.Task;

    public Task<ImportedSystemContent?> ReadPackageForImportAsync(
      Windows.ApplicationModel.DataTransfer.DataPackageView view, CancellationToken cancellationToken) =>
      Next.Task;
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RejectingADropDuringFirstCatalogReadKeepsRecognitionCancellable(bool cancel)
  {
    var ct = TestContext.Current.CancellationToken;
    string root = TemporaryRoot();
    try
    {
      var reader = new BaselineReader();
      var client = new CompletedImageSelectionClient();
      var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var settings = new SettingsViewModel(client);
      settings.SmokeBeforeSelectionRead = token =>
      {
        entered.TrySetResult();
        return release.Task.WaitAsync(token);
      };
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(new RecognitionViewModel(client, new FixedCaptureInput()), root, broker,
        annotations, settings, inferenceAttached: () => true, systemImportReader: reader);
      using var rejected = new RecognitionStateAwaiter(handler, state => state.ImportError == "invalid");
      try
      {
        await handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        var drop = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
        reader.Next.SetException(new IOException("bad image"));
        await drop;
        Assert.True((await rejected.Task).IsBusy);
        using var settled = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
        if (cancel) await handler.ExecuteAsync(new CancelRecognitionCommand(), ct);
        release.SetResult();
        var current = await settled.Task;
        Assert.Equal(cancel ? "recognition.cancelled" : "recognition.completed", current.StatusCode);
        Assert.Equal(cancel ? 0 : 1, client.Requests.Count);
        Assert.Null(current.ImportError);
      }
      finally { release.TrySetResult(); }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ColdCatalogRefreshDoesNotRewindACorrectedResultOrHideANativeDrop(bool rejection)
  {
    var ct = TestContext.Current.CancellationToken;
    string root = TemporaryRoot();
    try
    {
      var reader = new BaselineReader();
      var client = new CompletedImageSelectionClient();
      var submit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      client.SubmitGate = submit;
      var settings = new SettingsViewModel(client);
      bool attached = false;
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(new RecognitionViewModel(client, new FixedCaptureInput()), root, broker,
        annotations, settings, inferenceAttached: () => attached, systemImportReader: reader);
      var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var published = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
      RecognitionWorkbenchState? progress = null;
      handler.StateChanged += state =>
      {
        if (state is not RecognitionWorkbenchState next) return;
        if (next.IsBusy && next.Result is not null) progress = next;
        if (release.Task.IsCompleted) published.TrySetResult(next);
      };
      Task? drop = null;
      try
      {
        await handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
        await UntilAsync(() => client.Requests.Count == 1);
        attached = true;
        settings.SmokeBeforeSelectionRead = token =>
        {
          entered.TrySetResult();
          return release.Task.WaitAsync(token);
        };
        var refresh = settings.RefreshSelectionAsync(ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        submit.SetResult();
        await UntilAsync(() => handler.CurrentImageSessionId is not null);
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        drop = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct).AsTask();
        var original = Assert.IsType<RecognitionWorkbenchState>(progress);
        var update = await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
          original.StructuredResult!.Url, 0, "selection text", "金额 1120.30"), ct);
        Assert.Null(update.Error);
        var corrected = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(update.States));
        Assert.True(corrected.IsBusy);
        if (rejection)
        {
          reader.Next.SetException(new IOException("bad image"));
          await drop.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        release.SetResult();
        await refresh;
        var current = await published.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(!rejection, current.IsBusy);
        Assert.Equal(rejection ? "invalid" : null, current.ImportError);
        Assert.Equal(corrected.Result, current.Result);
        Assert.Equal(corrected.StructuredResult, current.StructuredResult);
        Assert.NotEqual(original.StructuredResult.Url, current.StructuredResult!.Url);
        Assert.Null((await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
          current.StructuredResult.Url, 0, "金额 1120.30", "已复核"), ct)).Error);
        Assert.Single(client.Requests);
      }
      finally
      {
        submit.TrySetResult();
        release.TrySetResult();
        reader.Next.TrySetResult(null);
        if (drop is not null) await drop;
      }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ScreenshotHistoryCannotHideADropWhichStartedAfterRecognition(bool rejected)
  {
    var ct = TestContext.Current.CancellationToken;
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      var reader = new BaselineReader();
      var client = new CompletedImageSelectionClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text", bmp);
      var settings = new SettingsViewModel(client);
      await settings.LoadSelectionAsync(ct);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root);
      history.SetEnabled(true);
      await using var handler = CreateHandler(new RecognitionViewModel(client, inputs), root, broker,
        annotations, settings, inferenceAttached: () => true, pinHistory: history, systemImportReader: reader);
      var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      handler.ScreenshotCaptureFinished += () => finished.TrySetResult();
      RecognitionWorkbenchState? current = null;
      var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
      Task? drop = null;
      handler.StateChanged += state =>
      {
        if (state is RecognitionWorkbenchState recognition) current = recognition;
        if (state is not PinEditWorkbenchState { StatusCode: "pinEdit.historyUpdated" } || drop is not null) return;
        if (rejected) reader.Next.SetException(new IOException("bad image"));
        drop = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct).AsTask();
      };
      try
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), ct);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.NotNull(drop);
        Assert.Equal(rejected, drop.IsCompleted);
        Assert.NotNull(current);
        Assert.NotNull(current.StructuredResult);
        Assert.Equal(!rejected, current.IsBusy);
        Assert.Equal(rejected ? "invalid" : null, current.ImportError);
        if (!rejected) await handler.ExecuteAsync(new CancelRecognitionCommand(), ct);
        reader.Next.TrySetResult(null);
        await drop.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(current.IsBusy);
        Assert.Equal(rejected ? "invalid" : "cancelled", current.ImportError);
        Assert.Null((await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
          current.StructuredResult!.Url, 0, "selection text", "已复核"), ct)).Error);
        Assert.Single(client.Requests);
        Assert.Single(history.Projection("selection text").Entries);
      }
      finally
      {
        reader.Next.TrySetResult(null);
        if (drop is not null) await drop;
      }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task DropFromBeforeDirectRecognitionCannotTakeTheNewResult(bool reload)
  {
    var ct = TestContext.Current.CancellationToken;
    string root = TemporaryRoot();
    try
    {
      var reader = new BaselineReader();
      var client = new CompletedImageSelectionClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text");
      var settings = new SettingsViewModel(client);
      await settings.LoadSelectionAsync(ct);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(new RecognitionViewModel(client, inputs), root, broker,
        annotations, settings, inferenceAttached: () => true, systemImportReader: reader);

      await using var app = new WorkbenchApplication([], WorkbenchRoute.Recognition, handler);
      await using var host = new WebWorkbenchHost(app, broker, annotations, applicationOwner: false);
      object document = new();
      host.RegisterBridge(document, _ => { }, action => { action(); return true; });
      string bootstrap = JsonSerializer.Serialize(new
      {
        version = 2, kind = "request", id = Guid.NewGuid(), type = "app.bootstrap", payload = new { },
      });
      await host.ReceiveWebMessageAsync(bootstrap, document);
      using var captured = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.Result is not null);
      client.SubmitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), ct);
      await UntilAsync(() => client.Requests.Count == 1);
      var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
      var pending = host.ImportDroppedContentAsync(package.GetView(), WorkbenchRoute.Recognition).AsTask();
      client.SubmitGate.SetResult();
      var initial = await captured.Task;
      var edit = await app.ExecuteAsync(new WorkbenchCommandEnvelope(Guid.NewGuid(), new UpdateRecognitionLineCommand(
        initial.StructuredResult!.Url, 0, "selection text", "金额 1120.30")), ct);
      Assert.Null(edit.Error);
      if (reload) host.ResetWebDocument();
      reader.Next.SetResult(new ImportedSystemContent(
        (SystemImportImageItem[])[new SystemImportImageItem(CaptureBytes, "image/bmp", 1, 1)],
        null, ImportedSystemContent.BitmapSource));
      await pending;
      if (reload) await host.ReceiveWebMessageAsync(bootstrap, document);
      var current = Assert.IsType<RecognitionWorkbenchState>((await app.BootstrapAsync(ct)).States
        .Single(state => state.Scope == "recognition").State);
      Assert.False(current.IsBusy);
      Assert.Null(current.ScreenshotSession);
      Assert.NotNull(current.StructuredResult);
      Assert.Null((await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
        current.StructuredResult.Url, 0, "金额 1120.30", "已复核"), ct)).Error);
      Assert.Single(client.Requests);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task DirectResultRetiresThePendingDropWithItsWebDocument(bool reload)
  {
    var ct = TestContext.Current.CancellationToken;
    string root = TemporaryRoot();
    try
    {
      var reader = new BaselineReader();
      var client = new CompletedImageSelectionClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text");
      var settings = new SettingsViewModel(client);
      await settings.LoadSelectionAsync(ct);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(new RecognitionViewModel(client, inputs), root, broker,
        annotations, settings, inferenceAttached: () => true, systemImportReader: reader);

      await using var app = new WorkbenchApplication([], WorkbenchRoute.Recognition, handler);
      await using var host = new WebWorkbenchHost(app, broker, annotations, applicationOwner: false);
      object document = new();
      host.RegisterBridge(document, _ => { }, action => { action(); return true; });
      string bootstrap = JsonSerializer.Serialize(new
      {
        version = 2, kind = "request", id = Guid.NewGuid(), type = "app.bootstrap", payload = new { },
      });
      await host.ReceiveWebMessageAsync(bootstrap, document);
      using var captured = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.Result is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), ct);
      var initial = await captured.Task;
      var edit = await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
        initial.StructuredResult!.Url, 0, "selection text", "金额 1120.30"), ct);
      var edited = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
      using var cancelled = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
      await handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
      Assert.Equal("recognition.cancelled", (await cancelled.Task).StatusCode);

      async Task<RecognitionWorkbenchState> Snapshot() =>
        Assert.IsType<RecognitionWorkbenchState>((await app.BootstrapAsync(ct)).States
          .Single(state => state.Scope == "recognition").State);
      var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
      var first = host.ImportDroppedContentAsync(package.GetView(), WorkbenchRoute.Recognition).AsTask();
      try
      {
        Assert.True((await Snapshot()).IsBusy);
        if (reload)
        {
          host.ResetWebDocument();
          await host.ReceiveWebMessageAsync(bootstrap, document);
          Assert.False((await Snapshot()).IsBusy);
        }
        else
        {
          var later = await host.ImportDroppedContentAsync(package.GetView(), WorkbenchRoute.Recognition);
          Assert.False(later.Ok);
          var pending = await Snapshot();
          Assert.True(pending.IsBusy);
          Assert.Equal("inProgress", pending.ImportError);
          await handler.ExecuteAsync(new CancelRecognitionCommand(), ct);
        }
      }
      finally
      {
        reader.Next.SetResult(new ImportedSystemContent(
          (SystemImportImageItem[])[new SystemImportImageItem(CaptureBytes, "image/bmp", 1, 1)],
          null, ImportedSystemContent.BitmapSource));
        await first;
      }
      var current = await Snapshot();
      Assert.False(current.IsBusy);
      Assert.Null(current.ScreenshotSession);
      Assert.Equal(edited.StructuredResult, current.StructuredResult);
      Assert.Null((await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
        edited.StructuredResult!.Url, 0, "金额 1120.30", "已复核"), ct)).Error);
      Assert.Single(client.Requests);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private sealed class ImportClock : TimeProvider
  {
    internal Action? OnLease { get; set; }

    public override DateTimeOffset GetUtcNow()
    {
      var callback = OnLease;
      OnLease = null;
      callback?.Invoke();
      return DateTimeOffset.UtcNow;
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task DirectResultSurvivesAbandonedBaselinePublication(bool cancelDocument)
  {
    var ct = TestContext.Current.CancellationToken;
    string root = TemporaryRoot();
    try
    {
      var reader = new BaselineReader();
      var client = new CompletedImageSelectionClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text");
      var settings = new SettingsViewModel(client);
      await settings.LoadSelectionAsync(ct);
      var clock = new ImportClock();
      using var broker = new WorkbenchResourceBroker(root, clock);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(new RecognitionViewModel(client, inputs), root, broker,
        annotations, settings, inferenceAttached: () => true, systemImportReader: reader);

      using var captured = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.Result is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), ct);
      var initial = await captured.Task;
      Assert.Null(initial.ScreenshotSession);
      var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
      using var cancelled = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
      await handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
      var state = await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.Equal("recognition.cancelled", state.StatusCode);
      var edit = await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
        state.StructuredResult!.Url, 0, "selection text", "金额 1120.30"), ct);
      var edited = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
      using var document = CancellationTokenSource.CreateLinkedTokenSource(ct);
      using var settled = new RecognitionStateAwaiter(handler, next => !next.IsBusy);
      var import = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), document.Token);
      clock.OnLease = cancelDocument ? document.Cancel : () => throw new IOException("synthetic write failure");
      reader.Next.SetResult(new ImportedSystemContent(
        (SystemImportImageItem[])[new SystemImportImageItem(CaptureBytes, "image/bmp", 1, 1)],
        null, ImportedSystemContent.BitmapSource));
      await import;
      var current = await settled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.Null(clock.OnLease);
      Assert.Null(current.ScreenshotSession);
      Assert.Equal(edited.Input, current.Input);
      Assert.Equal(edited.Result, current.Result);
      Assert.Equal(edited.StructuredResult, current.StructuredResult);
      Assert.Null((await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
        edited.StructuredResult!.Url, 0, "金额 1120.30", "已复核"), ct)).Error);
      Assert.Single(client.Requests);
      // 异步导入的线程可能碰巧也是关闭线程。用另一个线程确认没有遗留导入锁。
      await Task.Factory.StartNew(() => handler.DisposeAsync().AsTask(),
        ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap().WaitAsync(TimeSpan.FromSeconds(5), ct);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task DirectResultFollowsTheLastDropAfterAFilePickerWasAbandoned(bool accept)
  {
    var ct = TestContext.Current.CancellationToken;
    string root = TemporaryRoot();
    try
    {
      var reader = new BaselineReader();
      var client = new CompletedImageSelectionClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text");
      var settings = new SettingsViewModel(client);
      await settings.LoadSelectionAsync(ct);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(new RecognitionViewModel(client, inputs), root, broker,
        annotations, settings, inferenceAttached: () => true, systemImportReader: reader);

      using var captured = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.Result is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), ct);
      var initial = await captured.Task;
      Assert.Null(initial.ScreenshotSession);
      var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
      var old = reader.Next;
      var first = accept ? null : handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct).AsTask();
      using var cancelled = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
      await handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
      var state = await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.Equal("recognition.cancelled", state.StatusCode);
      var edit = await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
        state.StructuredResult!.Url, 0, "selection text", "金额 1120.30"), ct);
      var edited = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
      var states = new List<RecognitionWorkbenchState>();
      handler.StateChanged += next =>
      {
        if (next is RecognitionWorkbenchState current) states.Add(current);
      };
      reader.Next = new(TaskCreationOptions.RunContinuationsAsynchronously);
      using var settled = new RecognitionStateAwaiter(handler, next => !next.IsBusy);
      var second = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
      if (!accept) await handler.ExecuteAsync(new CancelRecognitionCommand(), ct);
      reader.Next.SetResult(new ImportedSystemContent(
        (SystemImportImageItem[])[new SystemImportImageItem(CaptureBytes, "image/bmp", 1, 1)],
        null, ImportedSystemContent.BitmapSource));
      var reply = await second;
      int count = states.Count;
      old.SetResult(null);
      if (first is not null) await first;
      Assert.Null(reply.Error);
      Assert.True(states[0].IsBusy);
      var current = await settled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.Single(client.Requests);
      if (accept)
      {
        Assert.NotNull(current.ScreenshotSession);
        Assert.Null(current.Result);
        foreach (var oldReference in new[] { edited.Result, edited.Input, edited.StructuredResult, edited.ResultImage })
          if (oldReference is not null)
            await Assert.ThrowsAsync<WorkbenchResourceAccessException>(
              () => broker.OpenAsync(new Uri(oldReference.Url), ct).AsTask());
      }
      else
      {
        Assert.Equal(count, states.Count);
        Assert.Equal("cancelled", current.ImportError);
        Assert.Null(current.ScreenshotSession);
        Assert.Equal(edited.Result, current.Result);
        Assert.Null((await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
          edited.StructuredResult!.Url, 0, "金额 1120.30", "已复核"), ct)).Error);
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }
  [Fact]
  public async Task OrdinaryRecognizeIntentRefusesUnreadyModeWithoutSubmitOrFallback()
  {
    string root = TemporaryRoot();
    try
    {
      // 模拟菜单渲染后环境变化：paddle_text 变为 preparation_required。
      var inference = new SelectionSubmitClient(textReady: false);
      var inputs = new SelectionActionCaptureInput(
        ScreenshotSelectionAction.Recognize, "paddle_text");
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true);
      int sessionReady = 0;
      handler.ScreenshotSessionReady += (_, _) => sessionReady++;
      int terminalShown = 0;
      handler.ScreenshotSelectionRecognized += () => terminalShown++;

      RecognitionWorkbenchState refused;
      using (var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.modeUnavailable"))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        refused = await completed.Task;
      }

      // 未准备的模式拒绝提交且不回退通用文字识别；反馈可见指向环境。
      Assert.Equal("recognition.modeUnavailable", refused.StatusCode);
      Assert.Empty(inference.Requests);
      Assert.Null(recognition.TaskEngine);
      Assert.Null(handler.CurrentImageSessionId);
      Assert.Equal(0, sessionReady);
      await UntilAsync(() => terminalShown == 1);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>动作栏目录携带产品损坏 reason（旧实现落入通用准备文案）。</summary>
  private sealed class ProductDamagedModeSelectionClient : SelectionSubmitClient
  {
    public override async Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken)
    {
      Wire.Health health = await base.GetHealthAsync(cancellationToken);
      Wire.CapabilityDescriptor? descriptor = health.CapabilityDescriptors?
        .FirstOrDefault(item => item.RecognitionModeCatalog is not null);
      if (descriptor is null) return health;
      Wire.RecognitionModeCatalog catalog = descriptor.RecognitionModeCatalog!;
      return health with
      {
        CapabilityDescriptors = (VibeOCR.Runtime.Contracts.Generated.Wire.CapabilityDescriptor[])[.. health.CapabilityDescriptors!.Select(item =>
          ReferenceEquals(item, descriptor)
            ? item with
            {
              RecognitionModeCatalog = catalog with
              {
                Modes = (VibeOCR.Runtime.Contracts.Generated.Wire.RecognitionModeDescriptor[])[.. catalog.Modes.Select(mode => mode.Id == Wire.RecognitionModeId.PaddleText
                  ? mode with
                  {
                    Availability = Wire.RecognitionModeAvailability.Unavailable,
                    ReasonCode = "product_runtime_damaged",
                  }
                  : mode)],
              },
            }
            : item)],
      };
    }
  }

  [Fact]
  public async Task OrdinaryRecognizeIntentSurfacesProductDamageTerminal()
  {
    // #321 R3-1：截图动作栏入口（typed 意图拒绝路径）在目录 reason 为
    // product_runtime_damaged 时必须以专属终态报修（旧实现终态为
    // recognition.modeUnavailable 且文案指向准备，本测试在旧实现上失败）。
    string root = TemporaryRoot();
    try
    {
      var inference = new ProductDamagedModeSelectionClient();
      var inputs = new SelectionActionCaptureInput(
        ScreenshotSelectionAction.Recognize, "paddle_text");
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true);
      int sessionReady = 0;
      handler.ScreenshotSessionReady += (_, _) => sessionReady++;
      int terminalShown = 0;
      handler.ScreenshotSelectionRecognized += () => terminalShown++;

      RecognitionWorkbenchState refused;
      using (var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.productRuntimeDamaged"))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        refused = await completed.Task;
      }

      Assert.Equal("recognition.productRuntimeDamaged", refused.StatusCode);
      Assert.Empty(inference.Requests);
      Assert.Null(recognition.TaskEngine);
      Assert.Equal(0, sessionReady);
      await UntilAsync(() => terminalShown == 1);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  /// <summary>提交后以失败 outcome 终态（动作栏显式识别失败分支）。</summary>
  private sealed class FailingOutcomeSelectionClient : SelectionSubmitClient
  {
    public override Task<JobUpdate> ObserveAsync(
      string jobId,
      int afterSequence,
      CancellationToken cancellationToken) => Task.FromResult(new JobUpdate
    {
      Snapshot = new JobSnapshot
      {
        JobId = jobId,
        Kind = JobKind.Recognition,
        Priority = JobPriority.Interactive,
        State = JobState.Failed,
      },
      Events = Array.Empty<StageEvent>(),
      Outcomes =
      (ItemOutcome[])[
        new ItemOutcome
        {
          ItemId = "it-0",
          State = ItemState.Failed,
          Attempt = 1,
        },
      ],
      ThroughSequence = afterSequence,
    });
  }

  [Fact]
  public async Task OrdinaryRecognizeFailureReachesVisibleTerminalWithoutRetrySubmit()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new FailingOutcomeSelectionClient();
      var inputs = new SelectionActionCaptureInput(
        ScreenshotSelectionAction.Recognize, "windows_text");
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true);
      int terminalShown = 0;
      handler.ScreenshotSelectionRecognized += () => terminalShown++;

      RecognitionWorkbenchState failed;
      using (var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.failed" &&
          state.ScreenshotSession is null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        failed = await completed.Task;
      }

      // 失败终态：可见、无会话残留、不自动重试（仅一次提交）。
      Assert.Equal("recognition.failed", failed.StatusCode);
      Assert.Null(failed.Result);
      Assert.Null(handler.CurrentImageSessionId);
      Assert.Single(inference.Requests);
      Assert.Equal("windows_text", recognition.TaskEngine);
      await UntilAsync(() => terminalShown == 1);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task PendingDeviceChangeCancelsScreenshotSelectionRecognitionWithoutSubmit()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new SelectionSubmitClient();
      var inputs = new SelectionActionCaptureInput(
        ScreenshotSelectionAction.Recognize, "windows_text");
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      using var changeCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
      Task Prepare(CancellationToken ct) => ct == changeCancellation.Token
        ? Task.Delay(Timeout.InfiniteTimeSpan, ct) : Task.CompletedTask;
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true, ensureRuntimeReady: Prepare);
      int terminalShown = 0;
      handler.ScreenshotSelectionRecognized += () => terminalShown++;

      Task<WorkbenchCommandOutcome> change = handler.ExecuteAsync(
        new SetRecognitionDeviceCommand("directml"), changeCancellation.Token).AsTask();
      Assert.True(handler.Settings.IsDeviceChanging);
      RecognitionWorkbenchState cancelled;
      using (var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.cancelled" &&
          state.ScreenshotSession is null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        cancelled = await completed.Task;
      }
      Assert.Equal("recognition.cancelled", cancelled.StatusCode);
      Assert.Empty(inference.Requests);
      Assert.Null(handler.CurrentImageSessionId);
      await UntilAsync(() => terminalShown == 1);

      // 取消设备更改后同一链路恢复：仅一次显式模式提交，无默认回退。
      await changeCancellation.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => change);
      Assert.False(handler.Settings.IsDeviceChanging);
      RecognitionWorkbenchState done;
      using (var recovered = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.Result is not null))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        done = await recovered.Task;
      }
      SubmitRequest request = Assert.Single(inference.Requests);
      Assert.Equal("OCR", request.Pipeline.PipelineId);
      Assert.Equal(OcrEngine.Windows, request.Pipeline.Engine);
      Assert.Equal("recognition.completed", done.StatusCode);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task DirectScreenshotSavePicksTargetBeforeWritingAndNeverStagesTempResource()
  {
    string root = TemporaryRoot();
    try
    {
      CancellationToken cancellationToken = TestContext.Current.CancellationToken;
      byte[] captureData = InputService.EncodeTopDownBmp([0, 0, 255, 255], 1, 1, 4);
      byte[] expectedPng = await QrCodeSavePlatform.EncodeImageAsync(
        captureData, BitmapEncoder.PngEncoderId, cancellationToken);
      var inference = new ThrowingSubmitClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Save, data: captureData);
      var recognition = new RecognitionViewModel(inference, inputs);
      var platform = new RecordingAnnotatedImagePlatform
      {
        OutputStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
        OutputGate = new(TaskCreationOptions.RunContinuationsAsynchronously),
      };
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotations, settings: new SettingsViewModel(inference), platform);

      using var terminal = new RecognitionStateAwaiter(handler,
        state => state.IsTerminal && state.StatusCode is "recognition.ready" or "recognition.cancelled" or "recognition.failed");
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), cancellationToken);
      await platform.OutputStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

      // 选择器已打开、用户尚未选目标：零临时资源上传，磁盘上也没有任何产物。
      Assert.Equal(1, platform.PickSavePathCalls);
      Assert.Equal((0, 0, 0), annotations.ActiveCounts);
      Assert.Null(platform.PickedSavePath);
      Assert.Empty(Directory.GetFiles(root, "*.png"));

      platform.OutputGate.TrySetResult();
      RecognitionWorkbenchState result = await terminal.Task;

      Assert.Equal("recognition.ready", result.StatusCode);
      Assert.NotNull(platform.PickedSavePath);
      Assert.Equal(expectedPng, platform.SavedBytes);
      // 原子写入：目标目录只多出最终文件，不残留 .vibeocr-*.tmp。
      Assert.Empty(Directory.GetFiles(root, ".vibeocr-*.tmp"));
      Assert.Empty(Directory.GetFiles(root, "*.png"));
      Assert.Equal((0, 0, 0), annotations.ActiveCounts);
      Assert.Null(platform.SaveSourcePath);
      Assert.Null(platform.CopiedBytes);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task WriteImageBytesReplacesDestinationAtomicallyAndLeavesNoTemporaryFile()
  {
    string root = TemporaryRoot();
    try
    {
      CancellationToken cancellationToken = TestContext.Current.CancellationToken;
      string destination = Path.Combine(root, "existing.png");
      await File.WriteAllBytesAsync(destination, [1, 2, 3], cancellationToken);

      await AnnotatedImagePlatform.WriteImageBytesAsync([9, 8, 7], destination, cancellationToken);

      Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(destination, cancellationToken));
      Assert.Equal(new[] { destination }, Directory.GetFiles(root));

      // 预先取消：不触碰目标，也不留下临时文件。
      using var cancelled = new CancellationTokenSource();
      cancelled.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(
        () => AnnotatedImagePlatform.WriteImageBytesAsync([4, 4], destination, cancelled.Token));
      Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(destination, cancellationToken));
      Assert.Equal(new[] { destination }, Directory.GetFiles(root));

      // 目标目录不存在：失败且不产生半成品。
      await Assert.ThrowsAnyAsync<IOException>(
        () => AnnotatedImagePlatform.WriteImageBytesAsync([5], Path.Combine(root, "missing", "x.png"), cancellationToken));
      Assert.Equal(new[] { destination }, Directory.GetFiles(root));
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Theory]
  [InlineData(ScreenshotSelectionAction.Copy)]
  [InlineData(ScreenshotSelectionAction.Save)]
  [InlineData(ScreenshotSelectionAction.Pin)]
  public async Task OrdinaryLocalOutputIntentsDoNotOpenEditorOrSubmitRecognition(
    ScreenshotSelectionAction action)
  {
    string root = TemporaryRoot();
    try
    {
      // 真实 1×1 BMP：本地输出路径要解码选区像素后重编码为 PNG。
      byte[] captureData = InputService.EncodeTopDownBmp([0, 0, 255, 255], 1, 1, 4);
      byte[] expectedPng = await QrCodeSavePlatform.EncodeImageAsync(
        captureData, BitmapEncoder.PngEncoderId, TestContext.Current.CancellationToken);
      var inference = new ThrowingSubmitClient();
      var inputs = new SelectionActionCaptureInput(action, data: captureData);
      var recognition = new RecognitionViewModel(inference, inputs);
      var platform = new RecordingAnnotatedImagePlatform();
      int runtimeReadyCalls = 0;
      var pins = new List<(Guid SessionId, long Revision, RecognitionTextLayerState? Layer,
        IReadOnlyList<WorkbenchExclusionBox> Boxes)>();
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore,
        settings: new SettingsViewModel(inference), platform,
        pinScreenshot: (image, sessionId, revision, layer, boxes) =>
        {
          pins.Add((sessionId, revision, layer, boxes));
          image.Dispose();
        }, ensureRuntimeReady: _ => { Interlocked.Increment(ref runtimeReadyCalls); return Task.CompletedTask; });
      int sessionReady = 0;
      handler.ScreenshotSessionReady += (_, _) => sessionReady++;
      var detached = new List<(Guid SessionId, long Revision)>();
      handler.ScreenshotSessionDetached += (id, revision) => detached.Add((id, revision));
      int terminalShown = 0;
      handler.ScreenshotSelectionRecognized += () => terminalShown++;

      using (var closed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is null &&
          state.StatusCode == "recognition.ready"))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        await closed.Task;
      }

      // 本地输出复用既有 PNG、剪贴板、保存与钉图平台，不提交识别或打开现场。
      Assert.Equal(0, inference.SubmitCalls);
      Assert.Equal(0, runtimeReadyCalls);
      Assert.Equal(0, sessionReady);
      Assert.Equal(0, terminalShown);
      Assert.Null(handler.CurrentImageSessionId);
      switch (action)
      {
        case ScreenshotSelectionAction.Copy:
          Assert.Equal(expectedPng, platform.CopiedBytes);
          Assert.Null(platform.SavedBytes);
          Assert.Empty(pins);
          break;
        case ScreenshotSelectionAction.Save:
          Assert.Equal(expectedPng, platform.SavedBytes);
          Assert.Null(platform.CopiedBytes);
          Assert.Empty(pins);
          break;
        case ScreenshotSelectionAction.Pin:
          Assert.Null(platform.CopiedBytes);
          Assert.Null(platform.SavedBytes);
          (Guid pinnedSession, long pinnedRevision, RecognitionTextLayerState? layer,
            IReadOnlyList<WorkbenchExclusionBox> boxes) = Assert.Single(pins);
          Assert.Equal(0, pinnedRevision);
          Assert.Null(layer);
          Assert.Empty(boxes);
          Assert.NotEqual(Guid.Empty, pinnedSession);
          Assert.Equal((pinnedSession, pinnedRevision), Assert.Single(detached));
          break;
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Theory]
  [InlineData("picker", false)]
  [InlineData("picker", true)]
  [InlineData("failed", true)]
  [InlineData("command", true)]
  [InlineData("stale", true)]
  [InlineData("saved", true)]
  public async Task OrdinarySaveCommitsOnlyAfterCurrentSuccessfulOutput(string outcome, bool withResult)
  {
    string root = TemporaryRoot();
    try
    {
      CancellationToken cancellationToken = TestContext.Current.CancellationToken;
      var inference = new EmptyTextStructuredRecognitionClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var platform = new RecordingAnnotatedImagePlatform
      {
        SaveAccepted = outcome != "picker",
        FailSave = outcome == "failed",
        OutputStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
        OutputGate = new(TaskCreationOptions.RunContinuationsAsynchronously),
      };
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), platform, pinHistory: history);
      TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
      handler.ScreenshotCaptureFinished += () => finished.TrySetResult();
      using var first = new RecognitionStateAwaiter(handler,
        state => state.IsTerminal && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), cancellationToken);
      RecognitionWorkbenchState initial = await first.Task;
      await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
      Guid sessionId = Guid.Parse(initial.ScreenshotSession!.SessionId);
      const long revision = 2;
      WorkbenchCommandOutcome revised = await handler.ExecuteAsync(
        new NotifyScreenshotSessionRevisionCommand(sessionId, revision), cancellationToken);
      RecognitionWorkbenchState previous = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(revised.States));
      if (withResult)
      {
        using var recognized = new RecognitionStateAwaiter(handler,
          state => state.IsTerminal && state.Result is not null);
        WorkbenchAnnotationLease export = UploadAnnotation(annotations, AnnotationPng);
        Assert.Null((await handler.ExecuteAsync(new RecognizeScreenshotImageCommand(
          export.ResourceUri.AbsoluteUri, sessionId, revision, []), cancellationToken)).Error);
        previous = await recognized.Task;
        Assert.NotNull(previous.StructuredResult);
      }
      RecognitionInput? previousInput = recognition.CurrentInput;
      RecognizeResponse? previousResult = recognition.Result;
      Assert.NotNull(previousInput);
      Assert.Equal(withResult, previousResult is not null);
      var detached = new List<Guid>();
      handler.ScreenshotSessionDetached += (id, _) => detached.Add(id);

      history.SetEnabled(true);
      inputs.SelectionAction = ScreenshotSelectionAction.Save;
      inputs.Data = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
      using var terminal = new RecognitionStateAwaiter(handler,
        state => state.IsTerminal && state.StatusCode is "recognition.ready" or "recognition.cancelled" or "recognition.failed");
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), cancellationToken);
      await platform.OutputStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
      Assert.Equal(sessionId, handler.CurrentImageSessionId);
      Assert.Same(previousInput, recognition.CurrentInput);
      Assert.Same(previousResult, recognition.Result);
      Assert.Empty(detached);
      Assert.Empty(history.Projection(null).Entries);

      RecognitionWorkbenchState result;
      if (outcome == "command")
      {
        Assert.Null((await handler.ExecuteAsync(new CancelRecognitionCommand(), cancellationToken)).Error);
        result = await terminal.Task;
      }
      else if (outcome == "stale")
      {
        using var replacement = new RecognitionStateAwaiter(handler,
          state => state.IsTerminal && state.ScreenshotSession is not null &&
            state.ScreenshotSession.SessionId != previous.ScreenshotSession!.SessionId);
        await handler.ExecuteAsync(new OpenRecognitionImageForEditCommand(), cancellationToken);
        result = await replacement.Task;
        // 代际替换必须结束保存等待，无须由旧 picker 再回调。
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
      }
      else
      {
        platform.OutputGate.TrySetResult();
        result = await terminal.Task;
      }
      platform.OutputGate.TrySetResult();
      await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

      Assert.Equal(1, platform.PickSavePathCalls);
      // 直接截图保存不再经过临时资源文件，也不向 annotation store 上传。
      Assert.Null(platform.SaveSourcePath);
      Assert.Equal(outcome == "saved", platform.PickedSavePath is not null && File.Exists(platform.PickedSavePath));
      Assert.Equal((0, 0, 0), annotations.ActiveCounts);
      if (outcome is "saved" or "stale")
      {
        Assert.Equal(sessionId, Assert.Single(detached));
        if (outcome == "saved")
        {
          Assert.Equal("recognition.ready", result.StatusCode);
          Assert.Null(result.ScreenshotSession);
          Assert.Null(recognition.CurrentInput);
          Assert.Null(recognition.Result);
          Assert.Single(history.Projection(null).Entries);
          Assert.Equal(
            await QrCodeSavePlatform.EncodeImageAsync(InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8),
              BitmapEncoder.PngEncoderId, cancellationToken),
            platform.SavedBytes);
        }
        else
        {
          Assert.Equal(Guid.Parse(result.ScreenshotSession!.SessionId), handler.CurrentImageSessionId);
          Assert.NotNull(recognition.CurrentInput);
          Assert.Empty(history.Projection(null).Entries);
        }
        return;
      }

      Assert.Equal(outcome == "failed" ? "recognition.failed" : "recognition.cancelled", result.StatusCode);
      Assert.Equal(previous.ScreenshotSession, result.ScreenshotSession);
      Assert.Equal(previous.Input, result.Input);
      Assert.Equal(previous.Result, result.Result);
      Assert.Equal(previous.StructuredResult, result.StructuredResult);
      Assert.Same(previousInput, recognition.CurrentInput);
      Assert.Same(previousResult, recognition.Result);
      Assert.Empty(detached);
      Assert.Empty(history.Projection(null).Entries);
      Assert.NotEmpty(await ReadResourceAsync(broker, result.Input!.Url));
      if (withResult) Assert.NotEmpty(await ReadResourceAsync(broker, result.StructuredResult!.Url));
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task EditorImportDuringGatedLocalCopyCancelsBeforeTouchingClipboard()
  {
    string root = TemporaryRoot();
    RecordingAnnotatedImagePlatform? platform = null;
    TaskCompletionSource? finished = null;
    try
    {
      CancellationToken cancellationToken = TestContext.Current.CancellationToken;
      var inference = new ThrowingSubmitClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      // 剪贴板重试门：复制已进入平台，但门未放开前不触碰模拟剪贴板。
      platform = new RecordingAnnotatedImagePlatform
      {
        OutputStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
        OutputGate = new(TaskCreationOptions.RunContinuationsAsynchronously),
      };
      finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root);
      history.SetEnabled(true);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), platform, pinHistory: history);
      handler.ScreenshotCaptureFinished += () => finished.TrySetResult();
      inputs.SelectionAction = ScreenshotSelectionAction.Copy;
      inputs.Data = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), cancellationToken);
      await platform.OutputStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
      Assert.Null(platform.CopiedBytes);

      // 不释放平台门：主窗识别页编辑导入换图增代，必须随代际取消直接结束旧复制。
      using var replacement = new RecognitionStateAwaiter(handler,
        state => state.IsTerminal && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new OpenRecognitionImageForEditCommand(), cancellationToken);
      RecognitionWorkbenchState replaced = await replacement.Task;
      await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

      // 旧复制无副作用：未触碰剪贴板、未录历史、旧资源已释放，且旧终态
      // 不覆盖新编辑会话。
      Assert.Null(platform.CopiedBytes);
      Assert.Equal((0, 0, 0), annotations.ActiveCounts);
      Assert.Empty(history.Projection(null).Entries);
      Assert.Equal(0, inference.SubmitCalls);
      Assert.Equal(Guid.Parse(replaced.ScreenshotSession!.SessionId), handler.CurrentImageSessionId);
      Assert.NotNull(recognition.CurrentInput);
    }
    finally
    {
      // 门仅作清理放开；等待旧流程退出后再删根目录，避免失败路径的文件竞争。
      platform?.OutputGate?.TrySetResult();
      if (finished is not null)
        try { await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
        catch (TimeoutException) { }
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task OrdinaryOpenSettingsIntentDropsCaptureAndRequestsSettings()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new ThrowingSubmitClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.OpenSettings);
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore,
        settings: new SettingsViewModel(inference));
      int settingsRequested = 0;
      handler.ScreenshotSelectionSettingsRequested += () => settingsRequested++;
      int terminalShown = 0;
      handler.ScreenshotSelectionRecognized += () => terminalShown++;

      RecognitionWorkbenchState cancelled;
      using (var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.cancelled"))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        cancelled = await completed.Task;
      }

      // 放弃捕获并显式进入设置；不残留会话/基准输入，不触发识别。
      await UntilAsync(() => settingsRequested == 1);
      Assert.Equal(0, terminalShown);
      Assert.Equal(0, inference.SubmitCalls);
      Assert.Null(handler.CurrentImageSessionId);
      Assert.Null(recognition.CurrentInput);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task OrdinaryRecognizeHoldsCaptureGuardUntilTerminalThenRecovers()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new SelectionSubmitClient();
      var inputs = new SelectionActionCaptureInput(
        ScreenshotSelectionAction.Recognize, "paddle_table");
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        inferenceAttached: () => true);
      var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      inference.SubmitGate = gate;

      using (var first = new RecognitionStateAwaiter(handler,
        state => state.IsBusy && state.StatusCode == "recognition.running"))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        await first.Task;
      }
      while (inference.Requests.Count == 0)
        await Task.Delay(20, TestContext.Current.CancellationToken);

      // 识别在途：快速二次唤起被单飞 guard 拒绝，不重入选区。
      WorkbenchCommandOutcome rejected = await handler.ExecuteAsync(
        new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      Assert.NotNull(rejected.Error);
      Assert.Equal("capture_in_progress", rejected.Error.Code);

      using (var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.Result is not null))
      {
        gate.TrySetResult();
        await completed.Task;
      }

      // 终态释放 guard：下一次普通截图可重新进入。
      inference.SubmitGate = null;
      using (var second = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.Result is not null))
      {
        WorkbenchCommandOutcome restarted = await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
        Assert.Null(restarted.Error);
        await second.Task;
      }
      Assert.Equal(2, inference.Requests.Count);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static RecognitionInput CapturedInput(
    byte[] data, ScreenshotSelectionAction? action = null, string? modeId = null) =>
    new(data, "image/bmp", "screenshot.bmp", "screenshot")
    {
      SelectionAction = action,
      SelectionRecognitionMode = modeId,
    };

  /// <summary>
  /// 按调用顺序出队的截图桩：每次捕获消费一个脚本，多余调用直接失败以
  /// 暴露意外的额外选区；用于终态同步回调重入用例。
  /// </summary>
  private sealed class ScriptedCaptureInput : IInputService
  {
    private readonly Queue<Func<CancellationToken, Task<RecognitionInput?>>> scripts = [];
    public int CaptureCalls;

    public void Enqueue(Func<CancellationToken, Task<RecognitionInput?>> script) => scripts.Enqueue(script);

    public Task<RecognitionInput?> PickFileAsync(CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(null);

    public Task<RecognitionInput?> ReadClipboardAsync(CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(null);

    public Task<RecognitionInput?> CaptureScreenAsync(CancellationToken cancellationToken) =>
      CaptureScreenWithActionsAsync(null, cancellationToken);

    public Task<RecognitionInput?> CaptureScreenWithActionsAsync(
      ScreenshotSelectionActions? actions, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref CaptureCalls);
      if (scripts.Count == 0) throw new InvalidOperationException("Unexpected capture call.");
      return scripts.Dequeue()(cancellationToken);
    }

    public Task<RecognitionInput?> CaptureScrollingScreenAsync(CancellationToken cancellationToken) =>
      CaptureScreenAsync(cancellationToken);

    public Task<RecognitionInput?> ReadDroppedFileAsync(
      string path, CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(null);
  }

  [Theory]
  [InlineData("session")]
  [InlineData("cancelled")]
  [InlineData("copy")]
  [InlineData("recognized")]
  public async Task TerminalCallbackReentrantCaptureKeepsGuardAndSharesHostWait(string firstOutcome)
  {
    string root = TemporaryRoot();
    try
    {
      CancellationToken cancellationToken = TestContext.Current.CancellationToken;
      // 真实 1×1 BMP：本地输出路径要解码选区像素后重编码为 PNG。
      byte[] localOutputBytes = InputService.EncodeTopDownBmp([0, 0, 255, 255], 1, 1, 4);
      var inference = new SelectionSubmitClient();
      var inputs = new ScriptedCaptureInput();
      inputs.Enqueue(ct => Task.FromResult(firstOutcome switch
      {
        "session" => CapturedInput(CaptureBytes),
        "cancelled" => null,
        "copy" => CapturedInput(localOutputBytes, ScreenshotSelectionAction.Copy),
        _ => CapturedInput(CaptureBytes, ScreenshotSelectionAction.Recognize, "paddle_table"),
      }));
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(cancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        new RecordingAnnotatedImagePlatform(), inferenceAttached: () => true);

      // 第一次截图终态的同步广播内重入第二次截图：第二次在选区挂起直到
      // 测试放行；此刻旧任务尚未离开 PublishTerminal，其 finally 还未执行。
      // 宿主侧接线与 MainWindow 一致：Starting 加深在途计数，Finished 由
      // 生命周期决定是否恢复窗口（最后一个结束才恢复一次）；先于下方 finished
      // 信号订阅，测试观察到收尾时窗口账目已更新。
      var lifecycle = new ScreenshotCaptureLifecycle();
      int restores = 0, finishedCount = 0;
      var secondFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var thirdFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      handler.ScreenshotCaptureStarting += () => lifecycle.Starting();
      handler.ScreenshotCaptureFinished += () =>
      {
        lifecycle.Finished(() => restores++);
        if (++finishedCount == 2) secondFinished.TrySetResult();
        else if (finishedCount == 3) thirdFinished.TrySetResult();
      };
      var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var reentered = new TaskCompletionSource<Task<WorkbenchCommandOutcome>>(
        TaskCreationOptions.RunContinuationsAsynchronously);
      RecognitionWorkbenchState? firstTerminal = null;
      handler.StateChanged += state =>
      {
        if (firstTerminal is not null ||
          state is not RecognitionWorkbenchState { IsTerminal: true, IsBusy: false } terminal)
          return;
        firstTerminal = terminal;
        inputs.Enqueue(async ct =>
        {
          await secondGate.Task.WaitAsync(ct);
          return CapturedInput(CaptureBytes);
        });
        reentered.TrySetResult(handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(), cancellationToken).AsTask());
      };
      var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      handler.ScreenshotCaptureFinished += () => finished.TrySetResult();

      WorkbenchCommandOutcome first = await handler.ExecuteAsync(
        new CaptureScreenshotSessionCommand(), cancellationToken);
      Assert.Null(first.Error);
      // 终态允许重入：第二次截图被接受并停在选区。
      Task<WorkbenchCommandOutcome> reentrantCapture = await reentered.Task.WaitAsync(
        TimeSpan.FromSeconds(5), cancellationToken);
      WorkbenchCommandOutcome second = await reentrantCapture;
      Assert.Null(second.Error);
      Assert.NotNull(firstTerminal);
      if (firstOutcome == "recognized") Assert.NotNull(firstTerminal.Result);
      else
      {
        Assert.Equal(
          firstOutcome == "session" ? "recognition.session"
            : firstOutcome == "cancelled" ? "recognition.cancelled" : "recognition.ready",
          firstTerminal.StatusCode);
      }
      // 旧任务离开终态广播后执行 finally；等其收尾（ScreenshotCaptureFinished
      // 是 finally 的最后一步）再发起第三次，排除时序侥幸。
      await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
      Assert.Equal(2, inputs.CaptureCalls);
      // 旧任务已收尾、第二次仍在选区：宿主等待未结束，窗口尚未恢复。
      Assert.Equal(0, restores);
      Assert.False(lifecycle.WaitAsync().IsCompleted);

      // 第二次仍在选区：旧任务 finally 迟到的释放不得清掉它持有的 guard。
      WorkbenchCommandOutcome third = await handler.ExecuteAsync(
        new CaptureScreenshotSessionCommand(), cancellationToken);
      Assert.Equal("capture_in_progress", third.Error?.Code);
      Assert.Equal(2, inputs.CaptureCalls);

      // 第二次到达终态后才释放 guard：第四次可再次进入。
      using (var secondTerminal = new RecognitionStateAwaiter(handler,
        state => state.IsTerminal && state.ScreenshotSession is not null))
      {
        secondGate.TrySetResult();
        await secondTerminal.Task;
      }
      // 终态发布早于 finally 中的 Finished。第四次属于独立周期，必须先观察
      // 第二次恢复窗口，否则两次可能合法地共享同一轮恢复。
      await secondFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
      Assert.Equal(1, restores);
      inputs.Enqueue(ct => Task.FromResult<RecognitionInput?>(CapturedInput(CaptureBytes)));
      using (var fourthTerminal = new RecognitionStateAwaiter(handler,
        state => state.IsTerminal && state.ScreenshotSession is not null))
      {
        WorkbenchCommandOutcome fourth = await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(), cancellationToken);
        Assert.Null(fourth.Error);
        await fourthTerminal.Task;
      }
      Assert.Equal(3, inputs.CaptureCalls);
      // 第二、四次各自收尾：每个重叠周期只在最后恢复一次，等待随之结束。
      await thirdFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
      Assert.Equal(2, restores);
      await lifecycle.WaitAsync();
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task SynchronousStartFailureAfterStartingRaisesFinishedOnceAndFreesGuard()
  {
    string root = TemporaryRoot();
    try
    {
      CancellationToken cancellationToken = TestContext.Current.CancellationToken;
      var inference = new SelectionSubmitClient();
      var inputs = new FixedCaptureInput();
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(cancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        new RecordingAnnotatedImagePlatform(), inferenceAttached: () => true);
      int started = 0, finished = 0;
      handler.ScreenshotCaptureStarting += () => started++;
      handler.ScreenshotCaptureFinished += () => finished++;
      // busy 状态的同步广播抛错：Starting 之后、后台任务启动之前失败。
      bool fail = true;
      handler.StateChanged += state =>
      {
        if (fail && state is RecognitionWorkbenchState { IsBusy: true })
          throw new InvalidOperationException("Synthetic bridge failure.");
      };

      WorkbenchCommandOutcome failed = await handler.ExecuteAsync(
        new CaptureScreenshotSessionCommand(), cancellationToken);
      Assert.NotNull(failed.Error);
      Assert.Equal(1, started);
      // 补发一次 Finished 配对：宿主的截图等待不会泄漏。
      Assert.Equal(1, finished);
      Assert.Equal(0, inputs.CaptureCalls);

      // guard 与 demand 已清理：下一次截图正常进入、配对到达终态。
      fail = false;
      using (var terminal = new RecognitionStateAwaiter(handler,
        state => state.IsTerminal && state.ScreenshotSession is not null))
      {
        WorkbenchCommandOutcome retried = await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(), cancellationToken);
        Assert.Null(retried.Error);
        await terminal.Task;
      }
      Assert.Equal(1, inputs.CaptureCalls);
      Assert.Equal(2, started);
      Assert.Equal(2, finished);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  /// <summary>
  /// 普通识别输入桩：选图/剪贴板/拖入返回同一张图并分别计数，用于验证
  /// 三个非截图识别入口都不占用截图单飞 guard。
  /// </summary>
  private sealed class OrdinaryInputService : IInputService
  {
    public int FileReads, ClipboardReads, DropReads, CaptureCalls;

    private static Task<RecognitionInput?> Image() =>
      Task.FromResult<RecognitionInput?>(new RecognitionInput(CaptureBytes, "image/png", "image.png", "file"));

    public Task<RecognitionInput?> PickFileAsync(CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref FileReads);
      return Image();
    }

    public Task<RecognitionInput?> ReadClipboardAsync(CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref ClipboardReads);
      return Image();
    }

    public Task<RecognitionInput?> ReadDroppedFileAsync(string path, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref DropReads);
      return Image();
    }

    public Task<RecognitionInput?> CaptureScreenAsync(CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref CaptureCalls);
      return Task.FromResult<RecognitionInput?>(CapturedInput(CaptureBytes));
    }

    public Task<RecognitionInput?> CaptureScrollingScreenAsync(CancellationToken cancellationToken) =>
      CaptureScreenAsync(cancellationToken);
  }

  [Theory]
  [InlineData("file")]
  [InlineData("clipboard")]
  [InlineData("drop")]
  public async Task OrdinaryInputRecognitionDoesNotOwnCaptureGuard(string entry)
  {
    string root = TemporaryRoot();
    try
    {
      CancellationToken cancellationToken = TestContext.Current.CancellationToken;
      var inference = new SelectionSubmitClient();
      var inputs = new OrdinaryInputService();
      var recognition = new RecognitionViewModel(inference, inputs);
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(cancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore, settings,
        new RecordingAnnotatedImagePlatform(), inferenceAttached: () => true);
      WorkbenchCommand command = entry switch
      {
        "clipboard" => new ReadRecognitionClipboardCommand(),
        "drop" => new RecognizeDroppedFileCommand(Path.Combine(root, "dropped.png")),
        _ => new SelectRecognitionImageCommand(),
      };

      // 识别在途（提交挂起）时截图不被拒绝：普通输入不占用截图单飞 guard，
      // 截图照常取代旧识别并到达会话终态。
      inference.SubmitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      WorkbenchCommandOutcome started = await handler.ExecuteAsync(command, cancellationToken);
      Assert.Null(started.Error);
      while (inference.Requests.Count == 0) await Task.Delay(20, cancellationToken);
      using (var captured = new RecognitionStateAwaiter(handler,
        state => state.IsTerminal && state.ScreenshotSession is not null))
      {
        WorkbenchCommandOutcome capture = await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(), cancellationToken);
        Assert.Null(capture.Error);
        await captured.Task;
      }
      Assert.Equal(1, inputs.CaptureCalls);

      // 被取代的识别放行后不得发布迟到终态；重发同一输入按原行为完成：
      // 产出结果并建立 recognition 自身编辑会话。
      inference.SubmitGate.TrySetResult();
      inference.SubmitGate = null;
      using (var recognized = new RecognitionStateAwaiter(handler,
        state => state.IsTerminal && state.StatusCode == "recognition.completed" && state.Result is not null))
      {
        WorkbenchCommandOutcome retried = await handler.ExecuteAsync(command, cancellationToken);
        Assert.Null(retried.Error);
        RecognitionWorkbenchState ready = await recognized.Task;
        Assert.NotNull(ready.ScreenshotSession);
      }
      Assert.Equal(2, inference.Requests.Count);
      Assert.Equal(entry == "file" ? 2 : 0, inputs.FileReads);
      Assert.Equal(entry == "clipboard" ? 2 : 0, inputs.ClipboardReads);
      Assert.Equal(entry == "drop" ? 2 : 0, inputs.DropReads);

      // 识别终态不触碰截图 guard：之后截图仍可进入并到达终态。
      using (var after = new RecognitionStateAwaiter(handler,
        state => state.IsTerminal && state.Result is null && state.ScreenshotSession is not null))
      {
        WorkbenchCommandOutcome capture = await handler.ExecuteAsync(
          new CaptureScreenshotSessionCommand(), cancellationToken);
        Assert.Null(capture.Error);
        await after.Task;
      }
      Assert.Equal(2, inputs.CaptureCalls);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task LocalOutputFailureClosesSessionReportsAndKeepsRecoverable()
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new ThrowingSubmitClient();
      var inputs = new SelectionActionCaptureInput(ScreenshotSelectionAction.Pin);
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotationStore = new WorkbenchAnnotationStore(root);
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore,
        settings: new SettingsViewModel(inference),
        pinScreenshot: (image, _, _, _, _) =>
        {
          image.Dispose();
          throw new InvalidOperationException("最多同时打开四张钉图。");
        });
      int terminalShown = 0;
      handler.ScreenshotSelectionRecognized += () => terminalShown++;

      RecognitionWorkbenchState failed;
      using (var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.failed"))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        failed = await completed.Task;
      }

      // 交接失败：状态可见（页面投影）、会话关闭、guard 释放（可立即
      // 重试）；纯本地动作失败不借识别终态事件激活主窗。
      Assert.Equal("recognition.failed", failed.StatusCode);
      Assert.Null(failed.ScreenshotSession);
      Assert.Equal(0, terminalShown);
      Assert.Equal(0, inference.SubmitCalls);
      WorkbenchCommandOutcome retried = await handler.ExecuteAsync(
        new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      Assert.Null(retried.Error);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task LocalOutputFailureBeforeTakeRevokesAnnotationLeaseDeterministically()
  {
    string root = TemporaryRoot();
    try
    {
      byte[] captureData = InputService.EncodeTopDownBmp([0, 0, 255, 255], 1, 1, 4);
      var inference = new ThrowingSubmitClient();
      var inputs = new SelectionActionCaptureInput(
        ScreenshotSelectionAction.Pin, data: captureData);
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      // 配额 1：若失败路径残留未消费条目，探测上传会直接被拒绝。
      using var annotationStore = new WorkbenchAnnotationStore(
        root, maximumUnconsumedEntries: 1);
      // 不注入 pin 委托：PinScreenshotImage 在 Take 之前抛错。
      await using var handler = CreateHandler(
        recognition, root, broker, annotationStore,
        settings: new SettingsViewModel(inference));

      using (var failed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.failed"))
      {
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(),
          TestContext.Current.CancellationToken);
        await failed.Task;
      }

      // 确定性回收契约：取消/失败不留下未消费 annotation，不以 TTL 掩盖。
      byte[] probe = await QrCodeSavePlatform.EncodeImageAsync(
        captureData, BitmapEncoder.PngEncoderId, TestContext.Current.CancellationToken);
      WorkbenchAnnotationLease probeLease = await annotationStore.UploadPngAsync(
        new MemoryStream(probe), TestContext.Current.CancellationToken);
      annotationStore.Revoke(probeLease.ResourceUri);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static readonly byte[] HistoryPixels =
    [0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 20, 40, 60, 255];

  private static async Task AssertHistoryImageAsync(PinHistoryStore history, byte[] pixels)
  {
    PinHistoryEntryState entry = Assert.Single(history.Projection(null).Entries);
    PinHistoryImage image = Assert.IsType<PinHistoryImage>(history.TryReadImage(entry.EntryId));
    Assert.True(PinSnapshotStore.TryValidatePng(image.Png, out int width, out int height));
    Assert.Equal((2, 2), (width, height));
    var decoded = await DecodePngAsync(image.Png);
    Assert.Equal(pixels, decoded.Pixels);
  }

  [Theory]
  [InlineData(0)]
  [InlineData(1)]
  [InlineData(2)]
  [InlineData(3)]
  public async Task BmpCaptureEnteringEditorRecordsHistoryWithoutAnyOutput(int entryPoint)
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      var inputs = new FixedCaptureInput { Data = bmp };
      var inference = new ThrowingSubmitClient();
      var recognition = new RecognitionViewModel(inference, inputs);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), inferenceAttached: () => false, pinHistory: history);
      WorkbenchCommand command = entryPoint switch
      {
        1 => new CaptureScrollingScreenshotCommand(),
        2 => new CaptureScreenshotTextSessionCommand(),
        3 => new CaptureRecognitionScreenCommand(),
        _ => new CaptureScreenshotSessionCommand(),
      };
      for (int capture = 0; capture < 2; capture++)
      {
        if (capture == 1) history.SetEnabled(true);
        using var ready = new RecognitionStateAwaiter(handler,
          state => !state.IsBusy && state.StatusCode == "recognition.session");
        await handler.ExecuteAsync(command, TestContext.Current.CancellationToken);
        RecognitionWorkbenchState state = await ready.Task;
        Assert.NotNull(state.ScreenshotSession);
        Assert.Equal("image/bmp", state.Input!.MediaType);
        Assert.Equal(bmp, await ReadResourceAsync(broker, state.Input.Url));
        Assert.Same(bmp, recognition.CurrentInput!.Data);
        Assert.Equal(capture, history.Projection(null).Count);
        await handler.ExecuteAsync(new CloseScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      }
      Assert.Equal(0, inference.SubmitCalls);
      await AssertHistoryImageAsync(history, HistoryPixels);
      PinHistoryImage? reopened = null;
      handler.PinHistoryReopenRequested += image => { reopened = image; return Task.CompletedTask; };
      WorkbenchCommandOutcome outcome = await handler.ExecuteAsync(
        new ReopenPinHistoryEntryCommand(history.Projection(null).Entries[0].EntryId), TestContext.Current.CancellationToken);
      Assert.Null(outcome.Error);
      Assert.NotNull(reopened);
      Assert.Equal(1, history.Projection(null).Count);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task BmpSelectionRecognitionRecordsHistoryWithoutChangingOcrInputOrDuplicating()
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      var inference = new SelectionSubmitClient();
      var recognition = new RecognitionViewModel(inference,
        new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text", bmp));
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root); history.SetEnabled(true);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        settings, inferenceAttached: () => true, pinHistory: history);
      using var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.completed");
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      await completed.Task;
      Assert.Same(bmp, recognition.CurrentInput!.Data);
      Assert.Equal("image/bmp", recognition.CurrentInput.MediaType);
      Assert.Equal(bmp, Assert.Single(inference.UploadedContent));
      Assert.Single(inference.Requests);
      await AssertHistoryImageAsync(history, HistoryPixels);
      Assert.Single(history.Projection("selection text").Entries);
      Assert.Equal("selection te", history.Projection(null).Entries[0].RecognizedText);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task SelectionRecognitionFailureStillRecordsCapturedHistoryWithoutTextEnrich()
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      var inference = new SelectionFailureClient();
      var recognition = new RecognitionViewModel(inference,
        new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text", bmp));
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root); history.SetEnabled(true);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        settings, inferenceAttached: () => true, pinHistory: history);
      using var completed = new RecognitionStateAwaiter(handler, state => !state.IsBusy);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      RecognitionWorkbenchState state = await completed.Task;
      // OCR 失败终态：像素已成功捕获，历史仍记录该截图；无结果不补充文本。
      Assert.Null(state.Result);
      Assert.Equal(JobState.Failed, recognition.TerminalState);
      await AssertHistoryImageAsync(history, HistoryPixels);
      Assert.Null(history.Projection(null).Entries[0].RecognizedText);
      Assert.Empty(history.Projection("selection text").Entries);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task HistoryNormalizationOrPersistenceFailureKeepsSuccessfulBmpEditor(bool persistenceFailure)
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = persistenceFailure ? InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8) : [66, 77];
      var inference = new ThrowingSubmitClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput { Data = bmp });
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root); history.SetEnabled(true);
      if (persistenceFailure)
      {
        string index = Path.Combine(PinHistoryStore.RootFor(root), "index.json");
        File.Delete(index); Directory.CreateDirectory(index);
      }
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), inferenceAttached: () => false, pinHistory: history);
      using var ready = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.session");
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      RecognitionWorkbenchState state = await ready.Task;
      Assert.NotNull(state.ScreenshotSession);
      Assert.Equal(bmp, await ReadResourceAsync(broker, state.Input!.Url));
      Assert.Equal(0, history.Projection(null).Count);
      Assert.Contains("截图已成功，但历史保存失败", history.Projection(null).Error);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task CancelledOrLateBmpCaptureDoesNotRecordHistory(bool late)
  {
    string root = TemporaryRoot();
    try
    {
      var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var inputs = new FixedCaptureInput
      {
        Data = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8),
        CancelCapture = !late,
        CaptureGate = late ? gate : null,
      };
      var inference = new ThrowingSubmitClient();
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root); history.SetEnabled(true);
      await using var handler = CreateHandler(new RecognitionViewModel(inference, inputs), root, broker, annotations,
        new SettingsViewModel(inference), inferenceAttached: () => false, pinHistory: history);
      var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      handler.ScreenshotCaptureFinished += () => finished.TrySetResult();
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      if (late)
      {
        await UntilAsync(() => inputs.CaptureCalls == 1);
        await handler.ExecuteAsync(new CancelRecognitionCommand(), TestContext.Current.CancellationToken);
        gate.TrySetResult();
      }
      await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      Assert.Equal(0, history.Projection(null).Count);
      Assert.Null(history.Projection(null).Error);
      Assert.Null(handler.CurrentImageSessionId);
    }
    finally { Directory.Delete(root, recursive: true); }
  }


  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public async Task JpegOutputAfterEnablingDoesNotBackfillCaptureTakenWhileDisabled(bool save, bool sessionCommand)
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      byte[] jpeg = await QrCodeSavePlatform.EncodeImageAsync(bmp, BitmapEncoder.JpegEncoderId, TestContext.Current.CancellationToken);
      var inference = new ThrowingSubmitClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput { Data = bmp });
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root);
      var platform = new RecordingAnnotatedImagePlatform();
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), platform, () => false, pinHistory: history);
      using var ready = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      RecognitionWorkbenchState state = await ready.Task;
      Assert.Equal(0, history.Projection(null).Count);
      history.SetEnabled(true);
      Guid session = Guid.Parse(state.ScreenshotSession!.SessionId);
      for (int repeat = 0; repeat < (sessionCommand ? 1 : 2); repeat++)
      {
        WorkbenchAnnotationLease lease = await annotations.UploadImageAsync(new MemoryStream(jpeg), "image/jpeg", TestContext.Current.CancellationToken);
        string uri = lease.ResourceUri.AbsoluteUri;
        WorkbenchCommand command = (save, sessionCommand) switch
        {
          (true, true) => new SaveScreenshotImageCommand(uri, session, 0),
          (false, true) => new CopyScreenshotImageCommand(uri, session, 0),
          (true, false) => new SaveAnnotatedImageCommand(uri),
          _ => new CopyAnnotatedImageCommand(uri),
        };
        Assert.Null((await handler.ExecuteAsync(command, TestContext.Current.CancellationToken)).Error);
        Assert.Equal(jpeg, save ? platform.SavedBytes : platform.CopiedBytes);
        Assert.Throws<WorkbenchAnnotationAccessException>(() => annotations.Take(lease.ResourceUri));
        // R8 契约：捕获时历史停用则不保录入键，之后启用也不追溯落盘。
        Assert.Equal(0, history.Projection(null).Count);
        Assert.Null(history.Projection(null).Error);
      }
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task EnablingDuringPendingSelectionReadinessDoesNotBackfillDisabledCapture()
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      var inference = new ReadinessGatedSubmitClient();
      var recognition = new RecognitionViewModel(inference,
        new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text", bmp));
      var settings = new SettingsViewModel(inference);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        settings, inferenceAttached: () => true, pinHistory: history);
      // 捕获时停用：提交前目录/readiness 等待挂起期间经生产命令启用历史，
      // 不得追溯落盘本次捕获（readiness 等待在生产可达；不预加载目录，
      // 使提交路径的首次加载即挂起）。
      inference.HealthGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.completed");
      Task<WorkbenchCommandOutcome> pending = handler.ExecuteAsync(
        new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken).AsTask();
      await UntilAsync(() => inference.HealthCalls == 1);
      Assert.Null((await handler.ExecuteAsync(
        new SetPinHistoryEnabledCommand(true), TestContext.Current.CancellationToken)).Error);
      Assert.True(history.IsEnabled);
      inference.HealthGate.TrySetResult();
      // 明确等真正 recognition.completed 终态（录入发生在该终态发布前）。
      await completed.Task;
      Assert.Null((await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Error);
      Assert.Equal(0, history.Projection(null).Count);
      Assert.Null(history.Projection(null).Error);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  private sealed class ReadinessGatedSubmitClient : SelectionSubmitClient
  {
    public TaskCompletionSource? HealthGate { get; set; }
    public int HealthCalls { get; private set; }

    public override async Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken)
    {
      // 提交路径的目录加载挂起（测试不预加载，首次调用即提交路径）。
      HealthCalls++;
      if (HealthGate is { } gate) await gate.Task;
      return await base.GetHealthAsync(cancellationToken);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task DisablingDuringAcceptedSelectionKeepsItsFrozenHistoryAuthorization(bool waitForReadiness)
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      var inference = new ReadinessGatedSubmitClient();
      var settings = new SettingsViewModel(inference);
      if (!waitForReadiness) await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      var recognition = new RecognitionViewModel(inference,
        new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text", bmp));
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root); history.SetEnabled(true);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        settings, inferenceAttached: () => true, pinHistory: history);
      var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      if (waitForReadiness) inference.HealthGate = gate; else inference.SubmitGate = gate;
      using var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.completed");
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      await UntilAsync(() => waitForReadiness ? inference.HealthCalls == 1 : inference.Requests.Count == 1);
      await handler.ExecuteAsync(new SetPinHistoryEnabledCommand(false), TestContext.Current.CancellationToken);
      gate.TrySetResult();
      await completed.Task;
      Assert.False(history.IsEnabled);
      await AssertHistoryImageAsync(history, HistoryPixels);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public async Task LocalOutputUsesHistorySwitchFrozenBeforeAwait(bool acceptedWhileEnabled, bool save)
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      var inference = new ThrowingSubmitClient();
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root); history.SetEnabled(acceptedWhileEnabled);
      var platform = new RecordingAnnotatedImagePlatform
      {
        OutputStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
        OutputGate = new(TaskCreationOptions.RunContinuationsAsynchronously),
      };
      var recognition = new RecognitionViewModel(inference,
        new SelectionActionCaptureInput(save ? ScreenshotSelectionAction.Save : ScreenshotSelectionAction.Copy, null, bmp));
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), platform, () => false, pinHistory: history);
      using var completed = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.ScreenshotSession is null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      await platform.OutputStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      history.SetEnabled(!acceptedWhileEnabled);
      platform.OutputGate.TrySetResult();
      await completed.Task;
      Assert.Equal(acceptedWhileEnabled ? 1 : 0, history.Projection(null).Count);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task EnablingDuringPendingSelectionRecognitionDoesNotBackfillDisabledCapture()
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      var inference = new SelectionSubmitClient();
      var recognition = new RecognitionViewModel(inference,
        new SelectionActionCaptureInput(ScreenshotSelectionAction.Recognize, "windows_text", bmp));
      var settings = new SettingsViewModel(inference);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root);
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        settings, inferenceAttached: () => true, pinHistory: history);
      // 捕获时停用：OCR 提交挂起期间经生产命令路径启用历史，不得追溯落盘
      // 本次捕获（SetPinHistoryEnabled 无 busy 门禁，该交错在生产可达）。
      inference.SubmitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var completed = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.StatusCode == "recognition.completed");
      Task<WorkbenchCommandOutcome> pending = handler.ExecuteAsync(
        new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken).AsTask();
      await UntilAsync(() => inference.Requests.Count == 1);
      Assert.Null((await handler.ExecuteAsync(
        new SetPinHistoryEnabledCommand(true), TestContext.Current.CancellationToken)).Error);
      Assert.True(history.IsEnabled);
      inference.SubmitGate.TrySetResult();
      // 明确等非 busy 终态：录入发生在该终态发布前，不得只等命令启动。
      await completed.Task;
      Assert.Null((await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Error);
      Assert.Equal(0, history.Projection(null).Count);
      Assert.Null(history.Projection(null).Error);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData(false, 0, true)]
  [InlineData(false, 1, true)]
  [InlineData(true, 0, true)]
  [InlineData(true, 1, true)]
  [InlineData(true, 1, false)]
  public async Task SceneOutputClosesMatchingSessionOnlyOnSuccess(bool save, int revision, bool accepted)
  {
    string root = TemporaryRoot();
    try
    {
      var inference = new ThrowingSubmitClient();
      var recognition = new RecognitionViewModel(inference, new FixedCaptureInput { Data = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8) });
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var platform = new RecordingAnnotatedImagePlatform { SaveAccepted = accepted };
      await using var handler = CreateHandler(recognition, root, broker, annotations,
        new SettingsViewModel(inference), platform, () => false);
      using var captured = new RecognitionStateAwaiter(handler,
        state => !state.IsBusy && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      var scene = await captured.Task;
      Assert.True(scene.ScreenshotSession!.SceneEditing);
      Guid session = Guid.Parse(scene.ScreenshotSession.SessionId);
      if (revision > 0)
        await handler.ExecuteAsync(new NotifyScreenshotSessionRevisionCommand(session, revision),
          TestContext.Current.CancellationToken);
      WorkbenchAnnotationLease lease = UploadAnnotation(annotations, AnnotationPng);
      WorkbenchCommand command = save
        ? new SaveScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, session, revision)
        : new CopyScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, session, revision);
      var outcome = await handler.ExecuteAsync(command, TestContext.Current.CancellationToken);
      if (!accepted)
      {
        Assert.NotNull(outcome.Error);
        Assert.Equal(session, handler.CurrentImageSessionId);
        Assert.NotNull(recognition.CurrentInput);
        return;
      }
      Assert.Null(outcome.Error);
      Assert.Equal(AnnotationPng, save ? platform.SavedBytes : platform.CopiedBytes);
      Assert.Null(handler.CurrentImageSessionId);
      Assert.Null(recognition.CurrentInput);
    }
    finally { Directory.Delete(root, recursive: true); }
  }
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task LateOutputDoesNotAssignPreviousCaptureToNewHistoryKey(bool save)
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      var inference = new ThrowingSubmitClient();
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root);
      var platform = new RecordingAnnotatedImagePlatform
      {
        OutputStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
        OutputGate = new(TaskCreationOptions.RunContinuationsAsynchronously),
      };
      await using var handler = CreateHandler(new RecognitionViewModel(inference, new FixedCaptureInput { Data = bmp }),
        root, broker, annotations, new SettingsViewModel(inference), platform, () => false, pinHistory: history);
      using var first = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.ScreenshotSession is not null);
      await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
      Guid firstSession = Guid.Parse((await first.Task).ScreenshotSession!.SessionId);
      history.SetEnabled(true);
      byte[] jpeg = await QrCodeSavePlatform.EncodeImageAsync(bmp, BitmapEncoder.JpegEncoderId, TestContext.Current.CancellationToken);
      WorkbenchAnnotationLease lease = await annotations.UploadImageAsync(new MemoryStream(jpeg), "image/jpeg", TestContext.Current.CancellationToken);
      WorkbenchCommand output = save ? new SaveScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, firstSession, 0)
        : new CopyScreenshotImageCommand(lease.ResourceUri.AbsoluteUri, firstSession, 0);
      Task<WorkbenchCommandOutcome> pending = handler.ExecuteAsync(output, TestContext.Current.CancellationToken).AsTask();
      await platform.OutputStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      try
      {
        history.SetEnabled(false);
        using var second = new RecognitionStateAwaiter(handler, state => !state.IsBusy && state.ScreenshotSession is not null &&
          state.ScreenshotSession.SessionId != firstSession.ToString("N"));
        await handler.ExecuteAsync(new CaptureScreenshotSessionCommand(), TestContext.Current.CancellationToken);
        await second.Task;
        history.SetEnabled(true);
      }
      finally { platform.OutputGate.TrySetResult(); }
      Assert.Null((await pending).Error);
      Assert.NotNull(handler.CurrentImageSessionId);
      Assert.NotEqual(firstSession, handler.CurrentImageSessionId);
      Assert.Equal(0, history.Projection(null).Count);
      Assert.Null(history.Projection(null).Error);
    }
    finally { Directory.Delete(root, recursive: true); }
  }


  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public async Task OrdinaryImageEditorJpegOutputsDoNotBecomeScreenshotHistory(bool save, bool sessionCommand)
  {
    string root = TemporaryRoot();
    try
    {
      byte[] bmp = InputService.EncodeTopDownBmp(HistoryPixels, 2, 2, 8);
      byte[] png = await QrCodeSavePlatform.EncodeImageAsync(bmp, BitmapEncoder.PngEncoderId, TestContext.Current.CancellationToken);
      byte[] jpeg = await QrCodeSavePlatform.EncodeImageAsync(bmp, BitmapEncoder.JpegEncoderId, TestContext.Current.CancellationToken);
      var inference = new ThrowingSubmitClient();
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      var history = new PinHistoryStore(root); history.SetEnabled(true);
      var platform = new RecordingAnnotatedImagePlatform();
      await using var handler = CreateHandler(new RecognitionViewModel(inference, new FixedCaptureInput { FileData = png }),
        root, broker, annotations, new SettingsViewModel(inference), platform, () => false, pinHistory: history);
      var ready = new TaskCompletionSource<ImageEditWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
      handler.StateChanged += state =>
      { if (state is ImageEditWorkbenchState { IsBusy: false, ScreenshotSession: not null } image) ready.TrySetResult(image); };
      await handler.ExecuteAsync(new SelectImageEditFileCommand(), TestContext.Current.CancellationToken);
      Guid session = Guid.Parse((await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).ScreenshotSession!.SessionId);
      WorkbenchAnnotationLease lease = await annotations.UploadImageAsync(new MemoryStream(jpeg), "image/jpeg", TestContext.Current.CancellationToken);
      string uri = lease.ResourceUri.AbsoluteUri;
      WorkbenchCommand command = (save, sessionCommand) switch
      {
        (true, true) => new SaveImageEditImageCommand(uri, session, 0),
        (false, true) => new CopyImageEditImageCommand(uri, session, 0),
        (true, false) => new SaveImageEditAnnotatedImageCommand(uri),
        _ => new CopyImageEditAnnotatedImageCommand(uri),
      };
      Assert.Null((await handler.ExecuteAsync(command, TestContext.Current.CancellationToken)).Error);
      Assert.Equal(jpeg, save ? platform.SavedBytes : platform.CopiedBytes);
      Assert.Equal(0, history.Projection(null).Count);
      Assert.Null(history.Projection(null).Error);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

}
