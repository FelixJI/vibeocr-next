using System.Text.Json;
using VibeOCR.App.Features.Pdf;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.ViewModels;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class PdfViewModelSupervisorTests
{
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task WorkbenchKeepsColdPreparationInputWhenAnotherDemandAttaches(bool failPreparation)
  {
    string root = Path.Combine(Path.GetTempPath(), $"vibeocr-pdf-demand-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
      var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      bool attached = false;
      int prepares = 0;
      var inference = new FakePdfInference();
      async Task Prepare(CancellationToken ct)
      {
        if (++prepares != 1) return;
        entered.TrySetResult();
        await release.Task.WaitAsync(ct);
        if (failPreparation) throw new InvalidOperationException("preparation failed");
      }
      var model = new PdfViewModel(inference, new StubPdfSource(), Prepare);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreatePdfWorkbenchHandler(model, root, broker, annotations,
        () => attached, Prepare);
      string path = Path.Combine(root, "authorized.pdf");
      Task<WorkbenchCommandOutcome> opening = handler.ExecuteAsync(new OpenDroppedPdfCommand(path),
        TestContext.Current.CancellationToken).AsTask();
      await entered.Task;
      attached = true; // Another independent demand has completed its attach.
      if (!failPreparation) model.Cancel();
      release.TrySetResult();
      WorkbenchCommandOutcome result = await opening;
      Assert.Null(result.Error);
      PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
      Assert.Equal(path, entry.RequestedPath);
      Assert.Equal(path, entry.Model.FilePath);
      Assert.False(entry.Model.HasRemoteSession);
      Assert.Equal(0, inference.OpenCalls);
      Assert.False(entry.Model.IsBusy);
      Assert.Equal(failPreparation ? PdfIssueKind.Failed : PdfIssueKind.Cancelled, entry.Model.TerminalIssue);
      await handler.ExecuteAsync(new OpenDroppedPdfCommand(path), TestContext.Current.CancellationToken);
      Assert.Same(entry, Assert.Single(handler.PdfDocuments));
      Assert.True(entry.Model.HasSession);
      Assert.False(entry.Model.RuntimePreparationIncomplete);
      Assert.Equal(2, prepares);
      Assert.Equal(1, inference.OpenCalls);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task WorkbenchDoesNotRetainRejectedPdfAfterRuntimePreparationCompletes()
  {
    string root = Path.Combine(Path.GetTempPath(), $"vibeocr-pdf-rejected-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
      var inference = new FailingPdfInference
      {
        OpenError = new InferenceClientException(HttpV2ErrorCode.ValidationError, "invalid PDF", retryable: false),
      };
      var model = new PdfViewModel(inference, new StubPdfSource(), _ => Task.CompletedTask);
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreatePdfWorkbenchHandler(model, root, broker, annotations,
        () => true, _ => Task.CompletedTask);
      WorkbenchCommandOutcome result = await handler.ExecuteAsync(
        new OpenDroppedPdfCommand(Path.Combine(root, "invalid.pdf")), TestContext.Current.CancellationToken);
      Assert.Null(result.Error);
      Assert.Empty(handler.PdfDocuments);
      Assert.False(model.RuntimePreparationIncomplete);
      Assert.Equal(PdfIssueKind.Failed, model.TerminalIssue);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public async Task CancelDuringPreparationKeepsInputWithoutCreatingWorkerSession()
  {
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var viewModel = new PdfViewModel(new FakePdfInference(), new StubPdfSource(), async ct =>
    {
      entered.TrySetResult();
      await Task.Delay(Timeout.Infinite, ct);
    });
    Task opening = viewModel.OpenPathAsync("retained.pdf", TestContext.Current.CancellationToken);
    await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
    Assert.True(viewModel.IsBusy);
    Assert.Equal("retained.pdf", viewModel.FilePath);
    viewModel.Cancel();
    await opening;
    Assert.False(viewModel.HasRemoteSession);
    Assert.False(viewModel.IsBusy);
    Assert.Equal("retained.pdf", viewModel.FilePath);
    Assert.Equal("已取消", viewModel.Status);
  }

  [Fact]
  public async Task CancelImmediatelyClearsBusyAndIgnoresLateOpen()
  {
    var completion = new TaskCompletionSource<PdfSessionOpenResult>();
    var fake = new FakePdfInference { PendingOpen = completion.Task };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    Task opening = viewModel.OpenPathAsync("old.pdf", CancellationToken.None);

    viewModel.Cancel();

    Assert.False(viewModel.IsBusy);
    Assert.Equal("已取消", viewModel.Status);
    completion.SetResult(new PdfSessionOpenResult("old", 2, "old.pdf"));
    await opening;
    Assert.False(viewModel.HasSession);
    Assert.Equal("已取消", viewModel.Status);
  }

  [Fact]
  public async Task CloseSessionClearsBusyAndSelectionWhileOpenIsPending()
  {
    var completion = new TaskCompletionSource<PdfSessionOpenResult>();
    var viewModel = new PdfViewModel(
        new FakePdfInference { PendingOpen = completion.Task }, new StubPdfSource());
    viewModel.SelectedPage = 1;
    Task opening = viewModel.OpenPathAsync("old.pdf", CancellationToken.None);

    viewModel.CloseSession();
    completion.SetResult(new PdfSessionOpenResult("old", 2, "old.pdf"));
    await opening;

    Assert.False(viewModel.IsBusy);
    Assert.Equal(-1, viewModel.SelectedPage);
    Assert.Empty(viewModel.Pages);
    Assert.False(viewModel.HasSession);
  }

  [Fact]
  public async Task DeleteReindexesRemainingPageAndPreservesItsResult()
  {
    var viewModel = new PdfViewModel(new FakePdfInference(), new StubPdfSource());
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);
    await viewModel.StartOcrAsync([0, 1], false, CancellationToken.None);
    viewModel.SelectedPage = 1;

    RecognizeResponse? survivingResult = viewModel.Pages[1].Result;
    await viewModel.DeletePagesAsync([0], CancellationToken.None);

    Assert.Equal(1, viewModel.PageCount);
    PdfPageViewModel page = Assert.Single(viewModel.Pages);
    Assert.Equal(0, page.Index);
    Assert.Equal("ocr-page-1", page.OcrText);
    Assert.NotNull(survivingResult);
    Assert.Same(survivingResult, page.Result);
    Assert.Equal(PdfPageState.Done, page.State);
    Assert.Equal(0, viewModel.SelectedPage);
  }

  [Fact]
  public async Task InvalidOcrSelectionDoesNotLeaveBusyState()
  {
    var fake = new FakePdfInference();
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);

    await viewModel.StartOcrAsync([-1], false, CancellationToken.None);

    Assert.False(viewModel.IsBusy);
    Assert.Equal(0, fake.RenderCalls);
    Assert.Equal("请选择有效的 PDF 页面", viewModel.Status);
  }

  [Fact]
  public async Task NoSessionReturnsEarly()
  {
    var viewModel = new PdfViewModel(new FakePdfInference(), new StubPdfSource());

    await viewModel.StartOcrAsync([0], false, CancellationToken.None);

    Assert.Equal("请先打开 PDF", viewModel.Status);
  }

  [Fact]
  public async Task LateDeleteCannotChangeAReplacementSession()
  {
    var completion = new TaskCompletionSource<PdfMutateResult>();
    var fake = new FakePdfInference { PendingDelete = completion.Task };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    await viewModel.OpenPathAsync("old.pdf", CancellationToken.None);
    Task deleting = viewModel.DeletePagesAsync([0], CancellationToken.None);
    await viewModel.OpenPathAsync("new.pdf", CancellationToken.None);

    completion.SetResult(new PdfMutateResult(1));
    await deleting;

    Assert.Equal("new.pdf", viewModel.FilePath);
    Assert.Equal(2, viewModel.Pages.Count);
    Assert.Equal(2, viewModel.PageCount);
    Assert.False(viewModel.IsBusy);
  }

  [Fact]
  public async Task CancelDuringRenderDoesNotSubmitOrLeaveProcessingPages()
  {
    var completion = new TaskCompletionSource<byte[]>();
    var fake = new FakePdfInference { PendingRender = completion.Task };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);
    Task recognizing = viewModel.StartOcrAsync([0, 1], false, CancellationToken.None);

    viewModel.Cancel();
    completion.SetResult([1, 2]);
    await recognizing;

    Assert.Equal(0, fake.SubmitCalls);
    Assert.Equal(1, fake.RenderCalls);
    Assert.All(viewModel.Pages, page => Assert.Equal(PdfPageState.None, page.State));
    Assert.False(viewModel.IsBusy);
    Assert.Equal("已取消", viewModel.Status);
  }

  [Fact]
  public async Task OcrRendersPagesThenSubmitsOneGenericRecognitionJob()
  {
    var fake = new FakePdfInference();
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);

    await viewModel.StartOcrAsync([0, 1], false, CancellationToken.None);

    Assert.Equal(2, fake.RenderCalls);
    Assert.Equal(1, fake.SubmitCalls);
    Assert.Equal(JobKind.Recognition, fake.LastRequest?.Kind);
    Assert.Equal(JobPriority.Background, fake.LastRequest?.Priority);
    Assert.Equal("OCR", fake.LastRequest?.Pipeline.PipelineId);
    Assert.Equal((string[])["page-0", "page-1"],
        fake.LastRequest!.Items.Select(item => item.ClientItemKey));
    Assert.Equal(2, fake.LastUploads?.Count);
    Assert.Equal(PdfPageState.Done, viewModel.Pages[0].State);
    Assert.Equal("ocr-page-0", viewModel.Pages[0].OcrText);
    Assert.Equal(PdfPageState.Done, viewModel.Pages[1].State);
    Assert.Equal("ocr-page-1", viewModel.Pages[1].OcrText);
    Assert.Equal("OCR 完成：成功 2 页，失败 0 页", viewModel.Status);
  }

  [Fact]
  public async Task VlDocumentPdfKeepsItsPhysicalPageAndCannotWriteTextLayer()
  {
    var gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new FakePdfInference
    {
      PendingRender = gate.Task,
      PendingOpen = Task.FromResult(new PdfSessionOpenResult("pdf-vl", 7, "test.pdf")),
    };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    var mode = new RecognitionModeOption(RecognitionModeCatalog.VlDocumentModeId, "document",
      RecognitionModeCatalog.VlDocumentPipeline, null, "advanced_component", "ready", null, null,
      new[] { "vl_device", "vl_source", "layout_device", "local_models_only" }, "process_keep_alive", true, false, false, true, true);
    CancellationToken token = TestContext.Current.CancellationToken;
    await viewModel.OpenPathAsync("test.pdf", token);
    viewModel.SetRecognitionMode(mode, vlDocumentPreference: new("formula", "vulkan") { Source = "paddleocr-huggingface", LayoutDevice = "cpu" });
    Assert.False(viewModel.CanAddTextLayer);
    await viewModel.StartOcrAsync([1], true, token, addTextLayer: true);
    Assert.Equal(0, fake.RenderCalls);
    Assert.Equal(0, fake.SubmitCalls);

    Task running = viewModel.StartOcrAsync([1, 2, 3, 4, 6], false, token);
    Assert.Equal(1, fake.RenderCalls);
    viewModel.SetRecognitionMode(mode, vlDocumentPreference: new("text", "cpu"));
    gate.SetResult(InferenceClientStub.TestPng);
    await running;

    SubmitRequest request = Assert.IsType<SubmitRequest>(fake.LastRequest);
    Assert.Equal(RecognitionModeCatalog.VlDocumentPipeline, request.Pipeline.PipelineId);
    Assert.Equal(2, fake.SubmitCalls);
    Assert.Equal("page-6", Assert.Single(request.Items).ClientItemKey);
    Assert.Null(viewModel.Pages[5].Result);
    Assert.Equal("ocr-page-6", viewModel.Pages[6].OcrText);
    Assert.Equal("vulkan", request.Pipeline.Options["vl_device"].GetString());
    Assert.Equal("paddleocr-huggingface", request.Pipeline.Options["vl_source"].GetString());
    Assert.Equal("cpu", request.Pipeline.Options["layout_device"].GetString());
    Assert.False(request.Pipeline.Options.ContainsKey("vl_task"));
    Assert.Null(viewModel.Pages[0].Result);
    Assert.Equal("ocr-page-1", viewModel.Pages[1].OcrText);
    Assert.Equal("pdf-item-0", viewModel.Pages[1].ResultReference?.ItemId);
    Assert.False(viewModel.IsModified);
    viewModel.SetRecognitionMode(null);
    Assert.True(viewModel.CanAddTextLayer);
  }

  [Fact]
  public async Task PaddleOnnxPdfPresetAndProviderFreezeBeforeRendering()
  {
    var gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new FakePdfInference { PendingRender = gate.Task };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    var mode = new RecognitionModeOption("paddle_text", "text", "OCR",
      OcrEngine.PaddleOcr, "base_runtime", "ready", null, "paddleocr-ort-cpu",
      (string[])["model_preset", "device"], "model_residency", true, true, true, true);
    viewModel.SetRecognitionMode(mode,
      new PaddleModeOptions { ModelPreset = "medium", Device = "cpu" });
    await viewModel.OpenPathAsync("test.pdf", TestContext.Current.CancellationToken);
    Task running = viewModel.StartOcrAsync([0, 1], false, TestContext.Current.CancellationToken);
    Assert.Equal(1, fake.RenderCalls);
    Assert.Equal(0, fake.SubmitCalls);
    viewModel.SetRecognitionMode(mode,
      new PaddleModeOptions { ModelPreset = "tiny", Device = "directml" });
    gate.SetResult(InferenceClientStub.TestPng);
    await running;

    SubmitRequest first = Assert.IsType<SubmitRequest>(fake.LastRequest);
    Assert.Equal(1, fake.SubmitCalls);
    Assert.Equal(2, first.Items.Count);
    Assert.Equal("medium", first.Pipeline.Options["model_preset"].GetString());
    Assert.Equal("cpu", first.Pipeline.Options["device"].GetString());
    Assert.All(viewModel.Pages, page => Assert.Equal(PdfPageState.Done, page.State));
    await viewModel.StartOcrAsync([0], false, TestContext.Current.CancellationToken);
    Assert.Equal(2, fake.SubmitCalls);
    Assert.Equal("tiny", fake.LastRequest!.Pipeline.Options["model_preset"].GetString());
    Assert.Equal("directml", fake.LastRequest.Pipeline.Options["device"].GetString());
    Assert.Equal("medium", first.Pipeline.Options["model_preset"].GetString());
  }

  [Fact]
  public async Task RecognitionModeRoutesPdfPagesThroughItsBoundPipeline()
  {
    var fake = new FakePdfInference();
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetRecognitionMode(new RecognitionModeOption(
        "paddle_structure",
        "document",
        "PP-StructureV3",
        null,
        "advanced_component",
        "ready",
        null,
        "paddleocr-cpu",
        [],
        "model_residency",
        true,
        true,
        true,
        true));
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);

    await viewModel.StartOcrAsync([0], false, CancellationToken.None);

    Assert.Equal("PP-StructureV3", fake.LastRequest?.Pipeline.PipelineId);
    Assert.Null(fake.LastRequest?.Pipeline.Engine);
  }

  [Fact]
  public async Task UnsupportedModeOptionRejectsPdfOcrInsteadOfSilentDrop()
  {
    // 回归契约（#110 AC2）：选项违反模式合同时，PDF OCR 在渲染/提交前
    // 明确拒绝并携带精确原因，不静默丢弃后仍提交。
    var fake = new FakePdfInference();
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetRecognitionMode(new RecognitionModeOption(
        "paddle_text",
        "text",
        "OCR",
        OcrEngine.PaddleOcr,
        "base_runtime",
        "ready",
        null,
        "paddleocr-ort-cpu",
        (string[])["use_doc_unwarping"],
        "model_residency",
        true,
        true,
        true,
        true), options: new PaddleModeOptions { UseTableRecognition = true });
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);

    await viewModel.StartOcrAsync([0], false, CancellationToken.None);

    Assert.Equal(0, fake.RenderCalls);
    Assert.Equal(0, fake.SubmitCalls);
    Assert.StartsWith("识别选项无效，已拒绝提交", viewModel.Status);
    Assert.Contains("use_table_recognition", viewModel.Status);
    Assert.Equal(PdfPageState.None, viewModel.Pages[0].State);
  }

  [Fact]
  public async Task OpenFailureKeepsNativeIssueForWorkbenchProjection()
  {
    // #110 回归：open 失败以原生语义码保留，供 workbench 映射固定
    // pdf.* 状态；无会话时不再被 PageCount 投影抹成 pdf.empty。
    var fake = new FailingPdfInference
    {
      OpenError = new InferenceClientException(
            HttpV2ErrorCode.BackendUnavailable, "supervisor down", retryable: true),
    };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());

    await viewModel.OpenPathAsync("scan.pdf", CancellationToken.None);

    Assert.Null(viewModel.SessionId);
    Assert.Equal(PdfIssueKind.BackendUnavailable, viewModel.TerminalIssue);
    Assert.Equal("Supervisor 暂不可用", viewModel.Status);
  }

  [Fact]
  public async Task WorkbenchSurfacesDroppedOpenFailureAsNativeIssueState()
  {
    // 回归（旧实现失败）：真实 open 失败后 workbench 只按 PageCount 发布
    // pdf.empty，用户看到“尚未建立 PDF 会话”，失败被抹掉。
    string resourceRoot = Path.Combine(
        Path.GetTempPath(), $"vibeocr-pdf-issue-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      var fake = new FailingPdfInference
      {
        OpenError = new InferenceClientException(
              HttpV2ErrorCode.BackendUnavailable, "supervisor down", retryable: true),
      };
      var pdf = new PdfViewModel(fake, new StubPdfSource());
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = CreatePdfWorkbenchHandler(pdf, resourceRoot, broker, annotationStore);

      WorkbenchCommandOutcome outcome = await handler.ExecuteAsync(
          new OpenDroppedPdfCommand("C:\\private\\scan.pdf"),
          CancellationToken.None);

      PdfWorkbenchState state = Assert.IsType<PdfWorkbenchState>(
          Assert.Single(outcome.States));
      Assert.Null(outcome.Error);
      Assert.False(state.IsBusy);
      Assert.Equal("pdf.backendUnavailable", state.StatusCode);
      Assert.Equal(0, state.PageCount);
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Fact]
  public async Task WorkbenchSurfacesMutateFailureWithOpenSession()
  {
    // 回归（旧实现失败）：会话打开时的 mutate 失败原先仍被 PageCount 投影
    // 成 pdf.open；现在按语义码发布，且不携带路径/异常细节。
    string resourceRoot = Path.Combine(
        Path.GetTempPath(), $"vibeocr-pdf-issue-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      var fake = new FailingPdfInference
      {
        RotateError = new InferenceClientException(
              HttpV2ErrorCode.OutOfMemory, "oom", retryable: false),
      };
      var pdf = new PdfViewModel(fake, new StubPdfSource());
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = CreatePdfWorkbenchHandler(pdf, resourceRoot, broker, annotationStore);

      WorkbenchCommandOutcome open = await handler.ExecuteAsync(
          new OpenDroppedPdfCommand("doc.pdf"), CancellationToken.None);
      Assert.Equal("pdf.open",
          Assert.IsType<PdfWorkbenchState>(Assert.Single(open.States)).StatusCode);

      WorkbenchCommandOutcome rotate = await handler.ExecuteAsync(
          new RotatePdfCommand(90), CancellationToken.None);

      PdfWorkbenchState state = Assert.IsType<PdfWorkbenchState>(
          Assert.Single(rotate.States));
      Assert.True(state.IsBusy);
      Assert.Contains("写入结果未确认", state.Summary);
      Assert.Equal("pdf.outOfMemory", state.StatusCode);
      Assert.Equal(2, state.PageCount);
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Fact]
  public async Task CancelledSaveAndRotateStayDistinctFromFailure()
  {
    // 取消与失败必须区分：取消不清除会话，也不得写成保存/操作失败。
    var fake = new FailingPdfInference();
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    await viewModel.OpenPathAsync("doc.pdf", CancellationToken.None);
    Assert.Null(viewModel.TerminalIssue);

    await viewModel.SaveAsync("C:\\out\\result.pdf", new CancellationToken(canceled: true));

    Assert.Equal(PdfIssueKind.Cancelled, viewModel.TerminalIssue);
    Assert.Equal("已取消", viewModel.Status);

    await viewModel.RotateAsync([0], 90, new CancellationToken(canceled: true));

    Assert.Equal(PdfIssueKind.Cancelled, viewModel.TerminalIssue);
    Assert.Equal("已取消", viewModel.Status);
    Assert.Equal("pdf-1", viewModel.SessionId);
    Assert.Equal(2, viewModel.PageCount);
  }

  [Fact]
  public async Task LateOpenFailureDoesNotOverrideNewerSession()
  {
    // 迟到失败（已被新会话取代）不得覆盖新会话状态或写入问题码。
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new FailingPdfInference { LateOpenGate = gate.Task };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());

    Task stale = viewModel.OpenPathAsync("bad.pdf", CancellationToken.None);
    await viewModel.OpenPathAsync("good.pdf", CancellationToken.None);

    gate.SetResult();
    await Assert.ThrowsAsync<InvalidOperationException>(() => stale);

    Assert.Equal("pdf-1", viewModel.SessionId);
    Assert.Null(viewModel.TerminalIssue);
    Assert.Equal("已打开 2 页", viewModel.Status);
  }

  [Fact]
  public async Task WorkbenchKeeps129PageSelectionAcrossWindowsAndExplicitWholeBookRange()
  {
    string root = Path.Combine(Path.GetTempPath(), "vibeocr-pdf-129-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      var client = new FailingPdfInference { PageCount = 129 };
      var model = new PdfViewModel(client, new StubPdfSource());
      using var broker = new WorkbenchResourceBroker(root);
      using var annotations = new WorkbenchAnnotationStore(root);
      await using var handler = CreatePdfWorkbenchHandler(model, root, broker, annotations);
      await handler.ExecuteAsync(new OpenDroppedPdfCommand("synthetic.pdf"), CancellationToken.None);
      await handler.ExecuteAsync(new SelectAllPdfPagesCommand(true), CancellationToken.None);
      WorkbenchCommandOutcome window = await handler.ExecuteAsync(new SetPdfWindowCommand(64), CancellationToken.None);
      Assert.Equal(129, Assert.IsType<PdfWorkbenchState>(Assert.Single(window.States)).SelectedPages!.Count);
      await handler.ExecuteAsync(new SelectPdfPagesCommand([]), CancellationToken.None);
      await handler.ExecuteAsync(new RotatePdfCommand(-90), CancellationToken.None);
      Assert.Null(client.RotatedPages);
      await handler.ExecuteAsync(new RotatePdfCommand(-90, "all"), CancellationToken.None);
      Assert.Equal(Enumerable.Range(0, 129), client.RotatedPages);
      Assert.Equal(-90, client.RotatedAngle);
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  private static DesktopWorkbenchCommandHandler CreatePdfWorkbenchHandler(
      PdfViewModel pdf,
      string resourceRoot,
      WorkbenchResourceBroker broker,
      WorkbenchAnnotationStore annotationStore,
      Func<bool>? inferenceAttached = null,
      Func<CancellationToken, Task>? ensureRuntimeReady = null) =>
      new(
          static () => throw new InvalidOperationException(),
          static () => throw new InvalidOperationException(),
          static () => throw new InvalidOperationException(),
          () => pdf,
          static () => throw new InvalidOperationException(),
          static () => throw new InvalidOperationException(),
          static () => throw new InvalidOperationException(),
          new DiagnosticsViewModel("test", new PrerequisiteReport([])),
          broker,
          resourceRoot,
          static () => 0,
          annotationStore, inferenceAttached: inferenceAttached, ensureRuntimeReady: ensureRuntimeReady);

  private sealed class StubPdfSource : IPdfFileSource
  {
    public Task<string?> PickFileAsync(CancellationToken ct) =>
        Task.FromResult<string?>("test.pdf");
  }

  /// <summary>
  /// 按需注入失败的 PDF 会话 fake：默认行为成功（会话 pdf-1，2 页），
  /// 通过 OpenError/RotateError/LateOpenGate 或预取消的 CancellationToken
  /// 触发待测的失败/取消路径。
  /// </summary>
  private sealed class FailingPdfInference : InferenceClientStub
  {
    public int PageCount { get; init; } = 2;
    public int[]? RotatedPages { get; private set; }
    public int RotatedAngle { get; private set; }
    public InferenceClientException? OpenError { get; init; }
    public InferenceClientException? RotateError { get; init; }
    public Task? LateOpenGate { get; init; }
    private int _openCalls;

    public override async Task<PdfSessionOpenResult> OpenPdfSessionAsync(
        string path,
        string? password,
        CancellationToken ct)
    {
      // LateOpenGate 只门控第一次 open（迟到失败）；后续 open 正常成功。
      if (++_openCalls == 1 && LateOpenGate is { } gate)
      {
        await gate;
        throw new InvalidOperationException("late open failed");
      }
      if (OpenError is { } error) throw error;
      return new PdfSessionOpenResult("pdf-1", PageCount, path);
    }

    public override Task<byte[]> RenderPdfPageAsync(
        string sessionId,
        int page,
        int size,
        CancellationToken ct) => Task.FromResult(new byte[] { 1, 2, 3 });

    public override Task<PdfMutateResult> RotatePdfPagesAsync(
        string sessionId,
        int[] pages,
        int angle,
        CancellationToken ct)
    {
      ct.ThrowIfCancellationRequested();
      if (RotateError is { } error) throw error;
      RotatedPages = pages; RotatedAngle = angle;
      return Task.FromResult(new PdfMutateResult(pages.Length));
    }

    public override Task<string> SavePdfAsync(
        string sessionId,
        string outputPath,
        CancellationToken ct)
    {
      ct.ThrowIfCancellationRequested();
      return Task.FromResult(outputPath);
    }
  }

  private static Wire.PdfMutationResponse BlockUpdateResponse(
    bool changed, int page = 0, bool withChangedFlag = true) => new()
  {
    SchemaVersion = 2,
    InstanceId = "runtime-1",
    Extra = withChangedFlag
      ? new Dictionary<string, JsonElement> { ["changed"] = JsonSerializer.SerializeToElement(changed) }
      : null,
    Diff = new Wire.ModelDiff
    {
      ReplacedPages = (VibeOCR.Runtime.Contracts.Generated.Wire.PdfPageInfoMirror[])[new Wire.PdfPageInfoMirror { PageIndex = page, HasTextLayer = true }],
      ModifiedFlag = changed,
    },
  };

  [Fact]
  public async Task BlockEditAppliesAtomicallyAndAdvancesRevision()
  {
    var fake = new FakePdfInference();
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetInspectionCapabilities((string[])["pdf.page-inspect.v1", "pdf.block-edit.v1"]);
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);
    long revision = viewModel.Revision;
    var original = new VibeOCR.App.RecognizeResponse { Text = "原始识别" };
    viewModel.Pages[0].Result = original;
    viewModel.Pages[0].RecognitionRevision = revision;

    PdfBlockEditResult result = await viewModel.UpdateBlockTextAsync(
      viewModel.SessionId!, revision, 0, 0, "新文本", "旧文本", CancellationToken.None);

    Assert.True(result.Applied, result.Error ?? "no-error");
    Assert.Equal(revision + 1, viewModel.Revision);
    Assert.True(viewModel.IsModified);
    Assert.Equal(1, fake.BlockUpdateCalls);
    Assert.Equal("旧文本", fake.LastBlockUpdateOldText);
    Assert.Same(original, viewModel.Pages[0].Result);
    Assert.Equal(revision, viewModel.Pages[0].RecognitionRevision);
    Assert.True(viewModel.Pages[0].CorrectedAfterRecognition);
  }

  [Fact]
  public async Task BlockEditNoopKeepsRevisionAndDirty()
  {
    var fake = new FakePdfInference { PendingBlockUpdate = Task.FromResult(BlockUpdateResponse(changed: false)) };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetInspectionCapabilities((string[])["pdf.page-inspect.v1", "pdf.block-edit.v1"]);
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);
    long revision = viewModel.Revision;

    PdfBlockEditResult result = await viewModel.UpdateBlockTextAsync(
      viewModel.SessionId!, revision, 0, 0, "相同", null, CancellationToken.None);

    Assert.False(result.Applied);
    Assert.True(result.Noop, result.Error ?? "no-error");
    Assert.Equal(revision, viewModel.Revision);
    Assert.False(viewModel.IsModified);
  }

  [Fact]
  public async Task BlockEditStaleExpectationIsRejectedInsideGate()
  {
    var fake = new FakePdfInference();
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetInspectionCapabilities((string[])["pdf.page-inspect.v1", "pdf.block-edit.v1"]);
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);

    PdfBlockEditResult result = await viewModel.UpdateBlockTextAsync(
      viewModel.SessionId!, viewModel.Revision + 5, 0, 0, "x", null, CancellationToken.None);

    Assert.False(result.Applied);
    Assert.False(result.Noop);
    Assert.Equal(0, fake.BlockUpdateCalls);
  }

  [Fact]
  public async Task SlowBlockEditBlocksRotateAndSaveUntilSettled()
  {
    var completion = new TaskCompletionSource<Wire.PdfMutationResponse>();
    var fake = new FakePdfInference { PendingBlockUpdate = completion.Task };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetInspectionCapabilities((string[])["pdf.page-inspect.v1", "pdf.block-edit.v1"]);
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);
    Task<PdfBlockEditResult> editing = viewModel.UpdateBlockTextAsync(
      viewModel.SessionId!, viewModel.Revision, 0, 0, "x", null, CancellationToken.None);
    await fake.BlockUpdateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    await viewModel.RotateAsync([0], 90, CancellationToken.None);
    Assert.Equal("后台操作尚未收尾", viewModel.Status);
    await viewModel.SaveAsync("out.pdf", CancellationToken.None);
    Assert.StartsWith("后台操作尚未收尾", viewModel.Summary);

    completion.SetResult(BlockUpdateResponse(changed: true));
    PdfBlockEditResult result = await editing;
    Assert.True(result.Applied, result.Error ?? "no-error");
    Assert.False(viewModel.IsSettling);
  }

  [Fact]
  public async Task CancelDuringBlockEditReturnsImmediatelyAndSettlesAfterWrite()
  {
    var completion = new TaskCompletionSource<Wire.PdfMutationResponse>();
    var fake = new FakePdfInference { PendingBlockUpdate = completion.Task };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetInspectionCapabilities((string[])["pdf.page-inspect.v1", "pdf.block-edit.v1"]);
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);
    long revision = viewModel.Revision;
    Task<PdfBlockEditResult> editing = viewModel.UpdateBlockTextAsync(
      viewModel.SessionId!, viewModel.Revision, 0, 0, "x", null, CancellationToken.None);
    await fake.BlockUpdateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    viewModel.Cancel();
    Assert.False(viewModel.IsBusy);
    Assert.Equal("已取消", viewModel.Status);
    Assert.True(viewModel.IsSettling);

    completion.SetResult(BlockUpdateResponse(changed: true));
    PdfBlockEditResult result = await editing;
    Assert.True(result.Applied, result.Error);
    Assert.True(viewModel.IsModified);
    Assert.Equal(revision + 1, viewModel.Revision);
    Assert.True(viewModel.Pages[0].HasTextLayer);
    Assert.False(viewModel.IsSettling);
  }

  [Fact]
  public async Task LateBlockEditFailureDoesNotPolluteReplacementSession()
  {
    var completion = new TaskCompletionSource<Wire.PdfMutationResponse>();
    var fake = new FakePdfInference { PendingBlockUpdate = completion.Task };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetInspectionCapabilities((string[])["pdf.page-inspect.v1", "pdf.block-edit.v1"]);
    await viewModel.OpenPathAsync("old.pdf", CancellationToken.None);
    Task<PdfBlockEditResult> editing = viewModel.UpdateBlockTextAsync(
      viewModel.SessionId!, viewModel.Revision, 0, 0, "x", null, CancellationToken.None);
    await fake.BlockUpdateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    await viewModel.OpenPathAsync("new.pdf", CancellationToken.None);
    string newSession = viewModel.SessionId!;
    completion.SetException(new IOException("connection reset"));
    PdfBlockEditResult result = await editing;

    Assert.False(result.Applied);
    Assert.Equal(newSession, viewModel.SessionId);
    Assert.Equal("new.pdf", viewModel.FilePath);
    // 新会话不得被旧会话的未确认结果污染：编辑收尾后不遗留 requiresReopen。
    Assert.False(viewModel.IsSettling);
    Assert.DoesNotContain("未确认", viewModel.Summary);
  }

  [Fact]
  public async Task TransportFailureIsUnconfirmedNotClaimedUnsubmitted()
  {
    var completion = new TaskCompletionSource<Wire.PdfMutationResponse>();
    var fake = new FakePdfInference { PendingBlockUpdate = completion.Task };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetInspectionCapabilities((string[])["pdf.page-inspect.v1", "pdf.block-edit.v1"]);
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);
    long revision = viewModel.Revision;
    Task<PdfBlockEditResult> editing = viewModel.UpdateBlockTextAsync(
      viewModel.SessionId!, revision, 0, 0, "x", null, CancellationToken.None);
    await fake.BlockUpdateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    completion.SetException(new IOException("connection reset"));
    PdfBlockEditResult result = await editing;

    Assert.False(result.Applied);
    Assert.Contains("未确认", result.Error);
    Assert.DoesNotContain("未提交", result.Error);
    Assert.Equal(revision, viewModel.Revision);
    Assert.True(viewModel.IsSettling);
  }

  [Fact]
  public async Task MissingChangedEvidenceFailsClosedWithoutFakeSuccess()
  {
    var fake = new FakePdfInference
    {
      PendingBlockUpdate = Task.FromResult(BlockUpdateResponse(changed: true, withChangedFlag: false)),
    };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetInspectionCapabilities((string[])["pdf.page-inspect.v1", "pdf.block-edit.v1"]);
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);
    long revision = viewModel.Revision;

    PdfBlockEditResult result = await viewModel.UpdateBlockTextAsync(
      viewModel.SessionId!, revision, 0, 0, "x", null, CancellationToken.None);

    Assert.False(result.Applied);
    Assert.Contains("未确认", result.Error);
    Assert.Equal(revision, viewModel.Revision);
    Assert.False(viewModel.IsModified);
  }

  [Fact]
  public async Task ValidationRejectionDoesNotRequireReopen()
  {
    var fake = new FakePdfInference
    {
      PendingBlockUpdate = Task.FromException<Wire.PdfMutationResponse>(
        new InferenceClientException(HttpV2ErrorCode.ValidationError, "新文本不能为空", false)),
    };
    var viewModel = new PdfViewModel(fake, new StubPdfSource());
    viewModel.SetInspectionCapabilities((string[])["pdf.page-inspect.v1", "pdf.block-edit.v1"]);
    await viewModel.OpenPathAsync("test.pdf", CancellationToken.None);

    PdfBlockEditResult result = await viewModel.UpdateBlockTextAsync(
      viewModel.SessionId!, viewModel.Revision, 0, 0, "x", null, CancellationToken.None);

    Assert.False(result.Applied);
    Assert.False(viewModel.IsSettling);
  }

  private sealed class FakePdfInference : InferenceClientStub
  {
    private IReadOnlyList<JobItem> _items = Array.Empty<JobItem>();
    private int _openSessions;

    public int OpenCalls => _openSessions;
    public int RenderCalls { get; private set; }
    public Task<PdfSessionOpenResult>? PendingOpen { get; init; }
    public Task<PdfMutateResult>? PendingDelete { get; init; }
    public Task<byte[]>? PendingRender { get; init; }
    public Task<Wire.PdfMutationResponse>? PendingBlockUpdate { get; init; }
    public int BlockUpdateCalls { get; private set; }
    public string? LastBlockUpdateOldText { get; private set; }
    public TaskCompletionSource BlockUpdateEntered { get; } = new();
    public int SubmitCalls { get; private set; }
    public SubmitRequest? LastRequest { get; private set; }
    public IReadOnlyDictionary<string, SubmitUpload>? LastUploads { get; private set; }

    public override Task<PdfSessionOpenResult> OpenPdfSessionAsync(
        string path,
        string? password,
        CancellationToken ct) =>
    PendingOpen ?? Task.FromResult(new PdfSessionOpenResult($"pdf-{++_openSessions}", 2, path));

    public override Task<PdfMutateResult> DeletePdfPagesAsync(
        string sessionId, int[] pages, CancellationToken ct) =>
        PendingDelete ?? Task.FromResult(new PdfMutateResult(2 - pages.Length));

    public override Task<byte[]> RenderPdfPageAsync(
        string sessionId,
        int page,
        int size,
        CancellationToken ct)
    {
      RenderCalls++;
      return PendingRender ?? Task.FromResult(TestPng);
    }

    public override Task<Wire.PdfMutationResponse> UpdatePdfBlockTextAsync(
        string sessionId,
        Wire.UpdateBlockTextRequest request,
        CancellationToken ct)
    {
      BlockUpdateCalls++;
      LastBlockUpdateOldText = request.ExpectedOldText;
      BlockUpdateEntered.TrySetResult();
      return PendingBlockUpdate ?? Task.FromResult(BlockUpdateResponse(changed: true, request.Page));
    }

    public override Task<JobRef> SubmitAsync(
        SubmitRequest request,
        IReadOnlyDictionary<string, SubmitUpload> uploads,
        CancellationToken cancellationToken)
    {
      SubmitCalls++;
      LastRequest = request;
      LastUploads = uploads;
      _items = request.Items.Select((item, index) => new JobItem
      {
        ItemId = $"pdf-item-{index}",
        ClientItemKey = item.ClientItemKey,
        Ordinal = item.Ordinal,
        DisplayName = item.DisplayName,
        State = ItemState.Queued,
      }).ToArray();
      return Task.FromResult(new JobRef
      {
        JobId = "pdf-ocr-1",
        Items = _items,
      });
    }

    public override Task<JobUpdate> ObserveAsync(
        string jobId,
        int afterSequence,
        CancellationToken cancellationToken)
    {
      // Reverse wire order to prove page mapping uses client item keys.
      ItemOutcome[] outcomes = _items.Reverse().Select(item => new ItemOutcome
      {
        ItemId = item.ItemId,
        State = ItemState.Succeeded,
        Attempt = 1,
        PayloadType = "ocr.v1",
        Payload = new Dictionary<string, JsonElement>
        {
          ["raw_text"] = JsonSerializer.SerializeToElement(
                  $"ocr-{item.ClientItemKey}"),
        },
      }).ToArray();
      return Task.FromResult(new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Background,
          State = JobState.Completed,
          Items = _items,
        },
        Events = Array.Empty<StageEvent>(),
        Outcomes = outcomes,
        ThroughSequence = afterSequence + 1,
      });
    }
  }
}
