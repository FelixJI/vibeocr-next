using System.Text.Json;
using VibeOCR.App.Features.Settings;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Features.Batch;
using VibeOCR.App.Features.Shell;
using VibeOCR.App.ViewModels;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using Xunit;

namespace VibeOCR.App.Tests;

/// <summary>
/// MinerU 连接的设置闭环契约：能力门控（ocr.mineru-remote-api.v1）、
/// extra.mineru_connection 读写、失败保持原生效配置，以及桥接命令与
/// 状态投影不泄漏 API Key 明文。
/// </summary>
public sealed class MineruConnectionWorkbenchTests
{
  [Fact]
  public async Task LoadSnapshotProjectsMineruConnectionFromBackendSettings()
  {
    var fake = new MineruInferenceClient
    {
      Health = MineruHealth(remoteCapability: true),
      Settings = RemoteConnectionSnapshot(),
    };
    var viewModel = new SettingsViewModel(fake);

    await viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);

    Assert.NotNull(viewModel.MineruConnection);
    Assert.True(viewModel.MineruConnection.Supported);
    Assert.True(viewModel.MineruConnection.IsRemote);
    Assert.Equal("https://mineru.example.com", viewModel.MineruConnection.ApiUrl);
    Assert.True(viewModel.MineruConnection.HasApiKey);
  }

  [Fact]
  public async Task SetRemotePersistsConnectionAndReloadsCatalog()
  {
    var fake = new MineruInferenceClient
    {
      Health = MineruHealth(remoteCapability: true),
    };
    var viewModel = new SettingsViewModel(fake);
    await viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);
    int healthCalls = fake.HealthCalls;

    await viewModel.SetMineruConnectionAsync(
      "remote",
      "https://mineru.example.com",
      "key-1",
      TestContext.Current.CancellationToken);

    JsonElement connection = fake.LastUpdate!.Extra["mineru_connection"];
    Assert.Equal("remote", connection.GetProperty("mode").GetString());
    Assert.Equal(
      "https://mineru.example.com",
      connection.GetProperty("api_url").GetString());
    Assert.Equal("key-1", connection.GetProperty("api_key").GetString());
    // 实际写入成功后回读刷新能力目录。
    Assert.True(fake.HealthCalls > healthCalls);
    Assert.Equal(1, fake.UpdateCalls);
    Assert.True(viewModel.MineruConnection?.IsRemote);
    Assert.Equal(
      "已保存 MinerU 远程配置（保存不验证服务连通性）",
      viewModel.Status);
    // API Key 明文不得进入用户可见状态文案。
    Assert.DoesNotContain("key-1", viewModel.Status);
  }

  [Fact]
  public async Task SetRemoteKeepsStoredKeyWhenApiKeyOmitted()
  {
    var fake = new MineruInferenceClient
    {
      Health = MineruHealth(remoteCapability: true),
      Settings = RemoteConnectionSnapshot(),
    };
    var viewModel = new SettingsViewModel(fake);
    await viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);

    // 未编辑 Key：宿主读回当前设置后合并，不得清除已存凭据。
    await viewModel.SetMineruConnectionAsync(
      "remote",
      "https://new.example.com",
      null,
      TestContext.Current.CancellationToken);

    JsonElement connection = fake.LastUpdate!.Extra["mineru_connection"];
    Assert.Equal("https://new.example.com", connection.GetProperty("api_url").GetString());
    Assert.Equal("stored-key", connection.GetProperty("api_key").GetString());
    Assert.True(viewModel.MineruConnection?.HasApiKey);
  }

  [Fact]
  public async Task SetLocalWritesModeOnlyWithoutRemoteFields()
  {
    var fake = new MineruInferenceClient
    {
      Health = MineruHealth(remoteCapability: true),
    };
    var viewModel = new SettingsViewModel(fake);
    await viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);

    await viewModel.SetMineruConnectionAsync(
      "local",
      apiUrl: "https://ignored.example.com",
      apiKey: "ignored",
      TestContext.Current.CancellationToken);

    JsonElement connection = fake.LastUpdate!.Extra["mineru_connection"];
    Assert.Equal("local", connection.GetProperty("mode").GetString());
    Assert.False(connection.TryGetProperty("api_url", out _));
    Assert.False(connection.TryGetProperty("api_key", out _));
    Assert.Equal("已保存 MinerU 本地配置", viewModel.Status);
    Assert.False(viewModel.MineruConnection?.IsRemote);
  }

  [Fact]
  public async Task OldBackendWithoutCapabilityCannotSaveRemoteConfiguration()
  {
    var fake = new MineruInferenceClient
    {
      Health = MineruHealth(remoteCapability: false),
    };
    var viewModel = new SettingsViewModel(fake);
    await viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);

    await viewModel.SetMineruConnectionAsync(
      "remote",
      "https://mineru.example.com",
      string.Empty,
      TestContext.Current.CancellationToken);

    // 旧 Backend 不接受远程写入，也不得假成功。
    Assert.Equal(0, fake.UpdateCalls);
    Assert.Contains("ocr.mineru-remote-api.v1", viewModel.Status);
    Assert.False(viewModel.MineruConnection?.IsRemote);
  }

  [Fact]
  public async Task InvalidRemoteInputFailsClosedKeepingEffectiveConfig()
  {
    var fake = new MineruInferenceClient
    {
      Health = MineruHealth(remoteCapability: true),
      Settings = RemoteConnectionSnapshot(),
    };
    var viewModel = new SettingsViewModel(fake);
    await viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);

    await viewModel.SetMineruConnectionAsync(
      "remote",
      "ftp://mineru.example.com",
      string.Empty,
      TestContext.Current.CancellationToken);

    Assert.Equal(0, fake.UpdateCalls);
    Assert.Contains("http(s)", viewModel.Status);
    // 失败保持原生效配置。
    Assert.Equal("https://mineru.example.com", viewModel.MineruConnection?.ApiUrl);
    Assert.True(viewModel.MineruConnection?.IsRemote);
  }

  [Fact]
  public async Task BackendRejectionKeepsEffectiveConfigAndLocalizesError()
  {
    var fake = new MineruInferenceClient
    {
      Health = MineruHealth(remoteCapability: true),
      UpdateThrows = new InferenceClientException(
        HttpV2ErrorCode.RuntimeCapabilityUnavailable,
        "capability missing",
        retryable: false),
    };
    var viewModel = new SettingsViewModel(fake);
    await viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);

    await viewModel.SetMineruConnectionAsync(
      "remote",
      "https://mineru.example.com",
      string.Empty,
      TestContext.Current.CancellationToken);

    Assert.Equal(1, fake.UpdateCalls);
    Assert.Equal("当前 Backend 不支持该能力", viewModel.Status);
    Assert.False(viewModel.MineruConnection?.IsRemote);
  }

  [Fact]
  public async Task WorkerIdleSavePreservesOtherSettingsAndKeepsProjectionOnFailure()
  {
    var initial = RemoteConnectionSnapshot() with { PaddleIdleSeconds = 120, MineruIdleSeconds = 0 };
    var fake = new MineruInferenceClient { Health = MineruHealth(remoteCapability: true), Settings = initial };
    var viewModel = new SettingsViewModel(fake);
    await viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);
    Assert.Equal(120, viewModel.PaddleIdleSeconds);
    Assert.Equal(0, viewModel.MineruIdleSeconds);
    await viewModel.SetWorkerIdleAsync(0, 600, TestContext.Current.CancellationToken);
    Assert.Equal(0, viewModel.PaddleIdleSeconds);
    Assert.Equal(600, viewModel.MineruIdleSeconds);
    Assert.Same(initial.Extra, fake.LastUpdate!.Extra);

    var failing = new MineruInferenceClient { Health = MineruHealth(remoteCapability: true), Settings = initial,
      UpdateThrows = new InferenceClientException(HttpV2ErrorCode.BackendUnavailable, "write failed", false) };
    var unchanged = new SettingsViewModel(failing);
    await unchanged.LoadSnapshotAsync(TestContext.Current.CancellationToken);
    await unchanged.SetWorkerIdleAsync(600, 600, TestContext.Current.CancellationToken);
    Assert.Equal(120, unchanged.PaddleIdleSeconds);
    Assert.Equal(0, unchanged.MineruIdleSeconds);
    Assert.Same(initial, failing.Settings);
  }

  [Fact]
  public async Task WorkerIdleBackendFailureProducesFailedBridgeReceiptAndPreservesAuthority()
  {
    string resourceRoot = Path.Combine(Path.GetTempPath(), $"vibeocr-worker-idle-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      SettingsSnapshot initial = RemoteConnectionSnapshot() with { PaddleIdleSeconds = 120, MineruIdleSeconds = 0 };
      var fake = new MineruInferenceClient
      {
        Health = MineruHealth(remoteCapability: true), Settings = initial,
        UpdateThrows = new InferenceClientException(HttpV2ErrorCode.BackendUnavailable, "write failed", false),
      };
      var settings = new SettingsViewModel(fake);
      await settings.LoadSnapshotAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = CreateWorkerIdleHandler(settings, broker, resourceRoot, annotationStore);
      await using var application = new WorkbenchApplication([], WorkbenchRoute.Settings, handler);
      var published = new List<SettingsWorkbenchState>();
      handler.StateChanged += state => { if (state is SettingsWorkbenchState update) published.Add(update); };
      Guid sessionId = Guid.NewGuid();
      string request = JsonSerializer.Serialize(new
      {
        version = 2, kind = "request", id = Guid.NewGuid(), type = "app.command",
        payload = new { sessionId, command = new { scope = "settings", action = "setWorkerIdle",
          arguments = new { paddleSeconds = 600, mineruSeconds = 600 } } },
      });
      WorkbenchCommandReceipt receipt = await application.ExecuteAsync(
        WorkbenchBridgeCodec.ParseCommand(request, sessionId), TestContext.Current.CancellationToken);

      Assert.False(receipt.Ok);
      using JsonDocument serialized = JsonDocument.Parse(WorkbenchBridgeCodec.SerializeReceipt(receipt));
      Assert.False(serialized.RootElement.GetProperty("payload").GetProperty("ok").GetBoolean());
      Assert.Equal("desktop_command_failed", receipt.Error!.Code);
      Assert.Equal(120, settings.PaddleIdleSeconds);
      Assert.Equal(0, settings.MineruIdleSeconds);
      Assert.Same(initial, fake.Settings);
      Assert.Equal(1, fake.UpdateCalls);
      SettingsWorkbenchState last = published.Last();
      Assert.Equal(settings.Status, last.StatusMessage);
      Assert.DoesNotContain("write failed", last.StatusMessage);
      Assert.Equal(120, last.PaddleIdleSeconds);
      Assert.Equal(0, last.MineruIdleSeconds);
      fake.UpdateThrows = null;
      WorkbenchCommandReceipt retry = await application.ExecuteAsync(
        WorkbenchBridgeCodec.ParseCommand(request, sessionId), TestContext.Current.CancellationToken);
      Assert.True(retry.Ok);
      Assert.Equal(600, settings.PaddleIdleSeconds);
      Assert.Equal(600, settings.MineruIdleSeconds);
      Assert.Same(initial.Extra, fake.LastUpdate!.Extra);
    }
    finally { Directory.Delete(resourceRoot, recursive: true); }
  }
  [Fact]
  public async Task UnloadedIdleProjectionIsExplicitAndSaveRefusedUntilRealRead()
  {
    string resourceRoot = Path.Combine(Path.GetTempPath(), $"vibeocr-worker-idle-unloaded-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      List<string> calls = [];
      var fake = new OrderedWorkerIdleClient(calls)
      {
        Settings = RemoteConnectionSnapshot() with { PaddleIdleSeconds = 120, MineruIdleSeconds = 0 },
      };
      var settings = new SettingsViewModel(fake);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      int preparations = 0;
      await using var handler = CreateWorkerIdleHandler(
        settings, broker, resourceRoot, annotationStore,
        ensureRuntimeReady: _ => { preparations++; calls.Add("prepare"); return Task.CompletedTask; },
        recognition: () => new RecognitionViewModel(fake, new EmptyRecognitionInput()));

      // 冷启动未读取真实策略：投影必须明确“未加载”（wire 层 null），
      // 不得以 600 占位通配真实已保存值。
      JsonElement coldState = IdleWireProjection(handler.Settings);
      Assert.Equal(JsonValueKind.Null, coldState.GetProperty("paddleIdleSeconds").ValueKind);
      Assert.Equal(JsonValueKind.Null, coldState.GetProperty("mineruIdleSeconds").ValueKind);

      // 未加载时保存被拒绝：不启动 Runtime、不读写真实设置，
      // 不用占位值覆盖未编辑字段。
      WorkbenchCommandOutcome refused = await handler.ExecuteAsync(
        new SetWorkerIdleCommand(60, 600), TestContext.Current.CancellationToken);
      Assert.Equal("desktop_command_failed", refused.Error?.Code);
      Assert.Equal(0, preparations);
      Assert.Equal(0, fake.GetCalls);
      Assert.Equal(0, fake.UpdateCalls);
      JsonElement refusedState = IdleWireProjection(handler.Settings);
      Assert.Equal(JsonValueKind.Null, refusedState.GetProperty("paddleIdleSeconds").ValueKind);
      Assert.Equal("请先加载空闲策略后再编辑保存。", settings.Status);

      // 显式加载走真实 handler 命令路径（与 UI“加载空闲策略”同一
      // settings.refreshRuntime），成功后呈现真实 120/0，此时保存携带
      // 真实未编辑值 60/0，MinerU 持久运行策略不被覆盖。
      WorkbenchCommandOutcome refreshed = await handler.ExecuteAsync(
        new RefreshRuntimeCommand(), TestContext.Current.CancellationToken);
      Assert.Null(refreshed.Error);
      WorkbenchCommandOutcome outcome = await handler.ExecuteAsync(
        new SetWorkerIdleCommand(60, 0), TestContext.Current.CancellationToken);
      Assert.Null(outcome.Error);
      var state = Assert.IsType<SettingsWorkbenchState>(Assert.Single(outcome.States));
      Assert.Equal(60, state.PaddleIdleSeconds);
      Assert.Equal(0, state.MineruIdleSeconds);
      Assert.Equal(60, fake.Settings.PaddleIdleSeconds);
      Assert.Equal(0, fake.Settings.MineruIdleSeconds);
      // 加载与保存各按需准备一次；保存仍先 prepare 再读改写。
      Assert.Equal(2, preparations);
      Assert.Equal(["prepare", "get", "update"], calls[^3..]);
    }
    finally { Directory.Delete(resourceRoot, recursive: true); }
  }

  private static JsonElement IdleWireProjection(WorkbenchSettingsOwner owner)
  {
    string wire = WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
      new WorkbenchStateEnvelope(1, "settings", WorkbenchStateChange.Replace, owner.CurrentState()));
    using JsonDocument document = JsonDocument.Parse(wire);
    return document.RootElement.GetProperty("payload").GetProperty("state").Clone();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ColdRuntimeLoadFailureOrCancelKeepsIdleUnknownAndSaveRefused(bool cancel)
  {
    string resourceRoot = Path.Combine(Path.GetTempPath(), $"vibeocr-worker-idle-load-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      List<string> calls = [];
      var fake = new OrderedWorkerIdleClient(calls)
      {
        Settings = RemoteConnectionSnapshot() with { PaddleIdleSeconds = 120, MineruIdleSeconds = 0 },
      };
      var settings = new SettingsViewModel(fake);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      Exception prepareError = cancel
        ? new OperationCanceledException()
        : new VibeOCR.App.Inference.InferenceClientNotAttachedException("runtime start refused");
      int preparations = 0;
      await using var handler = CreateWorkerIdleHandler(
        settings, broker, resourceRoot, annotationStore,
        ensureRuntimeReady: _ => { preparations++; return Task.FromException(prepareError); },
        recognition: () => new RecognitionViewModel(fake, new EmptyRecognitionInput()));
      CancellationToken token = TestContext.Current.CancellationToken;

      // 冷态显式加载（settings.refreshRuntime 命令路径）准备失败/取消：
      // 不进入任何真实读写。
      if (cancel)
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
          () => handler.ExecuteAsync(new RefreshRuntimeCommand(), token).AsTask());
      else
        Assert.Equal("desktop_command_failed",
          (await handler.ExecuteAsync(new RefreshRuntimeCommand(), token)).Error?.Code);
      Assert.Equal(1, preparations);
      Assert.Equal(0, fake.GetCalls);
      JsonElement afterFailedLoad = IdleWireProjection(handler.Settings);
      Assert.Equal(JsonValueKind.Null, afterFailedLoad.GetProperty("paddleIdleSeconds").ValueKind);
      Assert.Equal(JsonValueKind.Null, afterFailedLoad.GetProperty("mineruIdleSeconds").ValueKind);

      // 加载失败/取消后保存仍被拒绝：零准备增量、零读零写。
      WorkbenchCommandOutcome refused = await handler.ExecuteAsync(
        new SetWorkerIdleCommand(60, 600), token);
      Assert.Equal("desktop_command_failed", refused.Error?.Code);
      Assert.Equal(1, preparations);
      Assert.Equal(0, fake.GetCalls);
      Assert.Equal(0, fake.UpdateCalls);
      Assert.Equal("请先加载空闲策略后再编辑保存。", settings.Status);
      JsonElement afterRefused = IdleWireProjection(handler.Settings);
      Assert.Equal(JsonValueKind.Null, afterRefused.GetProperty("paddleIdleSeconds").ValueKind);
    }
    finally { Directory.Delete(resourceRoot, recursive: true); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task WorkerIdlePrepareFailureOrCancelKeepsConfirmedValuesWithoutBackendWrites(bool cancel)
  {
    string resourceRoot = Path.Combine(Path.GetTempPath(), $"vibeocr-worker-idle-prepare-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      List<string> calls = [];
      var fake = new OrderedWorkerIdleClient(calls);
      var settings = new SettingsViewModel(fake);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      Exception? prepareError = null;
      await using var handler = CreateWorkerIdleHandler(
        settings, broker, resourceRoot, annotationStore,
        ensureRuntimeReady: _ => prepareError is null
          ? Task.CompletedTask
          : Task.FromException(prepareError));
      var published = new List<SettingsWorkbenchState>();
      handler.StateChanged += state => { if (state is SettingsWorkbenchState update) published.Add(update); };
      CancellationToken token = TestContext.Current.CancellationToken;
      await settings.LoadSnapshotAsync(token);
      await handler.ExecuteAsync(new SetWorkerIdleCommand(300, 120), token);
      int reads = fake.GetCalls;
      int writes = fake.UpdateCalls;
      published.Clear();
      prepareError = cancel
        ? new OperationCanceledException()
        : new VibeOCR.App.Inference.InferenceClientNotAttachedException("runtime start refused");

      if (cancel)
      {
        await Assert.ThrowsAsync<OperationCanceledException>(
          () => handler.ExecuteAsync(new SetWorkerIdleCommand(0, 60), token).AsTask());
        Assert.Empty(published);
      }
      else
      {
        WorkbenchCommandOutcome refused = await handler.ExecuteAsync(
          new SetWorkerIdleCommand(0, 60), token);
        Assert.Equal("desktop_command_failed", refused.Error?.Code);
        Assert.Empty(refused.States);
        Assert.Empty(published);
      }
      // 准备失败/取消不触发读改写，模型与后端保持已确认值。
      Assert.Equal(reads, fake.GetCalls);
      Assert.Equal(writes, fake.UpdateCalls);
      Assert.Equal(300, settings.PaddleIdleSeconds);
      Assert.Equal(120, settings.MineruIdleSeconds);
    }
    finally { Directory.Delete(resourceRoot, recursive: true); }
  }

  [Fact]
  public void WorkerIdleBridgeAcceptsBoundedSecondsAndRejectsInvalidTypes()
  {
    Guid sessionId = Guid.NewGuid();
    string Command(string arguments) => JsonSerializer.Serialize(new
    {
      version = 2, kind = "request", id = Guid.NewGuid(), type = "app.command",
      payload = new { sessionId, command = new { scope = "settings", action = "setWorkerIdle",
        arguments = JsonDocument.Parse(arguments).RootElement } },
    });
    SetWorkerIdleCommand command = Assert.IsType<SetWorkerIdleCommand>(
      WorkbenchBridgeCodec.ParseCommand(Command("{\"paddleSeconds\":0,\"mineruSeconds\":2147483647}"), sessionId).Command);
    Assert.Equal(0, command.PaddleSeconds);
    Assert.Equal(int.MaxValue, command.MineruSeconds);
    foreach (string value in new[] { "-1", "true", "\"600\"", "1.5", "2147483648" })
      Assert.Throws<WorkbenchBridgeProtocolException>(() => WorkbenchBridgeCodec.ParseCommand(
        Command("{\"paddleSeconds\":" + value + ",\"mineruSeconds\":600}"), sessionId));
  }

  [Fact]
  public void BridgeParsesMineruConnectionCommands()
  {
    Guid sessionId = Guid.NewGuid();
    string Command(string action, string arguments) => JsonSerializer.Serialize(new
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
          scope = "settings",
          action,
          arguments = JsonDocument.Parse(arguments).RootElement,
        },
      },
    });

    SetMineruConnectionCommand local = Assert.IsType<SetMineruConnectionCommand>(
      WorkbenchBridgeCodec.ParseCommand(
        Command("setMineruConnection", """{"mode":"local"}"""), sessionId).Command);
    Assert.Equal("local", local.Mode);
    Assert.Null(local.ApiUrl);
    Assert.Null(local.ApiKey);

    SetMineruConnectionCommand remote = Assert.IsType<SetMineruConnectionCommand>(
      WorkbenchBridgeCodec.ParseCommand(
        Command(
          "setMineruConnection",
          """{"mode":"remote","apiUrl":"https://mineru.example.com","apiKey":"key-1"}"""),
        sessionId).Command);
    Assert.Equal("remote", remote.Mode);
    Assert.Equal("https://mineru.example.com", remote.ApiUrl);
    Assert.Equal("key-1", remote.ApiKey);

    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      WorkbenchBridgeCodec.ParseCommand(
        Command("setMineruConnection", """{"mode":"cluster"}"""), sessionId));
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      WorkbenchBridgeCodec.ParseCommand(
        Command(
          "setMineruConnection",
          """{"mode":"local","apiUrl":"https://mineru.example.com","apiKey":""}"""),
        sessionId));
    SetMineruConnectionCommand unchangedKey = Assert.IsType<SetMineruConnectionCommand>(
      WorkbenchBridgeCodec.ParseCommand(
        Command(
          "setMineruConnection",
          """{"mode":"remote","apiUrl":"https://mineru.example.com"}"""),
        sessionId).Command);
    Assert.Null(unchangedKey.ApiKey);
    Assert.IsType<PreparePaddleTextCommand>(
      WorkbenchBridgeCodec.ParseCommand(Command("preparePaddleText", "{}"), sessionId).Command);
    Assert.IsType<CancelPaddleTextCommand>(
      WorkbenchBridgeCodec.ParseCommand(Command("cancelPaddleText", "{}"), sessionId).Command);
    Assert.IsType<CancelVlRegionCommand>(
      WorkbenchBridgeCodec.ParseCommand(Command("cancelVlRegion", "{}"), sessionId).Command);
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      WorkbenchBridgeCodec.ParseCommand(Command("cancelVlRegion", """{"mode":"paddle_text"}"""), sessionId));
    Assert.IsType<PrepareMineruConnectionCommand>(
      WorkbenchBridgeCodec.ParseCommand(
        Command("prepareMineruConnection", "{}"), sessionId).Command);
    SetBatchTaskEngineCommand batch = Assert.IsType<SetBatchTaskEngineCommand>(
      WorkbenchBridgeCodec.ParseCommand(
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
              scope = "batch",
              action = "setTaskEngine",
              arguments = new { engine = "mineru_document" },
            },
          },
        }), sessionId).Command);
    Assert.Equal("mineru_document", batch.Engine);
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      WorkbenchBridgeCodec.ParseCommand(
        Command(
          "setMineruConnection",
          """{"mode":"remote","apiUrl":"https://mineru.example.com","apiKey":"a\nb"}"""),
        sessionId));
    Assert.Throws<WorkbenchBridgeProtocolException>(() =>
      WorkbenchBridgeCodec.ParseCommand(
        Command(
          "setMineruConnection",
          """{"mode":"remote","apiUrl":"","apiKey":""}"""),
        sessionId));
  }

  [Fact]
  public void SettingsStateSerializesMineruConnectionWithoutSecrets()
  {
    var state = new SettingsWorkbenchState(
      WorkbenchTheme.Light,
      false,
      "settings.ready",
      "cpu",
      false,
      CanPreparePaddleText: true,
      IsPreparingPaddleText: true,
      MineruConnection: new SettingsMineruConnectionState(
        true,
        "remote",
        "https://mineru.example.com",
        HasApiKey: true));
    string payload = WorkbenchBridgeCodec.SerializeState(
      Guid.NewGuid(),
      new WorkbenchStateEnvelope(3, "settings", WorkbenchStateChange.Replace, state));
    Assert.Contains("\"canPreparePaddleText\":true", payload);
    Assert.Contains("\"isPreparingPaddleText\":true", payload);
    Assert.Contains(
      "\"mineruConnection\":{\"supported\":true,\"mode\":\"remote\","
        + "\"apiUrl\":\"https://mineru.example.com\",\"hasApiKey\":true}",
      payload);
  }

  [Fact]
  public async Task SetMineruConnectionCommandRoutesThroughTheWorkbenchHandler()
  {
    string resourceRoot = Path.Combine(
      Path.GetTempPath(),
      $"vibeocr-mineru-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      var fake = new MineruInferenceClient
      {
        Health = MineruHealth(remoteCapability: true),
      };
      var settings = new SettingsViewModel(fake);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = new DesktopWorkbenchCommandHandler(
        () => new RecognitionViewModel(fake, new EmptyRecognitionInput()),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        () => settings,
        () => new ShellViewModel(
          new StubHotkeyRegistrar(),
          new StubStartupRegistrar()),
        static () => throw new InvalidOperationException(),
        new DiagnosticsViewModel("test", new PrerequisiteReport([])),
        broker,
        resourceRoot,
        static () => 0,
        annotationStore);

      WorkbenchCommandOutcome refresh = await handler.ExecuteAsync(
        new RefreshRuntimeCommand(),
        TestContext.Current.CancellationToken);
      Assert.Null(refresh.Error);

      WorkbenchCommandOutcome outcome = await handler.ExecuteAsync(
        new SetMineruConnectionCommand(
          "remote",
          "https://mineru.example.com",
          "key-1"),
        TestContext.Current.CancellationToken);

      Assert.Null(outcome.Error);
      SettingsWorkbenchState state = Assert.IsType<SettingsWorkbenchState>(
        Assert.Single(outcome.States));
      Assert.NotNull(state.MineruConnection);
      Assert.True(state.MineruConnection.Supported);
      Assert.Equal("remote", state.MineruConnection.Mode);
      Assert.Equal("https://mineru.example.com", state.MineruConnection.ApiUrl);
      Assert.True(state.MineruConnection.HasApiKey);
      Assert.Equal(1, fake.UpdateCalls);
      await handler.DisposeAsync();
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RemoteConnectionChangePublishesReadyRecognitionCatalogAndNavigationKeepsIt(
    bool prepare)
  {
    string resourceRoot = Path.Combine(
      Path.GetTempPath(), $"vibeocr-mineru-catalog-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      var fake = new MineruInferenceClient
      {
        Health = MineruModeHealth(ready: false),
        HealthAfterUpdate = prepare ? null : MineruModeHealth(ready: true),
        HealthAfterPreload = prepare ? MineruModeHealth(ready: true) : null,
        Settings = prepare ? RemoteConnectionSnapshot() : new SettingsSnapshot(),
      };
      var settings = new SettingsViewModel(fake);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = new DesktopWorkbenchCommandHandler(
        () => new RecognitionViewModel(fake, new EmptyRecognitionInput { HasInput = true }),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        () => settings,
        () => new ShellViewModel(new StubHotkeyRegistrar(), new StubStartupRegistrar()),
        static () => throw new InvalidOperationException(),
        new DiagnosticsViewModel("test", new PrerequisiteReport([])),
        broker,
        resourceRoot,
        static () => 0,
        annotationStore,
        inferenceAttached: () => true);
      await using var application = new WorkbenchApplication(
        (string[])["recognition.engine"], WorkbenchRoute.Settings, handler);
      WorkbenchBootstrap initial = await application.BootstrapAsync(
        TestContext.Current.CancellationToken);
      await handler.RefreshRecognitionCatalogAsync(TestContext.Current.CancellationToken, forceReload: false);
      initial = await application.BootstrapAsync(TestContext.Current.CancellationToken);
      AssertMineruMode(Assert.IsAssignableFrom<WorkbenchState>(
          initial.States.Single(state => state.Scope == "recognition").State),
        "preparation_required", requiresDownload: true);
      AssertMineruMode(Assert.IsAssignableFrom<WorkbenchState>(
          initial.States.Single(state => state.Scope == "batch").State),
        "preparation_required", requiresDownload: true);
      var completed = new TaskCompletionSource<RecognitionWorkbenchState>(
        TaskCreationOptions.RunContinuationsAsynchronously);
      handler.StateChanged += state =>
      {
        if (state is RecognitionWorkbenchState { StatusCode: "recognition.completed" } result)
          completed.TrySetResult(result);
      };
      WorkbenchCommandReceipt started = await application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new SelectRecognitionImageCommand()),
        TestContext.Current.CancellationToken);
      Assert.True(started.Ok);
      RecognitionWorkbenchState previous = await completed.Task.WaitAsync(
        TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      Assert.NotNull(previous.Input);
      Assert.NotNull(previous.Result);
      initial = await application.BootstrapAsync(TestContext.Current.CancellationToken);
      await using IAsyncEnumerator<WorkbenchStateEnvelope> updates = application
        .SubscribeAsync(initial.Revision, TestContext.Current.CancellationToken)
        .GetAsyncEnumerator(TestContext.Current.CancellationToken);

      WorkbenchCommand command = prepare
        ? new PrepareMineruConnectionCommand()
        : new SetMineruConnectionCommand("remote", "https://mineru.example.com", null);
      WorkbenchCommandReceipt changed = await application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), command),
        TestContext.Current.CancellationToken);
      Assert.True(changed.Ok);
      Assert.Equal(prepare ? 1 : 0, fake.PreloadCalls);
      RecognitionWorkbenchState? refreshed = null;
      while (await updates.MoveNextAsync().AsTask().WaitAsync(
        TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))
      {
        if (updates.Current.State is RecognitionWorkbenchState recognition)
        {
          refreshed = recognition;
          break;
        }
      }
      Assert.NotNull(refreshed);
      AssertMineruMode(refreshed, "ready", requiresDownload: false);
      Assert.Equal("recognition.completed", refreshed.StatusCode);
      Assert.NotNull(refreshed.Input);
      Assert.NotNull(refreshed.Result);
      BatchWorkbenchState? refreshedBatch = null;
      while (await updates.MoveNextAsync().AsTask().WaitAsync(
        TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))
      {
        if (updates.Current.State is BatchWorkbenchState batch)
        {
          refreshedBatch = batch;
          break;
        }
      }
      Assert.NotNull(refreshedBatch);
      AssertMineruMode(refreshedBatch, "ready", requiresDownload: false);

      WorkbenchCommandReceipt selected = await application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(),
          new SetTaskEngineCommand("mineru_document")),
        TestContext.Current.CancellationToken);
      Assert.True(selected.Ok);

      WorkbenchCommandReceipt navigated = await application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(),
          new NavigateWorkbenchCommand(WorkbenchRoute.Recognition)),
        TestContext.Current.CancellationToken);
      Assert.True(navigated.Ok);
      WorkbenchBootstrap afterNavigation = await application.BootstrapAsync(
        TestContext.Current.CancellationToken);
      Assert.Equal(WorkbenchRoute.Recognition, afterNavigation.Route);
      AssertMineruMode(Assert.IsAssignableFrom<WorkbenchState>(
          afterNavigation.States.Single(state => state.Scope == "recognition").State),
        "ready", requiresDownload: false);
      AssertMineruMode(Assert.IsAssignableFrom<WorkbenchState>(
          afterNavigation.States.Single(state => state.Scope == "batch").State),
        "ready", requiresDownload: false);
      BatchWorkbenchState batchAfterNavigation = Assert.IsType<BatchWorkbenchState>(
        afterNavigation.States.Single(state => state.Scope == "batch").State);
      Assert.False(Assert.Single(batchAfterNavigation.Engines!,
        engine => engine.Engine == "mineru_document").IsTaskOverride);
      Assert.True((await application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new SetTaskEngineCommand("paddle_text")),
        TestContext.Current.CancellationToken)).Ok);
      fake.FailModelPreparation = true;
      var failed = new TaskCompletionSource<RecognitionWorkbenchState>(
        TaskCreationOptions.RunContinuationsAsynchronously);
      bool showedDownload = false;
      handler.StateChanged += state =>
      {
        if (state is not RecognitionWorkbenchState recognition) return;
        if (recognition.IsBusy && recognition.StatusMessage == "正在下载模型 PP-OCRv6_small_det")
          showedDownload = true;
        if (recognition.StatusCode == "recognition.failed") failed.TrySetResult(recognition);
      };
      Assert.True((await application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new SelectRecognitionImageCommand()),
        TestContext.Current.CancellationToken)).Ok);
      var failure = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      Assert.True(showedDownload);
      Assert.Contains("模型未准备", failure.StatusMessage);
      using var envelope = JsonDocument.Parse(WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
        new WorkbenchStateEnvelope(4, "recognition", WorkbenchStateChange.Replace, failure)));
      Assert.Equal(failure.StatusMessage, envelope.RootElement.GetProperty("payload")
        .GetProperty("state").GetProperty("statusMessage").GetString());
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Fact]
  public async Task UnavailableBatchModeIsRejectedAtSelectionAndBeforeBackgroundStart()
  {
    string resourceRoot = Path.Combine(Path.GetTempPath(),
      $"vibeocr-batch-selection-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      var fake = new MineruInferenceClient { Health = MineruModeHealth(ready: true) };
      var settings = new SettingsViewModel(fake);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = new DesktopWorkbenchCommandHandler(
        () => new RecognitionViewModel(fake, new EmptyRecognitionInput()),
        () => new BatchViewModel(fake, new EmptyBatchFiles()),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        () => settings,
        () => new ShellViewModel(new StubHotkeyRegistrar(), new StubStartupRegistrar()),
        static () => throw new InvalidOperationException(),
        new DiagnosticsViewModel("test", new PrerequisiteReport([])),
        broker, resourceRoot, static () => 0, annotationStore);
      CancellationToken cancellationToken = TestContext.Current.CancellationToken;

      Assert.Null((await handler.ExecuteAsync(new RefreshRuntimeCommand(), cancellationToken)).Error);
      Assert.Null((await handler.ExecuteAsync(
        new SetBatchTaskEngineCommand("mineru_document"), cancellationToken)).Error);

      fake.Health = MineruModeHealth(ready: false, unavailable: true);
      Assert.Null((await handler.ExecuteAsync(new RefreshRuntimeCommand(), cancellationToken)).Error);
      WorkbenchCommandOutcome start = await handler.ExecuteAsync(
        new StartBatchCommand(), cancellationToken);
      Assert.Equal("recognition_mode_unavailable", start.Error?.Code);
      Assert.Empty(start.States);

      Assert.Null((await handler.ExecuteAsync(
        new SetBatchTaskEngineCommand(null), cancellationToken)).Error);
      WorkbenchCommandOutcome select = await handler.ExecuteAsync(
        new SetBatchTaskEngineCommand("mineru_document"), cancellationToken);
      Assert.Equal("recognition_mode_unavailable", select.Error?.Code);
      Assert.Empty(select.States);
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Fact]
  public async Task InvalidMineruTierDoesNotChangeTaskChoicesOrBreakCatalogRefresh()
  {
    string resourceRoot = Path.Combine(Path.GetTempPath(),
      $"vibeocr-mineru-tier-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      var fake = new MineruInferenceClient
      {
        Health = MineruModeHealthWithTier(Wire.MineruTierAvailability.Ready),
      };
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = new DesktopWorkbenchCommandHandler(
        () => new RecognitionViewModel(fake, new EmptyRecognitionInput()),
        () => new BatchViewModel(fake, new EmptyBatchFiles()),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        () => new SettingsViewModel(fake),
        () => new ShellViewModel(new StubHotkeyRegistrar(), new StubStartupRegistrar()),
        static () => throw new InvalidOperationException(),
        new DiagnosticsViewModel("test", new PrerequisiteReport([])),
        broker, resourceRoot, static () => 0, annotationStore);
      CancellationToken cancellationToken = TestContext.Current.CancellationToken;

      Assert.Null((await handler.ExecuteAsync(new RefreshRuntimeCommand(), cancellationToken)).Error);
      Assert.Null((await handler.ExecuteAsync(
        new SetTaskEngineCommand("mineru_document"), cancellationToken)).Error);
      Assert.Null((await handler.ExecuteAsync(
        new SetBatchTaskEngineCommand("mineru_document"), cancellationToken)).Error);

      fake.Health = MineruModeHealthWithTier(Wire.MineruTierAvailability.Unavailable);
      Assert.Null((await handler.ExecuteAsync(new RefreshRuntimeCommand(), cancellationToken)).Error);
      RecognitionWorkbenchState recognitionState = Assert.IsType<RecognitionWorkbenchState>(
        handler.InitialStates.Single(state => state.Scope == "recognition"));
      BatchWorkbenchState batchState = Assert.IsType<BatchWorkbenchState>(
        handler.InitialStates.Single(state => state.Scope == "batch"));
      Assert.Equal("mineru_document", recognitionState.TaskEngine);
      Assert.Equal("mineru_document", batchState.TaskEngine);
      AssertMineruMode(recognitionState, "unavailable", requiresDownload: false);
      AssertMineruMode(batchState, "unavailable", requiresDownload: false);
      Assert.Null((await handler.ExecuteAsync(new SetBatchWindowCommand(0), cancellationToken)).Error);
      Assert.Equal("recognition_mode_unavailable", (await handler.ExecuteAsync(
        new StartBatchCommand(), cancellationToken)).Error?.Code);

      Assert.Null((await handler.ExecuteAsync(
        new SetTaskEngineCommand(null), cancellationToken)).Error);
      Assert.Null((await handler.ExecuteAsync(
        new SetBatchTaskEngineCommand(null), cancellationToken)).Error);

      WorkbenchCommandOutcome recognition = await handler.ExecuteAsync(
        new SetTaskEngineCommand("mineru_document"), cancellationToken);
      WorkbenchCommandOutcome batch = await handler.ExecuteAsync(
        new SetBatchTaskEngineCommand("mineru_document"), cancellationToken);
      Assert.Equal("recognition_mode_unavailable", recognition.Error?.Code);
      Assert.Equal("recognition_mode_unavailable", batch.Error?.Code);

      Assert.Null((await handler.ExecuteAsync(new RefreshRuntimeCommand(), cancellationToken)).Error);
      recognitionState = Assert.IsType<RecognitionWorkbenchState>(
        handler.InitialStates.Single(state => state.Scope == "recognition"));
      batchState = Assert.IsType<BatchWorkbenchState>(
        handler.InitialStates.Single(state => state.Scope == "batch"));
      Assert.Null(recognitionState.TaskEngine);
      Assert.Null(batchState.TaskEngine);
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task TextPreparationRequiresExplicitActionAndReportsFailure(bool fail)
  {
    var fake = new MineruInferenceClient
    {
      Health = MineruModeHealth(ready: true),
      Settings = RemoteConnectionSnapshot(),
      ResidencyTask = Task.FromResult(new ResidencyStatus
      {
        Entries = (ResidencyEntry[])[new ResidencyEntry
        {
          Pipeline = "OCR", ResourceId = "paddle_text_small", Kind = ResidencyKind.Evicted,
          ModelsPrepared = false,
        }],
      }),
      PreloadTask = fail ? Task.FromException<ResidencyStatus>(new InferenceClientException(
        HttpV2ErrorCode.BackendUnavailable, "offline", retryable: true)) : null,
    };
    var viewModel = new SettingsViewModel(fake);
    await viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);
    Assert.True(viewModel.CanPreparePaddleText);
    Assert.True(viewModel.PaddleModelsMissing());
    Assert.False(viewModel.PaddleModelsMissing(new() { ModelPreset = "medium" }));
    Assert.Equal(0, fake.PreloadCalls);
    await viewModel.PreparePaddleTextAsync(TestContext.Current.CancellationToken);
    Assert.False(viewModel.IsBusy);
    Assert.Equal(1, fake.PreloadCalls);
    Assert.NotNull(fake.LastPreload);
    Assert.Equal("OCR", Assert.Single(fake.LastPreload.Pipelines));
    Assert.Equal(Wire.RecognitionModeId.PaddleText, Assert.Single(fake.LastPreload.RecognitionModes!));
    Assert.Contains(fail ? "准备失败" : "已准备好", viewModel.Status);
  }

  [Fact]
  public async Task OlderAvailabilityReadCannotOverwriteNewSourceHints()
  {
    var fake = new MineruInferenceClient
    {
      Health = MineruModeHealth(ready: true),
      Settings = RemoteConnectionSnapshot(),
    };
    var model = new SettingsViewModel(fake);
    var token = TestContext.Current.CancellationToken;
    await model.LoadSnapshotAsync(token);
    var delayed = new TaskCompletionSource<ResidencyStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
    fake.ResidencyTask = delayed.Task;
    var previous = model.RefreshPaddleCacheAsync(token);
    fake.ResidencyTask = Task.FromResult(new ResidencyStatus
    {
      Entries = (ResidencyEntry[])[new ResidencyEntry
      {
        Pipeline = "OCR", ResourceId = "paddle_text_small", Kind = ResidencyKind.Evicted,
        ModelsPrepared = false,
      }],
    });
    await model.RefreshPaddleCacheAsync(token);
    delayed.SetResult(new ResidencyStatus());
    await previous;
    Assert.True(model.PaddleModelsMissing());
    model.ClearSelection();
    Assert.False(model.PaddleModelsMissing());
  }

  [Fact]
  public async Task ProgressTimeoutLeavesPreloadCancellableAndPreservesMissingRoles()
  {
    var preload = new TaskCompletionSource<ResidencyStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new MineruInferenceClient
    {
      Health = MineruModeHealth(ready: true),
      Settings = RemoteConnectionSnapshot(),
      PreloadTask = preload.Task,
      ResidencyTask = Task.FromResult(new ResidencyStatus
      {
        Entries = (ResidencyEntry[])[new ResidencyEntry
        {
          Pipeline = "PP-StructureV3", ResourceId = "paddle_structure_tables", Kind = ResidencyKind.Evicted,
          ModelsPrepared = false,
        }, new ResidencyEntry
        {
          Pipeline = "OCR", ResourceId = "paddle_text_doc_orientation", Kind = ResidencyKind.Evicted,
          ModelsPrepared = false,
        }],
      }),
    };
    var model = new SettingsViewModel(fake);
    await model.LoadSnapshotAsync(TestContext.Current.CancellationToken);
    Assert.True(model.PaddleModelsMissing());
    Assert.False(model.PaddleModelsMissing(new() { UseDocOrientationClassify = false }));
    Assert.True(model.PaddleModelsMissing(mode: "paddle_structure"));
    var actions = WorkbenchImageOwner.BuildSelectionModeEntries(model.RecognitionSelection,
      mode => mode.Id == "paddle_table");
    var table = Assert.Single(actions, entry => entry.ModeId == "paddle_table");
    Assert.Equal("ready", table.Availability);
    Assert.Contains("需要联网下载", table.Hint);
    Assert.False(model.PaddleModelsMissing(new() { UseTableRecognition = false }, "paddle_structure"));
    Assert.False(model.PaddleModelsMissing(mode: "paddle_table"));
    fake.ResidencyTask = Task.FromException<ResidencyStatus>(new TaskCanceledException());
    var preparing = model.PreparePaddleTextAsync(TestContext.Current.CancellationToken);
    await fake.ProgressRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    Assert.True(model.IsPreparingPaddleText);
    model.CancelPaddleText();
    await preparing;
    Assert.Contains("已取消", model.Status);
    Assert.True(model.PaddleModelsMissing());
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task StaleRemotePreparationCannotReplaceNewerRead(bool fail)
  {
    var preload = new TaskCompletionSource<ResidencyStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
    var residency = new TaskCompletionSource<ResidencyStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new MineruInferenceClient
    {
      Health = MineruModeHealth(ready: true),
      Settings = RemoteConnectionSnapshot(),
      PreloadTask = preload.Task,
    };
    var viewModel = new SettingsViewModel(fake);
    await viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);
    Task preparation = viewModel.PrepareMineruRemoteAsync(TestContext.Current.CancellationToken);
    viewModel.InvalidateSnapshot();
    fake.ResidencyTask = residency.Task;
    Task newerRead = viewModel.LoadSnapshotAsync(TestContext.Current.CancellationToken);
    string newerStatus = viewModel.Status;
    int healthCalls = fake.HealthCalls;
    try
    {
      if (fail) preload.SetException(new InferenceClientException(
        HttpV2ErrorCode.BackendUnavailable, "old instance", retryable: true));
      else preload.SetResult(new ResidencyStatus());
      await preparation.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      Assert.True(viewModel.IsBusy);
      Assert.Equal(newerStatus, viewModel.Status);
      Assert.Equal(healthCalls, fake.HealthCalls);
    }
    finally
    {
      residency.TrySetResult(new ResidencyStatus());
      await newerRead.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
  }

  private static Wire.Health MineruModeHealthWithTier(Wire.MineruTierAvailability availability)
  {
    Wire.Health health = MineruModeHealth(ready: true);
    return health with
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
                Availability = availability,
                ReasonCode = availability == Wire.MineruTierAvailability.Unavailable
                  ? "tier_unavailable" : null,
              },
            ],
            Languages = (string[])["ch"],
          },
        },
      ],
    };
  }

  [Fact]
  public async Task CancelTextPreparationReleasesBusyStateForRetry()
  {
    var preload = new TaskCompletionSource<ResidencyStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new MineruInferenceClient
    {
      Health = MineruModeHealth(ready: true),
      Settings = RemoteConnectionSnapshot(),
      PreloadTask = preload.Task,
    };
    var model = new SettingsViewModel(fake);
    await model.LoadSnapshotAsync(TestContext.Current.CancellationToken);
    var first = model.PreparePaddleTextAsync(TestContext.Current.CancellationToken);
    Assert.True(model.IsPreparingPaddleText);
    model.CancelPaddleText();
    await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    Assert.False(model.IsBusy);
    Assert.False(model.IsPreparingPaddleText);
    Assert.Contains("已取消", model.Status);
    Assert.Contains("保留", model.Status);
    preload.SetResult(new ResidencyStatus());
    await model.PreparePaddleTextAsync(TestContext.Current.CancellationToken);
    Assert.Equal(2, fake.PreloadCalls);
    Assert.Contains("已准备好", model.Status);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ModelPreparationCancellationTargetsOnlyTheRequestedMode(bool vlRegion)
  {
    var completion = new TaskCompletionSource<ResidencyStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new MineruInferenceClient { Health = VlRegionHealth(), PreloadTask = completion.Task };
    var model = new SettingsViewModel(fake);
    CancellationToken token = TestContext.Current.CancellationToken;
    await model.LoadSnapshotAsync(token);

    Task preparing = vlRegion ? model.ChangeVlRegionResidencyAsync(prepare: true, token) : model.PreparePaddleTextAsync(token);
    Assert.Equal(vlRegion, model.IsPreparingVlRegion);
    Assert.Equal(!vlRegion, model.IsPreparingPaddleText);
    if (vlRegion) model.CancelPaddleText();
    else model.CancelVlRegion();
    Assert.False(fake.PreloadCancellation.IsCancellationRequested);
    if (vlRegion) model.CancelVlRegion();
    else model.CancelPaddleText();
    Assert.True(fake.PreloadCancellation.IsCancellationRequested);

    await preparing.WaitAsync(TimeSpan.FromSeconds(5), token);
    Assert.False(model.IsPreparingVlRegion);
    Assert.False(model.IsPreparingPaddleText);
    Assert.False(model.IsBusy);
    Assert.Contains("已取消准备", model.Status);
    Assert.Equal(vlRegion ? Wire.RecognitionModeId.PaddleRegionVl : Wire.RecognitionModeId.PaddleText,
      Assert.Single(fake.LastPreload!.RecognitionModes!));
  }

  [Fact]
  public async Task VlPreloadReportsVulkanReprobeFailure()
  {
    var details = new Dictionary<string, JsonElement>
    {
      ["reason"] = JsonSerializer.SerializeToElement("vl_vulkan_unavailable"),
    };
    var fake = new MineruInferenceClient
    {
      Health = VlRegionHealth(),
      Settings = new VlRegionPreference("table", "vulkan").Apply(new SettingsSnapshot()),
      PreloadTask = Task.FromException<ResidencyStatus>(
        new InferenceClientException(HttpV2ErrorCode.ValidationError, "Validation error", false, details)),
    };
    var model = new SettingsViewModel(fake);
    CancellationToken token = TestContext.Current.CancellationToken;
    await model.LoadSnapshotAsync(token);
    await model.ChangeVlRegionResidencyAsync(prepare: true, token);

    Assert.Equal(1, fake.PreloadCalls);
    Assert.Contains("Vulkan0", model.Status);
    Assert.Contains("CPU", model.Status);
    Assert.False(model.IsPreparingVlRegion);
  }

  private static Wire.Health VlRegionHealth()
  {
    Wire.Health health = MineruModeHealth(ready: true);
    Wire.CapabilityDescriptor descriptor = Assert.Single(health.CapabilityDescriptors!);
    Wire.RecognitionModeCatalog catalog = descriptor.RecognitionModeCatalog!;
    Wire.RecognitionModeDescriptor vl = Mode(Wire.RecognitionModeId.PaddleTable, ready: true);
    return health with
    {
      Capabilities = (string[])[.. health.Capabilities, RecognitionModeCatalog.VlRegionCapability],
      CapabilityDescriptors = (Wire.CapabilityDescriptor[])[descriptor with
      {
        RecognitionModeCatalog = catalog with
        {
          Modes = (Wire.RecognitionModeDescriptor[])[.. catalog.Modes, vl with
          {
            Id = Wire.RecognitionModeId.PaddleRegionVl,
            PipelineId = Wire.ExecutionPipelineId.PaddleOCRVLRegion,
            SupportedOptions = (string[])["vl_device", "vl_task", "local_models_only"],
            VlVulkanAvailable = true,
            Lifecycle = vl.Lifecycle with { SupportsPreload = true, SupportsRelease = true },
          }],
        },
      }],
    };
  }

  private static void AssertMineruMode(
    WorkbenchState state, string availability, bool requiresDownload)
  {
    IReadOnlyList<RecognitionEngineChoice>? engines = state switch
    {
      RecognitionWorkbenchState recognition => recognition.Engines,
      BatchWorkbenchState batch => batch.Engines,
      _ => throw new InvalidOperationException("Expected recognition or batch state."),
    };
    RecognitionEngineChoice mineru = Assert.Single(engines!,
      engine => engine.Engine == "mineru_document");
    Assert.Equal(availability, mineru.Availability);
    Assert.Equal(requiresDownload, mineru.RequiresDownload);
  }

  private static Wire.Health MineruModeHealth(bool ready, bool unavailable = false) => new()
  {
    SchemaVersion = 2,
    InstanceId = "sup-1",
    ProtocolVersion = 2,
    Ready = true,
    Draining = false,
    Capabilities =
    (string[])[
      RuntimeSelectionService.MineruRemoteApiCapability,
      RuntimeSelectionService.RecognitionModesCapability,
    ],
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
            Mode(Wire.RecognitionModeId.WindowsText, ready),
            Mode(Wire.RecognitionModeId.PaddleText, ready),
            Mode(Wire.RecognitionModeId.PaddleStructure, ready),
            Mode(Wire.RecognitionModeId.MineruDocument, ready, unavailable),
            Mode(Wire.RecognitionModeId.PaddleTable, ready),
          ],
        },
      },
    ],
  };

  private static Wire.RecognitionModeDescriptor Mode(
    Wire.RecognitionModeId id, bool ready, bool unavailable = false)
  {
    var (family, pipeline, engine, provisioning, lifecycle) = id switch
    {
      Wire.RecognitionModeId.WindowsText => (Wire.RecognitionModeFamily.Text,
        Wire.ExecutionPipelineId.OCR, (Wire.OcrEngineId?)Wire.OcrEngineId.Windows,
        Wire.RecognitionModeProvisioning.OperatingSystem, Wire.RecognitionModeLifecycleKind.Unmanaged),
      Wire.RecognitionModeId.PaddleText => (Wire.RecognitionModeFamily.Text,
        Wire.ExecutionPipelineId.OCR, (Wire.OcrEngineId?)Wire.OcrEngineId.Paddleocr,
        Wire.RecognitionModeProvisioning.BaseRuntime, Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
      Wire.RecognitionModeId.PaddleStructure => (Wire.RecognitionModeFamily.Document,
        Wire.ExecutionPipelineId.PPStructureV3, (Wire.OcrEngineId?)null,
        Wire.RecognitionModeProvisioning.AdvancedComponent, Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
      Wire.RecognitionModeId.MineruDocument => (Wire.RecognitionModeFamily.Document,
        Wire.ExecutionPipelineId.MinerU, (Wire.OcrEngineId?)null,
        Wire.RecognitionModeProvisioning.AdvancedComponent, Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
      Wire.RecognitionModeId.PaddleTable => (Wire.RecognitionModeFamily.Specialized,
        Wire.ExecutionPipelineId.TABLERECOGNITION, (Wire.OcrEngineId?)null,
        Wire.RecognitionModeProvisioning.AdvancedComponent, Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
      _ => throw new ArgumentOutOfRangeException(nameof(id)),
    };
    bool mineru = id == Wire.RecognitionModeId.MineruDocument;
    return new Wire.RecognitionModeDescriptor
    {
      Id = id,
      Family = family,
      PipelineId = pipeline,
      Engine = engine,
      Provisioning = provisioning,
      Availability = mineru && unavailable
        ? Wire.RecognitionModeAvailability.Unavailable
        : mineru && !ready
          ? Wire.RecognitionModeAvailability.PreparationRequired
          : Wire.RecognitionModeAvailability.Ready,
      ReasonCode = mineru && !ready ? "runtime_component_missing" : null,
      RequiredComponent = mineru && !ready ? "mineru-cpu" : null,
      SupportedOptions = [],
      Lifecycle = new Wire.RecognitionModeLifecycle
      {
        Kind = lifecycle,
        SupportsPreload = mineru || id == Wire.RecognitionModeId.PaddleText,
        SupportsTtl = mineru,
        SupportsPinning = false,
        SupportsRelease = mineru,
      },
    };
  }

  private static Wire.Health MineruHealth(bool remoteCapability) => new()
  {
    SchemaVersion = 2,
    InstanceId = "sup-1",
    ProtocolVersion = 2,
    Ready = true,
    Draining = false,
    Capabilities = remoteCapability
      ? (string[])[RuntimeSelectionService.MineruRemoteApiCapability]
      : [],
  };

  private static SettingsSnapshot RemoteConnectionSnapshot() => new()
  {
    Extra = new Dictionary<string, JsonElement>
    {
      ["mineru_connection"] = JsonSerializer.SerializeToElement(new
      {
        mode = "remote",
        api_url = "https://mineru.example.com",
        api_key = "stored-key",
      }),
    },
  };

  private sealed class MineruInferenceClient : InferenceClientStub, IInferenceClient
  {
    public Wire.Health Health { get; set; } = new()
    {
      SchemaVersion = 2,
      InstanceId = "sup-1",
      ProtocolVersion = 2,
      Ready = true,
      Draining = false,
      Capabilities = [],
    };

    public SettingsSnapshot Settings { get; set; } = new();

    public SettingsSnapshot? LastUpdate { get; private set; }

    public Wire.Health? HealthAfterUpdate { get; init; }

    public Wire.Health? HealthAfterPreload { get; init; }

    public InferenceClientException? UpdateThrows { get; set; }

    public int UpdateCalls { get; private set; }

    public int HealthCalls { get; private set; }

    public int PreloadCalls { get; private set; }
    public Wire.RuntimePreloadRequest? LastPreload { get; private set; }
    public CancellationToken PreloadCancellation { get; private set; }

    public Task<ResidencyStatus>? PreloadTask { get; init; }

    public Task<ResidencyStatus>? ResidencyTask { get; set; }
    public TaskCompletionSource ProgressRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken) => Task.FromResult(new JobRef
      {
        JobId = "job-mineru-test",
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

    public bool FailModelPreparation { get; set; }

    public override Task<JobUpdate> ObserveAsync(
      string jobId, int afterSequence, CancellationToken cancellationToken) =>
      Task.FromResult(FailModelPreparation ? new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Interactive,
          State = afterSequence == 0 ? JobState.Running : JobState.Failed,
          Stage = "model_downloading:PP-OCRv6_small_det",
        },
        Events = [],
        Outcomes = afterSequence == 0 ? [] : (ItemOutcome[])[new ItemOutcome
        {
          ItemId = "it-0",
          State = ItemState.Failed,
          Attempt = 1,
          ErrorCode = "BACKEND_UNAVAILABLE",
          ErrorDetail = new Dictionary<string, JsonElement>
          {
            ["reason"] = JsonSerializer.SerializeToElement("model_preparation_failed"),
          },
        }],
        ThroughSequence = afterSequence + 1,
      } : new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Interactive,
          State = JobState.Completed,
        },
        Events = [],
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
              ["raw_text"] = JsonSerializer.SerializeToElement("recognized text"),
            },
          },
        ],
        ThroughSequence = afterSequence,
      });

    public override Task<ResidencyStatus> GetResidencyAsync(
      CancellationToken cancellationToken)
    {
      if (PreloadCalls > 0) ProgressRequested.TrySetResult();
      return ResidencyTask ?? Task.FromResult(new ResidencyStatus());
    }

    public override Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken)
    {
      HealthCalls++;
      return Task.FromResult(Health);
    }

    public override Task<SettingsSnapshot> GetSettingsAsync(
      CancellationToken cancellationToken) => Task.FromResult(Settings);

    public override Task<SettingsSnapshot> UpdateSettingsAsync(
      SettingsSnapshot settings,
      CancellationToken cancellationToken)
    {
      UpdateCalls++;
      if (UpdateThrows is not null)
      {
        throw UpdateThrows;
      }
      LastUpdate = settings;
      Settings = settings;
      if (HealthAfterUpdate is not null) Health = HealthAfterUpdate;
      return Task.FromResult(settings);
    }

    public Task<ResidencyStatus> PreloadRuntimeAsync(
      Wire.RuntimePreloadRequest request,
      CancellationToken cancellationToken)
    {
      LastPreload = request;
      PreloadCancellation = cancellationToken;
      PreloadCalls++;
      if (HealthAfterPreload is not null) Health = HealthAfterPreload;
      return PreloadTask?.WaitAsync(cancellationToken) ?? Task.FromResult(new ResidencyStatus());
    }
  }

  internal static DesktopWorkbenchCommandHandler CreateWorkerIdleHandler(
    SettingsViewModel settings, WorkbenchResourceBroker broker,
    string resourceRoot, WorkbenchAnnotationStore annotationStore,
    Func<CancellationToken, Task>? ensureRuntimeReady = null,
    Func<VibeOCR.App.Features.Recognition.RecognitionViewModel>? recognition = null)
  {
    recognition ??= static () => throw new InvalidOperationException();
    return new(
    recognition,
    static () => throw new InvalidOperationException(),
    static () => throw new InvalidOperationException(),
    static () => throw new InvalidOperationException(),
    () => settings,
    () => new ShellViewModel(new StubHotkeyRegistrar(), new StubStartupRegistrar()),
    static () => throw new InvalidOperationException(),
    new DiagnosticsViewModel("test", new PrerequisiteReport([])),
    broker, resourceRoot, static () => 0, annotationStore, ensureRuntimeReady: ensureRuntimeReady);
  }

  /// <summary>
  /// 记录空闲设置读改写调用顺序的推理桩：prepare 由宿主注入的
  /// ensureRuntimeReady 记录，用于断言“先准备、后真实调用”；
  /// 暴露最小 health/residency 以支持 LoadSnapshot 加载真实值。
  /// </summary>
  private sealed class OrderedWorkerIdleClient(List<string> calls) : InferenceClientStub
  {
    public SettingsSnapshot Settings { get; set; } = new();

    public int GetCalls { get; private set; }

    public int UpdateCalls { get; private set; }

    public override Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken) => Task.FromResult(
      new Wire.Health
      {
        SchemaVersion = 2,
        InstanceId = "sup-idle",
        ProtocolVersion = 2,
        Ready = true,
        Draining = false,
        Capabilities = [],
      });

    public override Task<VibeOCR.Contracts.HttpV2.ResidencyStatus> GetResidencyAsync(
      CancellationToken cancellationToken) => Task.FromResult(new VibeOCR.Contracts.HttpV2.ResidencyStatus());

    public override Task<SettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken)
    {
      GetCalls++;
      calls.Add("get");
      return Task.FromResult(Settings);
    }

    public override Task<SettingsSnapshot> UpdateSettingsAsync(
      SettingsSnapshot settings, CancellationToken cancellationToken)
    {
      UpdateCalls++;
      calls.Add("update");
      Settings = settings;
      return Task.FromResult(settings);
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

  private sealed class EmptyRecognitionInput : IInputService
  {
    public bool HasInput { get; init; }

    public Task<RecognitionInput?> PickFileAsync(CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(HasInput
        ? new RecognitionInput([1, 2, 3, 4], "image/png", "image.png", "file")
        : null);

    public Task<RecognitionInput?> ReadClipboardAsync(CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(null);

    public Task<RecognitionInput?> CaptureScreenAsync(CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(null);

    public Task<RecognitionInput?> ReadDroppedFileAsync(
      string path, CancellationToken cancellationToken) => Task.FromResult<RecognitionInput?>(null);
  }

  private sealed class EmptyBatchFiles : IBatchFileSource
  {
    public Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<string>>([]);

    public Task<(byte[] Data, string MediaType)> ReadAsync(
      string path, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("No batch file should be read during selection.");
  }
}
