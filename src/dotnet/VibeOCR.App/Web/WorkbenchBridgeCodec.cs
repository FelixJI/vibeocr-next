using VibeOCR.App.Features.Configuration;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using VibeOCR.App.Workbench;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Features.Pdf;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Windows;

namespace VibeOCR.App.Web;

public sealed class WorkbenchBridgeProtocolException(
  string message,
  Exception? innerException = null) : Exception(message, innerException);

public static class WorkbenchBridgeCodec
{
  internal sealed record BootstrapResponse(string Json, bool RequiresSnapshot);

  internal static BootstrapResponse SerializeBootstrapResponse(Guid requestId, WorkbenchBootstrap bootstrap, CaptureSceneDescriptor? captureScene = null)
  {
    try { return new(SerializeBootstrap(requestId, bootstrap, captureScene), false); }
    catch (WorkbenchBridgeProtocolException)
    {
      string[] scopes = bootstrap.States.Select(state => state.Scope).ToArray();
      if (scopes.Length != scopes.Distinct(StringComparer.Ordinal).Count() || !scopes.Contains("shell") ||
        scopes.Any(scope => !WorkbenchStateMailbox.AllScopes.Contains(scope)))
        throw new WorkbenchBridgeProtocolException("Invalid bootstrap snapshot scopes.");
      // Validate the entire fixed snapshot before sending any startup control.
      foreach (WorkbenchStateEnvelope state in bootstrap.States) SerializeState(bootstrap.SessionId, state);
      string json = JsonSerializer.Serialize(new
      {
        version = WorkbenchProtocol.Version, kind = "response", id = requestId, type = "app.bootstrap",
        payload = new { sessionId = bootstrap.SessionId, revision = bootstrap.Revision, route = FormatRoute(bootstrap.Route),
          theme = BootstrapTheme(bootstrap), capabilities = bootstrap.Capabilities.Order(StringComparer.Ordinal), stateTransfer = "snapshot", stateScopes = scopes, captureScene },
      }, SerializerOptions);
      EnsureMessageSize(json);
      return new(json, true);
    }
  }

  private static string BootstrapTheme(WorkbenchBootstrap bootstrap) => (bootstrap.States.Select(state => state.State)
    .Select(state => state switch { SettingsWorkbenchState settings => (WorkbenchTheme?)settings.Theme, ThemeWorkbenchState theme => theme.Theme, _ => null })
    .FirstOrDefault(theme => theme is not null) ?? WorkbenchTheme.System).ToString().ToLowerInvariant();

  public const int MaxMessageBytes = 64 * 1024;
  private static readonly JsonSerializerOptions SerializerOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
  };
  private static readonly HashSet<string> EnvelopeFields =
    ["version", "kind", "id", "type", "payload"];
  private static readonly HashSet<string> EmptyFields = [];
  private static readonly HashSet<string> RecognitionOptionsFields = ["modeId", "options"];
  private static readonly HashSet<string> CommandPayloadFields =
    ["sessionId", "command"];
  private static readonly HashSet<string> CommandFields =
    ["scope", "action", "arguments"];
  private static readonly HashSet<string> RouteArgumentFields = ["route"];
  private static readonly HashSet<string> QrGenerateFields = ["text", "format", "captionMode", "captionText"];
  private static readonly HashSet<string> ForceArgumentFields = ["force"];
  private static readonly HashSet<string> TextArgumentFields = ["text"];
  private static readonly HashSet<string> ThemeArgumentFields = ["theme"];
  private static readonly HashSet<string> DegreesArgumentFields = ["degrees"];
  private static readonly HashSet<string> FormatArgumentFields = ["format"];
  private static readonly HashSet<string> ExportArgumentFields = ["format", "textMode"];
  private static readonly HashSet<string> EnabledArgumentFields = ["enabled"];
  private static readonly HashSet<string> ActionIdArgumentFields = ["actionId"];
  private static readonly HashSet<string> RecordingArgumentFields = ["recordingId"];
  private static readonly HashSet<string> ActionHotkeyArgumentFields =
    ["actionId", "hotkey"];
  private static readonly HashSet<string> ToolbarLayoutArgumentFields =
    ["edge", "autoHide"];
  private static readonly HashSet<string> ToolbarPreferencesArgumentFields =
    ["lingerMs", "theme", "peekPixels"];
  private static readonly HashSet<string> BatchMoveArgumentFields = ["itemId", "delta"];
  private static readonly HashSet<string> BatchItemArgumentFields = ["itemId"];
  private static readonly HashSet<string> PagesArgumentFields = ["pages"];
  private static readonly HashSet<string> StartArgumentFields = ["start"];
  private static readonly HashSet<string> UrlArgumentFields = ["url"];
  private static readonly HashSet<string> SourceKindOnlyFields = ["kind"];
  private static readonly HashSet<string> SourceArgumentFields = ["kind", "sourceId"];
  private static readonly HashSet<string> SourceIdOnlyArgumentFields = ["sourceId"];
  private static readonly HashSet<string> UpdateSourceArgumentFields = ["sourceId", "kind", "url"];
  private static readonly HashSet<string> DeviceArgumentFields = ["device"];
  private static readonly HashSet<string> MineruModeArgumentFields = ["mode"];
  private static readonly HashSet<string> MineruRemoteUrlArgumentFields =
    ["mode", "apiUrl"];
  private static readonly HashSet<string> MineruConnectionArgumentFields =
    ["mode", "apiUrl", "apiKey"];
  private static readonly HashSet<string> MineruRecognitionArgumentFields =
    ["tier", "ocrMode", "pageRange", "language"];
  private static readonly HashSet<string> DefaultModeArgumentFields = ["mode"];
  private const int MaxRecognitionModeIdLength = 64;
  private static readonly HashSet<string> TaskEngineArgumentFields = ["engine"];
  private static readonly HashSet<string> ResourceUriArgumentFields = ["resourceUri"];
  private static readonly HashSet<string> SessionRevisionArgumentFields =
    ["sessionId", "revision"];
  private static readonly HashSet<string> ImportRequestArgumentFields =
    ["sessionId", "revision", "requestId"];
  private static readonly HashSet<string> SaveProjectArgumentFields =
    ["contributeId", "sessionId", "revision"];
  private static readonly HashSet<string> ApplySnapshotArgumentFields =
    ["contributeId", "resourceUri", "sessionId", "revision", "excludeBoxes"];
  private static readonly HashSet<string> EntryIdArgumentFields = ["entryId"];
  private static readonly HashSet<string> ListHistoryArgumentFields = ["query"];
  private static readonly HashSet<string> RejectProjectOpenArgumentFields =
    ["pendingId", "sessionId", "revision"];
  private static readonly HashSet<string> AckProjectOpenArgumentFields =
    ["pendingId", "sessionId", "revision", "generation"];
  private static readonly HashSet<string> ReleaseAssetsArgumentFields =
    ["sessionId", "resourceUris"];
  private const int MaxImportRequestIdLength = 64;
  private const int MaxReleasedImportAssets = 16;
  private static readonly HashSet<string> SessionResourceArgumentFields =
    ["resourceUri", "sessionId", "revision"];
  private static readonly HashSet<string> SessionResourceWithExclusionArgumentFields =
    ["resourceUri", "sessionId", "revision", "excludeBoxes"];
  private static readonly HashSet<string> ImageRecognitionArgumentFields =
    ["resourceUri", "sessionId", "revision", "excludeBoxes", "modeId"];
  private static readonly HashSet<string> ImageRecognitionIntentArgumentFields =
    ["resourceUri", "sessionId", "revision", "excludeBoxes", "intent"];
  private static readonly HashSet<string> PinResourceArgumentFields =
    ["resourceUri", "sessionId", "revision", "excludeBoxes"];
  private static readonly HashSet<string> StructuredCopyArgumentFields =
    ["resourceUri", "blockIndex", "format"];
  private static readonly HashSet<string> LinesCopyArgumentFields =
    ["resourceUri", "mode"];
  private static readonly HashSet<string> MatchingLinesCopyArgumentFields =
    ["resourceUri", "lineIndexes"];
  private static readonly HashSet<string> CellsCopyArgumentFields =
    ["resourceUri", "blockIndex", "rowStart", "rowEnd", "columnStart", "columnEnd"];
  private static readonly HashSet<string> StructuredExportArgumentFields = ["resourceUri", "format"];
  private static readonly HashSet<string> TableRangeEditArgumentFields = ["resourceUri", "blockIndex", "edits"];
  private static readonly HashSet<string> TableCellChangeFields = ["row", "column", "expectedOldText", "newText"];
  private static readonly HashSet<string> TableCellEditArgumentFields =
    ["resourceUri", "blockIndex", "row", "column", "expectedOldText", "newText"];
  private static readonly HashSet<string> LineEditArgumentFields =
    ["resourceUri", "lineIndex", "expectedOldText", "newText"];
  private static readonly HashSet<string> SessionSelectionArgumentFields =
    ["sessionId", "revision", "text"];

  public static Guid ParseBootstrapRequest(string json)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(json);
    EnsureMessageSize(json);
    try
    {
      using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
      {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
      });
      JsonElement root = document.RootElement;
      EnsureObjectWithFields(root, EnvelopeFields, "envelope");
      if (root.GetProperty("version").GetInt32() != WorkbenchProtocol.Version ||
          root.GetProperty("kind").GetString() != "request" ||
          root.GetProperty("type").GetString() != "app.bootstrap" ||
          !Guid.TryParse(root.GetProperty("id").GetString(), out Guid id))
      {
        throw new WorkbenchBridgeProtocolException(
          "Workbench bridge bootstrap envelope is invalid.");
      }
      EnsureObjectWithFields(root.GetProperty("payload"), EmptyFields, "bootstrap payload");
      return id;
    }
    catch (WorkbenchBridgeProtocolException)
    {
      throw;
    }
    catch (Exception error) when (
      error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench bridge bootstrap JSON is invalid.",
        error);
    }
  }

  public static string SerializeBootstrap(Guid requestId, WorkbenchBootstrap bootstrap) => SerializeBootstrap(requestId, bootstrap, null);

  internal static string SerializeBootstrap(Guid requestId, WorkbenchBootstrap bootstrap, CaptureSceneDescriptor? captureScene)
  {
    ArgumentNullException.ThrowIfNull(bootstrap);
    Dictionary<string, object?> features = bootstrap.States
      .Where(state => state.Scope != "shell")
      .ToDictionary(
        state => state.Scope,
        state => SerializeWorkbenchState(state.State),
        StringComparer.Ordinal);
    string json = JsonSerializer.Serialize(new
    {
      version = WorkbenchProtocol.Version,
      kind = "response",
      id = requestId,
      type = "app.bootstrap",
      payload = new
      {
        sessionId = bootstrap.SessionId,
        revision = bootstrap.Revision,
        route = FormatRoute(bootstrap.Route),
        theme = BootstrapTheme(bootstrap),
        capabilities = bootstrap.Capabilities.Order(StringComparer.Ordinal),
        features,
        captureScene,
      },
    }, SerializerOptions);
    EnsureMessageSize(json);
    return json;
  }

  public static string SerializeReceipt(WorkbenchCommandReceipt receipt)
  {
    ArgumentNullException.ThrowIfNull(receipt);
    object? problem = receipt.Error is null
      ? null
      : new
      {
        receipt.Error.Code,
        category = receipt.Error.Category.ToString(),
        receipt.Error.Retryable,
        receipt.Error.MessageKey,
      };
    string json = JsonSerializer.Serialize(new
    {
      version = WorkbenchProtocol.Version,
      kind = "response",
      id = receipt.Id,
      type = "app.command",
      payload = new
      {
        revision = receipt.Revision,
        ok = receipt.Ok,
        problem,
      },
    }, SerializerOptions);
    EnsureMessageSize(json);
    return json;
  }

  public static string SerializeState(
    Guid sessionId,
    WorkbenchStateEnvelope state)
  {
    ArgumentNullException.ThrowIfNull(state);
    // 正常状态保留具名字段。钉图工程、屏蔽框和历史同帧超限时，仅消除
    // 每条历史重复的字段名，不截断摘要或丢弃资源。快照也走同一入口。
    string json = EncodeState(sessionId, state, compactHistory: false);
    if (state.State is PinEditWorkbenchState { History.Entries.Count: > 0 } &&
        Encoding.UTF8.GetByteCount(json) > MaxMessageBytes)
      json = EncodeState(sessionId, state, compactHistory: true);
    EnsureMessageSize(json);
    return json;
  }

  private static string EncodeState(Guid sessionId, WorkbenchStateEnvelope state, bool compactHistory) =>
    JsonSerializer.Serialize(new
    {
      version = WorkbenchProtocol.Version,
      kind = "event",
      id = Guid.NewGuid(),
      type = "app.state",
      payload = new
      {
        sessionId,
        revision = state.Revision,
        scope = state.Scope,
        change = state.Change.ToString().ToLowerInvariant(),
        state = SerializeWorkbenchState(state.State, compactHistory),
      },
    }, SerializerOptions);

  internal static string SerializePdfPreviewFlush(Guid id, Guid session, string documentId) =>
    JsonSerializer.Serialize(new { version = WorkbenchProtocol.Version, kind = "request", id,
      type = "pdf.flushPreview", payload = new { sessionId = session, documentId } }, SerializerOptions);

  internal static (Guid Id, Guid Session, string DocumentId, bool Ok) ParsePdfPreviewFlushResponse(string json)
  {
    EnsureMessageSize(json);
    try
    {
      using JsonDocument document = JsonDocument.Parse(json);
      JsonElement root = document.RootElement;
      EnsureObjectWithFields(root, EnvelopeFields, "preview flush envelope");
      JsonElement payload = root.GetProperty("payload");
      EnsureObjectWithFields(payload, new HashSet<string>(StringComparer.Ordinal) { "sessionId", "documentId", "ok" }, "preview flush payload");
      if (root.GetProperty("version").GetInt32() != WorkbenchProtocol.Version ||
        root.GetProperty("kind").GetString() != "response" || root.GetProperty("type").GetString() != "pdf.flushPreview" ||
        !Guid.TryParse(root.GetProperty("id").GetString(), out Guid id) ||
        !Guid.TryParse(payload.GetProperty("sessionId").GetString(), out Guid session) ||
        !Guid.TryParseExact(payload.GetProperty("documentId").GetString(), "N", out _))
        throw new WorkbenchBridgeProtocolException("Preview flush response identity is invalid.");
      return (id, session, payload.GetProperty("documentId").GetString()!, payload.GetProperty("ok").GetBoolean());
    }
    catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
    { throw new WorkbenchBridgeProtocolException("Preview flush response is invalid.", error); }
  }

  public static WorkbenchCommandEnvelope ParseCommand(
    string json,
    Guid expectedSessionId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(json);
    EnsureMessageSize(json);

    try
    {
      using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
      {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
      });
      JsonElement root = document.RootElement;
      EnsureObjectWithFields(root, EnvelopeFields, "envelope");
      if (root.GetProperty("version").GetInt32() != WorkbenchProtocol.Version ||
          root.GetProperty("kind").GetString() != "request" ||
          root.GetProperty("type").GetString() != "app.command")
      {
        throw new WorkbenchBridgeProtocolException(
          "Workbench bridge command envelope is invalid.");
      }
      if (!Guid.TryParse(root.GetProperty("id").GetString(), out Guid id))
      {
        throw new WorkbenchBridgeProtocolException(
          "Workbench bridge command id is invalid.");
      }

      JsonElement payload = root.GetProperty("payload");
      EnsureObjectWithFields(payload, CommandPayloadFields, "command payload");
      if (!Guid.TryParse(payload.GetProperty("sessionId").GetString(), out Guid sessionId) ||
          sessionId != expectedSessionId)
      {
        throw new WorkbenchBridgeProtocolException(
          "Workbench bridge command session is invalid.");
      }

      JsonElement command = payload.GetProperty("command");
      EnsureObjectWithFields(command, CommandFields, "command");
      string? scope = command.GetProperty("scope").GetString();
      string? action = command.GetProperty("action").GetString();
      JsonElement arguments = command.GetProperty("arguments");
      string? documentId = null; long? documentRevision = null;
      if (scope == "pdf" && action != "open")
      {
        documentId = arguments.GetProperty("documentId").GetString();
        if (!Guid.TryParseExact(documentId, "N", out _)) throw new WorkbenchBridgeProtocolException("PDF document identity is missing or invalid.");
        documentRevision = arguments.GetProperty("documentRevision").GetInt64();
        if (documentRevision < 0) throw new WorkbenchBridgeProtocolException("Invalid PDF revision");
        JsonObject fields = JsonNode.Parse(arguments.GetRawText())!.AsObject(); fields.Remove("documentId"); fields.Remove("documentRevision");
        arguments = JsonSerializer.SerializeToElement(fields);
      }
      WorkbenchCommand typedCommand = ParseTypedCommand(scope, action, arguments);
      if (documentId is not null) typedCommand = new PdfBoundCommand(documentId, typedCommand, documentRevision);
      return new WorkbenchCommandEnvelope(id, typedCommand);
    }
    catch (WorkbenchBridgeProtocolException)
    {
      throw;
    }
    catch (Exception error) when (
      error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench bridge command JSON is invalid.",
        error);
    }
  }

  private static WorkbenchRoute ParseRoute(string? route) => route switch
  {
    "recognition" => WorkbenchRoute.Recognition,
    "imageEdit" => WorkbenchRoute.ImageEdit,
    "batch" => WorkbenchRoute.Batch,
    "imageConversion" => WorkbenchRoute.ImageConversion,
    "qrcode" => WorkbenchRoute.QrCode,
    "pdf" => WorkbenchRoute.Pdf,
    "settings" => WorkbenchRoute.Settings,
    "about" => WorkbenchRoute.About,
    "diagnostics" => WorkbenchRoute.Diagnostics,
    _ => throw new WorkbenchBridgeProtocolException(
      "Workbench bridge route is invalid."),
  };

  private static WorkbenchCommand ParseTypedCommand(
    string? scope,
    string? action,
    JsonElement arguments)
  {
    switch (scope, action)
    {
      case ("settings", "setEditorPreferences"):
        EnsureObjectWithFields(arguments, new HashSet<string>((string[])["preferences"]), "command arguments");
        var editorPreferences = arguments.GetProperty("preferences").Deserialize<EditorPreferences>(EditorPreferencesStore.Json)
          ?? throw new WorkbenchBridgeProtocolException("Invalid editor preferences.");
        try { editorPreferences.Validate(); }
        catch (InvalidDataException error) { throw new WorkbenchBridgeProtocolException("Invalid editor preferences.", error); }
        return new SetEditorPreferencesCommand(editorPreferences);
      case ("settings", "pickImageOutputDirectory"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new PickImageOutputDirectoryCommand();
      case ("settings", "setSelectionToolbar"):
        EnsureObjectWithFields(arguments, new HashSet<string>((string[])["tools"]), "command arguments");
        return new SetSelectionToolbarCommand(ParseSelectionToolbarTools(arguments));
      case ("imageEdit", "savePresetImage"):
      case ("recognition", "savePresetImage"):
        bool boundPreset = arguments.TryGetProperty("sessionId", out _);
        EnsureObjectWithFields(arguments, new HashSet<string>(boundPreset
          ? (string[])["resourceUri", "presetId", "presetBinding", "sessionId", "revision"] : (string[])["resourceUri", "presetId", "presetBinding"]), "command arguments");
        return new SavePresetImageCommand(ReadAnnotationResourceUri(arguments), arguments.GetProperty("presetId").GetString() ?? "", scope!,
          boundPreset ? ParseGuidArgument(arguments, "sessionId") : null, boundPreset ? ParseContentRevision(arguments) : null, ReadPresetBinding(arguments));
      // pinEdit 预设输出与会话强绑定：必须携带 sessionId/revision，
      // 宿主侧拒绝缺失或过期绑定，防止过期钉图快照被写入默认输出。
      case ("pinEdit", "savePresetImage"):
        EnsureObjectWithFields(arguments, new HashSet<string>((string[])["resourceUri", "presetId", "presetBinding", "sessionId", "revision"]), "command arguments");
        return new SavePresetImageCommand(ReadAnnotationResourceUri(arguments), arguments.GetProperty("presetId").GetString() ?? "", "pinEdit",
          ParseGuidArgument(arguments, "sessionId"), ParseContentRevision(arguments), ReadPresetBinding(arguments));
      case ("imageConversion", "createPdf"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "generation", "queueRevision", "itemCount" }, "command arguments");
        long generation = arguments.GetProperty("generation").GetInt64();
        long expectedRevision = arguments.GetProperty("queueRevision").GetInt64();
        int itemCount = arguments.GetProperty("itemCount").GetInt32();
        if (generation < 0 || expectedRevision < 0 || itemCount is < 1 or > 512)
          throw new WorkbenchBridgeProtocolException("Invalid image PDF selection.");
        return new CreateImagePdfCommand(generation, expectedRevision, itemCount);
      case ("imageConversion", "cancelPdf"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "generation" }, "command arguments");
        long cancelGeneration = arguments.GetProperty("generation").GetInt64();
        if (cancelGeneration <= 0) throw new WorkbenchBridgeProtocolException("Invalid image PDF generation.");
        return new CancelImagePdfCommand(cancelGeneration);
      case ("imageConversion", "start"):
        HashSet<string> startFields = ["batchId", "itemCount", "presetBinding"];
        long? queueRevision = null;
        if (arguments.TryGetProperty("queueRevision", out var revisionValue))
        {
          startFields.Add("queueRevision");
          queueRevision = revisionValue.GetInt64();
          if (queueRevision < 0) throw new WorkbenchBridgeProtocolException("Invalid conversion queue revision.");
        }
        EnsureObjectWithFields(arguments, startFields, "command arguments");
        return new StartImageConversionCommand(ParseGuidArgument(arguments, "batchId"),
          arguments.GetProperty("itemCount").GetInt32(), ReadPresetBinding(arguments), queueRevision);
      case ("imageConversion", "cancel"):
        EnsureObjectWithFields(arguments, new HashSet<string>((string[])["batchId"]), "command arguments");
        return new CancelImageConversionCommand(ParseGuidArgument(arguments, "batchId"));
      case ("imageConversion", "convertItem"):
        EnsureObjectWithFields(arguments, new HashSet<string>((string[])["batchId", "requestId", "index"]), "command arguments");
        return new ConvertImageItemCommand(ParseGuidArgument(arguments, "batchId"), ParseGuidArgument(arguments, "requestId"), arguments.GetProperty("index").GetInt32());
      case ("shell", "navigate"):
        EnsureObjectWithFields(arguments, RouteArgumentFields, "command arguments");
        return new NavigateWorkbenchCommand(
          ParseRoute(arguments.GetProperty("route").GetString()));
      case ("imageEdit", "selectImage"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new SelectImageEditFileCommand();
      case ("imageEdit", "readClipboard"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ReadImageEditClipboardCommand();
      case ("imageEdit", "notifyScreenshotRevision"):
        EnsureObjectWithFields(
          arguments, SessionRevisionArgumentFields, "command arguments");
        return new NotifyImageEditRevisionCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("imageEdit", "closeScreenshotSession"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CloseImageEditSessionCommand();
      case ("imageEdit", "copyScreenshotImage"):
        EnsureObjectWithFields(
          arguments, SessionResourceArgumentFields, "command arguments");
        return new CopyImageEditImageCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("imageEdit", "saveScreenshotImage"):
        EnsureObjectWithFields(
          arguments, SessionResourceArgumentFields, "command arguments");
        return new SaveImageEditImageCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("imageEdit", "pinScreenshotImage"):
      {
        // excludeBoxes 可选：无该字段保持旧命令形状（空排除区）。
        bool withExclusions = !HasExactFields(arguments, SessionResourceArgumentFields);
        EnsureObjectWithFields(
          arguments,
          withExclusions ? PinResourceArgumentFields : SessionResourceArgumentFields,
          "command arguments");
        return new PinImageEditImageCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          withExclusions ? ParseExclusionBoxes(arguments) : []);
      }
      case ("imageEdit", "recognizeScreenshotImage"):
        EnsureObjectWithFields(
          arguments, arguments.TryGetProperty("modeId", out _)
            ? ImageRecognitionArgumentFields : arguments.TryGetProperty("intent", out _)
              ? ImageRecognitionIntentArgumentFields : SessionResourceWithExclusionArgumentFields, "command arguments");
        return new RecognizeImageEditImageCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          ParseExclusionBoxes(arguments),
          ParseOptionalImageRecognitionMode(arguments),
          ParseOptionalImageRecognitionIntent(arguments));
      case ("imageEdit", "prepareScreenshotTextLayer"):
        EnsureObjectWithFields(
          arguments, SessionResourceArgumentFields, "command arguments");
        return new PrepareImageEditTextLayerCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("imageEdit", "cancelScreenshotTextLayer"):
        EnsureObjectWithFields(
          arguments, SessionRevisionArgumentFields, "command arguments");
        return new CancelImageEditTextLayerCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("imageEdit", "copyScreenshotSelection"):
        return new CopyImageEditSelectionCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          ParseSelectionText(arguments));
      case ("imageEdit", "copyAnnotatedImage"):
        return new CopyImageEditAnnotatedImageCommand(ParseAnnotationResourceUri(arguments));
      case ("imageEdit", "saveAnnotatedImage"):
        return new SaveImageEditAnnotatedImageCommand(ParseAnnotationResourceUri(arguments));
      case ("imageEdit", "pasteSystemContent"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new PasteImageEditSystemContentCommand();
      case ("imageEdit", "ackImport"):
        EnsureObjectWithFields(arguments, ImportRequestArgumentFields, "command arguments");
        return new AckImageEditImportCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          ParseImportRequestId(arguments));
      case ("imageEdit", "rejectProjectOpen"):
        EnsureObjectWithFields(arguments, RejectProjectOpenArgumentFields, "command arguments");
        return new RejectImageEditProjectOpenCommand(
          ParseGuidArgument(arguments, "pendingId"),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("imageEdit", "rejectImport"):
        EnsureObjectWithFields(arguments, ImportRequestArgumentFields, "command arguments");
        return new RejectImageEditImportCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          ParseImportRequestId(arguments));
      case ("imageEdit", "releaseAssets"):
        EnsureObjectWithFields(arguments, ReleaseAssetsArgumentFields, "command arguments");
        return new ReleaseImageEditAssetsCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseReleasedImportAssets(arguments));
      case ("imageEdit", "saveProject"):
        EnsureObjectWithFields(arguments, SaveProjectArgumentFields, "command arguments");
        return new SaveImageEditProjectCommand(
          ParseProjectContributionId(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("imageEdit", "openProject"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new OpenImageEditProjectCommand();
      case ("imageEdit", "ackProjectOpen"):
        EnsureObjectWithFields(arguments, AckProjectOpenArgumentFields, "command arguments");
        long openGeneration = arguments.GetProperty("generation").GetInt64();
        if (openGeneration is < 0 or > 1_000_000_000)
          throw new WorkbenchBridgeProtocolException("Project open generation is invalid.");
        return new AckImageEditProjectOpenCommand(
          ParseGuidArgument(arguments, "pendingId"),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          openGeneration);
      // ---- #238 pinEdit：仅实现有真实消费者的动作（C6：无空命令）。 ----
      case ("pinEdit", "notifyScreenshotRevision"):
        EnsureObjectWithFields(
          arguments, SessionRevisionArgumentFields, "command arguments");
        return new NotifyPinEditRevisionCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("pinEdit", "closeScreenshotSession"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ClosePinEditSessionCommand();
      case ("pinEdit", "copyScreenshotImage"):
        EnsureObjectWithFields(
          arguments, SessionResourceArgumentFields, "command arguments");
        return new CopyPinEditImageCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("pinEdit", "saveScreenshotImage"):
        EnsureObjectWithFields(
          arguments, SessionResourceArgumentFields, "command arguments");
        return new SavePinEditImageCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("pinEdit", "copyAnnotatedImage"):
        return new CopyPinEditAnnotatedImageCommand(ParseAnnotationResourceUri(arguments));
      case ("pinEdit", "saveAnnotatedImage"):
        return new SavePinEditAnnotatedImageCommand(ParseAnnotationResourceUri(arguments));
      case ("pinEdit", "rejectProjectRestore"):
        EnsureObjectWithFields(arguments, RejectProjectOpenArgumentFields, "command arguments");
        return new RejectPinProjectRestoreCommand(ParseGuidArgument(arguments, "pendingId"),
          ParseGuidArgument(arguments, "sessionId"), ParseContentRevision(arguments));
      case ("pinEdit", "applySnapshot"):
        EnsureObjectWithFields(arguments, ApplySnapshotArgumentFields, "command arguments");
        return new ApplyPinEditSnapshotCommand(
          ParseProjectContributionId(arguments),
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          arguments.TryGetProperty("excludeBoxes", out _) ? ParseExclusionBoxes(arguments) : null);
      case ("pinEdit", "ackImport"):
        EnsureObjectWithFields(arguments, ImportRequestArgumentFields, "command arguments");
        return new AckPinEditImportCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          ParseImportRequestId(arguments));
      case ("pinEdit", "rejectImport"):
        EnsureObjectWithFields(arguments, ImportRequestArgumentFields, "command arguments");
        return new RejectPinEditImportCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          ParseImportRequestId(arguments));
      case ("pinEdit", "releaseAssets"):
        EnsureObjectWithFields(arguments, ReleaseAssetsArgumentFields, "command arguments");
        return new ReleasePinEditAssetsCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseReleasedImportAssets(arguments));
      case ("pinEdit", "showManager"):
        EnsureObjectWithFields(arguments, EmptyFields, "show pin manager arguments");
        return new ShowPinManagerCommand();
      case ("pinEdit", "setHistoryEnabled"):
        EnsureObjectWithFields(arguments, EnabledArgumentFields, "command arguments");
        if (arguments.GetProperty("enabled").ValueKind != JsonValueKind.True &&
          arguments.GetProperty("enabled").ValueKind != JsonValueKind.False)
          throw new WorkbenchBridgeProtocolException("Pin history enabled flag is invalid.");
        return new SetPinHistoryEnabledCommand(arguments.GetProperty("enabled").GetBoolean());
      case ("pinEdit", "listHistory"):
        EnsureObjectWithFields(arguments, ListHistoryArgumentFields, "command arguments");
        return new ListPinHistoryCommand(ParseHistoryQuery(arguments));
      case ("pinEdit", "previewHistoryText"):
        EnsureObjectWithFields(arguments, EntryIdArgumentFields, "command arguments");
        return new PreviewPinHistoryTextCommand(
          arguments.GetProperty("entryId").ValueKind == JsonValueKind.Null ? null : ParseHistoryEntryId(arguments));
      case ("pinEdit", "copyHistoryText"):
        EnsureObjectWithFields(arguments, ResourceUriArgumentFields, "command arguments");
        return new CopyPinHistoryTextCommand(ParseResultResourceUri(arguments));
      case ("pinEdit", "reopenHistoryEntry"):
        EnsureObjectWithFields(arguments, EntryIdArgumentFields, "command arguments");
        return new ReopenPinHistoryEntryCommand(ParseHistoryEntryId(arguments));
      case ("pinEdit", "deleteHistoryEntry"):
        EnsureObjectWithFields(arguments, EntryIdArgumentFields, "command arguments");
        return new DeletePinHistoryEntryCommand(ParseHistoryEntryId(arguments));
      case ("pinEdit", "clearHistory"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ClearPinHistoryCommand();
      case ("recognition", "pasteSystemContent"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new PasteScreenshotSystemContentCommand();
      case ("recognition", "ackImport"):
        EnsureObjectWithFields(arguments, ImportRequestArgumentFields, "command arguments");
        return new AckScreenshotImportCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          ParseImportRequestId(arguments));
      case ("recognition", "rejectImport"):
        EnsureObjectWithFields(arguments, ImportRequestArgumentFields, "command arguments");
        return new RejectScreenshotImportCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          ParseImportRequestId(arguments));
      case ("recognition", "releaseAssets"):
        EnsureObjectWithFields(arguments, ReleaseAssetsArgumentFields, "command arguments");
        return new ReleaseScreenshotAssetsCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseReleasedImportAssets(arguments));
      case ("recognition", "saveProject"):
        EnsureObjectWithFields(arguments, SaveProjectArgumentFields, "command arguments");
        return new SaveScreenshotProjectCommand(
          ParseProjectContributionId(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("recognition", "selectImage"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new SelectRecognitionImageCommand();
      case ("recognition", "readClipboard"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ReadRecognitionClipboardCommand();
      case ("recognition", "openImageForEdit"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new OpenRecognitionImageForEditCommand();
      case ("recognition", "pasteImageForEdit"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new PasteRecognitionImageForEditCommand();
      case ("recognition", "captureScreen"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CaptureRecognitionScreenCommand();
      case ("recognition", "captureScreenshotSession"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CaptureScreenshotSessionCommand();
      case ("recognition", "captureScreenshotTextSession"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CaptureScreenshotTextSessionCommand();
      case ("recognition", "captureScrollingScreenshot"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CaptureScrollingScreenshotCommand();
      case ("recognition", "closeScreenshotSession"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CloseScreenshotSessionCommand();
      case ("recognition", "notifyScreenshotRevision"):
        EnsureObjectWithFields(
          arguments, SessionRevisionArgumentFields, "command arguments");
        return new NotifyScreenshotSessionRevisionCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("recognition", "copyScreenshotImage"):
        EnsureObjectWithFields(
          arguments, SessionResourceArgumentFields, "command arguments");
        return new CopyScreenshotImageCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("recognition", "saveScreenshotImage"):
        EnsureObjectWithFields(
          arguments, SessionResourceArgumentFields, "command arguments");
        return new SaveScreenshotImageCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("recognition", "pinScreenshotImage"):
      {
        // excludeBoxes 可选：无该字段保持旧命令形状（空排除区）。
        bool withExclusions = !HasExactFields(arguments, SessionResourceArgumentFields);
        EnsureObjectWithFields(
          arguments,
          withExclusions ? PinResourceArgumentFields : SessionResourceArgumentFields,
          "command arguments");
        return new PinScreenshotImageCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          withExclusions ? ParseExclusionBoxes(arguments) : []);
      }
      case ("recognition", "recognizeScreenshotImage"):
        EnsureObjectWithFields(
          arguments, arguments.TryGetProperty("modeId", out _)
            ? ImageRecognitionArgumentFields : arguments.TryGetProperty("intent", out _)
              ? ImageRecognitionIntentArgumentFields : SessionResourceWithExclusionArgumentFields, "command arguments");
        return new RecognizeScreenshotImageCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          ParseExclusionBoxes(arguments),
          ParseOptionalImageRecognitionMode(arguments),
          ParseOptionalImageRecognitionIntent(arguments));
      case ("recognition", "prepareScreenshotTextLayer"):
        EnsureObjectWithFields(
          arguments, SessionResourceArgumentFields, "command arguments");
        return new PrepareScreenshotTextLayerCommand(
          ReadAnnotationResourceUri(arguments),
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("recognition", "cancelScreenshotTextLayer"):
        EnsureObjectWithFields(
          arguments, SessionRevisionArgumentFields, "command arguments");
        return new CancelScreenshotTextLayerCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments));
      case ("recognition", "copyScreenshotSelection"):
        return new CopyScreenshotSelectionCommand(
          ParseGuidArgument(arguments, "sessionId"),
          ParseContentRevision(arguments),
          ParseSelectionText(arguments));
      case ("recognition", "cancel"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CancelRecognitionCommand();
      case ("recognition", "renewResult"):
        EnsureObjectWithFields(arguments, ResourceUriArgumentFields, "command arguments");
        return new RenewRecognitionTextCommand(ParseResultResourceUri(arguments), RestoreReview: true);
      case ("recognition", "renewText"):
        EnsureObjectWithFields(arguments, ResourceUriArgumentFields, "command arguments");
        return new RenewRecognitionTextCommand(ParseResultResourceUri(arguments));
      case ("recognition", "copy"):
        return new CopyRecognitionResultCommand(ParseFormat(
          arguments,
          ["plain", "markdown", "rich"]));
      case ("recognition", "copyStructured"):
        return ParseStructuredCopy(arguments);
      case ("recognition", "copyLines"):
      {
        EnsureObjectWithFields(arguments, LinesCopyArgumentFields, "command arguments");
        string? linesMode = arguments.GetProperty("mode").GetString();
        if (linesMode is not ("raw" or "line" or "merged" or "smart"))
          throw new WorkbenchBridgeProtocolException(
            "Workbench recognition line copy mode is invalid.");
        return new CopyRecognitionLinesCommand(
          ParseResultResourceUri(arguments),
          linesMode);
      }
      case ("recognition", "copyMatchingLines"):
      {
        EnsureObjectWithFields(arguments, MatchingLinesCopyArgumentFields, "command arguments");
        JsonElement indexes = arguments.GetProperty("lineIndexes");
        if (indexes.ValueKind != JsonValueKind.Array ||
          indexes.GetArrayLength() is < 1 or > RecognitionLinesBlock.MaximumLines)
          throw new WorkbenchBridgeProtocolException("Invalid matching line count.");
        var lines = new List<int>(indexes.GetArrayLength());
        foreach (JsonElement index in indexes.EnumerateArray())
        {
          if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int value) ||
            value is < 0 or >= RecognitionLinesBlock.MaximumLines ||
            (lines.Count > 0 && value <= lines[^1]))
            throw new WorkbenchBridgeProtocolException("Invalid matching line index.");
          lines.Add(value);
        }
        return new CopyMatchingRecognitionLinesCommand(ParseResultResourceUri(arguments), lines);
      }
      case ("recognition", "copyStructuredCells"):
      {
        EnsureObjectWithFields(arguments, CellsCopyArgumentFields, "command arguments");
        int cellsBlockIndex = arguments.GetProperty("blockIndex").GetInt32();
        if (cellsBlockIndex is < 0 or > 4095)
          throw new WorkbenchBridgeProtocolException(
            "Workbench structured block index is invalid.");
        int rowStart = arguments.GetProperty("rowStart").GetInt32();
        int rowEnd = arguments.GetProperty("rowEnd").GetInt32();
        int columnStart = arguments.GetProperty("columnStart").GetInt32();
        int columnEnd = arguments.GetProperty("columnEnd").GetInt32();
        if (rowStart < 0 || columnStart < 0 || rowEnd < rowStart || columnEnd < columnStart ||
          rowEnd >= StructuredResultClipboard.MaxRows || columnEnd >= StructuredResultClipboard.MaxColumns)
          throw new WorkbenchBridgeProtocolException(
            "Workbench structured cell range is invalid.");
        return new CopyStructuredCellsCommand(
          ParseResultResourceUri(arguments),
          cellsBlockIndex,
          rowStart,
          rowEnd,
          columnStart,
          columnEnd);
      }
      case ("batch", "updateStructureCells"):
      case ("pdf", "updateStructureCells"):
      case ("recognition", "updateTableCells"):
      {
        EnsureObjectWithFields(arguments, TableRangeEditArgumentFields, "command arguments");
        int blockIndex = arguments.GetProperty("blockIndex").GetInt32();
        JsonElement changes = arguments.GetProperty("edits");
        if (blockIndex is < 0 or > 4095 || changes.ValueKind != JsonValueKind.Array ||
          changes.GetArrayLength() is < 1 or > 1024)
          throw new WorkbenchBridgeProtocolException("Workbench table range edit is invalid.");
        var edits = new List<Wire.TableCellChange>(changes.GetArrayLength());
        var anchors = new HashSet<(int, int)>();
        foreach (JsonElement change in changes.EnumerateArray())
        {
          EnsureObjectWithFields(change, TableCellChangeFields, "table cell change");
          var edit = ParseTableCellChange(change);
          if (!anchors.Add((edit.Row, edit.Column)))
            throw new WorkbenchBridgeProtocolException("Workbench table range contains duplicate anchors.");
          edits.Add(edit);
        }
        var command = new UpdateRecognitionTableCellsCommand(ParseResultResourceUri(arguments), blockIndex, edits);
        return scope switch
        {
          "pdf" => new EditPdfStructureTableCommand(command),
          "batch" => new EditBatchTableCommand(command),
          _ => command,
        };
      }
      case ("batch", "updateStructureCell"):
      case ("pdf", "updateStructureCell"):
      case ("recognition", "updateTableCell"):
      {
        EnsureObjectWithFields(arguments, TableCellEditArgumentFields, "command arguments");
        int blockIndex = arguments.GetProperty("blockIndex").GetInt32();
        if (blockIndex is < 0 or > 4095)
          throw new WorkbenchBridgeProtocolException("Workbench structured block index is invalid.");
        var edit = ParseTableCellChange(arguments);
        var command = new UpdateRecognitionTableCellCommand(
          ParseResultResourceUri(arguments), blockIndex, edit.Row, edit.Column, edit.ExpectedOldText, edit.NewText);
        return scope switch
        {
          "pdf" => new EditPdfStructureTableCommand(command),
          "batch" => new EditBatchTableCommand(command),
          _ => command,
        };
      }
      case ("pdf", "exportStructure"):
      {
        string structureFormat = ParseFormat(arguments, ["text", "markdown", "html", "docx", "xlsx"], StructuredExportArgumentFields);
        return new ExportPdfStructureCommand(ParseResultResourceUri(arguments), structureFormat switch
        {
          "docx" => ResultExportFormat.Docx,
          "html" => ResultExportFormat.Html,
          "markdown" => ResultExportFormat.Markdown,
          "xlsx" => ResultExportFormat.Xlsx,
          _ => ResultExportFormat.Text,
        });
      }
      case ("recognition", "updateLine"):
      {
        EnsureObjectWithFields(arguments, LineEditArgumentFields, "command arguments");
        int lineIndex = arguments.GetProperty("lineIndex").GetInt32();
        string? expectedOldText = arguments.GetProperty("expectedOldText").GetString();
        string? editedText = arguments.GetProperty("newText").GetString();
        if (lineIndex < 0 || lineIndex > 9999 ||
          expectedOldText is null || expectedOldText.Length > 10_000 ||
          string.IsNullOrWhiteSpace(editedText) || editedText.Length > 10_000)
          throw new WorkbenchBridgeProtocolException(
            "Workbench recognition line edit is invalid.");
        return new UpdateRecognitionLineCommand(
          ParseResultResourceUri(arguments),
          lineIndex,
          expectedOldText,
          editedText);
      }
      case ("recognition", "export"):
      {
        if (arguments.TryGetProperty("resourceUri", out _))
          return new ExportRecognitionResultCommand(
            ParseFormat(arguments, ["xlsx_numeric"], StructuredExportArgumentFields),
            ResourceUri: ParseResultResourceUri(arguments));
        // textMode 可选：lines 结果按选定排版模式重建导出文本（宿主权威）。
        bool withTextMode = arguments.TryGetProperty("textMode", out _);
        string exportFormat = ParseFormat(arguments, ["text", "markdown", "html", "docx", "xlsx"],
          withTextMode ? ExportArgumentFields : FormatArgumentFields);
        string? textMode = null;
        if (withTextMode)
        {
          textMode = arguments.GetProperty("textMode").GetString();
          if (textMode is not ("raw" or "line" or "merged" or "smart"))
            throw new WorkbenchBridgeProtocolException(
              "Workbench recognition export text mode is invalid.");
        }
        return new ExportRecognitionResultCommand(
          exportFormat,
          textMode);
      }
      case ("recognition", "copyAnnotatedImage"):
        return new CopyAnnotatedImageCommand(ParseAnnotationResourceUri(arguments));
      case ("recognition", "saveAnnotatedImage"):
        return new SaveAnnotatedImageCommand(ParseAnnotationResourceUri(arguments));
      case ("imageConversion", "addFiles"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new AddImageConversionFilesCommand();
      case ("imageConversion", "clear"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ClearImageConversionCommand();
      case ("imageConversion", "removeItem"):
        EnsureObjectWithFields(arguments, BatchItemArgumentFields, "command arguments");
        return new RemoveImageConversionItemCommand(ParseGuidArgument(arguments, "itemId"));
      case ("imageConversion", "moveItem"):
        EnsureObjectWithFields(arguments, BatchMoveArgumentFields, "command arguments");
        int imageDelta = arguments.GetProperty("delta").GetInt32();
        if (imageDelta is not (-1 or 1)) throw new WorkbenchBridgeProtocolException("Invalid image move delta.");
        return new MoveImageConversionItemCommand(ParseGuidArgument(arguments, "itemId"), imageDelta);
      case ("imageConversion", "setWindow"):
        return new SetImageConversionWindowCommand(ParseWindowStart(arguments));
      case ("batch", "addFiles"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new AddBatchFilesCommand();
      case ("batch", "exportAll"):
        return new ExportBatchCommand(ParseFormat(
          arguments,
          ["text", "markdown", "html", "docx", "xlsx"]));
      case ("batch", "start"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new StartBatchCommand();
      case ("batch", "cancel"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CancelBatchCommand();
      case ("batch", "clear"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ClearBatchCommand();
      case ("batch", "moveItem"):
        EnsureObjectWithFields(arguments, BatchMoveArgumentFields, "command arguments");
        int delta = arguments.GetProperty("delta").GetInt32();
        if (delta is not (-1 or 1))
        {
          throw new WorkbenchBridgeProtocolException(
            "Workbench batch move delta is invalid.");
        }
        return new MoveBatchItemCommand(
          ParseGuidArgument(arguments, "itemId"),
          delta);
      case ("batch", "setItemPageRange"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "itemId", "pageRange" }, "command arguments");
        return new SetBatchItemPageRangeCommand(ParseGuidArgument(arguments, "itemId"),
          arguments.GetProperty("pageRange").GetString());
      case ("batch", "removeItem"):
        EnsureObjectWithFields(arguments, BatchItemArgumentFields, "command arguments");
        return new RemoveBatchItemCommand(ParseGuidArgument(arguments, "itemId"));
      case ("batch", "setWindow"):
        return new SetBatchWindowCommand(ParseWindowStart(arguments));
      case ("batch", "setTaskModelPreset"):
        return new SetBatchTaskModelPresetCommand(ParseTaskModelPreset(arguments));
      case ("batch", "setTaskEngine"):
        return new SetBatchTaskEngineCommand(ParseTaskEngine(arguments));
      case ("pdf", "setTaskModelPreset"):
        return new SetPdfTaskModelPresetCommand(ParseTaskModelPreset(arguments));
      case ("pdf", "setTaskEngine"):
        return new SetPdfTaskEngineCommand(ParseTaskEngine(arguments));
      case ("pdf", "activateDocument"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments"); return new ActivatePdfDocumentCommand();
      case ("pdf", "saveAs"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments"); return new SavePdfAsCommand();
      case ("pdf", "exportDocuments"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "modifiedOnly", "retry" }, "command arguments");
        return new ExportPdfDocumentsCommand(arguments.GetProperty("modifiedOnly").GetBoolean(), arguments.GetProperty("retry").GetBoolean());
      case ("pdf", "exportPages"):
        EnsureObjectWithFields(arguments, PagesArgumentFields, "command arguments");
        var copyPages = ParsePageIndexes(arguments.GetProperty("pages"));
        if (copyPages.Count == 0) throw new WorkbenchBridgeProtocolException("Select pages before exporting a copy.");
        return new ExportPdfPagesCommand(copyPages);
      case ("pdf", "cancelExport"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments"); return new CancelPdfExportCommand();
      case ("pdf", "setPreviewPosition"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "position" }, "command arguments");
        JsonElement position = arguments.GetProperty("position");
        var positionFields = new HashSet<string> { "zoom", "left", "top", "showBoxes", "block", "draft", "revision", "page" };
        if (position.ValueKind == JsonValueKind.Object && position.TryGetProperty("originalText", out _)) positionFields.Add("originalText");
        EnsureObjectWithFields(position, positionFields, "PDF preview position");
        PdfPreviewPosition view = position.Deserialize<PdfPreviewPosition>(SerializerOptions) ?? throw new WorkbenchBridgeProtocolException("Missing PDF position");
        if (!double.IsFinite(view.Left) || !double.IsFinite(view.Top) || view.Left < 0 || view.Top < 0 || view.Zoom is { } zoom && (!double.IsFinite(zoom) || zoom < .01 || zoom > 8) || view.Draft is null || view.Draft.Length > 65536 || view.Block is < 0 ||
          view.OriginalText is { } original && (original.Length > 2000 || view.Block is null))
          throw new WorkbenchBridgeProtocolException("Invalid PDF position");
        return new SetPdfPreviewPositionCommand(view);
      case ("pdf", "open"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new OpenPdfCommand();
      case ("pdf", "rotate"):
        return ParseRotate(arguments);
      case ("pdf", "orient"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "range", "landscape" }, "command arguments");
        return new OrientPdfCommand(ParsePdfRange(arguments), arguments.GetProperty("landscape").GetBoolean());
      case ("pdf", "correctOrientation"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "range" }, "command arguments");
        return new CorrectPdfOrientationCommand(ParsePdfRange(arguments));
      case ("pdf", "insertBlank"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "afterIndex", "width", "height", "revision" }, "command arguments");
        double width = arguments.GetProperty("width").GetDouble(), height = arguments.GetProperty("height").GetDouble();
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
          throw new WorkbenchBridgeProtocolException("PDF page size is invalid.");
        return new InsertPdfBlankCommand(arguments.GetProperty("afterIndex").GetInt32(), width, height, arguments.GetProperty("revision").GetInt64());
      case ("pdf", "insertFrom"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "afterIndex", "revision" }, "command arguments");
        return new InsertPdfFromCommand(arguments.GetProperty("afterIndex").GetInt32(), arguments.GetProperty("revision").GetInt64());
      case ("pdf", "movePage"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "fromIndex", "toIndex", "revision" }, "command arguments");
        return new MovePdfPageCommand(arguments.GetProperty("fromIndex").GetInt32(), arguments.GetProperty("toIndex").GetInt32(), arguments.GetProperty("revision").GetInt64());
      case ("pdf", "close"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ClosePdfCommand();
      case ("pdf", "deletePages"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new DeletePdfPagesCommand();
      case ("pdf", "ocrPages"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new OcrPdfPagesCommand();
      case ("pdf", "addTextLayers"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "range", "overwrite" }, "command arguments");
        string? range = arguments.GetProperty("range").GetString();
        if (range is not ("selected" or "all" or "unlayered"))
          throw new WorkbenchBridgeProtocolException("PDF range is invalid.");
        return new AddPdfTextLayersCommand(range, arguments.GetProperty("overwrite").GetBoolean());
      case ("pdf", "deleteTextLayers"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "pages", "revision", "confirmed" }, "command arguments");
        if (!arguments.GetProperty("confirmed").GetBoolean())
          throw new WorkbenchBridgeProtocolException("PDF deletion requires confirmation.");
        return new DeletePdfTextLayersCommand(ParsePageIndexes(arguments.GetProperty("pages")), arguments.GetProperty("revision").GetInt64());
      case ("pdf", "cancel"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CancelPdfCommand();
      case ("pdf", "setProcessingSettings"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "settings" }, "command arguments");
        JsonElement pdfSettings = arguments.GetProperty("settings");
        EnsureObjectWithFields(pdfSettings, new HashSet<string> { "renderDpi", "maxPixels", "fontSizeRatio", "fontSizeRetryCount", "fontSizeShrinkFactor", "minFontSize", "compressOnSave", "cleanOnSave" }, "PDF settings");
        PdfProcessingSettings processingSettings = pdfSettings.Deserialize<PdfProcessingSettings>(SerializerOptions)
          ?? throw new WorkbenchBridgeProtocolException("PDF settings missing.");
        processingSettings.Validate();
        return new SetPdfProcessingSettingsCommand(processingSettings);
      case ("pdf", "save"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new SavePdfCommand();
      case ("pdf", "selectPages"):
        EnsureObjectWithFields(arguments, PagesArgumentFields, "command arguments");
        return new SelectPdfPagesCommand(ParsePageIndexes(
          arguments.GetProperty("pages")));
      case ("pdf", "selectAll"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "selected" }, "command arguments");
        return new SelectAllPdfPagesCommand(arguments.GetProperty("selected").GetBoolean());
      case ("pdf", "selectPage"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "page", "selected" }, "command arguments");
        return new SelectPdfPageCommand(arguments.GetProperty("page").GetInt32(), arguments.GetProperty("selected").GetBoolean());
      case ("pdf", "setCurrentPage"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "page" }, "command arguments");
        return new SetCurrentPdfPageCommand(arguments.GetProperty("page").GetInt32());
      case ("pdf", "setDemand"):
        return ParseSetPdfDemand(arguments);
      case ("pdf", "updateBlockText"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "page", "blockIndex", "newText", "expectedOldText", "revision", "sessionId" }, "command arguments");
        string? expectedOld = arguments.GetProperty("expectedOldText").GetString();
        string? pdfSession = arguments.GetProperty("sessionId").GetString();
        string newText = arguments.GetProperty("newText").GetString()!;
        if (string.IsNullOrWhiteSpace(newText) || expectedOld is null || string.IsNullOrWhiteSpace(pdfSession))
          throw new WorkbenchBridgeProtocolException("PDF block text is invalid.");
        return new UpdatePdfBlockTextCommand(
          arguments.GetProperty("page").GetInt32(),
          arguments.GetProperty("blockIndex").GetInt32(),
          newText,
          expectedOld,
          arguments.GetProperty("revision").GetInt64(), pdfSession);
      case ("pdf", "retryPageInspect"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new RetryPdfPageInspectCommand();
      case ("pdf", "setWindow"):
        return new SetPdfWindowCommand(ParseWindowStart(arguments));
      case ("qrcode", "generate"):
        bool extendedQr = !HasExactFields(arguments, TextArgumentFields);
        EnsureObjectWithFields(arguments, extendedQr ? QrGenerateFields : TextArgumentFields, "command arguments");
        string? text = arguments.GetProperty("text").GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
          throw new WorkbenchBridgeProtocolException(
            "Workbench QR code text is invalid.");
        }
        string format = extendedQr ? arguments.GetProperty("format").GetString()! : "qrcode";
        string captionMode = extendedQr ? arguments.GetProperty("captionMode").GetString()! : "off";
        string captionText = extendedQr ? arguments.GetProperty("captionText").GetString()! : "";
        if (format is not ("qrcode" or "code128" or "ean13") ||
            captionMode is not ("off" or "payload" or "custom") || captionText is null)
          throw new WorkbenchBridgeProtocolException("Workbench code generation options are invalid.");
        return new GenerateQrCodeCommand(text, format, captionMode, captionText);
      case ("qrcode", "decodeCurrent"):
        EnsureObjectWithFields(arguments, ForceArgumentFields, "command arguments");
        return new DecodeCurrentQrCodeCommand(arguments.GetProperty("force").GetBoolean());
      case ("qrcode", "copyImage"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CopyQrCodeImageCommand();
      case ("qrcode", "decode"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new DecodeQrCodeCommand();
      case ("qrcode", "decodeClipboard"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new DecodeQrCodeClipboardCommand();
      case ("qrcode", "cancel"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CancelQrCodeCommand();
      case ("qrcode", "clear"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ClearQrCodeCommand();
      case ("qrcode", "save"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new SaveQrCodeCommand();
      case ("qrcode", "openUrl"):
        EnsureObjectWithFields(arguments, UrlArgumentFields, "command arguments");
        string? url = arguments.GetProperty("url").GetString();
        if (!IsAllowedWebUri(url))
        {
          throw new WorkbenchBridgeProtocolException(
            "Workbench QR code URL is invalid.");
        }
        return new OpenQrCodeUrlCommand(url!);
      case ("about", "openProject"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new OpenProjectPageCommand();
      case ("settings", "refreshRuntime"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new RefreshRuntimeCommand();
      case ("settings", "setRecognitionDevice"):
        EnsureObjectWithFields(arguments, DeviceArgumentFields, "command arguments");
        JsonElement deviceField = arguments.GetProperty("device");
        string? device = deviceField.ValueKind == JsonValueKind.String ? deviceField.GetString() : null;
        return device is "auto" or "cpu" or "directml"
          ? new SetRecognitionDeviceCommand(device)
          : throw new WorkbenchBridgeProtocolException("未知的识别计算设备。");
      case ("settings", "setTheme"):
        EnsureObjectWithFields(arguments, ThemeArgumentFields, "command arguments");
        return new SetThemeCommand(ParseTheme(
          arguments.GetProperty("theme").GetString()));
      case ("settings", "setStartup"):
        EnsureObjectWithFields(arguments, EnabledArgumentFields, "command arguments");
        return new SetStartupCommand(arguments.GetProperty("enabled").GetBoolean());
      case ("settings", "setMinimizeToTray"):
        EnsureObjectWithFields(arguments, EnabledArgumentFields, "command arguments");
        return new SetMinimizeToTrayCommand(arguments.GetProperty("enabled").GetBoolean());
      case ("settings", "beginHotkeyRecording"):
        EnsureObjectWithFields(arguments, RecordingArgumentFields, "command arguments");
        return new BeginHotkeyRecordingCommand(ParseGuidArgument(arguments, "recordingId"));
      case ("settings", "endHotkeyRecording"):
        EnsureObjectWithFields(arguments, RecordingArgumentFields, "command arguments");
        return new EndHotkeyRecordingCommand(ParseGuidArgument(arguments, "recordingId"));
      case ("settings", "setActionHotkey"):
        bool hasHotkey = !HasExactFields(arguments, ActionIdArgumentFields);
        if (hasHotkey)
        {
          EnsureObjectWithFields(arguments, ActionHotkeyArgumentFields, "command arguments");
        }
        else
        {
          EnsureObjectWithFields(arguments, ActionIdArgumentFields, "command arguments");
        }
        string? actionHotkey = hasHotkey
          ? arguments.GetProperty("hotkey").GetString()
          : null;
        if (actionHotkey is not null &&
          (actionHotkey.Length == 0 || actionHotkey.Length > 64))
        {
          throw new WorkbenchBridgeProtocolException(
            "Workbench action hotkey is invalid.");
        }
        return new SetActionHotkeyCommand(
          ParseActionId(arguments),
          actionHotkey);
      case ("settings", "resetActionHotkey"):
        EnsureObjectWithFields(arguments, ActionIdArgumentFields, "command arguments");
        return new ResetActionHotkeyCommand(ParseActionId(arguments));
      case ("settings", "setFloatingToolbarEnabled"):
        EnsureObjectWithFields(arguments, EnabledArgumentFields, "command arguments");
        return new SetFloatingToolbarEnabledCommand(
          arguments.GetProperty("enabled").GetBoolean());
      case ("settings", "setFloatingToolbarLayout"):
        EnsureObjectWithFields(arguments, ToolbarLayoutArgumentFields, "command arguments");
        return new SetFloatingToolbarLayoutCommand(
          ParseToolbarEdge(arguments.GetProperty("edge").GetString()),
          arguments.GetProperty("autoHide").GetBoolean());
      case ("settings", "setFloatingToolbarPreferences"):
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.EnumerateObject().Any() ||
          arguments.EnumerateObject().Any(field => !ToolbarPreferencesArgumentFields.Contains(field.Name)))
        {
          throw new WorkbenchBridgeProtocolException("Workbench floating toolbar preference is invalid.");
        }
        int? lingerMs = null;
        int? peekPixels = null;
        string? toolbarTheme = null;
        if (arguments.TryGetProperty("lingerMs", out JsonElement delayArgument))
        {
          if (delayArgument.ValueKind != JsonValueKind.Number || !delayArgument.TryGetInt32(out int delay) ||
            delay is < 100 or > 5000)
          {
            throw new WorkbenchBridgeProtocolException("Workbench floating toolbar preference is invalid.");
          }
          lingerMs = delay;
        }
        if (arguments.TryGetProperty("theme", out JsonElement themeArgument))
        {
          toolbarTheme = themeArgument.GetString();
          if (toolbarTheme is not ("system" or "light" or "dark"))
          {
            throw new WorkbenchBridgeProtocolException("Workbench floating toolbar preference is invalid.");
          }
        }
        if (arguments.TryGetProperty("peekPixels", out JsonElement peekArgument))
        {
          if (peekArgument.ValueKind != JsonValueKind.Number || !peekArgument.TryGetInt32(out int pixels) ||
            pixels is < 1 or > 20)
          {
            throw new WorkbenchBridgeProtocolException("Workbench floating toolbar preference is invalid.");
          }
          peekPixels = pixels;
        }
        return new SetFloatingToolbarPreferencesCommand(lingerMs, toolbarTheme, peekPixels);
      case ("settings", "showFloatingToolbar"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ShowFloatingToolbarCommand();
      case ("settings", "hideFloatingToolbar"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new HideFloatingToolbarCommand();
      case ("settings", "setSource"):
        bool hasSourceId = !HasExactFields(arguments, SourceKindOnlyFields);
        if (hasSourceId)
        {
          EnsureObjectWithFields(arguments, SourceArgumentFields, "command arguments");
        }
        else
        {
          EnsureObjectWithFields(arguments, SourceKindOnlyFields, "command arguments");
        }
        string kind = arguments.GetProperty("kind").GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(kind) || kind.Length > 64)
        {
          throw new WorkbenchBridgeProtocolException("Workbench source kind is invalid.");
        }
        string? sourceId = hasSourceId
          ? arguments.GetProperty("sourceId").GetString()
          : null;
        if (sourceId is not null && (sourceId.Length == 0 || sourceId.Length > 64))
        {
          throw new WorkbenchBridgeProtocolException("Workbench source id is invalid.");
        }
        return new SetDownloadSourceCommand(kind, sourceId);
      case ("settings", "setWorkerIdle"):
        EnsureObjectWithFields(arguments, new HashSet<string> { "paddleSeconds", "mineruSeconds" }, "command arguments");
        JsonElement paddleIdleElement = arguments.GetProperty("paddleSeconds");
        JsonElement mineruIdleElement = arguments.GetProperty("mineruSeconds");
        if (paddleIdleElement.ValueKind != JsonValueKind.Number || !paddleIdleElement.TryGetInt32(out int paddleSeconds) || paddleSeconds < 0 ||
            mineruIdleElement.ValueKind != JsonValueKind.Number || !mineruIdleElement.TryGetInt32(out int mineruSeconds) || mineruSeconds < 0)
          throw new WorkbenchBridgeProtocolException("空闲时间须为 0 到 2147483647 的整数秒。");
        return new SetWorkerIdleCommand(paddleSeconds, mineruSeconds);
      case ("settings", "setMineruConnection"):
        return ParseMineruConnection(arguments);
      case ("settings", "setMineruRecognition"):
        return ParseMineruRecognition(arguments);
      case ("settings", "setDefaultRecognitionMode"):
        return ParseDefaultRecognitionMode(arguments);
      case ("settings", "setVlRegion"):
        return ParseVlRegion(arguments);
      case ("settings", "setVlDevice"):
        EnsureObjectWithFields(arguments, VlDeviceFields, "command arguments");
        if (!arguments.TryGetProperty("device", out JsonElement vlDevice) ||
            vlDevice.ValueKind != JsonValueKind.String || vlDevice.GetString() is not ("cpu" or "vulkan"))
          throw new WorkbenchBridgeProtocolException("VL 计算设备无效。");
        return new SetVlDeviceCommand(vlDevice.GetString()!);
      case ("settings", "prepareVlDocument"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new PrepareVlDocumentCommand();
      case ("settings", "cancelVlDocument"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CancelVlDocumentCommand();
      case ("settings", "releaseVlDocument"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ReleaseVlDocumentCommand();
      case ("settings", "prepareVlRegion"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new PrepareVlRegionCommand();
      case ("settings", "cancelVlRegion"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CancelVlRegionCommand();
      case ("settings", "releaseVlRegion"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ReleaseVlRegionCommand();
      case ("settings", "cancelPaddleText"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CancelPaddleTextCommand();
      case ("settings", "preparePaddleText"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new PreparePaddleTextCommand();
      case ("settings", "prepareMineruConnection"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new PrepareMineruConnectionCommand();
      case ("recognition", "setOptions"):
        EnsureObjectWithFields(arguments, RecognitionOptionsFields, "command arguments");
        string? modeId = arguments.GetProperty("modeId").GetString();
        // #270：paddle_formula / paddle_document_vl 已退役，不再接受其
        // 选项写入；旧持久化记录由 PaddleModeOptions.Load 兼容读取。
        if (modeId is not ("paddle_text" or "paddle_table" or "paddle_structure"))
          throw new WorkbenchBridgeProtocolException(
            RecognitionModeCatalog.IsRetiredModeId(modeId)
              ? "该识别模式已退役，不再支持保存其识别选项；请选择其他模式。"
              : "Unsupported Paddle recognition mode.");
        PaddleModeOptions options = arguments.GetProperty("options")
          .Deserialize<PaddleModeOptions>(PaddleModeOptions.JsonOptions)
          ?? throw new WorkbenchBridgeProtocolException("Recognition options must be an object.");
        return new SetRecognitionOptionsCommand(modeId, options);
      case ("recognition", "setTaskModelPreset"):
        return new SetTaskModelPresetCommand(ParseTaskModelPreset(arguments));
      case ("recognition", "setTaskEngine"):
        return new SetTaskEngineCommand(ParseTaskEngine(arguments));
      case ("update", "check"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CheckUpdateCommand();
      case ("update", "download"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new DownloadUpdateCommand();
      case ("update", "cancel"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CancelUpdateCommand();
      case ("update", "setSource"):
        return ParseSetUpdateSource(arguments);
      case ("diagnostics", "refresh"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new RefreshDiagnosticsCommand();
      case ("diagnostics", "export"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new ExportDiagnosticsCommand();
      case ("diagnostics", "copy"):
        EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
        return new CopyDiagnosticsCommand();
      default:
        throw new WorkbenchBridgeProtocolException(
          "Workbench bridge command type is not supported.");
    }
  }

  private static CopyStructuredResultCommand ParseStructuredCopy(
    JsonElement arguments)
  {
    EnsureObjectWithFields(arguments, StructuredCopyArgumentFields, "command arguments");
    int blockIndex = arguments.GetProperty("blockIndex").GetInt32();
    if (blockIndex is < 0 or > 4095)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench structured block index is invalid.");
    }
    string? format = arguments.GetProperty("format").GetString();
    if (format is not ("table" or "latex"))
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench structured copy format is invalid.");
    }
    return new CopyStructuredResultCommand(
      ParseResultResourceUri(arguments), blockIndex, format);
  }

  private static Wire.TableCellChange ParseTableCellChange(JsonElement arguments)
  {
    int row = arguments.GetProperty("row").GetInt32();
    int column = arguments.GetProperty("column").GetInt32();
    string? oldText = arguments.GetProperty("expectedOldText").GetString();
    string? newText = arguments.GetProperty("newText").GetString();
    if (row is < 0 or >= StructuredResultClipboard.MaxRows || column is < 0 or >= StructuredResultClipboard.MaxColumns ||
      oldText is null or { Length: > 10_000 } || newText is null or { Length: > 10_000 })
      throw new WorkbenchBridgeProtocolException("Workbench table cell edit is invalid.");
    return new Wire.TableCellChange { Row = row, Column = column, ExpectedOldText = oldText, NewText = newText };
  }

  private static string ParseResultResourceUri(JsonElement arguments)
  {
    string? value = arguments.GetProperty("resourceUri").GetString();
    if (value is null || !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ||
      !WorkbenchResourceBroker.IsResourceUri(uri))
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench result URI is invalid.");
    }
    return uri.AbsoluteUri;
  }

  private static ImageOutputBinding ReadPresetBinding(JsonElement arguments)
  {
    ImageOutputBinding binding = arguments.GetProperty("presetBinding").Deserialize<ImageOutputBinding>(EditorPreferencesStore.Json)
      ?? throw new WorkbenchBridgeProtocolException("Missing output preset binding.");
    if (binding.Preset is null || string.IsNullOrWhiteSpace(binding.Directory))
      throw new WorkbenchBridgeProtocolException("Invalid output preset binding.");
    try { (EditorPreferences.Default with { Output = binding.Preset }).Validate(); }
    catch (InvalidDataException error) { throw new WorkbenchBridgeProtocolException("Invalid output preset binding.", error); }
    return binding;
  }

  private static string ParseAnnotationResourceUri(JsonElement arguments)
  {
    EnsureObjectWithFields(arguments, ResourceUriArgumentFields, "command arguments");
    return ReadAnnotationResourceUri(arguments);
  }

  private static string ReadAnnotationResourceUri(JsonElement arguments)
  {
    string? value = arguments.GetProperty("resourceUri").GetString();
    if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ||
        !WorkbenchAnnotationStore.IsResourceUri(uri))
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench annotated image URI is invalid.");
    }
    return uri.AbsoluteUri;
  }

  private static long ParseContentRevision(JsonElement arguments)
  {
    long revision = arguments.GetProperty("revision").GetInt64();
    if (revision is < 0 or > 1_000_000_000)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench screenshot session revision is invalid.");
    }
    return revision;
  }

  private const int MaximumExclusionBoxes = 64;
  private static readonly HashSet<string> ExclusionBoxFields = ["x", "y", "width", "height"];

  /// <summary>
  /// 解析可选 excludeBoxes：[0,1000] 归一化矩形，正面积为限；
  /// 每个盒子字段精确匹配（与顶层 trustboundary 一致），数值必须有限，
  /// 越界、退化、非对象和超量整体拒绝，不静默截断用户掩膜。
  /// </summary>
  private static IReadOnlyList<WorkbenchExclusionBox> ParseExclusionBoxes(
    JsonElement arguments)
  {
    JsonElement boxes = arguments.GetProperty("excludeBoxes");
    if (boxes.ValueKind != JsonValueKind.Array || boxes.GetArrayLength() > MaximumExclusionBoxes)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench pin exclusion boxes are invalid.");
    }
    List<WorkbenchExclusionBox> parsed = [];
    foreach (JsonElement box in boxes.EnumerateArray())
    {
      EnsureObjectWithFields(box, ExclusionBoxFields, "pin exclusion box");
      double boxX = box.GetProperty("x").GetDouble();
      double boxY = box.GetProperty("y").GetDouble();
      double boxWidth = box.GetProperty("width").GetDouble();
      double boxHeight = box.GetProperty("height").GetDouble();
      if (!double.IsFinite(boxX) || !double.IsFinite(boxY) ||
        !double.IsFinite(boxWidth) || !double.IsFinite(boxHeight))
      {
        throw new WorkbenchBridgeProtocolException(
          "Workbench pin exclusion box is invalid.");
      }
      if (boxX < 0 || boxY < 0 ||
        boxX + boxWidth > 1000 || boxY + boxHeight > 1000 ||
        boxWidth <= 0 || boxHeight <= 0)
      {
        throw new WorkbenchBridgeProtocolException(
          "Workbench pin exclusion box is out of range.");
      }
      parsed.Add(new WorkbenchExclusionBox(boxX, boxY, boxWidth, boxHeight));
    }
    return parsed;
  }

  private static string ParseSelectionText(JsonElement arguments)
  {
    EnsureObjectWithFields(arguments, SessionSelectionArgumentFields, "command arguments");
    string? text = arguments.GetProperty("text").GetString();
    if (string.IsNullOrWhiteSpace(text) || text.Length > 16_384)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench screenshot selection text is invalid.");
    }
    return text;
  }

  private static RotatePdfCommand ParseRotate(JsonElement arguments)
  {
    HashSet<string> fields = arguments.ValueKind == JsonValueKind.Object
      ? arguments.EnumerateObject().Select(property => property.Name).ToHashSet(
        StringComparer.Ordinal)
      : [];
    if (fields.Count == 0)
    {
      EnsureObjectWithFields(arguments, EmptyFields, "command arguments");
      return new RotatePdfCommand();
    }
    EnsureObjectWithFields(arguments, arguments.TryGetProperty("range", out _) ? new HashSet<string> { "degrees", "range" } : DegreesArgumentFields, "command arguments");
    int degrees = arguments.GetProperty("degrees").GetInt32();
    if (degrees is not (90 or -90))
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench PDF rotation is invalid.");
    }
    return new RotatePdfCommand(degrees, arguments.TryGetProperty("range", out _) ? ParsePdfRange(arguments) : "selected");
  }

  /// <summary>pdf.setDemand 严格解析：仅允许 page/visiblePages/thumbnailSize/
  /// previewMaxEdge 四字段（另有既有 docId/revision 绑定层负责迟到丢弃）。
  /// page/visiblePages 必需；尺寸 nullable 正整数，缺省沿用已有有效档；
  /// page=-1 表示无 preview 需求（此时 previewMaxEdge 必须缺省）。</summary>
  private static SetPdfDemandCommand ParseSetPdfDemand(JsonElement arguments)
  {
    if (arguments.ValueKind != JsonValueKind.Object)
      throw new WorkbenchBridgeProtocolException("Workbench bridge command arguments must be an object.");
    HashSet<string> actual = arguments.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
    if (!actual.IsSubsetOf(new HashSet<string> { "page", "visiblePages", "thumbnailSize", "previewMaxEdge" }) ||
        !actual.IsSupersetOf(new HashSet<string> { "page", "visiblePages" }))
      throw new WorkbenchBridgeProtocolException("Workbench command arguments fields are invalid.");
    int page = arguments.GetProperty("page").GetInt32();
    if (page < -1) throw new WorkbenchBridgeProtocolException("PDF demand page is invalid.");
    IReadOnlyList<int> visiblePages = ParsePageIndexes(arguments.GetProperty("visiblePages"));
    if (visiblePages.Count > 64) throw new WorkbenchBridgeProtocolException("PDF demand visiblePages exceeds the projection window.");
    int? thumbnailSize = null;
    if (arguments.TryGetProperty("thumbnailSize", out JsonElement thumbnail) && thumbnail.ValueKind != JsonValueKind.Null)
    {
      if (thumbnail.ValueKind != JsonValueKind.Number || !thumbnail.TryGetInt32(out int size) || size <= 0)
        throw new WorkbenchBridgeProtocolException("PDF demand thumbnailSize is invalid.");
      thumbnailSize = size;
    }
    int? previewMaxEdge = null;
    if (arguments.TryGetProperty("previewMaxEdge", out JsonElement preview) && preview.ValueKind != JsonValueKind.Null)
    {
      if (page < 0) throw new WorkbenchBridgeProtocolException("PDF demand previewMaxEdge requires a current page.");
      if (preview.ValueKind != JsonValueKind.Number || !preview.TryGetInt32(out int edge) || edge <= 0)
        throw new WorkbenchBridgeProtocolException("PDF demand previewMaxEdge is invalid.");
      previewMaxEdge = edge;
    }
    return new SetPdfDemandCommand(page, visiblePages, thumbnailSize, previewMaxEdge);
  }

  private static string ParsePdfRange(JsonElement arguments)
  {
    string? range = arguments.GetProperty("range").GetString();
    return range is "selected" or "all" ? range : throw new WorkbenchBridgeProtocolException("PDF range is invalid.");
  }

  private static SetMineruConnectionCommand ParseMineruConnection(
    JsonElement arguments)
  {
    // local 仅携带 mode；remote 携带完整 url/key，多余或缺失字段 fail closed。
    if (arguments.ValueKind != JsonValueKind.Object ||
      !arguments.TryGetProperty("mode", out JsonElement modeElement) ||
      modeElement.ValueKind != JsonValueKind.String)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench MinerU mode is invalid.");
    }
    string mode = modeElement.GetString()!;
    if (mode is not ("local" or "remote"))
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench MinerU mode is invalid.");
    }
    if (mode == "local")
    {
      EnsureObjectWithFields(arguments, MineruModeArgumentFields, "command arguments");
      return new SetMineruConnectionCommand(mode, null, null);
    }
    bool hasApiKeyField = !HasExactFields(arguments, MineruRemoteUrlArgumentFields);
    if (hasApiKeyField)
    {
      EnsureObjectWithFields(
        arguments, MineruConnectionArgumentFields, "command arguments");
    }
    else
    {
      EnsureObjectWithFields(
        arguments, MineruRemoteUrlArgumentFields, "command arguments");
    }
    string? apiUrl = arguments.GetProperty("apiUrl").GetString();
    if (string.IsNullOrEmpty(apiUrl) ||
      apiUrl.Length > MineruConnectionSettings.MaxApiUrlLength)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench MinerU service url is invalid.");
    }
    if (!arguments.TryGetProperty("apiKey", out JsonElement apiKeyElement))
    {
      // 省略 apiKey=保留 Backend 已存 Key；宿主读回当前设置后合并。
      return new SetMineruConnectionCommand(mode, apiUrl, null);
    }
    if (apiKeyElement.ValueKind != JsonValueKind.String)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench MinerU api key is invalid.");
    }
    string apiKey = apiKeyElement.GetString()!;
    // 空字符串=显式清除；长度无任意上限，由桥接消息总限额约束。
    if (apiKey.Contains('\r') || apiKey.Contains('\n'))
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench MinerU api key is invalid.");
    }
    return new SetMineruConnectionCommand(mode, apiUrl, apiKey);
  }

  private static SetMineruRecognitionCommand ParseMineruRecognition(
    JsonElement arguments)
  {
    EnsureObjectWithFields(arguments, MineruRecognitionArgumentFields, "command arguments");
    string? tier = arguments.GetProperty("tier").GetString();
    string? ocrMode = arguments.GetProperty("ocrMode").GetString();
    string? pageRange = arguments.GetProperty("pageRange").GetString();
    string? language = arguments.GetProperty("language").GetString();
    if (!MineruRecognitionSettings.TryParseTier(tier, out _))
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench MinerU tier is invalid.");
    }
    if (!MineruRecognitionSettings.TryParseOcrMode(ocrMode, out _))
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench MinerU ocr mode is invalid.");
    }
    // 与 Platform 契约同一语法/限额；语义（页数、文件类型）由 Backend 负责。
    if (!MineruRecognitionSettings.IsValidPageRange(pageRange))
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench MinerU page range is invalid.");
    }
    if (string.IsNullOrEmpty(language) || language.Length > 32)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench MinerU language is invalid.");
    }
    return new SetMineruRecognitionCommand(tier!, ocrMode!, pageRange!, language);
  }

  private static ScreenshotRecognitionIntent? ParseOptionalImageRecognitionIntent(JsonElement arguments)
  {
    if (!arguments.TryGetProperty("intent", out JsonElement element)) return null;
    if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int intent) &&
      intent is (int)ScreenshotRecognitionIntent.Text or (int)ScreenshotRecognitionIntent.Table)
      return (ScreenshotRecognitionIntent)intent;
    throw new WorkbenchBridgeProtocolException("Workbench image recognition intent is invalid.");
  }

  private static string? ParseOptionalImageRecognitionMode(JsonElement arguments)
  {
    // 旧命令省略字段；显式提供时不接受 null/空值来悄悄退回全局模式。
    if (!arguments.TryGetProperty("modeId", out JsonElement element)) return null;
    if (element.ValueKind == JsonValueKind.String &&
      element.GetString() is { Length: > 0 and <= MaxRecognitionModeIdLength } mode &&
      !string.IsNullOrWhiteSpace(mode)) return mode;
    throw new WorkbenchBridgeProtocolException("Workbench image recognition mode is invalid.");
  }

  private static readonly HashSet<string> VlDeviceFields = new(StringComparer.Ordinal) { "device" };

  private static readonly HashSet<string> VlRegionFields = new(StringComparer.Ordinal) { "task", "device" };

  private static SetVlRegionCommand ParseVlRegion(JsonElement arguments)
  {
    EnsureObjectWithFields(arguments, VlRegionFields, "command arguments");
    if (!arguments.TryGetProperty("task", out JsonElement taskElement) ||
        taskElement.ValueKind != JsonValueKind.String ||
        taskElement.GetString() is not ("text" or "table" or "formula") ||
        !arguments.TryGetProperty("device", out JsonElement deviceElement) ||
        deviceElement.ValueKind != JsonValueKind.String ||
        deviceElement.GetString() is not ("cpu" or "vulkan"))
      throw new WorkbenchBridgeProtocolException("VL 区域识别的类型或设备无效。");
    return new SetVlRegionCommand(new VlRegionPreference(taskElement.GetString()!, deviceElement.GetString()!));
  }

  private static SetDefaultRecognitionModeCommand ParseDefaultRecognitionMode(
    JsonElement arguments)
  {
    // 仅接受非空字符串模式 id；未知/不可用由宿主目录校验 fail closed。
    if (arguments.ValueKind != JsonValueKind.Object ||
      !arguments.TryGetProperty("mode", out JsonElement modeElement) ||
      modeElement.ValueKind != JsonValueKind.String)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench default recognition mode is invalid.");
    }
    string mode = modeElement.GetString()!;
    if (string.IsNullOrWhiteSpace(mode) || mode.Length > MaxRecognitionModeIdLength)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench default recognition mode is invalid.");
    }
    EnsureObjectWithFields(arguments, DefaultModeArgumentFields, "command arguments");
    return new SetDefaultRecognitionModeCommand(mode);
  }



  /// <summary>来源 id：null（清除/跟随）或形状合法的目录 id；目录成员由管理器校验。</summary>
  private static string? ParseSourceId(JsonElement element) =>
    element.ValueKind switch
    {
      JsonValueKind.Null => null,
      JsonValueKind.String when element.GetString() is { } id &&
        id.Length <= 40 && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-') => id,
      _ => throw new WorkbenchBridgeProtocolException("下载来源标识无效。"),
    };

  private static string ParseActionId(JsonElement arguments)
  {
    string? actionId = arguments.GetProperty("actionId").GetString();
    if (string.IsNullOrWhiteSpace(actionId) || actionId.Length > 64)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench action id is invalid.");
    }
    return actionId;
  }

  private static ScreenEdge ParseToolbarEdge(string? edge) => edge switch
  {
    "top" => ScreenEdge.Top,
    "bottom" => ScreenEdge.Bottom,
    "left" => ScreenEdge.Left,
    "right" => ScreenEdge.Right,
    _ => throw new WorkbenchBridgeProtocolException(
      "Workbench floating toolbar edge is invalid."),
  };

  private static string? ParseTaskModelPreset(JsonElement arguments)
  {
    bool hasPreset = !HasExactFields(arguments, EmptyFields);
    EnsureObjectWithFields(arguments, hasPreset ? new HashSet<string> { "preset" } : EmptyFields,
      "command arguments");
    string? preset = hasPreset ? arguments.GetProperty("preset").GetString() : null;
    if (hasPreset && preset is not ("tiny" or "small" or "medium"))
      throw new WorkbenchBridgeProtocolException("Workbench task model preset is invalid.");
    return preset;
  }

  /// <summary>
  /// 解析更新源选择：sourceId 仅接受 auto/direct/custom；custom 必须携带
  /// kind（url_prefix/forward_proxy）与受长度限制的 url；auto/direct 不得携带
  /// 额外字段。URL 语义边界由宿主端 ValidateCustomSource fail closed。
  /// </summary>
  private static SetUpdateSourceCommand ParseSetUpdateSource(JsonElement arguments)
  {
    if (HasExactFields(arguments, SourceIdOnlyArgumentFields))
    {
      string? sourceIdOnly = arguments.GetProperty("sourceId").GetString();
      if (sourceIdOnly is "auto" or "direct") return new SetUpdateSourceCommand(sourceIdOnly);
      if (sourceIdOnly == "custom")
      {
        throw new WorkbenchBridgeProtocolException(
          "Workbench custom update source requires kind and url.");
      }
      throw new WorkbenchBridgeProtocolException("Workbench update source id is invalid.");
    }
    EnsureObjectWithFields(arguments, UpdateSourceArgumentFields, "command arguments");
    string? sourceId = arguments.GetProperty("sourceId").GetString();
    string? kind = arguments.GetProperty("kind").GetString();
    string? url = arguments.GetProperty("url").GetString();
    if (sourceId is not "custom" || kind is not ("url_prefix" or "forward_proxy") ||
      string.IsNullOrEmpty(url) || url.Length > VibeOCR.App.Features.Update.VelopackFeedFactory.MaximumUrlLength)
    {
      throw new WorkbenchBridgeProtocolException("Workbench update source selection is invalid.");
    }
    return new SetUpdateSourceCommand(sourceId, kind, url);
  }

  private static string? ParseTaskEngine(JsonElement arguments)
  {
    bool hasEngine = !HasExactFields(arguments, EmptyFields);
    EnsureObjectWithFields(arguments,
      hasEngine ? TaskEngineArgumentFields : EmptyFields, "command arguments");
    string? engine = hasEngine ? arguments.GetProperty("engine").GetString() : null;
    if (hasEngine && (string.IsNullOrEmpty(engine) || engine.Length > 32))
    {
      throw new WorkbenchBridgeProtocolException("Workbench task engine is invalid.");
    }
    return engine;
  }

  private static int ParseWindowStart(JsonElement arguments)
  {
    EnsureObjectWithFields(arguments, StartArgumentFields, "command arguments");
    int start = arguments.GetProperty("start").GetInt32();
    if (start is < 0 or > 1_000_000)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench collection window is invalid.");
    }
    return start;
  }

  private static string ParseFormat(
    JsonElement arguments,
    string[] allowed,
    HashSet<string>? fields = null)
  {
    EnsureObjectWithFields(arguments, fields ?? FormatArgumentFields, "command arguments");
    string? format = arguments.GetProperty("format").GetString();
    if (format is null || !allowed.Contains(format))
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench result format is invalid.");
    }
    return format;
  }

  private static WorkbenchTheme ParseTheme(string? theme) => theme switch
  {
    "system" => WorkbenchTheme.System,
    "light" => WorkbenchTheme.Light,
    "dark" => WorkbenchTheme.Dark,
    _ => throw new WorkbenchBridgeProtocolException(
      "Workbench theme is invalid."),
  };

  private static string FormatRoute(WorkbenchRoute route) => route switch
  {
    WorkbenchRoute.Recognition => "recognition",
    WorkbenchRoute.ImageEdit => "imageEdit",
    WorkbenchRoute.Batch => "batch",
    WorkbenchRoute.ImageConversion => "imageConversion",
    WorkbenchRoute.QrCode => "qrcode",
    WorkbenchRoute.Pdf => "pdf",
    WorkbenchRoute.Settings => "settings",
    WorkbenchRoute.About => "about",
    WorkbenchRoute.Diagnostics => "diagnostics",
    _ => throw new WorkbenchBridgeProtocolException(
      "Workbench bridge route is invalid."),
  };

  private static object SerializeImportState(ImageEditImportState import) => new
  {
    import.RequestId,
    import.SessionId,
    import.Revision,
    items = import.Items.Select(item => new
    {
      item.Kind,
      item.AssetId,
      item.ResourceUri,
      item.MediaType,
      item.ByteLength,
      item.PixelWidth,
      item.PixelHeight,
      item.TextLength,
      item.TextLines,
    }).ToArray(),
  };

  /// <summary>工程打开时仅向工作台投影绑定与受控引用。</summary>
  private static object SerializeProjectOpenState(WorkbenchProjectOpenState projectOpen) => new
  {
    projectOpen.PendingId,
    projectOpen.SessionId,
    projectOpen.Revision,
    projectOpen.Generation,
    manifest = projectOpen.Manifest,
    source = projectOpen.Source,
    assets = projectOpen.Assets ?? [],
    patches = projectOpen.Patches ?? [],
  };

  // 状态帧还包括会话、模式目录、遮挡和其他资源引用。最多用一半传行，
  // 过大的列表用相同编码交由资源代理持有，整帧仍执行原有的严格预算校验。
  internal static byte[]? ExternalTextLayerLines(IReadOnlyList<RecognitionTextLayerLine> lines)
  {
    byte[] json = JsonSerializer.SerializeToUtf8Bytes(lines, SerializerOptions);
    return json.Length > MaxMessageBytes / 2 ? json : null;
  }

  private sealed class TextLayerProjection(RecognitionTextLayerState layer)
  {
    public string Status => layer.Status;
    public string? Reason => layer.Reason;
    public object? Binding => layer.Binding is { } binding
      ? new { binding.SessionId, binding.Revision } : null;
    public string? ModeId => layer.ModeId;
    public string? ServiceInstance => layer.ServiceInstance;
    public WorkbenchResourceReference? Image => layer.Image;
    public IReadOnlyList<RecognitionTextLayerLine> Lines => layer.LinesResource is null ? layer.Lines ?? [] : [];
    public string? StatusMessage => layer.StatusMessage;

    // 短列表、无文字和任务状态保留原契约，不附加空的资源字段。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbenchResourceReference? LinesResource => layer.LinesResource;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LineCount => layer.LinesResource is null ? null : layer.Lines?.Count ?? 0;
  }

  private static TextLayerProjection? SerializeTextLayerState(RecognitionTextLayerState? layer) =>
    layer is null ? null : new(layer);

  private static object? SerializeWorkbenchState(WorkbenchState? state, bool compactHistory = false) => state switch
  {
    ShellWorkbenchState shell => new { route = FormatRoute(shell.Route) },
    ImageEditWorkbenchState imageEdit => new
    {
      imageEdit.IsBusy,
      imageEdit.StatusCode,
      recognitionModes = imageEdit.RecognitionModes ?? [],
      imageEdit.Input,
      screenshotSession = imageEdit.ScreenshotSession is null ? null : new
      {
        sessionId = imageEdit.ScreenshotSession.SessionId,
        revision = imageEdit.ScreenshotSession.Revision,
        textSelectionRequested = imageEdit.ScreenshotSession.TextSelectionRequested,
        sceneEditing = imageEdit.ScreenshotSession.SceneEditing,
        excludeBoxes = imageEdit.ScreenshotSession.ExcludeBoxes ?? [],
      },
      textLayer = SerializeTextLayerState(imageEdit.TextLayer),
      import = imageEdit.Import is null ? null : SerializeImportState(imageEdit.Import),
      importError = imageEdit.ImportError,
      projectOpen = imageEdit.ProjectOpen is null ? null : SerializeProjectOpenState(imageEdit.ProjectOpen),
    },
    PinEditWorkbenchState pinEdit => new
    {
      pinEdit.IsBusy,
      pinEdit.StatusCode,
      pinEdit.Input,
      screenshotSession = pinEdit.ScreenshotSession is null ? null : new
      {
        sessionId = pinEdit.ScreenshotSession.SessionId,
        revision = pinEdit.ScreenshotSession.Revision,
        textSelectionRequested = pinEdit.ScreenshotSession.TextSelectionRequested,
        sceneEditing = pinEdit.ScreenshotSession.SceneEditing,
        excludeBoxes = pinEdit.ScreenshotSession.ExcludeBoxes ?? [],
      },
      import = pinEdit.Import is null ? null : SerializeImportState(pinEdit.Import),
      importError = pinEdit.ImportError,
      projectRestore = pinEdit.ProjectRestore is null ? null : SerializeProjectOpenState(pinEdit.ProjectRestore),
      history = pinEdit.History is null ? null : new
      {
        enabled = pinEdit.History.Enabled,
        pinEdit.History.CanReadText,
        pinEdit.History.TextPreview,
        error = pinEdit.History.Error,
        count = pinEdit.History.Count,
        totalBytes = pinEdit.History.TotalBytes,
        maximumEntries = pinEdit.History.MaximumEntries,
        maximumBytes = pinEdit.History.MaximumBytes,
        compactEntries = compactHistory,
        entries = compactHistory
          ? (object)pinEdit.History.Entries.Select(entry => new object?[]
          {
            entry.EntryId, entry.CreatedAt, entry.Width, entry.Height, entry.Bytes, entry.RecognizedText,
          }).ToArray()
          : pinEdit.History.Entries,
      },
    },
    RecognitionWorkbenchState recognition => new
    {
      recognition.IsBusy,
      recognition.StatusCode,
      recognition.StatusMessage,
      recognition.CanEditTableCells,
      recognition.CanEditTableRanges,
      recognition.CanExportNumericTables,
      recognition.ExportWarning,
      recognition.ResultEditOrigin,
      recognitionModes = recognition.RecognitionModes ?? [],
      recognition.Input,
      recognition.Result,
      engines = recognition.Engines ?? [],
      recognition.TaskEngine,
      screenshotSession = recognition.ScreenshotSession is null ? null : new
      {
        sessionId = recognition.ScreenshotSession.SessionId,
        revision = recognition.ScreenshotSession.Revision,
        textSelectionRequested = recognition.ScreenshotSession.TextSelectionRequested,
        sceneEditing = recognition.ScreenshotSession.SceneEditing,
        excludeBoxes = recognition.ScreenshotSession.ExcludeBoxes ?? [],
      },
      textLayer = SerializeTextLayerState(recognition.TextLayer),
      structuredResult = recognition.StructuredResult,
      resultImage = recognition.ResultImage,
      import = recognition.Import is null ? null : SerializeImportState(recognition.Import),
      importError = recognition.ImportError,
    },
    ImageConversionWorkbenchState conversion => new
    {
      conversion.PdfExport,
      conversion.ItemCount, conversion.Items, conversion.WindowStart, conversion.WindowSize, conversion.BatchId, conversion.QueueRevision,
    },
    BatchWorkbenchState batch => new
    {
      batch.IsRunning,
      batch.ItemCount,
      batch.CompletedCount,
      batch.FailedCount,
      items = batch.Items ?? [],
      batch.WindowStart,
      batch.PreviousWindowStart,
      batch.WindowSize,
      batch.NextFailed,
      batch.NextCancelled,
      batch.NextUnconfirmed,
      engines = batch.Engines ?? [],
      batch.TaskEngine,
      batch.ExportedCount,
      batch.ExportIncomplete,
      inputKindNotice = batch.InputKindNotice,
      batch.ModelProgress,
      batch.HasExportableResults,
      batch.IsCancelling,
      batch.CancelledCount,
      batch.UnconfirmedCount,
      batch.Problem,
    },
    PdfWorkbenchState pdf => new
    {
      pdf.IsBusy,
      pdf.StatusCode,
      pdf.PageCount,
      pdf.SelectedPage,
      selectedPages = pdf.SelectedPages ?? [],
      pages = pdf.Pages ?? [],
      pdf.WindowStart,
      engines = pdf.Engines ?? [],
      taskEngine = pdf.TaskEngine,
      pdf.Revision, pdf.IsModified, pdf.DetectedCount, pdf.TextLayerCount, pdf.AddedCount,
      pdf.Phase, pdf.ProgressCurrent, pdf.ProgressTotal, pdf.Summary, pdf.CanAddTextLayer, pdf.ProcessingSettings,
      pagePreview = pdf.PagePreview,
      pageInspect = pdf.PageInspect,
      pageInspectStatusCode = pdf.PageInspectStatusCode,
      sessionId = pdf.SessionId,
      canInspectPage = pdf.CanInspectPage,
      canCorrectText = pdf.CanCorrectText,
      documentId = pdf.DocumentId, documents = pdf.Documents ?? [], previewPosition = pdf.PreviewPosition,
      canCopyExport = pdf.CanCopyExport, exporting = pdf.Exporting, exportItems = pdf.ExportItems ?? [], exportGeneration = pdf.ExportGeneration,
      pdf.CanExportPages, pdf.ExportingPages, pdf.PageCopyNotice,
      canDemandPages = pdf.CanDemandPages,
      currentPage = pdf.CurrentPage,
    },
    QrCodeWorkbenchState qrCode => new
    {
      qrCode.IsBusy,
      qrCode.StatusCode,
      qrCode.Results,
      qrCode.GeneratedResource,
      qrCode.PreviewRevision,
      qrCode.NeedsPreviewDecode,
      qrCode.StatusMessage,
      items = qrCode.Items ?? [],
    },
    SettingsWorkbenchState settings => new
    {
      theme = settings.Theme.ToString().ToLowerInvariant(),
      settings.IsBusy,
      settings.StatusCode,
      settings.Backend,
      settings.StartupEnabled,
      settings.MinimizeToTray,
      settings.ShellSettingsError,
      sources = settings.Sources ?? [],
      hotkeyActions = settings.HotkeyActions is null ? [] : settings.HotkeyActions.Select(action => new
      {
        action.ActionId,
        action.DisplayName,
        action.ConfiguredHotkey,
        action.RegisteredHotkey,
        action.Error,
        action.DefaultHotkey,
      }),
      floatingToolbar = settings.FloatingToolbar is null ? null : new
      {
        settings.FloatingToolbar.Enabled,
        settings.FloatingToolbar.Edge,
        settings.FloatingToolbar.AutoHide,
        settings.FloatingToolbar.LingerMs,
        settings.FloatingToolbar.PeekPixels,
        settings.FloatingToolbar.Theme,
        settings.FloatingToolbar.Visibility,
        settings.FloatingToolbar.Error,
      },
      settings.EditorPreferences, settings.ImageOutputDirectory, settings.EditorPreferencesError,
      SelectionToolbar = settings.SelectionToolbar ?? [],
      SelectionToolbarError = settings.SelectionToolbarError,
      settings.StatusMessage,
      settings.PaddleIdleSeconds,
      settings.MineruIdleSeconds,
      workers = settings.Workers ?? [],
      settings.WorkerSettingsWarning,
      settings.CanPreparePaddleText,
      settings.DefaultTextModelsMissing,
      settings.IsPreparingPaddleText,
      settings.ServiceStatus,
      settings.RecognitionDevice,
      mineruConnection = settings.MineruConnection is null ? null : new
      {
        settings.MineruConnection.Supported,
        settings.MineruConnection.Mode,
        apiUrl = settings.MineruConnection.ApiUrl,
        hasApiKey = settings.MineruConnection.HasApiKey,
      },
      defaultRecognitionMode = settings.DefaultRecognitionMode is null ? null : new
      {
        settings.DefaultRecognitionMode.Supported,
        settings.DefaultRecognitionMode.ModeId,
        settings.DefaultRecognitionMode.Stored,
        settings.DefaultRecognitionMode.ReasonCode,
      },
      mineruRecognition = settings.MineruRecognition is null ? null : new
      {
        settings.MineruRecognition.Supported,
        settings.MineruRecognition.Stored,
        settings.MineruRecognition.Tier,
        settings.MineruRecognition.OcrMode,
        settings.MineruRecognition.PageRange,
        settings.MineruRecognition.Language,
        settings.MineruRecognition.Invalid,
        settings.MineruRecognition.InvalidReason,
        tiers = settings.MineruRecognition.Tiers ?? [],
        languages = settings.MineruRecognition.Languages ?? [],
        settings.MineruRecognition.DefaultTier,
      },
      recognitionModes = settings.RecognitionModes ?? [],
      settings.VlRegion,
      settings.VlDocument,
    },
    UpdateWorkbenchState update => new
    {
      update.IsBusy,
      update.StatusCode,
      update.LatestVersion,
      update.UpdateAvailable,
      update.DownloadPercent,
      update.CanCancelRuntimeMaintenance,
      update.StatusMessage,
      update.DetectionEndpoint,
      sources = update.Sources?.Select(source => new
      {
        source.Id,
        source.Kind,
        source.DisplayName,
        source.Endpoint,
        source.Selected,
      }).ToArray(),
    },
    AboutWorkbenchState about => new
    {
      about.Version,
      about.License,
      about.ProjectUrl,
    },
    DiagnosticsWorkbenchState diagnostics => new
    {
      diagnostics.SupervisorStatus,
      diagnostics.ProtocolStatus,
      diagnostics.IsReady,
      diagnostics.Milestones,
      diagnostics.DeviceEvidence,
      workers = diagnostics.Workers ?? [],
    },
    ThemeWorkbenchState theme => theme.EditorPreferences is null
      ? (object)new { theme = theme.Theme.ToString().ToLowerInvariant() }
      : new { theme = theme.Theme.ToString().ToLowerInvariant(), theme.EditorPreferences, theme.ImageOutputDirectory, theme.EditorPreferencesError },
    null => null,
    _ => throw new WorkbenchBridgeProtocolException(
      "Workbench state type is not supported."),
  };

  private static void EnsureMessageSize(string json)
  {
    int bytes = Encoding.UTF8.GetByteCount(json);
    if (bytes > MaxMessageBytes)
    {
      throw new WorkbenchBridgeProtocolException(
        $"Workbench bridge message exceeds the size limit ({bytes} > {MaxMessageBytes} UTF-8 bytes).");
    }
  }

  private static Guid ParseGuidArgument(JsonElement arguments, string name)
  {
    if (!Guid.TryParse(arguments.GetProperty(name).GetString(), out Guid value))
    {
      throw new WorkbenchBridgeProtocolException(
        $"Workbench {name} is invalid.");
    }
    return value;
  }

  /// <summary>框选动作栏工具序列：字符串数组，元素非字符串或为空即协议失败；
  /// 词汇表过滤与去重由存储层钳制（未知 id 静默丢弃，非协议错误）。</summary>
  private static IReadOnlyList<string> ParseSelectionToolbarTools(JsonElement arguments)
  {
    if (arguments.GetProperty("tools") is not { ValueKind: JsonValueKind.Array } array)
      throw new WorkbenchBridgeProtocolException("Workbench tools must be an array.");
    List<string> tools = [];
    foreach (JsonElement entry in array.EnumerateArray())
    {
      string? tool = entry.ValueKind == JsonValueKind.String ? entry.GetString() : null;
      if (string.IsNullOrEmpty(tool))
        throw new WorkbenchBridgeProtocolException("Workbench tools entries must be strings.");
      tools.Add(tool);
    }
    return tools;
  }

  /// <summary>/__project 保存贡献令牌：严格 32 位小写十六进制（宿主生成）。</summary>
  private static Guid ParseProjectContributionId(JsonElement arguments)
  {
    string? token = arguments.GetProperty("contributeId").GetString();
    if (!Guid.TryParseExact(token, "N", out Guid value))
    {
      throw new WorkbenchBridgeProtocolException("Project contribution id is invalid.");
    }
    return value;
  }

  /// <summary>#238 历史条目 id：宿主生成的 Guid（N 格式），不接受任意字符串。</summary>
  private static string ParseHistoryEntryId(JsonElement arguments)
  {
    string? entryId = arguments.GetProperty("entryId").GetString();
    if (!Guid.TryParseExact(entryId, "N", out _))
    {
      throw new WorkbenchBridgeProtocolException("Pin history entry id is invalid.");
    }
    return entryId!;
  }

  /// <summary>#238 历史检索词：可为 null；非空时有界。</summary>
  private const int MaxHistoryQueryLength = 128;
  private static string? ParseHistoryQuery(JsonElement arguments)
  {
    JsonElement query = arguments.GetProperty("query");
    if (query.ValueKind == JsonValueKind.Null) return null;
    string? value = query.GetString();
    if (string.IsNullOrWhiteSpace(value)) return null;
    if (value.Length > MaxHistoryQueryLength)
    {
      throw new WorkbenchBridgeProtocolException("Pin history query is too long.");
    }
    return value;
  }

  /// <summary>导入请求 id：非空有界不透明字符串（宿主生成），不接受任意大 payload。</summary>
  private static string ParseImportRequestId(JsonElement arguments)
  {
    string? requestId = arguments.GetProperty("requestId").GetString();
    if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > MaxImportRequestIdLength)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench image import request id is invalid.");
    }
    return requestId;
  }

  /// <summary>导入资产释放列表：只接受宿主 owned opaque 资源 URI（同源
  /// __resource/32hex）；本地路径、文件/网络 URL 一律拒绝，不是授权凭证。</summary>
  private static IReadOnlyList<string> ParseReleasedImportAssets(JsonElement arguments)
  {
    JsonElement uris = arguments.GetProperty("resourceUris");
    if (uris.ValueKind != JsonValueKind.Array || uris.GetArrayLength() > MaxReleasedImportAssets)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench image import release list is invalid.");
    }
    List<string> accepted = [];
    foreach (JsonElement entry in uris.EnumerateArray())
    {
      string? uri = entry.GetString();
      if (uri is null || !Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) ||
        !WorkbenchResourceBroker.IsResourceUri(parsed))
      {
        throw new WorkbenchBridgeProtocolException(
          "Workbench image import release URI is invalid.");
      }
      accepted.Add(parsed.AbsoluteUri);
    }
    return accepted;
  }

  private static IReadOnlyList<int> ParsePageIndexes(JsonElement element)
  {
    if (element.ValueKind != JsonValueKind.Array)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench PDF page selection must be an array.");
    }
    int[] pages = element.EnumerateArray().Select(page => page.GetInt32()).ToArray();
    if (pages.Length > 512 || pages.Any(page => page is < 0 or > 4095) ||
        pages.Distinct().Count() != pages.Length)
    {
      throw new WorkbenchBridgeProtocolException(
        "Workbench PDF page selection is invalid.");
    }
    return pages;
  }

  private static bool IsAllowedWebUri(string? value) =>
    value is not null && value.Length <= 2048 &&
    Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
    uri.Scheme is "http" or "https" &&
    string.IsNullOrEmpty(uri.UserInfo);

  private static bool HasExactFields(
    JsonElement element,
    IReadOnlySet<string> expected)
  {
    if (element.ValueKind != JsonValueKind.Object)
    {
      return false;
    }
    return element
      .EnumerateObject()
      .Select(property => property.Name)
      .ToHashSet(StringComparer.Ordinal)
      .SetEquals(expected);
  }

  private static void EnsureObjectWithFields(
    JsonElement element,
    IReadOnlySet<string> expected,
    string label)
  {
    if (element.ValueKind != JsonValueKind.Object)
    {
      throw new WorkbenchBridgeProtocolException(
        $"Workbench bridge {label} must be an object.");
    }
    HashSet<string> actual = element
      .EnumerateObject()
      .Select(property => property.Name)
      .ToHashSet(StringComparer.Ordinal);
    if (!actual.SetEquals(expected))
    {
      throw new WorkbenchBridgeProtocolException(
        $"Workbench bridge {label} fields are invalid.");
    }
  }
}
