using VibeOCR.App.Web;
using VibeOCR.App.Features.Configuration;
using VibeOCR.App.Features.Update;
using VibeOCR.App.Workbench;
using Xunit;
using System.Text.Json;
using System.Text;

namespace VibeOCR.App.Tests;

public sealed class WorkbenchBridgeCodecTests
{
  [Theory]
  [InlineData("recognition")]
  [InlineData("imageEdit")]
  public void ImageRecognitionIntentIsNumericClosedAndExclusive(string scope)
  {
    Guid session = Guid.NewGuid();
    const string resource = "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef";
    for (int intent = 0; intent < 2; intent++)
    {
      var command = ParseForTest(CommandJson(session, scope, "recognizeScreenshotImage",
        JsonSerializer.Serialize(new { resourceUri = resource, sessionId = session, revision = 0, excludeBoxes = Array.Empty<object>(), intent })), session).Command;
      var parsed = command switch
      {
        RecognizeScreenshotImageCommand c => c.Intent,
        RecognizeImageEditImageCommand c => c.Intent,
        _ => throw new InvalidOperationException(),
      };
      Assert.Equal(intent, (int)parsed!.Value);
    }
    foreach (object? intent in new object?[] { null, 2, -1, "Text", 0.5, true })
      Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, scope,
        "recognizeScreenshotImage", JsonSerializer.Serialize(new { resourceUri = resource, sessionId = session, revision = 0, excludeBoxes = Array.Empty<object>(), intent })), session));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, scope,
      "recognizeScreenshotImage", JsonSerializer.Serialize(new { resourceUri = resource, sessionId = session, revision = 0, excludeBoxes = Array.Empty<object>(), intent = 0, modeId = "paddle_text" })), session));
  }

  [Theory]
  [InlineData("cpu")]
  [InlineData("directml")]
  [InlineData("auto")]
  public void RecognitionDeviceIsIndependentOfAnyEnvironment(string device)
  {
    Guid session = Guid.NewGuid();
    var command = Assert.IsType<SetRecognitionDeviceCommand>(ParseForTest(CommandJson(session,
      "settings", "setRecognitionDevice", JsonSerializer.Serialize(new { device })), session).Command);
    Assert.Equal(device, command.Device);
    foreach (object invalid in new object[] { "cuda", 1, new[] { "cpu" } })
      Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session,
        "settings", "setRecognitionDevice", JsonSerializer.Serialize(new { device = invalid })), session));
  }

  [Fact]
  public void TrayCommandRequiresOnlyBooleanEnabled()
  {
    Guid session = Guid.NewGuid();
    Assert.True(Assert.IsType<SetMinimizeToTrayCommand>(ParseForTest(
      CommandJson(session, "settings", "setMinimizeToTray", "{\"enabled\":true}"), session).Command).Enabled);
    foreach (string arguments in new[] { "{}", "{\"enabled\":\"true\"}", "{\"enabled\":true,\"path\":\"private\"}" })
      Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(
        CommandJson(session, "settings", "setMinimizeToTray", arguments), session));
  }

  [Theory]
  [InlineData("recognition", typeof(SetTaskModelPresetCommand))]
  [InlineData("batch", typeof(SetBatchTaskModelPresetCommand))]
  [InlineData("pdf", typeof(SetPdfTaskModelPresetCommand))]
  public void TaskModelPresetBridgeHasClosedValuesAndExplicitInheritance(string scope, Type expected)
  {
    Guid session = Guid.NewGuid();
    foreach (string arguments in new[] { "{}", "{\"preset\":\"tiny\"}", "{\"preset\":\"small\"}", "{\"preset\":\"medium\"}" })
      Assert.IsType(expected, ParseForTest(CommandJson(session, scope, "setTaskModelPreset", arguments), session).Command);
    foreach (string arguments in new[] { "{\"preset\":\"large\"}", "{\"preset\":null}", "{\"preset\":\"tiny\",\"path\":\"private\"}" })
      Assert.Throws<WorkbenchBridgeProtocolException>(() =>
        ParseForTest(CommandJson(session, scope, "setTaskModelPreset", arguments), session));
  }

  [Fact]
  public void ImageConversionPdfUsesQueueAndGenerationWithoutWebProvidedPaths()
  {
    Guid session = Guid.NewGuid();
    WorkbenchCommand Parse(string action, object values) =>
      ParseForTest(CommandJson(session, "imageConversion", action, JsonSerializer.Serialize(values)), session).Command;
    var queue = new ImageConversionWorkbenchState(51, []) { QueueRevision = 7, PdfExport = new(3, "running") };
    using var frame = JsonDocument.Parse(WorkbenchBridgeCodec.SerializeState(session,
      new WorkbenchStateEnvelope(12, queue.Scope, WorkbenchStateChange.Replace, queue)));
    var export = frame.RootElement.GetProperty("payload").GetProperty("state").GetProperty("pdfExport");
    Assert.Equal(3, export.GetProperty("generation").GetInt64());
    Assert.Equal("running", export.GetProperty("phase").GetString());
    Assert.Equal(new CreateImagePdfCommand(2, 7, 51), Parse("createPdf", new { generation = 2, queueRevision = 7, itemCount = 51 }));
    Assert.Equal(new CancelImagePdfCommand(3), Parse("cancelPdf", new { generation = 3 }));
    foreach (object invalid in new object[]
    {
      new { generation = 2, queueRevision = 7, itemCount = 51, paths = new[] { "C:/input.png" } },
      new { generation = 2, queueRevision = 7, itemCount = 51, directory = "C:/output" },
      new { generation = 2, itemCount = 51 },
      new { generation = 2, queueRevision = -1, itemCount = 2 },
      new { generation = 2, queueRevision = 7, itemCount = 513 },
    })
      Assert.Throws<WorkbenchBridgeProtocolException>(() => Parse("createPdf", invalid));
  }

  [Fact]
  public void ImageConversionHasItsOwnRouteAndCommandsWithoutWebFilePaths()
  {
    Guid session = Guid.NewGuid();
    Assert.IsType<AddImageConversionFilesCommand>(ParseForTest(CommandJson(session, "imageConversion", "addFiles", "{}"), session).Command);
    Guid batchId = Guid.NewGuid(), requestId = Guid.NewGuid();
    var presetBinding = new ImageOutputBinding(new(), "C:/authorized-output");
    string start = JsonSerializer.Serialize(new { batchId, itemCount = 2, presetBinding }, EditorPreferencesStore.Json);
    Assert.Equal(new StartImageConversionCommand(batchId, 2, presetBinding),
      ParseForTest(CommandJson(session, "imageConversion", "start", start), session).Command);
    var queue = new ImageConversionWorkbenchState(2, []) { QueueRevision = 7 };
    using var frame = JsonDocument.Parse(WorkbenchBridgeCodec.SerializeState(session,
      new WorkbenchStateEnvelope(12, queue.Scope, WorkbenchStateChange.Replace, queue)));
    long queueRevision = frame.RootElement.GetProperty("payload").GetProperty("state").GetProperty("queueRevision").GetInt64();
    string retry = JsonSerializer.Serialize(new { batchId, itemCount = 2, presetBinding, queueRevision }, EditorPreferencesStore.Json);
    Assert.Equal(new StartImageConversionCommand(batchId, 2, presetBinding, 7),
      ParseForTest(CommandJson(session, "imageConversion", "start", retry), session).Command);
    string invalid = JsonSerializer.Serialize(new { batchId, itemCount = 2, presetBinding, queueRevision = -1 }, EditorPreferencesStore.Json);
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      ParseForTest(CommandJson(session, "imageConversion", "start", invalid), session));
    string cancel = JsonSerializer.Serialize(new { batchId });
    Assert.Equal(new CancelImageConversionCommand(batchId),
      ParseForTest(CommandJson(session, "imageConversion", "cancel", cancel), session).Command);
    string convert = JsonSerializer.Serialize(new { batchId, requestId, index = 0 });
    Assert.Equal(new ConvertImageItemCommand(batchId, requestId, 0),
      ParseForTest(CommandJson(session, "imageConversion", "convertItem", convert), session).Command);
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      ParseForTest(CommandJson(session, "imageConversion", "convertItem", "{\"index\":0}"), session));
    string untrustedInput = JsonSerializer.Serialize(new { batchId, requestId, index = 0, path = "C:/private.png" });
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      ParseForTest(CommandJson(session, "imageConversion", "convertItem", untrustedInput), session));
    Assert.Equal(WorkbenchRoute.ImageConversion, Assert.IsType<NavigateWorkbenchCommand>(ParseForTest(CommandJson(session, "shell", "navigate", "{\"route\":\"imageConversion\"}"), session).Command).Route);
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, "imageConversion", "addFiles", "{\"path\":\"C:/private.png\"}"), session));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, "batch", "prepareImageExport", "{\"index\":0}"), session));
  }

  [Fact]
  public void PresetOutputNeverAcceptsWebPathsAndRetainsSessionBinding()
  {
    Guid session = Guid.NewGuid();
    string resource = "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef";
    string valid = JsonSerializer.Serialize(new { resourceUri = resource, presetId = "default", presetBinding = new { preset = new ImageOutputPreset(), directory = "C:/authorized-output" }, sessionId = session.ToString("N"), revision = 3 }, EditorPreferencesStore.Json);
    SavePresetImageCommand command = Assert.IsType<SavePresetImageCommand>(ParseForTest(CommandJson(session, "imageEdit", "savePresetImage", valid), session).Command);
    Assert.Equal(session, command.SessionId);
    Assert.Equal(3, command.Revision);
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, "imageEdit", "savePresetImage", JsonSerializer.Serialize(new { resourceUri = resource, presetId = "default", directory = "C:/private" })), session));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, "settings", "pickImageOutputDirectory", "{\"path\":\"C:/private\"}"), session));
  }

  [Fact]
  public void DensePinRestoreAndHistorySearchKeepEveryEntryAndResource()
  {
    static string Id() => Guid.NewGuid().ToString("N");
    static WorkbenchResourceReference Resource(string media = "image/png") =>
      new($"https://app.vibeocr/__resource/{Id()}", media, 1650);
    var created = new DateTimeOffset(2026, 11, 30, 20, 21, 10, TimeSpan.FromHours(8)).AddTicks(1234567);
    var rows = Enumerable.Range(0, 200).Select(i =>
      new PinHistoryEntryState(Id(), created.AddSeconds(-i), 1920, 1080, 125766, new string('中', 12))).ToArray();
    var selected = new PinHistoryTextPreview(rows[75].EntryId, Resource("text/plain; charset=utf-8"), "中");
    var history = new PinHistoryState(true, 200, rows.Sum(x => x.Bytes), 200, 256L << 20, rows, null, true, selected);
    var patches = Enumerable.Range(1, 126).Select(i => new WorkbenchProjectOpenPatch(i, Resource())).ToArray();
    var source = Resource();
    var project = new WorkbenchProjectOpenState(Id(), Id(), 0, 8, Resource("application/json; charset=utf-8"),
      source, Array.Empty<WorkbenchProjectOpenAsset>(), patches);
    var boxes = Enumerable.Range(0, 64).Select(i => new WorkbenchExclusionBox(
      (i % 8 + 1) * 100 + 0.135791357913579, (i / 8 + 1) * 100 + 0.135791357913579,
      40.135791357913579, 40.135791357913579)).ToArray();
    WorkbenchExclusionBox.ValidateCollection(boxes);
    var state = new PinEditWorkbenchState(false, "pinEdit.session", source,
      new(project.SessionId, 0, ExcludeBoxes: boxes), History: history, ProjectRestore: project);
    var envelope = new WorkbenchStateEnvelope(2, "pinEdit", WorkbenchStateChange.Replace, state);
    var shell = new WorkbenchStateEnvelope(1, "shell", WorkbenchStateChange.Replace, new ShellWorkbenchState(WorkbenchRoute.ImageEdit));
    var bootstrap = new WorkbenchBootstrap(2, Guid.NewGuid(), 2, WorkbenchRoute.ImageEdit,
      new[] { shell, envelope }, new HashSet<string> { "recognition.file" });

    string json = WorkbenchBridgeCodec.SerializeState(bootstrap.SessionId, envelope);
    Assert.True(Encoding.UTF8.GetByteCount(json) <= WorkbenchBridgeCodec.MaxMessageBytes);
    using var frame = JsonDocument.Parse(json);
    var payload = frame.RootElement.GetProperty("payload").GetProperty("state");
    var pinHistory = payload.GetProperty("history");
    Assert.True(pinHistory.GetProperty("compactEntries").GetBoolean());
    var delivered = pinHistory.GetProperty("entries");
    Assert.Equal(rows.Length, delivered.GetArrayLength());
    for (int i = 0; i < rows.Length; i++)
    {
      JsonElement row = delivered[i];
      Assert.Equal(6, row.GetArrayLength());
      Assert.Equal(rows[i], new PinHistoryEntryState(row[0].GetString()!, row[1].GetDateTimeOffset(),
        row[2].GetInt32(), row[3].GetInt32(), row[4].GetInt64(), row[5].GetString()));
    }
    Assert.Equal(selected.Resource.Url, pinHistory.GetProperty("textPreview").GetProperty("resource").GetProperty("url").GetString());
    Assert.Equal(64, payload.GetProperty("screenshotSession").GetProperty("excludeBoxes").GetArrayLength());
    var resources = payload.GetProperty("projectRestore").GetProperty("patches");
    Assert.Equal(patches.Select(p => p.Resource.Url),
      resources.EnumerateArray().Select(p => p.GetProperty("resource").GetProperty("url").GetString()));
    var response = WorkbenchBridgeCodec.SerializeBootstrapResponse(Guid.NewGuid(), bootstrap);
    Assert.True(Encoding.UTF8.GetByteCount(response.Json) <= WorkbenchBridgeCodec.MaxMessageBytes);
  }

  [Fact]
  public void HistoryPreviewUsesAnEntryIdAndCopyAcceptsOnlyAResourceReference()
  {
    Guid session = Guid.NewGuid();
    WorkbenchCommand Parse(string name, object args) =>
      ParseForTest(CommandJson(session, "pinEdit", name, JsonSerializer.Serialize(args)), session).Command;
    string entryId = Guid.NewGuid().ToString("N");
    string resourceUri = $"https://app.vibeocr/__resource/{Guid.NewGuid():N}";
    Assert.Equal(new PreviewPinHistoryTextCommand(entryId), Parse("previewHistoryText", new { entryId }));
    Assert.Equal(new PreviewPinHistoryTextCommand(null), Parse("previewHistoryText", new { entryId = (string?)null }));
    Assert.Equal(new CopyPinHistoryTextCommand(resourceUri), Parse("copyHistoryText", new { resourceUri }));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => Parse("previewHistoryText", new { entryId = "missing" }));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => Parse("copyHistoryText", new { resourceUri, text = "替换" }));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => Parse("copyHistoryText", new { resourceUri = "other" }));
  }

  [Fact]
  public void PinEditPresetOutputRequiresSessionBindingAndKeepsOpaqueResourceBoundary()
  {
    // #239×#238 连接：pinEdit.savePresetImage 与既有预设输出同一资源/路径
    // 边界，但会话/修订为强制字段，缺失即 fail closed，不降级为可选绑定。
    Guid session = Guid.NewGuid();
    string resource = "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef";
    string valid = JsonSerializer.Serialize(new { resourceUri = resource, presetId = "default", presetBinding = new { preset = new ImageOutputPreset(), directory = "C:/authorized-output" }, sessionId = session.ToString("N"), revision = 3 }, EditorPreferencesStore.Json);
    SavePresetImageCommand command = Assert.IsType<SavePresetImageCommand>(
      ParseForTest(CommandJson(session, "pinEdit", "savePresetImage", valid), session).Command);
    Assert.Equal("pinEdit", command.Scope);
    Assert.Equal(session, command.SessionId);
    Assert.Equal(3, command.Revision);
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(
      CommandJson(session, "pinEdit", "savePresetImage",
        JsonSerializer.Serialize(new { resourceUri = resource, presetId = "default" })), session));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(
      CommandJson(session, "pinEdit", "savePresetImage",
        JsonSerializer.Serialize(new { resourceUri = resource, presetId = "default", sessionId = session.ToString("N") })), session));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(
      CommandJson(session, "pinEdit", "savePresetImage",
        JsonSerializer.Serialize(new { resourceUri = resource, presetId = "default", sessionId = session.ToString("N"), revision = 0, directory = "C:/private" })), session));
  }

  [Fact]
  public void ImageConversionDecodeFailureIsReportedInTheItemReceipt()
  {
    var issue = new WorkbenchProblem("image_conversion_decode_unavailable", WorkbenchProblemCategory.Unavailable,
      false, "workbench.error.desktopCommandFailed");
    string json = WorkbenchBridgeCodec.SerializeReceipt(new WorkbenchCommandReceipt(Guid.NewGuid(), 2, issue));
    Assert.Contains("\"code\":\"image_conversion_decode_unavailable\"", json);
  }

  [Fact]
  public void UpdateSourceSelectionEnforcesClosedContract()
  {
    Guid session = Guid.NewGuid();
    var direct = Assert.IsType<SetUpdateSourceCommand>(ParseForTest(
      CommandJson(session, "update", "setSource", "{\"sourceId\":\"direct\"}"), session).Command);
    Assert.Equal("direct", direct.SourceId);
    Assert.Null(direct.Kind);
    var custom = Assert.IsType<SetUpdateSourceCommand>(ParseForTest(
      CommandJson(session, "update", "setSource",
        "{\"sourceId\":\"custom\",\"kind\":\"forward_proxy\",\"url\":\"http://127.0.0.1:7890\"}"), session).Command);
    Assert.Equal("custom", custom.SourceId);
    Assert.Equal("forward_proxy", custom.Kind);
    Assert.Equal("http://127.0.0.1:7890", custom.Url);
    foreach (string invalid in new[] {
      "{\"sourceId\":\"custom\"}",
      "{\"sourceId\":\"unknown\"}",
      "{\"sourceId\":\"custom\",\"kind\":\"unknown_kind\",\"url\":\"https://mirror.example.com/\"}",
      "{\"sourceId\":\"custom\",\"kind\":\"url_prefix\",\"url\":\"\"}",
      "{\"sourceId\":\"custom\",\"kind\":\"url_prefix\",\"url\":\"https://mirror.example.com/" + new string('a', 2100) + "\"}",
      "{\"sourceId\":\"direct\",\"kind\":\"url_prefix\",\"url\":\"https://mirror.example.com/\"}" })
      Assert.Throws<WorkbenchBridgeProtocolException>(() =>
        ParseForTest(CommandJson(session, "update", "setSource", invalid), session));
  }

  [Fact]
  public void UpdateStateSerializesSourcesAndStatusMessage()
  {
    Guid session = Guid.NewGuid();
    string json = WorkbenchBridgeCodec.SerializeState(session, new WorkbenchStateEnvelope(
      7, "update", WorkbenchStateChange.Replace,
      new UpdateWorkbenchState(
        false, "update.unchecked", null, false,
        StatusMessage: "已切换更新源，请重新检查更新",
        DetectionEndpoint: "https://mirror.example.com/" + VelopackFeedFactory.DirectBaseUrl,
        Sources: (UpdateSourceOptionState[])[new UpdateSourceOptionState(
          "custom", "url_prefix", "自定义镜像前缀",
          "https://mirror.example.com", true)])));
    Assert.Contains("\"statusCode\":\"update.unchecked\"", json);
    Assert.Contains("\"statusMessage\":", json);
    Assert.Contains("\"detectionEndpoint\":\"https://mirror.example.com/", json);
    Assert.Contains("\"selected\":true", json);
    Assert.Contains("\"id\":\"custom\"", json);
    Assert.Contains("\"kind\":\"url_prefix\"", json);
  }

  [Fact]
  public void PdfBlockEditRequiresDocumentSessionAndOldText()
  {
    Guid bridgeSession = Guid.NewGuid();
    string arguments = JsonSerializer.Serialize(new { page = 0, blockIndex = 2, newText = "中 English", expectedOldText = "old", revision = 9, sessionId = "pdf-7" });
    var parsed = Assert.IsType<UpdatePdfBlockTextCommand>(ParseForTest(CommandJson(bridgeSession, "pdf", "updateBlockText", arguments), bridgeSession).Command);
    Assert.Equal("pdf-7", parsed.SessionId);
    Assert.Equal("old", parsed.ExpectedOldText);
    Assert.Equal(9, parsed.Revision);
    foreach (string invalid in new[] {
      JsonSerializer.Serialize(new { page = 0, blockIndex = 2, newText = "new", expectedOldText = "old", revision = 9 }),
      JsonSerializer.Serialize(new { page = 0, blockIndex = 2, newText = "new", expectedOldText = (string?)null, revision = 9, sessionId = "pdf-7" }),
      JsonSerializer.Serialize(new { page = 0, blockIndex = 2, newText = " ", expectedOldText = "old", revision = 9, sessionId = "pdf-7" }) })
      Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(bridgeSession, "pdf", "updateBlockText", invalid), bridgeSession));
  }
  [Fact]
  public void PdfRangesAndInsertionKeepHostAuthorizationBoundary()
  {
    Guid session = Guid.NewGuid();
    var rotate = Assert.IsType<RotatePdfCommand>(ParseForTest(CommandJson(session, "pdf", "rotate", "{\"degrees\":-90,\"range\":\"all\"}"), session).Command);
    Assert.Equal("all", rotate.Range); Assert.Equal(-90, rotate.Degrees);
    Assert.IsType<CorrectPdfOrientationCommand>(ParseForTest(CommandJson(session, "pdf", "correctOrientation", "{\"range\":\"selected\"}"), session).Command);
    Assert.IsType<InsertPdfFromCommand>(ParseForTest(CommandJson(session, "pdf", "insertFrom", "{\"afterIndex\":0,\"revision\":2}"), session).Command);
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, "pdf", "insertFrom", "{\"afterIndex\":0,\"revision\":2,\"sourcePath\":\"C:/private.pdf\"}"), session));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, "pdf", "rotate", "{\"degrees\":90,\"range\":\"implicit\"}"), session));
  }
  [Theory]
  [InlineData("switchEnvironment")]
  [InlineData("refreshEnvironmentList")]
  [InlineData("deleteEnvironment")]
  [InlineData("runEnvironmentCleanup")]
  [InlineData("setEnvironmentSources")]
  public void RetiredEnvironmentCommandsAreRejected(string command)
  {
    Guid session = Guid.NewGuid();
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, "settings", command, "{}"), session));
  }

  [Fact]
  public void SettingsStateCarriesActionHotkeysAndFloatingToolbar()
  {
    var state = new SettingsWorkbenchState(
      WorkbenchTheme.Light,
      false,
      "settings.ready",
      "cpu",
      false,
      HotkeyActions:
      (SettingsHotkeyActionState[])[
        new SettingsHotkeyActionState(
          "screenshot_recognize",
          "快捷截图识别",
          "Ctrl+Alt+Q",
          RegisteredHotkey: null,
          "快捷键注册失败：该组合可能已被其他应用占用。",
          "Ctrl+Alt+Q"),
      ],
      FloatingToolbar: new SettingsFloatingToolbarState(
        true,
        "left",
        false,
        "userHidden",
        "无法保存悬浮工具栏设置，原设置已保留：disk full", PeekPixels: 8));
    using JsonDocument json = JsonDocument.Parse(WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
      new WorkbenchStateEnvelope(1, "settings", WorkbenchStateChange.Replace, state)));
    JsonElement settings = json.RootElement.GetProperty("payload").GetProperty("state");
    JsonElement action = Assert.Single(settings.GetProperty("hotkeyActions").EnumerateArray());
    Assert.Equal("screenshot_recognize", action.GetProperty("actionId").GetString());
    Assert.Equal("快捷截图识别", action.GetProperty("displayName").GetString());
    Assert.Equal("Ctrl+Alt+Q", action.GetProperty("configuredHotkey").GetString());
    // 配置已存但未注册生效必须如实区分，不得冒称当前生效。
    Assert.Null(action.GetProperty("registeredHotkey").GetString());
    Assert.Contains("已被其他应用占用", action.GetProperty("error").GetString());
    Assert.Equal("Ctrl+Alt+Q", action.GetProperty("defaultHotkey").GetString());
    JsonElement toolbar = settings.GetProperty("floatingToolbar");
    Assert.True(toolbar.GetProperty("enabled").GetBoolean());
    Assert.Equal("left", toolbar.GetProperty("edge").GetString());
    Assert.False(toolbar.GetProperty("autoHide").GetBoolean());
    Assert.Equal(300, toolbar.GetProperty("lingerMs").GetInt32());
    Assert.Equal(8, toolbar.GetProperty("peekPixels").GetInt32());
    Assert.Equal("system", toolbar.GetProperty("theme").GetString());
    Assert.Equal("userHidden", toolbar.GetProperty("visibility").GetString());
    Assert.Contains(
      "原设置已保留",
      toolbar.GetProperty("error").GetString());
  }




  [Fact]
  public void SettingsStateProjectsNullableBackend()
  {
    var state = new SettingsWorkbenchState(
      WorkbenchTheme.Light,
      false,
      "settings.ready",
      Backend: null,
      StartupEnabled: false);
    string payload = WorkbenchBridgeCodec.SerializeState(
      Guid.NewGuid(),
      new WorkbenchStateEnvelope(4, "settings", WorkbenchStateChange.Replace, state));
    // 未读取真实快照：backend 为 null。
    Assert.Contains("\"backend\":null", payload);

    string activePayload = WorkbenchBridgeCodec.SerializeState(
      Guid.NewGuid(),
      new WorkbenchStateEnvelope(5, "settings", WorkbenchStateChange.Replace,
        state with { Backend = "nvidia_cuda" }));
    Assert.Contains("\"backend\":\"nvidia_cuda\"", activePayload);
  }

  [Fact]
  public void ParseCommandProducesTypedNavigateCommand()
  {
    Guid sessionId = Guid.NewGuid();
    Guid commandId = Guid.NewGuid();
    string json = $$"""
      {
        "version": 2,
        "kind": "request",
        "id": "{{commandId}}",
        "type": "app.command",
        "payload": {
          "sessionId": "{{sessionId}}",
          "command": {
            "scope": "shell",
            "action": "navigate",
            "arguments": { "route": "pdf" }
          }
        }
      }
      """;

    WorkbenchCommandEnvelope envelope = ParseForTest(
      json,
      sessionId);

    Assert.Equal(commandId, envelope.Id);
    NavigateWorkbenchCommand command = Assert.IsType<NavigateWorkbenchCommand>(
      envelope.Command);
    Assert.Equal(WorkbenchRoute.Pdf, command.Route);
  }

  [Fact]
  public void ParseBootstrapRequiresAnExactEmptyRequest()
  {
    Guid requestId = Guid.NewGuid();
    string json = $$"""
      {
        "version": 2,
        "kind": "request",
        "id": "{{requestId}}",
        "type": "app.bootstrap",
        "payload": {}
      }
      """;

    Assert.Equal(requestId, WorkbenchBridgeCodec.ParseBootstrapRequest(json));
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      WorkbenchBridgeCodec.ParseBootstrapRequest(json.Replace("{}", "{\"extra\":true}")));
  }

  [Fact]
  public async Task SerializeBootstrapMatchesTheWebContract()
  {
    await using var application = new WorkbenchApplication(
      (string[])["recognition.capture"],
      WorkbenchRoute.Recognition);
    WorkbenchBootstrap bootstrap = await application.BootstrapAsync(
      TestContext.Current.CancellationToken);

    string json = WorkbenchBridgeCodec.SerializeBootstrap(
      Guid.Parse("11111111-1111-1111-1111-111111111111"),
      bootstrap);
    using JsonDocument document = JsonDocument.Parse(json);
    JsonElement root = document.RootElement;

    Assert.Equal("response", root.GetProperty("kind").GetString());
    Assert.Equal("app.bootstrap", root.GetProperty("type").GetString());
    JsonElement payload = root.GetProperty("payload");
    Assert.Equal(bootstrap.SessionId.ToString(), payload.GetProperty("sessionId").GetString());
    Assert.Equal("recognition", payload.GetProperty("route").GetString());
    Assert.Equal("system", payload.GetProperty("theme").GetString());
    Assert.Equal("recognition.capture", payload.GetProperty("capabilities")[0].GetString());
    Assert.Equal(JsonValueKind.Object, payload.GetProperty("features").ValueKind);
  }

  [Fact]
  public void SerializeReceiptAndStateKeepCorrelationAndRevision()
  {
    Guid id = Guid.NewGuid();
    Guid sessionId = Guid.NewGuid();
    var receipt = new WorkbenchCommandReceipt(id, 7, null);
    var state = new WorkbenchStateEnvelope(
      7,
      "shell",
      WorkbenchStateChange.Replace,
      new ShellWorkbenchState(WorkbenchRoute.Diagnostics));

    using JsonDocument response = JsonDocument.Parse(
      WorkbenchBridgeCodec.SerializeReceipt(receipt));
    Assert.Equal(id.ToString(), response.RootElement.GetProperty("id").GetString());
    Assert.True(response.RootElement.GetProperty("payload").GetProperty("ok").GetBoolean());

    using JsonDocument @event = JsonDocument.Parse(
      WorkbenchBridgeCodec.SerializeState(sessionId, state));
    JsonElement payload = @event.RootElement.GetProperty("payload");
    Assert.Equal(sessionId.ToString(), payload.GetProperty("sessionId").GetString());
    Assert.Equal(7, payload.GetProperty("revision").GetInt64());
    Assert.Equal("diagnostics", payload.GetProperty("state").GetProperty("route").GetString());
  }

  [Fact]
  public void ParseScreenshotSessionCommandsValidateSessionFields()
  {
    Guid sessionId = Guid.NewGuid();
    const string resourceUri =
      "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef";

    NotifyScreenshotSessionRevisionCommand notify = Assert.IsType<NotifyScreenshotSessionRevisionCommand>(
      ParseForTest(
        CommandJson(
          sessionId,
          "recognition",
          "notifyScreenshotRevision",
          $$"""{"sessionId":"{{sessionId}}","revision":3}"""),
        sessionId).Command);
    Assert.Equal(sessionId, notify.SessionId);
    Assert.Equal(3, notify.Revision);

    RecognizeScreenshotImageCommand recognize = Assert.IsType<RecognizeScreenshotImageCommand>(
      ParseForTest(
        CommandJson(
          sessionId,
          "recognition",
          "recognizeScreenshotImage",
          $$"""{"resourceUri":"{{resourceUri}}","sessionId":"{{sessionId}}","revision":3,"excludeBoxes":[{"x":0,"y":0,"width":500,"height":200}]}"""),
        sessionId).Command);
    Assert.Equal(resourceUri, recognize.ResourceUri);
    Assert.Equal(sessionId, recognize.SessionId);
    Assert.Equal(3, recognize.Revision);
    Assert.Single(recognize.ExcludeBoxes);
    Assert.Equal(500, recognize.ExcludeBoxes[0].Width);

    CopyScreenshotImageCommand copy = Assert.IsType<CopyScreenshotImageCommand>(
      ParseForTest(
        CommandJson(
          sessionId,
          "recognition",
          "copyScreenshotImage",
          $$"""{"resourceUri":"{{resourceUri}}","sessionId":"{{sessionId}}","revision":0}"""),
        sessionId).Command);
    Assert.Equal(0, copy.Revision);

    SaveScreenshotImageCommand save = Assert.IsType<SaveScreenshotImageCommand>(
      ParseForTest(
        CommandJson(
          sessionId,
          "recognition",
          "saveScreenshotImage",
          $$"""{"resourceUri":"{{resourceUri}}","sessionId":"{{sessionId}}","revision":0}"""),
        sessionId).Command);
    Assert.Equal(sessionId, save.SessionId);

    // 负数/越界 revision、缺失字段与越权 URI 一律 fail closed。
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      ParseForTest(
        CommandJson(
          sessionId,
          "recognition",
          "notifyScreenshotRevision",
          $$"""{"sessionId":"{{sessionId}}","revision":-1}"""),
        sessionId));
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      ParseForTest(
        CommandJson(
          sessionId,
          "recognition",
          "copyScreenshotImage",
          $$"""{"sessionId":"{{sessionId}}","revision":0}"""),
        sessionId));
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      ParseForTest(
        CommandJson(
          sessionId,
          "recognition",
          "recognizeScreenshotImage",
          $$"""{"resourceUri":"file:///tmp/out.png","sessionId":"{{sessionId}}","revision":0,"excludeBoxes":[]}"""),
        sessionId));
  }

  [Fact]
  public void SerializeRecognitionStateCarriesScreenshotSession()
  {
    var state = new RecognitionWorkbenchState(
      false,
      "recognition.session",
      Input: new WorkbenchResourceReference(
        "https://app.vibeocr/__resource/session-input",
        "image/png",
        4),
      Result: null,
      ScreenshotSession: new RecognitionScreenshotSessionState(
        "0123456789abcdef0123456789abcdef",
        7,
        true));
    using JsonDocument json = JsonDocument.Parse(WorkbenchBridgeCodec.SerializeState(
      Guid.NewGuid(),
      new WorkbenchStateEnvelope(1, "recognition", WorkbenchStateChange.Replace, state)));
    JsonElement session = json.RootElement.GetProperty("payload").GetProperty("state").GetProperty("screenshotSession");
    Assert.Equal("0123456789abcdef0123456789abcdef", session.GetProperty("sessionId").GetString());
    Assert.Equal(7, session.GetProperty("revision").GetInt64());
    Assert.True(session.GetProperty("textSelectionRequested").GetBoolean());
  }

  [Fact]
  public void SerializeImageEditStateUsesIsolatedScope()
  {
    var state = new ImageEditWorkbenchState(
      false,
      "recognition.session",
      Input: new WorkbenchResourceReference(
        "https://app.vibeocr/__resource/image-edit-input",
        "image/png",
        4),
      ScreenshotSession: new RecognitionScreenshotSessionState(
        "0123456789abcdef0123456789abcdef",
        3));
    string json = WorkbenchBridgeCodec.SerializeState(
      Guid.NewGuid(),
      new WorkbenchStateEnvelope(1, "imageEdit", WorkbenchStateChange.Replace, state));
    using JsonDocument document = JsonDocument.Parse(json);
    JsonElement payload = document.RootElement.GetProperty("payload");
    Assert.Equal("imageEdit", payload.GetProperty("scope").GetString());
    JsonElement stateElement = payload.GetProperty("state");
    Assert.False(stateElement.GetProperty("isBusy").GetBoolean());
    Assert.Equal("recognition.session", stateElement.GetProperty("statusCode").GetString());
    Assert.Equal(
      "https://app.vibeocr/__resource/image-edit-input",
      stateElement.GetProperty("input").GetProperty("url").GetString());
    JsonElement session = stateElement.GetProperty("screenshotSession");
    Assert.Equal("0123456789abcdef0123456789abcdef", session.GetProperty("sessionId").GetString());
    Assert.Equal(3, session.GetProperty("revision").GetInt64());
    // imageEdit scope 不携带引擎目录/任务模式：字段不存在而非空壳。
    Assert.False(stateElement.TryGetProperty("engines", out _));
    Assert.False(stateElement.TryGetProperty("taskEngine", out _));
    Assert.False(stateElement.TryGetProperty("result", out _));
  }

  [Fact]
  public void ParseCommandSupportsTheClosedWebActionSet()
  {
    Guid sessionId = Guid.NewGuid();
    (string Scope, string Action, string Arguments, Type Type)[] cases =
    [
      ("recognition", "selectImage", "{}", typeof(SelectRecognitionImageCommand)),
      ("recognition", "readClipboard", "{}", typeof(ReadRecognitionClipboardCommand)),
      ("recognition", "openImageForEdit", "{}", typeof(OpenRecognitionImageForEditCommand)),
      ("recognition", "pasteImageForEdit", "{}", typeof(PasteRecognitionImageForEditCommand)),
      ("recognition", "captureScreen", "{}", typeof(CaptureRecognitionScreenCommand)),
      ("recognition", "captureScreenshotSession", "{}", typeof(CaptureScreenshotSessionCommand)),
      ("recognition", "captureScrollingScreenshot", "{}", typeof(CaptureScrollingScreenshotCommand)),
      ("recognition", "captureScreenshotTextSession", "{}", typeof(CaptureScreenshotTextSessionCommand)),
      ("recognition", "closeScreenshotSession", "{}", typeof(CloseScreenshotSessionCommand)),
      ("recognition", "copyAnnotatedImage", "{\"resourceUri\":\"https://app.vibeocr/__annotation/00000000000000000000000000000000\"}", typeof(CopyAnnotatedImageCommand)),
      ("recognition", "saveAnnotatedImage", "{\"resourceUri\":\"https://app.vibeocr/__annotation/11111111111111111111111111111111\"}", typeof(SaveAnnotatedImageCommand)),
      ("imageEdit", "selectImage", "{}", typeof(SelectImageEditFileCommand)),
      ("imageEdit", "readClipboard", "{}", typeof(ReadImageEditClipboardCommand)),
      ("imageEdit", "notifyScreenshotRevision", "{\"sessionId\":\"12345678-1234-1234-1234-123456789abc\",\"revision\":2}", typeof(NotifyImageEditRevisionCommand)),
      ("imageEdit", "closeScreenshotSession", "{}", typeof(CloseImageEditSessionCommand)),
      ("imageEdit", "copyScreenshotImage", "{\"resourceUri\":\"https://app.vibeocr/__annotation/00000000000000000000000000000000\",\"sessionId\":\"12345678-1234-1234-1234-123456789abc\",\"revision\":0}", typeof(CopyImageEditImageCommand)),
      ("imageEdit", "saveScreenshotImage", "{\"resourceUri\":\"https://app.vibeocr/__annotation/11111111111111111111111111111111\",\"sessionId\":\"12345678-1234-1234-1234-123456789abc\",\"revision\":0}", typeof(SaveImageEditImageCommand)),
      ("imageEdit", "pinScreenshotImage", "{\"resourceUri\":\"https://app.vibeocr/__annotation/22222222222222222222222222222222\",\"sessionId\":\"12345678-1234-1234-1234-123456789abc\",\"revision\":0,\"excludeBoxes\":[{\"x\":1,\"y\":1,\"width\":2,\"height\":2}]}", typeof(PinImageEditImageCommand)),
      ("imageEdit", "recognizeScreenshotImage", "{\"resourceUri\":\"https://app.vibeocr/__annotation/33333333333333333333333333333333\",\"sessionId\":\"12345678-1234-1234-1234-123456789abc\",\"revision\":0,\"excludeBoxes\":[]}", typeof(RecognizeImageEditImageCommand)),
      ("imageEdit", "prepareScreenshotTextLayer", "{\"resourceUri\":\"https://app.vibeocr/__annotation/44444444444444444444444444444444\",\"sessionId\":\"12345678-1234-1234-1234-123456789abc\",\"revision\":0}", typeof(PrepareImageEditTextLayerCommand)),
      ("imageEdit", "cancelScreenshotTextLayer", "{\"sessionId\":\"12345678-1234-1234-1234-123456789abc\",\"revision\":0}", typeof(CancelImageEditTextLayerCommand)),
      ("imageEdit", "copyScreenshotSelection", "{\"sessionId\":\"12345678-1234-1234-1234-123456789abc\",\"revision\":0,\"text\":\"选中文字\"}", typeof(CopyImageEditSelectionCommand)),
      ("imageEdit", "copyAnnotatedImage", "{\"resourceUri\":\"https://app.vibeocr/__annotation/55555555555555555555555555555555\"}", typeof(CopyImageEditAnnotatedImageCommand)),
      ("imageEdit", "saveAnnotatedImage", "{\"resourceUri\":\"https://app.vibeocr/__annotation/66666666666666666666666666666666\"}", typeof(SaveImageEditAnnotatedImageCommand)),
      ("recognition", "copyStructured", "{\"resourceUri\":\"https://app.vibeocr/__resource/22222222222222222222222222222222\",\"blockIndex\":1,\"format\":\"latex\"}", typeof(CopyStructuredResultCommand)),
      ("batch", "addFiles", "{}", typeof(AddBatchFilesCommand)),
      ("batch", "exportAll", "{\"format\":\"markdown\"}", typeof(ExportBatchCommand)),
      ("batch", "setWindow", "{\"start\":40}", typeof(SetBatchWindowCommand)),
      ("pdf", "open", "{}", typeof(OpenPdfCommand)),
      ("pdf", "rotate", "{}", typeof(RotatePdfCommand)),
      ("pdf", "setWindow", "{\"start\":64}", typeof(SetPdfWindowCommand)),
      ("pdf", "setDemand", "{\"page\":-1,\"visiblePages\":[],\"thumbnailSize\":null}", typeof(SetPdfDemandCommand)),
      ("qrcode", "generate", "{\"text\":\"hello\"}", typeof(GenerateQrCodeCommand)),
      ("qrcode", "decode", "{}", typeof(DecodeQrCodeCommand)),
      ("qrcode", "cancel", "{}", typeof(CancelQrCodeCommand)),
      ("about", "openProject", "{}", typeof(OpenProjectPageCommand)),
      ("settings", "refreshRuntime", "{}", typeof(RefreshRuntimeCommand)),
      ("settings", "setRecognitionDevice", "{\"device\":\"cpu\"}", typeof(SetRecognitionDeviceCommand)),
      ("settings", "beginHotkeyRecording", "{\"recordingId\":\"12345678-1234-1234-1234-123456789abc\"}", typeof(BeginHotkeyRecordingCommand)),
      ("settings", "endHotkeyRecording", "{\"recordingId\":\"12345678-1234-1234-1234-123456789abc\"}", typeof(EndHotkeyRecordingCommand)),
      ("settings", "setTheme", "{\"theme\":\"dark\"}", typeof(SetThemeCommand)),
      ("settings", "setActionHotkey", "{\"actionId\":\"clipboard_recognize\",\"hotkey\":\"Ctrl+Alt+C\"}", typeof(SetActionHotkeyCommand)),
      ("settings", "resetActionHotkey", "{\"actionId\":\"screenshot_recognize\"}", typeof(ResetActionHotkeyCommand)),
      ("settings", "setFloatingToolbarEnabled", "{\"enabled\":true}", typeof(SetFloatingToolbarEnabledCommand)),
      ("settings", "setFloatingToolbarLayout", "{\"edge\":\"left\",\"autoHide\":false}", typeof(SetFloatingToolbarLayoutCommand)),
      ("settings", "setFloatingToolbarPreferences", "{\"lingerMs\":100,\"theme\":\"light\"}", typeof(SetFloatingToolbarPreferencesCommand)),
      ("settings", "showFloatingToolbar", "{}", typeof(ShowFloatingToolbarCommand)),
      ("settings", "hideFloatingToolbar", "{}", typeof(HideFloatingToolbarCommand)),
      ("update", "check", "{}", typeof(CheckUpdateCommand)),
      ("update", "setSource", "{\"sourceId\":\"direct\"}", typeof(SetUpdateSourceCommand)),
      ("diagnostics", "export", "{}", typeof(ExportDiagnosticsCommand)),
      ("diagnostics", "copy", "{}", typeof(CopyDiagnosticsCommand)),
    ];

    foreach ((string scope, string action, string arguments, Type type) in cases)
    {
      var argumentNode = System.Text.Json.Nodes.JsonNode.Parse(arguments)!.AsObject();
    if (scope == "pdf" && action != "open") { argumentNode["documentId"] = "77777777777777777777777777777777"; argumentNode["documentRevision"] = 0; }
      string json = JsonSerializer.Serialize(new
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
            scope,
            action,
            arguments = argumentNode,
          },
        },
      });
      Assert.IsType(type, ParseForTest(json, sessionId).Command);
    }
  }

  [Fact]
  public void ParseAnnotatedImageCommandsAcceptOnlyOpaqueSameOriginUris()
  {
    Guid sessionId = Guid.NewGuid();
    const string resourceUri =
      "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef";
    CopyAnnotatedImageCommand copy = Assert.IsType<CopyAnnotatedImageCommand>(
      ParseForTest(
        CommandJson(
          sessionId,
          "recognition",
          "copyAnnotatedImage",
          $$"""{"resourceUri":"{{resourceUri}}"}"""),
        sessionId).Command);
    Assert.Equal(resourceUri, copy.ResourceUri);

    string[] invalid =
    [
      "C:/Users/example/annotation.png",
      "data:image/png;base64,iVBORw0KGgo=",
      "https://app.vibeocr/__resource/0123456789abcdef0123456789abcdef",
      "https://app.vibeocr/__annotation/0123456789abcdef0123456789abcdef?download=1",
    ];
    foreach (string value in invalid)
    {
      Assert.Throws<WorkbenchBridgeProtocolException>(() =>
        ParseForTest(
          CommandJson(
            sessionId,
            "recognition",
            "saveAnnotatedImage",
            JsonSerializer.Serialize(new { resourceUri = value })),
          sessionId));
    }
  }

  [Fact]
  public void ParseCommandAcceptsAPathFreeBatchReorder()
  {
    Guid sessionId = Guid.NewGuid();
    Guid itemId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    string json = CommandJson(
      sessionId,
      "batch",
      "moveItem",
      $$"""{"itemId":"{{itemId}}","delta":-1}""");

    MoveBatchItemCommand command = Assert.IsType<MoveBatchItemCommand>(
      ParseForTest(json, sessionId).Command);

    Assert.Equal(itemId, command.ItemId);
    Assert.Equal(-1, command.Delta);
    Assert.DoesNotContain("path", json, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void ParseCommandRejectsRemovedBatchConcurrencyAction()
  {
    Guid sessionId = Guid.NewGuid();
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      ParseForTest(
        CommandJson(sessionId, "batch", "setConcurrency", "{\"concurrency\":2}"),
        sessionId));
  }

  [Fact]
  public void MatchingLinesRequireOrderedIndexesWithinOneBridgeMessage()
  {
    Guid session = Guid.NewGuid();
    const string resourceUri = "https://app.vibeocr/__resource/0123456789abcdef0123456789abcdef";
    WorkbenchCommand Parse(object args) => WorkbenchBridgeCodec.ParseCommand(
      CommandJson(session, "recognition", "copyMatchingLines", JsonSerializer.Serialize(args)), session).Command;
    var all = Enumerable.Range(0, 10_000).ToArray();
    var command = Assert.IsType<CopyMatchingRecognitionLinesCommand>(Parse(new { resourceUri, lineIndexes = all }));
    Assert.Equal(all, command.LineIndexes);
    foreach (object lineIndexes in new object[]
    {
      Array.Empty<int>(), new[] { -1 }, new[] { 10_000 }, new[] { 3, 3 }, new[] { 7, 4 },
      new[] { 1.5 }, new[] { "2" }, 3, Enumerable.Range(0, 10_001).ToArray(),
    })
      Assert.Throws<WorkbenchBridgeProtocolException>(() => Parse(new { resourceUri, lineIndexes }));
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      Parse(new { resourceUri, lineIndexes = new[] { 1 }, text = "不能用 Web 正文替换原行" }));
  }

  [Fact]
  public void NumericExcelExportIsBoundToAStructuredResource()
  {
    Guid session = Guid.NewGuid();
    const string uri = "https://app.vibeocr/__resource/0123456789abcdef0123456789abcdef";
    WorkbenchCommand Parse(object args) => ParseForTest(
      CommandJson(session, "recognition", "export", JsonSerializer.Serialize(args)), session).Command;
    Assert.Equal(
      new ExportRecognitionResultCommand("xlsx_numeric", ResourceUri: uri),
      Parse(new { format = "xlsx_numeric", resourceUri = uri }));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => Parse(new { format = "xlsx_numeric" }));
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      Parse(new { format = "xlsx_numeric", resourceUri = uri, textMode = "line" }));
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      Parse(new { format = "xlsx", resourceUri = uri }));
  }

  [Theory]
  [InlineData("docx")]
  [InlineData("xlsx")]
  public void ParseCommandAcceptsClassicDocumentExportFormats(string format)
  {
    Guid sessionId = Guid.NewGuid();
    ExportRecognitionResultCommand command = Assert.IsType<ExportRecognitionResultCommand>(
      ParseForTest(
        CommandJson(
          sessionId,
          "recognition",
          "export",
          $$"""{"format":"{{format}}"}"""),
        sessionId).Command);

    Assert.Equal(format, command.Format);
  }

  [Fact]
  public void ParseCodeOptionsAndRejectInvalidOrExtraFields()
  {
    Guid session = Guid.NewGuid();
    GenerateQrCodeCommand generate = Assert.IsType<GenerateQrCodeCommand>(ParseForTest(
      CommandJson(session, "qrcode", "generate", "{\"text\":\"590123412345\",\"format\":\"ean13\",\"captionMode\":\"custom\",\"captionText\":\"说明\"}"), session).Command);
    Assert.Equal(new GenerateQrCodeCommand("590123412345", "ean13", "custom", "说明"), generate);
    Assert.True(Assert.IsType<DecodeCurrentQrCodeCommand>(ParseForTest(
      CommandJson(session, "qrcode", "decodeCurrent", "{\"force\":true}"), session).Command).Force);
    Assert.IsType<CopyQrCodeImageCommand>(ParseForTest(
      CommandJson(session, "qrcode", "copyImage", "{}"), session).Command);
    foreach (string arguments in new[] {
      "{\"text\":\"x\",\"format\":\"unknown\",\"captionMode\":\"off\",\"captionText\":\"\"}",
      "{\"text\":\"x\",\"format\":\"qrcode\",\"captionMode\":\"unknown\",\"captionText\":\"\"}",
      "{\"text\":\"x\",\"format\":\"qrcode\",\"captionMode\":\"off\",\"captionText\":\"\",\"path\":\"x\"}" })
      Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(
        CommandJson(session, "qrcode", "generate", arguments), session));
  }

  [Theory]
  [InlineData("""{"pages":[]}""")]
  [InlineData("""{"pages":[1,1]}""")]
  [InlineData("""{"pages":[4096]}""")]
  [InlineData("""{"pages":[2],"path":"elsewhere.pdf"}""")]
  [InlineData("""{"pages":[2],"overwrite":true}""")]
  public void PdfPageCopyRejectsInvalidSelectionOrWebProvidedTargets(string arguments)
  {
    Guid session = Guid.NewGuid();
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      WorkbenchBridgeCodec.ParseCommand(CommandJson(session, "pdf", "exportPages", arguments), session));
  }

  [Fact]
  public void ParseCommandAcceptsPdfSelectionAndOnlySafeQrUrls()
  {
    Guid sessionId = Guid.NewGuid();
    SelectPdfPagesCommand selection = Assert.IsType<SelectPdfPagesCommand>(
      ParseForTest(
        CommandJson(sessionId, "pdf", "selectPages", "{\"pages\":[0,2,7]}"),
        sessionId).Command);
    Assert.Equal((int[])[0, 2, 7], selection.Pages);

    OpenQrCodeUrlCommand open = Assert.IsType<OpenQrCodeUrlCommand>(
      ParseForTest(
        CommandJson(
          sessionId,
          "qrcode",
          "openUrl",
          "{\"url\":\"https://example.test/result\"}"),
        sessionId).Command);
    Assert.Equal("https://example.test/result", open.Url);
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      ParseForTest(
        CommandJson(
          sessionId,
          "qrcode",
          "openUrl",
          "{\"url\":\"javascript:alert(1)\"}"),
        sessionId));
  }

  [Fact]
  public void SerializeFeatureStatesExposeOpaqueDataWithoutLocalPaths()
  {
    Guid sessionId = Guid.NewGuid();
    var batch = new BatchWorkbenchState(
      false,
      1,
      1,
      0,
      (BatchWorkbenchItem[])[new BatchWorkbenchItem(Guid.NewGuid(), "invoice.png", "batch.item.completed", "合计 42")]);
    string json = WorkbenchBridgeCodec.SerializeState(
      sessionId,
      new WorkbenchStateEnvelope(4, "batch", WorkbenchStateChange.Replace, batch));

    using JsonDocument document = JsonDocument.Parse(json);
    JsonElement state = document.RootElement.GetProperty("payload").GetProperty("state");
    Assert.Equal("invoice.png", state.GetProperty("items")[0].GetProperty("name").GetString());
    Assert.False(state.TryGetProperty("concurrency", out _));
    Assert.DoesNotContain("path", json, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("base64", json, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void ParseStructuredCopyAcceptsOnlyOpaqueResourcesAndKnownFormats()
  {
    Guid sessionId = Guid.NewGuid();
    CopyStructuredResultCommand command = Assert.IsType<CopyStructuredResultCommand>(
      ParseForTest(
        CommandJson(
          sessionId,
          "recognition",
          "copyStructured",
          """{"resourceUri":"https://app.vibeocr/__resource/33333333333333333333333333333333","blockIndex":0,"format":"table"}"""),
        sessionId).Command);
    Assert.Equal(
      "https://app.vibeocr/__resource/33333333333333333333333333333333",
      command.ResourceUri);
    Assert.Equal(0, command.BlockIndex);
    Assert.Equal("table", command.Format);

    string[] invalid =
    [
      """{"resourceUri":"https://app.vibeocr/__annotation/33333333333333333333333333333333","blockIndex":0,"format":"table"}""",
      """{"resourceUri":"file:///tmp/out.json","blockIndex":0,"format":"table"}""",
      """{"resourceUri":"https://app.vibeocr/__resource/33333333333333333333333333333333","blockIndex":-1,"format":"table"}""",
      """{"resourceUri":"https://app.vibeocr/__resource/33333333333333333333333333333333","blockIndex":0,"format":"html"}""",
      """{"resourceUri":"https://app.vibeocr/__resource/33333333333333333333333333333333","format":"table"}""",
    ];
    foreach (string arguments in invalid)
    {
      Assert.Throws<WorkbenchBridgeProtocolException>(() =>
        ParseForTest(
          CommandJson(sessionId, "recognition", "copyStructured", arguments),
          sessionId));
    }
  }

  [Fact]
  public void SerializeCollectionWindowsAndAboutMetadata()
  {
    Guid sessionId = Guid.NewGuid();
    string batchJson = WorkbenchBridgeCodec.SerializeState(
      sessionId,
      new WorkbenchStateEnvelope(
        5,
        "batch",
        WorkbenchStateChange.Replace,
        new BatchWorkbenchState(false, 80, 0, 0, [], 40)));
    using JsonDocument batch = JsonDocument.Parse(batchJson);
    Assert.Equal(
      40,
      batch.RootElement.GetProperty("payload").GetProperty("state")
        .GetProperty("windowStart").GetInt32());
    // 结构化预览与导出不完整标志必须进入 wire，否则 Web 端无法呈现。
    string structuredBatchJson = WorkbenchBridgeCodec.SerializeState(
      sessionId,
      new WorkbenchStateEnvelope(
        7,
        "batch",
        WorkbenchStateChange.Replace,
        new BatchWorkbenchState(
          false,
          1,
          1,
          0,
          (BatchWorkbenchItem[])[new BatchWorkbenchItem(
            Guid.NewGuid(),
            "table.png",
            "batch.item.completed",
            "表格",
            new WorkbenchResourceReference(
              "https://app.vibeocr/__resource/44444444444444444444444444444444",
              "application/json; charset=utf-8",
              128))],
          ExportIncomplete: true,
          InputKindNotice: "mixed-input scheduling note")));
    using JsonDocument structuredBatch = JsonDocument.Parse(structuredBatchJson);
    JsonElement batchState = structuredBatch.RootElement
      .GetProperty("payload").GetProperty("state");
    Assert.Equal(
      "https://app.vibeocr/__resource/44444444444444444444444444444444",
      batchState.GetProperty("items")[0].GetProperty("structuredResult")
        .GetProperty("url").GetString());
    Assert.True(batchState.GetProperty("exportIncomplete").GetBoolean());
    // 调度提示（如 Office 走 flash 档）必须进入 wire，否则 Web 端无法呈现。
    Assert.Equal(
      "mixed-input scheduling note",
      batchState.GetProperty("inputKindNotice").GetString());

    string pdfJson = WorkbenchBridgeCodec.SerializeState(
      sessionId,
      new WorkbenchStateEnvelope(
        8,
        "pdf",
        WorkbenchStateChange.Replace,
        new PdfWorkbenchState(
          false,
          "pdf.open",
          1,
          0,
          (int[])[0],
          (PdfWorkbenchPage[])[new PdfWorkbenchPage(
            0,
            "pdf.page.done",
            null,
            new WorkbenchResourceReference(
              "https://app.vibeocr/__resource/55555555555555555555555555555555",
              "application/json; charset=utf-8",
              64))],
          Engines: (RecognitionEngineChoice[])[new RecognitionEngineChoice(
            "paddle_table",
            "表格",
            true,
            true,
            "ready",
            false)],
          TaskEngine: "paddle_table")));
    using JsonDocument pdf = JsonDocument.Parse(pdfJson);
    JsonElement pdfState = pdf.RootElement.GetProperty("payload").GetProperty("state");
    Assert.Equal(
      "https://app.vibeocr/__resource/55555555555555555555555555555555",
      pdfState.GetProperty("pages")[0].GetProperty("structuredResult")
        .GetProperty("url").GetString());
    Assert.Equal(
      "paddle_table",
      pdfState.GetProperty("taskEngine").GetString());
    Assert.Equal(
      "paddle_table",
      pdfState.GetProperty("engines")[0].GetProperty("engine").GetString());

    string recognitionJson = WorkbenchBridgeCodec.SerializeState(
      sessionId,
      new WorkbenchStateEnvelope(
        9,
        "recognition",
        WorkbenchStateChange.Replace,
        new RecognitionWorkbenchState(
          false,
          "recognition.completed",
          StructuredResult: new WorkbenchResourceReference(
            "https://app.vibeocr/__resource/66666666666666666666666666666666",
            "application/json; charset=utf-8",
            32))));
    using JsonDocument recognition = JsonDocument.Parse(recognitionJson);
    Assert.Equal(
      "https://app.vibeocr/__resource/66666666666666666666666666666666",
      recognition.RootElement.GetProperty("payload").GetProperty("state")
        .GetProperty("structuredResult").GetProperty("url").GetString());

    string aboutJson = WorkbenchBridgeCodec.SerializeState(
      sessionId,
      new WorkbenchStateEnvelope(
        6,
        "about",
        WorkbenchStateChange.Replace,
        new AboutWorkbenchState(
          "0.2.0",
          "Proprietary",
          "https://github.com/felji/VibeOCR")));
    using JsonDocument about = JsonDocument.Parse(aboutJson);
    JsonElement state = about.RootElement.GetProperty("payload").GetProperty("state");
    Assert.Equal("0.2.0", state.GetProperty("version").GetString());
    Assert.Equal("Proprietary", state.GetProperty("license").GetString());
  }


  [Fact]
  public void BootstrapTransferNeverBypassesAnOversizedSingleScope()
  {
    var bootstrap = new WorkbenchBootstrap(2, Guid.NewGuid(), 7, WorkbenchRoute.Recognition,
      (WorkbenchStateEnvelope[])[new(7, "shell", WorkbenchStateChange.Replace, new ShellWorkbenchState(WorkbenchRoute.Recognition)),
        new(7, "recognition", WorkbenchStateChange.Replace, new RecognitionWorkbenchState(false, new string('x', WorkbenchBridgeCodec.MaxMessageBytes)))], new HashSet<string>());
    Assert.Throws<WorkbenchBridgeProtocolException>(() => WorkbenchBridgeCodec.SerializeBootstrapResponse(Guid.NewGuid(), bootstrap));
  }


  [Fact]
  public void BoundedFeatureWindowFitsTheBridgeForWorstCaseUnicode()
  {
    BatchWorkbenchItem[] items = Enumerable.Range(0, 40)
      .Select(index => new BatchWorkbenchItem(
        Guid.NewGuid(),
        new string('文', 80),
        "batch.item.completed",
        new string('字', 120)))
      .ToArray();
    string json = WorkbenchBridgeCodec.SerializeState(
      Guid.NewGuid(),
      new WorkbenchStateEnvelope(
        99,
        "batch",
        WorkbenchStateChange.Replace,
        new BatchWorkbenchState(false, 500, 40, 0, items)));

    Assert.True(Encoding.UTF8.GetByteCount(json) < WorkbenchBridgeCodec.MaxMessageBytes);
  }

  [Fact]
  public void ShellActionCommandsRejectInvalidEdgesHotkeysAndActionIds()
  {
    Guid sessionId = Guid.NewGuid();
    (string Action, string Arguments)[] invalid =
    [
      ("setFloatingToolbarLayout", "{\"edge\":\"diagonal\",\"autoHide\":true}"),
      ("setFloatingToolbarPreferences", "{\"lingerMs\":99,\"theme\":\"system\"}"),
      ("setFloatingToolbarPreferences", "{\"lingerMs\":5001,\"theme\":\"dark\"}"),
      ("setFloatingToolbarPreferences", "{\"lingerMs\":300.5,\"theme\":\"light\"}"),
      ("setFloatingToolbarPreferences", "{\"lingerMs\":300,\"theme\":\"unknown\"}"),
      ("setFloatingToolbarPreferences", "{}"),
      ("setFloatingToolbarPreferences", "{\"peekPixels\":0}"),
      ("setFloatingToolbarPreferences", "{\"peekPixels\":21}"),
      ("setFloatingToolbarPreferences", "{\"peekPixels\":2.5}"),
      ("setFloatingToolbarPreferences", "{\"peekPixels\":null}"),
      ("setFloatingToolbarPreferences", "{\"lingerMs\":null}"),
      ("setFloatingToolbarPreferences", "{\"theme\":null}"),
      ("setFloatingToolbarPreferences", "{\"lingerMs\":99}"),
      ("setFloatingToolbarPreferences", "{\"lingerMs\":5001}"),
      ("setFloatingToolbarPreferences", "{\"lingerMs\":300.5}"),
      ("setFloatingToolbarPreferences", "{\"theme\":\"unknown\"}"),
      ("setFloatingToolbarPreferences", "{\"theme\":\"dark\",\"enabled\":true}"),
      ("setActionHotkey", "{\"actionId\":\"clipboard_recognize\",\"hotkey\":\"\"}"),
      ("setActionHotkey", "{\"actionId\":\" \"}"),
      ("resetActionHotkey", "{\"actionId\":\"\"}"),
      ("beginHotkeyRecording", "{\"recordingId\":\"bad-id\"}"),
      ("endHotkeyRecording", "{}"),
      ("endHotkeyRecording", "{\"recordingId\":\"12345678-1234-1234-1234-123456789abc\",\"extra\":true}"),
    ];

    foreach ((string action, string arguments) in invalid)
    {
      Assert.Throws<WorkbenchBridgeProtocolException>(() =>
        ParseForTest(
          CommandJson(sessionId, "settings", action, arguments),
          sessionId));
    }

    // 禁用快捷键不带 hotkey 字段是合法形状。
    WorkbenchCommandEnvelope disable = ParseForTest(
      CommandJson(
        sessionId,
        "settings",
        "setActionHotkey",
        "{\"actionId\":\"clipboard_recognize\"}"),
      sessionId);
    SetActionHotkeyCommand command = Assert.IsType<SetActionHotkeyCommand>(disable.Command);
    Assert.Equal("clipboard_recognize", command.ActionId);
    Assert.Null(command.Hotkey);
  }

  [Theory]
  [InlineData("{\"lingerMs\":100}", 100, null)]
  [InlineData("{\"lingerMs\":5000}", 5000, null)]
  [InlineData("{\"theme\":\"system\"}", null, "system")]
  [InlineData("{\"theme\":\"light\"}", null, "light")]
  [InlineData("{\"theme\":\"dark\"}", null, "dark")]
  public void ToolbarPreferencesAcceptSingleFieldPatches(string arguments, int? lingerMs, string? theme)
  {
    Guid sessionId = Guid.NewGuid();
    WorkbenchCommandEnvelope envelope = ParseForTest(
      CommandJson(sessionId, "settings", "setFloatingToolbarPreferences", arguments), sessionId);
    SetFloatingToolbarPreferencesCommand command = Assert.IsType<SetFloatingToolbarPreferencesCommand>(envelope.Command);
    Assert.Equal(lingerMs, command.LingerMs);
    Assert.Equal(theme, command.Theme);
  }

  [Fact]
  public void ToolbarPreferencesAcceptPeekPixelsPatch()
  {
    Guid sessionId = Guid.NewGuid();
    WorkbenchCommandEnvelope envelope = ParseForTest(
      CommandJson(sessionId, "settings", "setFloatingToolbarPreferences", "{\"peekPixels\":8}"), sessionId);
    var command = Assert.IsType<SetFloatingToolbarPreferencesCommand>(envelope.Command);
    Assert.Equal(8, command.PeekPixels);
    Assert.Null(command.LingerMs);
    Assert.Null(command.Theme);
  }

  [Theory]
  [InlineData("selected", true)]
  [InlineData("all", true)]
  [InlineData("unlayered", true)]
  [InlineData("window", false)]
  public void PdfTextLayerRangeIsExplicit(string range, bool valid)
  {
    Guid session = Guid.NewGuid();
    string json = CommandJson(session, "pdf", "addTextLayers", JsonSerializer.Serialize(new { range, overwrite = false }));
    if (valid) Assert.IsType<AddPdfTextLayersCommand>(ParseForTest(json, session).Command);
    else Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(json, session));
  }

  [Theory]
  [InlineData(false, false)]
  [InlineData(true, true)]
  public void PdfLayerDeletionRequiresConfirmationAndRevision(bool confirmed, bool valid)
  {
    Guid session = Guid.NewGuid();
    string json = CommandJson(session, "pdf", "deleteTextLayers", JsonSerializer.Serialize(new { pages = new[] { 3, 70 }, revision = 12, confirmed }));
    if (valid)
    {
      var command = Assert.IsType<DeletePdfTextLayersCommand>(ParseForTest(json, session).Command);
      Assert.Equal((int[])[3, 70], command.Pages);
      Assert.Equal(12, command.Revision);
    }
    else Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(json, session));
  }

  [Theory]
  [InlineData(2000, 2, true)]
  [InlineData(2001, 2, false)]
  [InlineData(10, null, false)]
  public void PdfDraftOriginalTextIsBoundToAnEditableBlockAndBounded(int length, int? block, bool valid)
  {
    Guid session = Guid.NewGuid();
    string json = CommandJson(session, "pdf", "setPreviewPosition", JsonSerializer.Serialize(new {position = new {zoom = (double?)null, left = 0, top = 0, showBoxes = true, block, originalText = new string('x', length), draft = "改变", page = 0, revision = 7}}));
    if (valid) Assert.Equal(length, Assert.IsType<SetPdfPreviewPositionCommand>(ParseForTest(json, session).Command).Position.OriginalText!.Length);
    else Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(json, session));
  }

  [Fact]
  public void PdfPositionWithoutDraftRelationshipRemainsCompatibleWithExistingProducers()
  {
    Guid session = Guid.NewGuid();
    string json = CommandJson(session, "pdf", "setPreviewPosition", JsonSerializer.Serialize(new {position = new {zoom = (double?)null, left = 0, top = 0, showBoxes = true, block = (int?)null, draft = "", page = 0, revision = 7}}));
    Assert.Null(Assert.IsType<SetPdfPreviewPositionCommand>(ParseForTest(json, session).Command).Position.OriginalText);
  }

  [Fact]
  public void PdfCommandsRequireAndRetainOpaqueDocumentIdentity()
  {
    Guid session = Guid.NewGuid();
    string json = CommandJson(session, "pdf", "save", "{}");
    PdfBoundCommand bound = Assert.IsType<PdfBoundCommand>(WorkbenchBridgeCodec.ParseCommand(json, session).Command);
    Assert.Equal("77777777777777777777777777777777", bound.DocumentId);
    Assert.IsType<SavePdfCommand>(bound.Command);
    var root = System.Text.Json.Nodes.JsonNode.Parse(json)!;
    root["payload"]!["command"]!["arguments"]!.AsObject().Remove("documentId");
    Assert.Throws<WorkbenchBridgeProtocolException>(() => WorkbenchBridgeCodec.ParseCommand(root.ToJsonString(), session));
  }
  [Fact]
  public void ParseCommandSupportsSystemImportActionsAndRejectsNonOwnedUris()
  {
    Guid sessionId = Guid.NewGuid();
    // 粘贴系统内容：空参数命令（Web 不传路径/内容，宿主独占读取）。
    Assert.IsType<PasteImageEditSystemContentCommand>(ParseForTest(
      CommandJson(sessionId, "imageEdit", "pasteSystemContent", "{}"), sessionId).Command);
    Assert.IsType<PasteScreenshotSystemContentCommand>(ParseForTest(
      CommandJson(sessionId, "recognition", "pasteSystemContent", "{}"), sessionId).Command);
    // ack/reject：严格字段（sessionId/revision/requestId）。
    string ackArguments = $$"""
      { "sessionId": "{{sessionId}}", "revision": 3, "requestId": "{{new string('a', 32)}}" }
      """;
    AckImageEditImportCommand ack = Assert.IsType<AckImageEditImportCommand>(ParseForTest(
      CommandJson(sessionId, "imageEdit", "ackImport", ackArguments), sessionId).Command);
    Assert.Equal(3, ack.Revision);
    Assert.IsType<RejectScreenshotImportCommand>(ParseForTest(
      CommandJson(sessionId, "recognition", "rejectImport", ackArguments), sessionId).Command);
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(
      CommandJson(sessionId, "imageEdit", "ackImport",
        $$"""{ "sessionId": "{{sessionId}}", "revision": 3, "requestId": "req", "extra": 1 }"""),
      sessionId));

    // releaseAssets：只接受宿主 owned opaque 资源 URI；本地路径与外部 URL 均拒绝。
    string validRelease = $$"""
      { "sessionId": "{{sessionId}}", "resourceUris": ["https://app.vibeocr/__resource/0123456789abcdef0123456789abcdef"] }
      """;
    ReleaseImageEditAssetsCommand release = Assert.IsType<ReleaseImageEditAssetsCommand>(ParseForTest(
      CommandJson(sessionId, "imageEdit", "releaseAssets", validRelease), sessionId).Command);
    Assert.Single(release.ResourceUris);
    Assert.IsType<ReleaseScreenshotAssetsCommand>(ParseForTest(
      CommandJson(sessionId, "recognition", "releaseAssets", validRelease), sessionId).Command);
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(
      CommandJson(sessionId, "imageEdit", "releaseAssets",
        $$"""{ "sessionId": "{{sessionId}}", "resourceUris": ["C:\\Users\\someone\\pictures\\secret.png"] }"""),
      sessionId));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(
      CommandJson(sessionId, "recognition", "releaseAssets",
        $$"""{ "sessionId": "{{sessionId}}", "resourceUris": ["https://evil.example.com/__resource/0123456789abcdef0123456789abcdef"] }"""),
      sessionId));
    // 粘贴命令不接受任何参数字段（含路径/内容字节）。
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(
      CommandJson(sessionId, "imageEdit", "pasteSystemContent",
        $$"""{ "path": "C:\\temp\\x.png" }"""),
      sessionId));
  }
  [Theory]
  [InlineData("{}", false)]
  [InlineData("""{"format":"html"}""", true)]
  [InlineData("""{"format":"html","textMode":"merged"}""", true)]
  [InlineData("""{"format":"html","textMode":"sideways"}""", false)]
  [InlineData("""{"format":"html","textMode":true}""", false)]
  [InlineData("""{"format":"html","textMode":"merged","texMode":"merged"}""", false)]
  [InlineData("""{"format":"invalid","textMode":"merged"}""", false)]
  public void RecognitionExportValidatesTheOptionalLineModeWithoutRejectingIt(string arguments, bool valid)
  {
    Guid session = Guid.NewGuid();
    string json = CommandJson(session, "recognition", "export", arguments);
    if (!valid)
    {
      Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(json, session));
      return;
    }
    var parsed = Assert.IsType<ExportRecognitionResultCommand>(ParseForTest(json, session).Command);
    Assert.Equal("html", parsed.Format);
    Assert.Equal(arguments.Contains("textMode", StringComparison.Ordinal) ? "merged" : null, parsed.TextMode);
  }

  private static WorkbenchCommandEnvelope ParseForTest(string json, Guid session)
  {
    WorkbenchCommandEnvelope envelope = WorkbenchBridgeCodec.ParseCommand(json, session);
    return envelope.Command is PdfBoundCommand bound ? envelope with { Command = bound.Command } : envelope;
  }

  private static string CommandJson(
    Guid sessionId,
    string scope,
    string action,
    string arguments)
  {
    var argumentNode = System.Text.Json.Nodes.JsonNode.Parse(arguments)!.AsObject();
    if (scope == "pdf" && action != "open")
    {
      argumentNode["documentId"] = "77777777777777777777777777777777";
      argumentNode["documentRevision"] = 0;
    }
    return JsonSerializer.Serialize(new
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
          scope,
          action,
          arguments = argumentNode,
        },
      },
    });
  }

  [Fact]
  public void PinRestoreRejectionHasExactBoundArgumentsAndPinScope()
  {
    Guid session = Guid.NewGuid(), pending = Guid.NewGuid();
    string args = JsonSerializer.Serialize(new { pendingId = pending.ToString("N"), sessionId = session.ToString("N"), revision = 0 });
    var command = Assert.IsType<RejectPinProjectRestoreCommand>(ParseForTest(CommandJson(session, "pinEdit", "rejectProjectRestore", args), session).Command);
    Assert.Equal(pending, command.PendingId); Assert.Equal(session, command.SessionId);
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, "imageEdit", "rejectProjectRestore", args), session));
    Assert.Throws<WorkbenchBridgeProtocolException>(() => ParseForTest(CommandJson(session, "pinEdit", "rejectProjectRestore", "{}"), session));
  }

}
