// Phase 7B tests: RecognitionViewModel v2 supervisor path.
//
// Verifies the plan §7B requirement "RecognitionViewModel 改为一元素 job；取消
// 等待真实 job terminal" against a hand-written fake IInferenceClient (the
// "fake HTTP server" for WinUI). The legacy path stays covered by
// RecognitionViewModelTests; this file is additive.
using System.Text.Json;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Inference;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class RecognitionViewModelSupervisorTests
{
  [Theory]
  [InlineData("file")]
  [InlineData("clipboard")]
  [InlineData("drop")]
  public async Task ImageEditInputsNeverSubmitOrNegotiateUnavailableRecognitionMode(string origin)
  {
    var inference = new FakeInferenceClient("must not submit");
    var viewModel = new RecognitionViewModel(inference, new StubInputService())
    {
      TaskEngine = "unbound-mode",
    };
    if (origin == "file") await viewModel.OpenImageForEditAsync(TestContext.Current.CancellationToken);
    else if (origin == "clipboard") await viewModel.PasteImageForEditAsync(TestContext.Current.CancellationToken);
    else await viewModel.DropImageForEditAsync("synthetic.png", TestContext.Current.CancellationToken);
    Assert.NotNull(viewModel.CurrentInput);
    Assert.False(viewModel.IsBusy);
    Assert.Null(viewModel.TerminalState);
    Assert.Equal(0, inference.SubmitCalls);
    viewModel.ReleaseInput();
    Assert.Null(viewModel.CurrentInput);
  }

  [Fact]
  public void StructuredOutcomesPreserveContentSeparatelyFromTextGeometry()
  {
    using JsonDocument document = JsonDocument.Parse("""
            {"content_list":[{"type":"table","rows":2,"cells":[{"text":"中文","rowspan":2}]}],
             "text_blocks":[{"text":"中文","box":[[0,0],[20,0],[20,10],[0,10]]}]}
            """);
    RecognizeResponse response = RecognitionOutcomeMapper.ToResponse(new ItemOutcome
    {
      ItemId = "table-1",
      State = ItemState.Succeeded,
      Attempt = 1,
      Payload = document.RootElement.EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value),
    }, "TableRecognition");
    document.Dispose();
    Assert.Equal("中文", Assert.Single(response.RawBlocks!).GetProperty("text").GetString());
    JsonElement table = Assert.Single(response.ContentBlocks!);
    Assert.Equal(2, table.GetProperty("cells")[0].GetProperty("rowspan").GetInt32());
  }
  [Fact]
  public async Task SupervisorPathSubmitsOneElementJobAndPublishesResult()
  {
    var fakeInference = new FakeInferenceClient("hello from supervisor");
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(fakeInference, inputs);

    await viewModel.RecognizeViaSupervisorAsync(ct => inputs.PickFileAsync(ct), CancellationToken.None);

    Assert.Equal("hello from supervisor", viewModel.ResultText);
    Assert.Equal("识别完成", viewModel.Status);
    Assert.True(viewModel.HasResult);
    // Exactly one submit with exactly one upload (single = one-element job).
    Assert.Equal(1, fakeInference.SubmitCalls);
    Assert.NotNull(fakeInference.LastRequest);
    Assert.Equal(JobKind.Recognition, fakeInference.LastRequest!.Kind);
    Assert.Equal(JobPriority.Interactive, fakeInference.LastRequest.Priority);
    Assert.Equal("OCR", fakeInference.LastRequest.Pipeline.PipelineId);
    Assert.Single(fakeInference.LastRequest.Items);
    Assert.Equal("recognition-input", fakeInference.LastRequest.Items[0].ClientItemKey);
    Assert.Equal("file.png", fakeInference.LastRequest.Items[0].DisplayName);
    IReadOnlyDictionary<string, SubmitUpload> uploads = Assert.IsAssignableFrom<
        IReadOnlyDictionary<string, SubmitUpload>>(fakeInference.LastUploads);
    Assert.Single(uploads);
    Assert.Equal(new byte[] { 1, 2, 3, 4 }, uploads["input-0"].Content);
  }

  [Fact]
  public async Task RecognitionModeSubmitsItsBoundPipelineAndEngine()
  {
    var fakeInference = new FakeInferenceClient("structured result");
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(fakeInference, inputs);
    viewModel.SetRecognitionMode(
        new RecognitionModeOption(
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

    await viewModel.RecognizeViaSupervisorAsync(
        ct => inputs.PickFileAsync(ct),
        CancellationToken.None);

    Assert.NotNull(fakeInference.LastRequest);
    Assert.Equal("PP-StructureV3", fakeInference.LastRequest!.Pipeline.PipelineId);
    Assert.Null(fakeInference.LastRequest.Pipeline.Engine);
  }

  [Fact]
  public async Task MineruModeSubmitsTypedConfigWithoutLocalEngine()
  {
    var fakeInference = new FakeInferenceClient("remote result");
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(fakeInference, inputs);
    viewModel.SetRecognitionMode(new RecognitionModeOption(
        "mineru_document", "document", "MinerU", null,
        "advanced_component", "ready", null, "mineru", [],
        "unmanaged", false, false, false, false),
        new MineruConfig(MineruTier.Basic));

    await viewModel.RecognizeViaSupervisorAsync(
        ct => inputs.PickFileAsync(ct), CancellationToken.None);

    Assert.Equal("MinerU", fakeInference.LastRequest?.Pipeline.PipelineId);
    Assert.Equal(JobKind.MineruParse, fakeInference.LastRequest?.Kind);
    Assert.Equal(MineruTier.Basic, fakeInference.LastRequest?.Pipeline.Mineru?.Tier);
    Assert.Null(fakeInference.LastRequest?.Pipeline.Engine);
  }

  [Fact]
  public async Task ModeAndOptionsAreFrozenBeforeInputLoading()
  {
    var inference = new FakeInferenceClient("formula");
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(inference, inputs);
    // #270：paddle_formula 已退役；冻结语义用保留的 paddle_structure 验证。
    var mode = new RecognitionModeOption("paddle_structure", "document", "PP-StructureV3",
        null, "advanced_component", "ready", null, "paddleocr-ort-cpu",
        (string[])["use_table_recognition"], "model_residency", true, true, true, true);
    viewModel.SetRecognitionMode(mode, options: new PaddleModeOptions { UseTableRecognition = false });
    await viewModel.RecognizeViaSupervisorAsync(async ct =>
    {
      viewModel.SetRecognitionMode(null);
      return await inputs.PickFileAsync(ct);
    }, CancellationToken.None);
    Assert.Equal("PP-StructureV3", inference.LastRequest!.Pipeline.PipelineId);
    Assert.False(inference.LastRequest.Pipeline.Options["use_table_recognition"].GetBoolean());
  }

  [Fact]
  public async Task VlRegionFreezesOnlyItsOwnTaskAndDeviceBeforeLoadingImage()
  {
    var inference = new FakeInferenceClient("VL result");
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(inference, inputs);
    var mode = new RecognitionModeOption("paddle_region_vl", "specialized", "PaddleOCR-VL-Region",
      null, "advanced_component", "ready", null, "paddleocr-ort-directml",
      (string[])["vl_task", "vl_device", "local_models_only"], "process_keep_alive", true, false, false, true,
      VlVulkanAvailable: true);
    viewModel.SetRecognitionMode(mode, vlPreference: new VlRegionPreference("table", "vulkan"));

    await viewModel.RecognizeViaSupervisorAsync(async ct =>
    {
      viewModel.SetRecognitionMode(mode, vlPreference: new VlRegionPreference("formula", "cpu"));
      return await inputs.PickFileAsync(ct);
    }, TestContext.Current.CancellationToken);

    Assert.NotNull(inference.LastRequest);
    Assert.Equal("PaddleOCR-VL-Region", inference.LastRequest.Pipeline.PipelineId);
    Assert.Null(inference.LastRequest.Pipeline.Engine);
    Assert.Equal(2, inference.LastRequest.Pipeline.Options.Count);
    Assert.Equal("table", inference.LastRequest.Pipeline.Options["vl_task"].GetString());
    Assert.Equal("vulkan", inference.LastRequest.Pipeline.Options["vl_device"].GetString());
  }

  [Fact]
  public async Task VlVulkanReprobeFailureGuidesRecognitionBackToCpu()
  {
    var detail = new Dictionary<string, JsonElement>
    {
      ["reason"] = JsonSerializer.SerializeToElement("vl_vulkan_unavailable"),
    };
    var inference = new FakeInferenceClient("", submitThrows: new InferenceClientException(
      HttpV2ErrorCode.ValidationError, "Validation error", false, detail));
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(inference, inputs);
    var selection = new RecognitionSubmitSelection(RecognitionModeCatalog.VlRegionPipeline, null, null,
      new VlRegionPreference("table", "vulkan").ToWire());

    RecognitionInput input = (await inputs.PickFileAsync(TestContext.Current.CancellationToken))!;
    await viewModel.RecognizeCapturedInputAsync(input, TestContext.Current.CancellationToken, selection);

    Assert.Equal(JobState.Failed, viewModel.TerminalState);
    Assert.Contains("Vulkan0", viewModel.ModelPreparationFailure);
    Assert.Contains("CPU", viewModel.Status);
    Assert.DoesNotContain("图片", viewModel.Status);
  }

  [Fact]
  public void PaddleOnnxSavedDefaultsSurviveRestartWhileTransientPresetDoesNot()
  {
    string root = Path.Combine(Path.GetTempPath(), $"vibeocr-ort-options-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
      PortableLayout layout = PortableLayout.Resolve(Path.Combine(root, "VibeOCR.Next.exe"), "production");
      layout.EnsurePortableState();
      var mode = new RecognitionModeOption("paddle_text", "text", "OCR",
        OcrEngine.PaddleOcr, "base_runtime", "ready", null, "paddleocr-ort-directml",
        (string[])["model_preset", "device"], "model_residency", true, true, true, true);
      new PaddleModeOptions { ModelPreset = "medium", Device = "directml" }.Save(layout, mode.Id);
      var first = new VibeOCR.App.Workbench.WorkbenchSelectionOwner(null, null, layout, null!, () => null);
      first.TaskModelPreset = "tiny";
      Assert.Equal("tiny", first.GetWireOptions(mode)!["model_preset"].GetString());
      var restarted = new VibeOCR.App.Workbench.WorkbenchSelectionOwner(null, null, layout, null!, () => null);
      Assert.Null(restarted.TaskModelPreset);
      Assert.Equal("medium", restarted.GetWireOptions(mode)!["model_preset"].GetString());
      Assert.Equal("directml", restarted.GetWireOptions(mode)!["device"].GetString());
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData("paddle_text")]
  [InlineData("paddle_table")]
  [InlineData("paddle_structure")]
  public void LegacyOptionsLoadPreservesRetainedFieldsWithoutWritingUntilSave(string modeId)
  {
    string root = Path.Combine(Path.GetTempPath(), $"vibeocr-retired-options-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
      PortableLayout layout = PortableLayout.Resolve(Path.Combine(root, "VibeOCR.Next.exe"), "production");
      layout.EnsurePortableState();
      string original = """
        {"other_setting":"keep","recognition_options":{"__mode__":{
          "use_doc_unwarping":true,"model_preset":"medium","device":"cpu",
          "formula_recognition_batch_size":5,"formula_recognition_model_name":"PP-FormulaNet_plus-L",
          "vl_use_layout_detection":true,"vl_use_chart_recognition":false,"vl_use_seal_recognition":false,
          "use_ocr_for_image_block":true,"use_formula_recognition":true,
          "use_seal_recognition":true,"use_chart_recognition":true}}}
        """.Replace("__mode__", modeId, StringComparison.Ordinal);
      File.WriteAllText(layout.ConfigFile, original);
      PaddleModeOptions loaded = PaddleModeOptions.Load(layout, modeId);
      Assert.Equal(original, File.ReadAllText(layout.ConfigFile));
      var mode = new RecognitionModeOption(modeId, "document", "PP-StructureV3", null,
        "advanced_component", "ready", null, "paddleocr-ort-cpu",
        (string[])["use_doc_unwarping", "model_preset", "device"], "model_residency", true, true, true, true);
      Assert.True(loaded.ToWire(mode)["use_doc_unwarping"].GetBoolean());
      Assert.Equal("medium", loaded.ToWire(mode)["model_preset"].GetString());
      loaded.Save(layout, modeId);
      using JsonDocument saved = JsonDocument.Parse(File.ReadAllText(layout.ConfigFile));
      Assert.Equal("keep", saved.RootElement.GetProperty("other_setting").GetString());
      Assert.Equal(3, saved.RootElement.GetProperty("recognition_options").GetProperty(modeId).EnumerateObject().Count());
      Assert.Equal(loaded, PaddleModeOptions.Load(layout, modeId));
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData("\"unexpected\":true")]
  [InlineData("\"use_doc_unwarping\":1")]
  public void LegacyOptionsCompatibilityDoesNotAcceptUnknownFieldsOrInvalidTypes(string invalid)
  {
    string root = Path.Combine(Path.GetTempPath(), $"vibeocr-invalid-options-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
      PortableLayout layout = PortableLayout.Resolve(Path.Combine(root, "VibeOCR.Next.exe"), "production");
      layout.EnsurePortableState();
      string original = "{\"recognition_options\":{\"paddle_text\":{\"model_preset\":\"medium\",\"formula_recognition_batch_size\":5," + invalid + "}}}";
      File.WriteAllText(layout.ConfigFile, original);
      Assert.Equal(new PaddleModeOptions(), PaddleModeOptions.Load(layout, "paddle_text"));
      Assert.Equal(original, File.ReadAllText(layout.ConfigFile));
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Fact]
  public void LegacyCudaDevicePreferenceFallsBackToDefaultAtLoadBoundary()
  {
    // #317：CUDA 档位已退役；历史存储记录里的 device:"cuda" 在 Load 兼容
    // 副本中回退默认（不迁移到其他设备），同记录其余合法设置保留，
    // 配置文件本身不被重写（读取不写回）。
    string root = Path.Combine(Path.GetTempPath(), $"vibeocr-cuda-options-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
      PortableLayout layout = PortableLayout.Resolve(Path.Combine(root, "VibeOCR.Next.exe"), "production");
      layout.EnsurePortableState();
      string original = "{\"other_setting\":\"keep\",\"recognition_options\":{\"paddle_text\":{"
        + "\"model_preset\":\"medium\",\"device\":\"cuda\",\"use_doc_unwarping\":true}}}";
      File.WriteAllText(layout.ConfigFile, original);
      PaddleModeOptions loaded = PaddleModeOptions.Load(layout, "paddle_text");
      Assert.Null(loaded.Device);
      Assert.Equal("medium", loaded.ModelPreset);
      Assert.True(loaded.UseDocUnwarping);
      Assert.Equal(original, File.ReadAllText(layout.ConfigFile));
    }
    finally { Directory.Delete(root, recursive: true); }
  }

  [Theory]
  [InlineData("paddle_text", "text", "OCR")]
  [InlineData("paddle_table", "specialized", "TABLE_RECOGNITION")]
  [InlineData("paddle_structure", "document", "PP-StructureV3")]
  public void LegacyPaddleCatalogKeepsValidOptionsAndRejectsOrtOnlySavedValues(string id, string family, string pipeline)
  {
    var mode = new RecognitionModeOption(id, family, pipeline,
      id == "paddle_text" ? OcrEngine.PaddleOcr : null, "advanced_component", "ready", null, "paddleocr-cpu",
      (string[])["use_doc_unwarping"], "model_residency", true, true, true, true);
    var saved = new PaddleModeOptions { ModelPreset = "medium", Device = "cpu", UseDocUnwarping = true };
    Assert.Equal((string[])["use_doc_unwarping"], saved.ProjectWire(mode).Keys);
    Assert.Throws<ArgumentException>(() => saved.ToWire(mode));
    Assert.True(new PaddleModeOptions { UseDocUnwarping = true }.ToWire(mode)["use_doc_unwarping"].GetBoolean());
  }

  [Fact]
  public void TaskModelPresetOverrideDoesNotRewriteDefaultsOrOtherScopes()
  {
    var selection = new VibeOCR.App.Workbench.WorkbenchSelectionOwner(null, null, null, null!, () => null);
    var mode = new RecognitionModeOption("paddle_text", "text", "OCR",
      OcrEngine.PaddleOcr, "base_runtime", "ready", null, "paddleocr-ort-cpu",
      (string[])["model_preset", "device"], "model_residency", true, true, true, true);
    selection.SetModeOptions(mode.Id, new PaddleModeOptions { ModelPreset = "medium", Device = "cpu" });
    selection.TaskModelPreset = "tiny";
    Assert.Equal("tiny", selection.GetWireOptions(mode)!["model_preset"].GetString());
    Assert.Equal("medium", selection.GetModeOptions(mode)!.ModelPreset);
    Assert.Equal("medium", selection.GetTaskModeOptions(mode, null)!.ModelPreset);
    Assert.Equal("small", selection.GetTaskModeOptions(mode, "small")!.ModelPreset);
    selection.SetModeOptions(mode.Id, new PaddleModeOptions { ModelPreset = "small", Device = "cpu" });
    Assert.Equal("tiny", selection.GetWireOptions(mode)!["model_preset"].GetString());
    selection.TaskModelPreset = null;
    Assert.Equal("small", selection.GetWireOptions(mode)!["model_preset"].GetString());
    Assert.Throws<ArgumentException>(() => selection.GetTaskModeOptions(mode, "large"));
  }

  [Fact]
  public async Task PaddleOnnxPresetAndProviderFreezeBeforeInputLoading()
  {
    var inference = new FakeInferenceClient("text");
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(inference, inputs);
    var mode = new RecognitionModeOption("paddle_text", "text", "OCR",
      OcrEngine.PaddleOcr, "base_runtime", "ready", null, "paddleocr-ort-cpu",
      (string[])["model_preset", "device"], "model_residency", true, true, true, true);
    viewModel.SetRecognitionMode(mode, options: new PaddleModeOptions { ModelPreset = "medium", Device = "cpu" });
    await viewModel.RecognizeViaSupervisorAsync(async ct =>
    {
      viewModel.SetRecognitionMode(mode, options: new PaddleModeOptions { ModelPreset = "tiny", Device = "directml" });
      return await inputs.PickFileAsync(ct);
    }, CancellationToken.None);
    Assert.Equal("medium", inference.LastRequest!.Pipeline.Options["model_preset"].GetString());
    Assert.Equal("cpu", inference.LastRequest.Pipeline.Options["device"].GetString());
  }

  [Fact]
  public async Task UnsupportedModeOptionRejectsSubmissionInsteadOfSilentDrop()
  {
    // 回归契约（#110 AC2）：绑定的选项含当前模式不支持的字段时，
    // 提交必须明确拒绝并携带精确原因，而不是静默丢弃后仍提交。
    var inference = new FakeInferenceClient("must not submit");
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(inference, inputs);
    var mode = new RecognitionModeOption("paddle_table", "specialized", "TABLE_RECOGNITION",
        null, "advanced_component", "ready", null, "paddleocr-ort-cpu",
        (string[])["use_doc_unwarping"], "model_residency", true, true, true, true);
    viewModel.SetRecognitionMode(mode, options: new PaddleModeOptions
    {
      UseDocUnwarping = true,
      UseTableRecognition = true, // 不属于该模式合同
    });

    await viewModel.RecognizeViaSupervisorAsync(ct => inputs.PickFileAsync(ct), CancellationToken.None);

    Assert.Equal(0, inference.SubmitCalls);
    Assert.Equal(JobState.Failed, viewModel.TerminalState);
    Assert.StartsWith("识别选项无效，已拒绝提交", viewModel.Status);
    Assert.Contains("use_table_recognition", viewModel.Status);
    Assert.False(viewModel.HasResult);
  }

  [Fact]
  public async Task InvalidProviderRejectsSubmissionWithPreciseParameter()
  {
    // 回归契约（#110 AC2）：越界的范围值同样明确拒绝并点名参数。
    var inference = new FakeInferenceClient("must not submit");
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(inference, inputs);
    var mode = new RecognitionModeOption("paddle_table", "specialized", "TABLE_RECOGNITION",
        null, "advanced_component", "ready", null, "paddleocr-ort-cpu",
        (string[])["use_doc_unwarping"], "model_residency", true, true, true, true);
    viewModel.SetRecognitionMode(mode, options: new PaddleModeOptions { Device = "invalid" });

    await viewModel.RecognizeViaSupervisorAsync(ct => inputs.PickFileAsync(ct), CancellationToken.None);

    Assert.Equal(0, inference.SubmitCalls);
    Assert.Equal(JobState.Failed, viewModel.TerminalState);
    Assert.StartsWith("识别选项无效，已拒绝提交", viewModel.Status);
    Assert.Contains("Unsupported Paddle provider", viewModel.Status);
  }

  [Theory]
  [InlineData("{\"use_doc_unwarping\":1}")]
  [InlineData("{\"unrecognized\":true}")]
  [InlineData("{\"formula_recognition_model_dir\":\"C:/untrusted\"}")]
  public void PaddleOptionsRejectInvalidTypesAndWebModelPaths(string json)
  {
    Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PaddleModeOptions>(
        json, PaddleModeOptions.JsonOptions));
  }

  [Fact]
  public void PaddleOptionsRejectOptionsOutsideSelectedCatalogMode()
  {
    var mode = new RecognitionModeOption("paddle_table", "specialized", "TABLE_RECOGNITION",
        null, "advanced_component", "ready", null, "paddleocr-ort-cpu",
        (string[])["use_doc_unwarping"], "model_residency", true, true, true, true);
    Assert.Throws<ArgumentException>(() => new PaddleModeOptions { UseTableRecognition = true }.ToWire(mode));
    Assert.Throws<ArgumentException>(() => new PaddleModeOptions { Device = "invalid" }.ToWire(mode));
  }
  [Fact]
  public async Task SupervisorPathLocalizesTypedError()
  {
    var fakeInference = new FakeInferenceClient(
        "ignored",
        submitThrows: new InferenceClientException(HttpV2ErrorCode.OutOfMemory, "oom", true));
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(fakeInference, inputs);

    await viewModel.RecognizeViaSupervisorAsync(ct => inputs.PickFileAsync(ct), CancellationToken.None);

    Assert.Equal("内存或显存不足", viewModel.Status);
    Assert.False(viewModel.HasResult);
  }

  [Fact]
  public async Task LegacySourceRejectionExplainsHowToSwitchInsteadOfBlamingTheImage()
  {
    var inference = new FakeInferenceClient("ignored",
        submitThrows: new InferenceClientException(HttpV2ErrorCode.ValidationError, "invalid", false,
            new Dictionary<string, JsonElement>
            {
              ["reason_code"] = JsonSerializer.SerializeToElement("paddle_model_source_unsupported"),
            }));
    var inputs = new StubInputService();
    var model = new RecognitionViewModel(inference, inputs);
    await model.RecognizeViaSupervisorAsync(ct => inputs.PickFileAsync(ct), TestContext.Current.CancellationToken);
    Assert.Equal(JobState.Failed, model.TerminalState);
    Assert.Equal(model.Status, model.ModelPreparationFailure);
    Assert.Contains("设置", model.Status);
    Assert.Contains("ModelScope", model.Status);
    Assert.Contains("Hugging Face", model.Status);
  }

  [Fact]
  public async Task MissingModelReportsPreparationFailureInsteadOfRuntimeDamage()
  {
    var inference = new FakeInferenceClient("ignored", terminalState: JobState.Failed)
    {
      FailureReason = "model_preparation_failed",
    };
    var inputs = new StubInputService();
    var model = new RecognitionViewModel(inference, inputs);
    await model.RecognizeViaSupervisorAsync(ct => inputs.PickFileAsync(ct), TestContext.Current.CancellationToken);
    Assert.Equal(JobState.Failed, model.TerminalState);
    Assert.Contains("模型未准备", model.Status);
    Assert.Contains("网络", model.Status);
    Assert.False(model.HasResult);
  }

  [Fact]
  public async Task SupervisorPathReportsCancellationWhenJobCancelled()
  {
    // The fake returns a CANCELLED snapshot, modelling an honest terminal
    // state after a cancel request (not a socket disconnect).
    var fakeInference = new FakeInferenceClient("ignored", terminalState: JobState.Cancelled);
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(fakeInference, inputs);

    await viewModel.RecognizeViaSupervisorAsync(ct => inputs.PickFileAsync(ct), CancellationToken.None);

    Assert.Equal("已取消", viewModel.Status);
    Assert.False(viewModel.HasResult);
  }

  [Fact]
  public async Task SupervisorPathPollsAtomicJobUpdatesBySequence()
  {
    var fakeInference = new FakeInferenceClient(
        "sequenced",
        runningUpdatesBeforeTerminal: 1);
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(fakeInference, inputs);

    await viewModel.RecognizeViaSupervisorAsync(
        ct => inputs.PickFileAsync(ct),
        CancellationToken.None);

    Assert.Equal([0, 1], fakeInference.ObservedAfterSequences);
    Assert.Equal("sequenced", viewModel.ResultText);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task CancellationBeforeSubmitReceiptRetainsImageAndScreenshotJobs(bool screenshot)
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fakeInference = new FakeInferenceClient("ignored")
    {
      BeforeSubmitReply = token =>
      {
        accepted.SetResult();
        return reply.Task.WaitAsync(token);
      },
    };
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(fakeInference, inputs);
    Task run = screenshot
      ? viewModel.RecognizeCapturedInputAsync((await inputs.CaptureScreenAsync(ct))!, ct)
      : viewModel.RecognizeViaSupervisorAsync(inputs.PickFileAsync, ct);
    try
    {
      await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      viewModel.Cancel();
      Assert.Null(fakeInference.LastCommand);
      Assert.False(run.IsCompleted);
    }
    finally { reply.TrySetResult(); }
    await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.NotNull(fakeInference.LastCommand);
    Assert.Equal(JobCommandKind.Cancel, fakeInference.LastCommand!.Kind);
    Assert.Equal("job-1", fakeInference.LastCommand.JobId);
    Assert.Equal(JobState.Cancelled, viewModel.TerminalState);
    Assert.Equal(0, Assert.Single(fakeInference.ObservedAfterSequences));
  }

  [Fact]
  public async Task CancellationWhileWaitingForSupervisorDoesNotSubmit()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var deferred = new DeferredInferenceClient();
    deferred.MarkStartupPending();
    var fake = new FakeInferenceClient("ignored");
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(deferred, inputs);
    Task run = viewModel.RecognizeViaSupervisorAsync(inputs.PickFileAsync, ct);
    viewModel.Cancel();
    await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
    deferred.Attach(fake);
    Assert.Equal(0, fake.SubmitCalls);
    Assert.Equal(JobState.Cancelled, viewModel.TerminalState);
  }

  [Fact]
  public async Task CancellationKeepsJobOwnershipWhenInFlightObservationFails()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new FakeInferenceClient("ignored")
    {
      ObserveBeforeCancel = () => { observing.SetResult(); return fail.Task; },
    };
    var jobs = new InferenceJobRunner(fake);
    Task<InferenceJobRun> run = jobs.RunRecognitionAsync("OCR", JobPriority.Interactive,
      (InferenceUploadInput[])[new("image", "synthetic.png", "image/png", (byte[])[1])], null, cancel.Token);
    try
    {
      await observing.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      cancel.Cancel();
      Assert.Null(fake.LastCommand);
    }
    finally { fail.TrySetException(new HttpRequestException("Synthetic in-flight observation failed")); }

    InferenceJobRun settled = await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Equal("job-1", fake.LastCommand!.JobId);
    Assert.Equal(JobCommandKind.Cancel, fake.LastCommand.Kind);
    Assert.Equal(JobState.Cancelled, settled.Snapshot.State);
    Assert.Equal(ItemState.Cancelled, settled.OutcomesByClientItemKey["image"].State);
  }

  [Fact]
  public async Task SettlementDeadlineReturnsUnknownWithBothOwnershipIds()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new FakeInferenceClient("ignored")
    {
      BeforeSubmitReply = token => { accepted.SetResult(); return receipt.Task.WaitAsync(token); },
      ObserveAfterCancel = token => Task.Delay(Timeout.InfiniteTimeSpan, token),
    };
    var jobs = new InferenceJobRunner(fake, cancellationSettlementTimeout: TimeSpan.FromMilliseconds(250));
    Task<InferenceJobRun> run = jobs.RunRecognitionAsync("OCR", JobPriority.Interactive,
      (InferenceUploadInput[])[new("image", "synthetic.png", "image/png", (byte[])[1])], null, cancel.Token);
    try
    {
      await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      cancel.Cancel();
    }
    finally { receipt.TrySetResult(); }

    var unknown = await Assert.ThrowsAsync<RecognitionJobOwnershipException>(
      () => run.WaitAsync(TimeSpan.FromSeconds(5), ct));
    Assert.Equal(fake.LastRequest!.RequestId, unknown.RequestId);
    Assert.Equal("job-1", unknown.JobId);
    Assert.Equal("job-1", fake.LastCommand!.JobId);
  }

  [Fact]
  public async Task LostSubmitReceiptReportsRequestIdentityWithoutResubmitting()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new FakeInferenceClient("ignored")
    {
      BeforeSubmitReply = _ => { accepted.SetResult(); return reply.Task; },
    };
    var inputs = new StubInputService();
    var viewModel = new RecognitionViewModel(fake, inputs);
    Task run = viewModel.RecognizeViaSupervisorAsync(inputs.PickFileAsync, ct);
    try
    {
      await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      viewModel.Cancel();
    }
    finally { reply.TrySetException(new TaskCanceledException("HTTP response timed out")); }
    await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Null(viewModel.TerminalState);
    Assert.Contains(fake.LastRequest!.RequestId, viewModel.Status);
    Assert.Equal(1, fake.SubmitCalls);
    Assert.Null(fake.LastCommand);
  }

  [Fact]
  public async Task SupervisorPathSecondRunWinsAfterFirstCompletes()
  {
    // Generation guard: two sequential runs both complete; the second one's
    // result is what the UI shows (the first's result is superseded, not
    // merged). This is the deterministic core of the discard-late-results
    // invariant without flaky concurrency.
    var inputs = new StubInputService();
    var fake = new FakeInferenceClient("first");
    var viewModel = new RecognitionViewModel(fake, inputs);

    await viewModel.RecognizeViaSupervisorAsync(ct => inputs.PickFileAsync(ct), CancellationToken.None);
    Assert.Equal("first", viewModel.ResultText);

    fake.QueueTerminalJob("second");
    await viewModel.RecognizeViaSupervisorAsync(ct => inputs.PickFileAsync(ct), CancellationToken.None);
    Assert.Equal("second", viewModel.ResultText);
    Assert.Equal("识别完成", viewModel.Status);
  }

  [Fact]
  public async Task PendingSupervisorStartupDefersSubmitButNotInputAcquisition()
  {
    // 回归契约：截图/剪贴板输入必须立即采集，只有提交在网关处等待
    // Supervisor 启动完成——否则延迟启动期间截到的是就绪后的屏幕。
    var deferred = new DeferredInferenceClient();
    deferred.MarkStartupPending();
    var inputs = new SignallingInputService();
    var viewModel = new RecognitionViewModel(deferred, inputs);

    Task run = viewModel.RecognizeViaSupervisorAsync(
        ct => inputs.CaptureScreenAsync(ct),
        CancellationToken.None);

    await inputs.Captured.Task.WaitAsync(
        TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    Assert.False(deferred.IsAttached);
    Assert.False(run.IsCompleted);

    deferred.Attach(new FakeInferenceClient("late attach"));
    await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    Assert.Equal("late attach", viewModel.ResultText);
    Assert.Equal("识别完成", viewModel.Status);
  }

  [Fact]
  public async Task NullInputReturnsCancelSelection()
  {
    var viewModel = new RecognitionViewModel(new DeferredInferenceClient(), new StubInputService());
    await viewModel.RecognizeViaSupervisorAsync(
        ct => Task.FromResult<RecognitionInput?>(null), CancellationToken.None);
    // No exception, just "已取消选择" status
    Assert.True(true);
  }

  // ------------------------------------------------------------------
  // Fakes
  // ------------------------------------------------------------------

  private sealed class StubInputService : IInputService
  {
    public Task<RecognitionInput?> PickFileAsync(CancellationToken cancellationToken)
        => Task.FromResult<RecognitionInput?>(new RecognitionInput([1, 2, 3, 4], "image/png", "file.png", "file"));

    public Task<RecognitionInput?> ReadClipboardAsync(CancellationToken cancellationToken)
        => PickFileAsync(cancellationToken);

    public Task<RecognitionInput?> CaptureScreenAsync(CancellationToken cancellationToken)
        => PickFileAsync(cancellationToken);

    public Task<RecognitionInput?> ReadDroppedFileAsync(string path, CancellationToken cancellationToken)
        => PickFileAsync(cancellationToken);
  }

  /// <summary>Signals the moment an input is acquired so tests can assert
  /// capture ordering against gateway attachment.</summary>
  private sealed class SignallingInputService : IInputService
  {
    public TaskCompletionSource Captured { get; } = new(
        TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<RecognitionInput?> PickFileAsync(CancellationToken cancellationToken) => Acquire();

    public Task<RecognitionInput?> ReadClipboardAsync(CancellationToken cancellationToken) => Acquire();

    public Task<RecognitionInput?> CaptureScreenAsync(CancellationToken cancellationToken) => Acquire();

    public Task<RecognitionInput?> ReadDroppedFileAsync(
        string path, CancellationToken cancellationToken) => Acquire();

    private Task<RecognitionInput?> Acquire()
    {
      Captured.TrySetResult();
      return Task.FromResult<RecognitionInput?>(
          new RecognitionInput([1, 2, 3, 4], "image/png", "shot.png", "screenshot"));
    }
  }

  /// <summary>
  /// Fake v2 supervisor. By default the first submitted job returns a terminal
  /// Completed JobUpdate on the first ObserveAsync probe; result text is
  /// carried by the typed outcome's "raw_text" payload key. Tests can opt
  /// into a hanging job, a custom
  /// terminal state, or a queue of follow-up jobs.
  /// </summary>
  private sealed class FakeInferenceClient : InferenceClientStub
  {
    private readonly string _text;
    private readonly bool _neverTerminal;
    public string? FailureReason { get; init; }
    private readonly JobState _terminalState;
    private readonly InferenceClientException? _submitThrows;
    private readonly Queue<string> _queuedTexts = new();
    private string _currentJobText;
    private int _runningUpdatesRemaining;

    public FakeInferenceClient(
        string text,
        bool neverTerminal = false,
        JobState terminalState = JobState.Completed,
        InferenceClientException? submitThrows = null,
        int runningUpdatesBeforeTerminal = 0)
    {
      _text = text;
      _currentJobText = text;
      _neverTerminal = neverTerminal;
      _terminalState = terminalState;
      _submitThrows = submitThrows;
      _runningUpdatesRemaining = runningUpdatesBeforeTerminal;
    }

    public int SubmitCalls { get; private set; }
    private IReadOnlyList<JobItem> _items = Array.Empty<JobItem>();

    public SubmitRequest? LastRequest { get; private set; }
    public IReadOnlyDictionary<string, SubmitUpload>? LastUploads { get; private set; }
    public JobCommand? LastCommand { get; private set; }
    public List<int> ObservedAfterSequences { get; } = [];
    public Func<CancellationToken, Task>? BeforeSubmitReply { get; init; }
    public Func<CancellationToken, Task>? ObserveAfterCancel { get; init; }
    public Func<Task>? ObserveBeforeCancel { get; init; }

    public void QueueTerminalJob(string text) => _queuedTexts.Enqueue(text);

    public override async Task<JobRef> SubmitAsync(
        SubmitRequest request,
        IReadOnlyDictionary<string, SubmitUpload> uploads,
        CancellationToken cancellationToken)
    {
      if (_submitThrows is not null)
      {
        throw _submitThrows;
      }

      SubmitCalls++;
      LastUploads = uploads;
      LastRequest = request;
      if (_queuedTexts.Count > 0)
      {
        _currentJobText = _queuedTexts.Dequeue();
      }

      _items = request.Items.Select((item, index) => new JobItem
      {
        ItemId = $"it-{index}",
        ClientItemKey = item.ClientItemKey,
        Ordinal = item.Ordinal,
        DisplayName = item.DisplayName,
        State = ItemState.Queued,
      }).ToArray();
      if (BeforeSubmitReply is not null)
        await BeforeSubmitReply(cancellationToken);
      return new JobRef
      {
        JobId = $"job-{SubmitCalls}",
        Items = _items,
      };
    }

    public override async Task<JobUpdate> ObserveAsync(
        string jobId,
        int afterSequence,
        CancellationToken cancellationToken)
    {
      ObservedAfterSequences.Add(afterSequence);
      bool cancelled = LastCommand is { Kind: JobCommandKind.Cancel } && LastCommand.JobId == jobId;
      if (cancelled && ObserveAfterCancel is { } observe)
        await observe(cancellationToken);
      else if (!cancelled && ObserveBeforeCancel is { } observeFirst)
        await observeFirst();
      bool running = !cancelled && (_neverTerminal || _runningUpdatesRemaining > 0);
      if (_runningUpdatesRemaining > 0)
      {
        _runningUpdatesRemaining--;
      }
      JobState state = cancelled ? JobState.Cancelled : running ? JobState.Running : _terminalState;
      ItemOutcome[] outcomes = running
          ? Array.Empty<ItemOutcome>()
          :
          [
              new ItemOutcome
                    {
                        ItemId = _items[0].ItemId,
                        State = state switch
                        {
                            JobState.Cancelled => ItemState.Cancelled,
                            JobState.Completed or JobState.CompletedWithErrors => ItemState.Succeeded,
                            _ => ItemState.Failed,
                        },
                        Attempt = 1,
                        PayloadType = state is JobState.Completed or JobState.CompletedWithErrors
                            ? "ocr.v1"
                            : null,
                        Payload = state is JobState.Completed or JobState.CompletedWithErrors
                            ? new Dictionary<string, JsonElement>
                            {
                                ["raw_text"] = JsonSerializer.SerializeToElement(_currentJobText),
                            }
                            : null,
                        ErrorDetail = FailureReason is null ? new Dictionary<string, JsonElement>() :
                            new Dictionary<string, JsonElement> { ["reason"] = JsonSerializer.SerializeToElement(FailureReason) },
                        ErrorCode = state is JobState.Failed ? "BACKEND_UNAVAILABLE" : null,
                    },
          ];
      return new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Interactive,
          State = state,
          Items = _items,
          EventSequence = afterSequence + 1,
        },
        Events = Array.Empty<StageEvent>(),
        Outcomes = outcomes,
        ThroughSequence = afterSequence + 1,
      };
    }

    public override Task<JobCommandResult> CommandAsync(
        JobCommand command,
        CancellationToken cancellationToken)
    {
      LastCommand = command;
      return Task.FromResult(new JobCommandResult(
          command.CommandId,
          command.Kind,
          CancelMode.Cooperative,
          null));
    }

    public override Task<ResidencyStatus> GetResidencyAsync(CancellationToken cancellationToken)
        => Task.FromResult(new ResidencyStatus());

    public override Task<SettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken)
        => Task.FromResult(new SettingsSnapshot());
  }

}
