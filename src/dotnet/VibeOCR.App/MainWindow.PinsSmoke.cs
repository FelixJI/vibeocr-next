using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using VibeOCR.App.Features.Pins;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace VibeOCR.App;

public sealed partial class MainWindow
{
  // 在 Activate 之前订阅，避免错过早到的首帧。冷启动和场景操作共享外层
  // 30 秒进程预算，订阅任务存在本身并不表示首次快照已经发完。
  internal async Task ActivatePinSmokeAsync()
  {
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void Observe(string state)
    {
      CaptureUiSmokeTrace.Stage($"pins.host.{state}");
      if (state == "bridge-ready") ready.TrySetResult();
    }
    webHost.StateChanged += Observe;
    try
    {
      Activate();
      await ready.Task;
      if (!webHost.HasSubscription)
        throw new InvalidOperationException("Pin workbench subscription ended during bootstrap.");
    }
    finally { webHost.StateChanged -= Observe; }
  }

  internal async Task ShutdownPinsSmokeAsync(bool verifyBrowserExit)
  {
    CoreWebView2? core = verifyBrowserExit ? WorkbenchWebView.CoreWebView2 : null;
    CoreWebView2Environment? environment = core?.Environment;
    uint browserPid = core?.BrowserProcessId ?? 0;
    var browserExited = new TaskCompletionSource<CoreWebView2BrowserProcessExitKind>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    void OnBrowserExited(CoreWebView2Environment _, CoreWebView2BrowserProcessExitedEventArgs args)
    {
      if (args.BrowserProcessId == browserPid) browserExited.TrySetResult(args.BrowserProcessExitKind);
    }

    // A closed App process does not prove the browser group released the isolated test profile.
    if (environment is not null) environment.BrowserProcessExited += OnBrowserExited;
    try
    {
      Close();
      await ShutdownCompletion;
      if (!verifyBrowserExit) return;
      if (environment is null || browserPid == 0)
        throw new InvalidOperationException("Pin smoke WebView2 browser process is missing.");
      WorkbenchWebView.Close();
      CoreWebView2BrowserProcessExitKind exitKind = await browserExited.Task.WaitAsync(TimeSpan.FromSeconds(10));
      if (exitKind != CoreWebView2BrowserProcessExitKind.Normal)
        throw new InvalidOperationException($"Pin smoke WebView2 process {browserPid} exited with {exitKind}.");
      CaptureUiSmokeTrace.Stage("pins.browser-exited");
    }
    finally
    {
      if (environment is not null) environment.BrowserProcessExited -= OnBrowserExited;
    }
  }

  private static async Task WaitForPinCheckAsync(Func<Task<bool>> condition, string failure)
  {
    var elapsed = Stopwatch.StartNew();
    while (!await condition())
    {
      if (elapsed.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(failure);
      await Task.Delay(25);
    }
  }

  private async Task VerifyPinPhysicalClientAsync()
  {
    async Task<WorkbenchAnnotationFile> CreateImageAsync(int width, int height)
    {
      using var encoded = new InMemoryRandomAccessStream();
      BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
      byte[] pixels = new byte[width * height * 4];
      Array.Fill(pixels, (byte)255);
      encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
        (uint)width, (uint)height, 96, 96, pixels);
      await encoder.FlushAsync();
      encoded.Seek(0);
      WorkbenchAnnotationLease lease = await annotationStore.UploadPngAsync(
        encoded.AsStreamForRead(), CancellationToken.None);
      return annotationStore.Take(lease.ResourceUri);
    }

    using WorkbenchAnnotationFile original = await CreateImageAsync(976, 836);
    using WorkbenchAnnotationFile snapshot = await CreateImageAsync(800, 600);
    using WorkbenchAnnotationFile secondImage = await CreateImageAsync(976, 836);
    Guid pinSession = Guid.NewGuid();
    var pinLayer = new RecognitionTextLayerState("textlayer.ready", null, new(pinSession.ToString("N"), 0),
      "paddle_text", "pins-smoke", null, (RecognitionTextLayerLine[])[new("VibeOCR 123", 100, 100, 600, 200)]);
    using var pin = new PinnedImageWindow(original, pinSession, 0, pinLayer, [],
      () => Task.FromResult<RecognitionTextLayerState?>(null), () => "pins-smoke");
    using var secondPin = new PinnedImageWindow(secondImage, pinSession, 0, pinLayer, [],
      () => Task.FromResult<RecognitionTextLayerState?>(null), () => "pins-smoke");
    int doubleTaps = 0;
    Action stopFirstTap = pin.SmokeObserveDoubleTap(() => doubleTaps++);
    Action stopSecondTap = secondPin.SmokeObserveDoubleTap(() => doubleTaps++);
    var failures = new List<string>();
    string TraceDragState(string phase)
    {
      string state = $"first=[{pin.SmokeMouseInputState}], second=[{secondPin.SmokeMouseInputState}]";
      CaptureUiSmokeTrace.Stage($"pins.drag-state.{phase}: {state}");
      return state;
    }
    void CheckDragReleased(PinnedImageWindow target, string phase)
    {
      bool released = target.SmokeMouseInputReleased;
      string state = TraceDragState(phase);
      if (!released)
        throw new InvalidOperationException($"Pin drag returned before its mouse input released: target={target.PinId}; {state}");
    }
    void CheckClient(string phase)
    {
      var expected = pin.SmokeExpectedOriginalClientSize;
      var actual = pin.SmokeClientSize;
      string evidence = $"{phase}: actual={actual.Width}x{actual.Height}, expected={expected.Width}x{expected.Height}";
      CaptureUiSmokeTrace.Stage("pins.physical-client." + evidence);
      if (actual.Width != expected.Width || actual.Height != expected.Height) failures.Add(evidence);
    }

    try
    {
      await pin.ShowAsync();
      await WaitForPinCheckAsync(() => Task.FromResult(pin.SmokeDocumentReady), "Geometry pin did not load.");
      await secondPin.ShowAsync();
      await WaitForPinCheckAsync(() => Task.FromResult(secondPin.SmokeDocumentReady), "Second geometry pin did not load.");
      CheckClient("initial");
      await UntilPinStageWidthAsync(pin, original.Width, "Initial pin stage lost physical 1:1 scale.");
      // 直接拖动契约：与 text-selection e2e 同一真实鼠标路径 helper。真实按下
      // 必须先被 band 处理，随后窗口按请求的物理位移精确移动。
      TraceDragState("initial.before");
      var beforeDrag = pin.SmokePosition;
      await pin.SmokeDragTitleBarAsync(40, 30);
      CheckDragReleased(pin, "initial.after");
      var afterDrag = pin.SmokePosition;
      if (afterDrag.X != beforeDrag.X + 40 || afterDrag.Y != beforeDrag.Y + 30)
        throw new InvalidOperationException($"Pin band drag moved " +
          $"({afterDrag.X - beforeDrag.X},{afterDrag.Y - beforeDrag.Y}) instead of (40,30).");
      CaptureUiSmokeTrace.Stage("pins.band-drag");
      foreach (PinnedImageWindow target in new[] { secondPin, pin })
      {
        TraceDragState($"switch-{target.PinId}.before");
        var before = target.SmokePosition;
        await target.SmokeDragTitleBarAsync(40, 30);
        CheckDragReleased(target, $"switch-{target.PinId}.after");
        var after = target.SmokePosition;
        if (after.X != before.X + 40 || after.Y != before.Y + 30)
          throw new InvalidOperationException($"Pin {target.PinId} lost its exact physical delta after a window switch: " +
            $"before=({before.X},{before.Y}), after=({after.X},{after.Y}), " +
            $"delta=({after.X - before.X},{after.Y - before.Y}), expected=(40,30).");
      }
      CaptureUiSmokeTrace.Stage("pins.alternating-band-drags");
      var firstGeometry = pin.RecoveryState();
      var secondGeometry = secondPin.RecoveryState();
      // Only the guarded band points and drag delta must fit; preserve width at high DPI.
      int bandWidth = (int)Math.Ceiling(Math.Max(firstGeometry.Width, secondGeometry.Width) * 0.75) + 80;
      var workAreas = Features.Pins.PinSnapshotStore.CurrentWorkAreas()
        .Where(area => area.Width >= bandWidth && area.Height >= 560).ToArray();
      if (workAreas.Length == 0)
        throw new InvalidOperationException("Work area cannot expose both pin activation bands.");
      var workArea = workAreas.MaxBy(area => area.Height);
      int testHeight = Math.Min(300, (workArea.Height - 160) / 2);
      try
      {
        pin.RestoreGeometry(firstGeometry with
        { X = workArea.X + 40, Y = workArea.Y + 40, Height = testHeight });
        secondPin.RestoreGeometry(secondGeometry with
        { X = workArea.X + 40, Y = workArea.Y + testHeight + 120, Height = testHeight });
        secondPin.Activate();
        await WaitForPinCheckAsync(() => Task.FromResult(
          VibeOCR.Platform.Windows.ScreenTargetQuery.GetForegroundWindowHandle() == secondPin.Handle), "Sibling pin did not become foreground.");
        foreach (var (target, sibling) in new[] { (pin, secondPin), (secondPin, pin) })
        {
          TraceDragState($"inactive-{target.PinId}.before");
          var before = target.SmokePosition;
          await target.SmokeDragTitleBarAsync(40, 30, sibling);
          CheckDragReleased(target, $"inactive-{target.PinId}.after");
          var after = target.SmokePosition;
          if (after.X != before.X + 40 || after.Y != before.Y + 30)
            throw new InvalidOperationException($"Inactive pin activation lost the exact drag displacement: target={target.PinId}, " +
              $"before=({before.X},{before.Y}), after=({after.X},{after.Y}), " +
              $"delta=({after.X - before.X},{after.Y - before.Y}), expected=(40,30).");
        }
        CaptureUiSmokeTrace.Stage("pins.inactive-sibling-band-drags");
      }
      finally
      {
        pin.RestoreGeometry(firstGeometry);
        secondPin.RestoreGeometry(secondGeometry);
      }
      if (doubleTaps != 0) throw new InvalidOperationException("Pin activation/drag caused DoubleTapped.");
      // #319 菜单可见性契约最小复现：ShowAt 的 Opened/IsOpen 相对单次 WebView
      // 往返异步，与取字 e2e 同一契约，用有界等待真实状态而非固定 sleep。
      pin.SmokeRevealActions();
      await UntilPinStateAsync(() => pin.SmokeActionsFlyoutOpen && pin.SmokeMoreButtonOpacity == 1
        ? null : $"flyoutOpen={pin.SmokeActionsFlyoutOpen}, opacity={pin.SmokeMoreButtonOpacity}",
        "Pinned actions menu did not reach its fully visible open state");
      CaptureUiSmokeTrace.Stage("pins.actions-flyout-visible");
      pin.SmokeInvokeZoomIn();
      await UntilPinStageWidthAsync(pin, original.Width * pin.SmokeZoom, "Zoomed pin stage did not enlarge.");
      pin.SmokeSetOpacity(0.65);
      await pin.SmokeDismissActionsAsync();
      pin.SmokeInvokeToggleTopmost();
      pin.SmokeInvokeToggleTopmost();
      pin.SmokeInvokeMaximize();
      await WaitForPinCheckAsync(() => Task.FromResult(pin.SmokeIsMaximized), "Geometry pin did not maximize.");
      pin.SmokeInvokeOriginalSize();
      await WaitForPinCheckAsync(() => Task.FromResult(!pin.SmokeIsMaximized && pin.SmokeZoom == 1),
        "Geometry pin did not restore.");
      CheckClient("original-size");
      await UntilPinStageWidthAsync(pin, original.Width, "Restored pin stage lost physical 1:1 scale.");
      await CopyPinSubstringAsync(pin);
      await pin.SmokeDismissActionsAsync();
      CaptureUiSmokeTrace.Stage("pins.actions-after-restore-copy");
      pin.SmokeInvokeMinimize();
      await UntilPinStateAsync(() => pin.SmokeIsMinimized ? null : "not minimized", "First geometry pin did not minimize.");
      pin.SmokeRestoreFromMinimized();
      await UntilPinStateAsync(() => !pin.SmokeIsMinimized ? null : "still minimized", "First geometry pin did not restore.");
      await secondPin.SmokeMouseClickCloseButtonAsync();
      await UntilPinStateAsync(() => secondPin.SmokeDisposed ? null : "still open", "Real mouse did not close second geometry pin.");
      CaptureUiSmokeTrace.Stage("pins.second-native-close");
      await pin.ApplySnapshotAsync(snapshot.Path, snapshot.Width, snapshot.Height, Guid.NewGuid(), []);
      CheckClient("snapshot");
      await UntilPinStageWidthAsync(pin, snapshot.Width, "Snapshot pin stage lost physical 1:1 scale.");
      if (failures.Count != 0)
        throw new InvalidOperationException("Pin physical client mismatch: " + string.Join("; ", failures));
    }
    finally { stopSecondTap(); stopFirstTap(); secondPin.ForceClose(); pin.ForceClose(); }
  }

  internal bool SmokeHistoryInitializing => pinHistoryStore?.Initialization.IsCompleted == false;
  internal Task SmokeHistoryInitialization => pinHistoryStore!.Initialization;

  internal async Task VerifyLoadingHistoryQueryAsync(Action release)
  {
    using var stop = new CancellationTokenSource();
    async Task<PinEditWorkbenchState> ObserveAsync()
    {
      await foreach (WorkbenchStateEnvelope state in application.SubscribeAsync(0, stop.Token,
        new HashSet<string> { "pinEdit" }))
        if (state.State is PinEditWorkbenchState { History.Count: > 0 } history) return history;
      throw new InvalidOperationException("History publication ended before initialization.");
    }
    Task<PinEditWorkbenchState> published = ObserveAsync();
    try
    {
      await application.ExecuteAsync(new(Guid.NewGuid(), new ListPinHistoryCommand("no-match-loading-query")), CancellationToken.None);
      release();
      PinEditWorkbenchState loaded = await published.WaitAsync(TimeSpan.FromSeconds(10));
      if (loaded.History!.Entries.Count != 0)
        throw new InvalidOperationException("History initialization cleared the already submitted query.");
      CaptureUiSmokeTrace.Stage("pins.loading-query-preserved");
    }
    finally { stop.Cancel(); }
  }

  internal async Task VerifyPinsSelfCheckAsync(bool lifecycle, Task bridgeReady)
  {
    CaptureUiSmokeTrace.Stage("pins.main-ready");
    if (!lifecycle) await VerifyPinPhysicalClientAsync();
    await bridgeReady;
    Features.Recognition.PinnedImageWindow.SmokeFilterEvents.Clear();
    Features.Recognition.PinnedImageWindow.SmokeFilterRecording = true;
    if (commandHandler.InitialStates.OfType<PinEditWorkbenchState>().Single().History is not { Enabled: false })
      throw new InvalidOperationException("History must be available and disabled without an editing session.");
    await application.ExecuteAsync(new(Guid.NewGuid(), new NavigateWorkbenchCommand(WorkbenchRoute.ImageEdit)), CancellationToken.None);
    await WaitForPinCheckAsync(async () => await WorkbenchWebView.ExecuteScriptAsync(
      "!!document.querySelector('[aria-label=\"截图历史\"]')") == "true", "Main history entry was absent.");

    using var encoded = new InMemoryRandomAccessStream();
    BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
    byte[] pixels = new byte[64 * 32 * 4];
    for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 50; pixels[i + 1] = 140; pixels[i + 2] = 220; pixels[i + 3] = 255; }
    // Two real raster H glyphs: one in the initially excluded left quarter, one visible.
    foreach (int startX in new[] { 4, 44 })
      for (int y = 6; y < 25; y++)
        for (int x = startX; x < startX + 10; x++)
          if (x < startX + 2 || x >= startX + 8 || y is >= 14 and < 17)
          { int at = (y * 64 + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, 64, 32, 96, 96, pixels);
    await encoder.FlushAsync();
    encoded.Seek(0);
    using var reader = new DataReader(encoded.GetInputStreamAt(0));
    await reader.LoadAsync(checked((uint)encoded.Size));
    byte[] png = new byte[checked((int)encoded.Size)];
    reader.ReadBytes(png);
    string initialImage = Path.Combine(resourceRoot, "pins-smoke-source.png");
    await File.WriteAllBytesAsync(initialImage, png);
    await application.ExecuteAsync(new(Guid.NewGuid(), new OpenDroppedImageEditFileCommand(initialImage)), CancellationToken.None);
    await WaitForPinCheckAsync(async () => await WorkbenchWebView.ExecuteScriptAsync(
      "document.body.textContent.includes('原图 64×32')") == "true",
      "Main image editor did not load the source.");
    // 屏蔽工具在「遮挡 ▾」族菜单内（家族分组后无直出按钮）。
    await ClickSmokeMenuitemAsync("遮挡工具选项", "屏蔽", WorkbenchWebView);
    await WorkbenchWebView.ExecuteScriptAsync("""
      (()=>{const c=document.querySelector('canvas[aria-label="图片检查画布"]');const r=c.getBoundingClientRect();
      const e=(type,x,y,buttons)=>c.dispatchEvent(new PointerEvent(type,{bubbles:true,pointerId:1,pointerType:'mouse',isPrimary:true,button:0,buttons,clientX:r.left+r.width*x/900,clientY:r.top+r.height*y/600}));
      e('pointerdown',1,76,1);e('pointermove',224,524,1);e('pointerup',224,524,0);})()
      """);
    // 输出格式经输出设置面板的 Select 选择 JPEG（主排内联 Select 已随
    // 动作区重组移除；面板 Select 的 aria-label 不变）。
    await WorkbenchWebView.ExecuteScriptAsync(
      """(() => { const s = document.querySelector('select[aria-label="输出格式"]'); s.value = 'image/jpeg'; s.dispatchEvent(new Event('change', { bubbles: true })); })()""");
    await WaitForPinCheckAsync(async () => await WorkbenchWebView.ExecuteScriptAsync(
      "document.querySelector('select[aria-label=\"输出格式\"]').value === 'image/jpeg'") == "true",
      "JPEG output format selection did not apply.");
    string pinRoot = PinSnapshotStore.RootFor(layout.DataRoot);
    if (!lifecycle)
    {
      int windowCount = CountSmokeAppWindows();
      File.WriteAllText(pinRoot, "owned persistence blocker");
      try
      {
        for (int attempt = 0; attempt < 2; attempt++)
        {
          // 阻断器失败路径改由宿主侧直接触发：与 web 命令共用同一
          // PinScreenshot 持久化失败边界。动作区重组后 web 钉图入口经
          // 「输出 ▾」菜单，没有直出按钮 disabled 翻转那类确定性完成
          // 信号可供冒烟轮询（web 失败回执路径由 e2e pins 套件覆盖）。
          WorkbenchAnnotationLease blockedLease =
            await annotationStore.UploadPngAsync(new MemoryStream(png), CancellationToken.None);
          bool blocked = false;
          try
          {
            PinScreenshot(annotationStore.Take(blockedLease.ResourceUri), Guid.NewGuid(), 0, null, []);
          }
          catch (IOException)
          {
            blocked = true;
          }
          if (!blocked) throw new InvalidOperationException("Blocked pin unexpectedly succeeded.");
          await WaitForPinCheckAsync(() => Task.FromResult(CountSmokeAppWindows() == windowCount), "Failed pin leaked an unregistered native window.");
          if (pinnedImages.Count != 0) throw new InvalidOperationException("Failed pin was registered.");
        }
      }
      finally { File.Delete(pinRoot); }
      await VerifyRecoveryBeforeCleanupAsync(png);
    }
    await ClickSmokeMenuitemAsync("输出操作", "钉图", WorkbenchWebView);
    await WaitForPinCheckAsync(() => Task.FromResult(pinnedImages.Count == 1), "JPEG selection prevented first pin creation.");
    if (pinSnapshotStore!.ReadSnapshotPng(pinnedImages[0].PinId) is not { Width: 64, Height: 32 })
      throw new InvalidOperationException("First pin was not a decodable owned PNG.");
    if (await WorkbenchWebView.ExecuteScriptAsync(
      "document.querySelector('select[aria-label=\"输出格式\"]').value === 'image/jpeg'") != "true")
      throw new InvalidOperationException("First pin changed the ordinary output format.");
    WorkbenchAnnotationLease secondLease = await annotationStore.UploadPngAsync(new MemoryStream(png), CancellationToken.None);
    PinScreenshot(annotationStore.Take(secondLease.ResourceUri), Guid.NewGuid(), 0, null, []);
    PinnedImageWindow first = pinnedImages[0], second = pinnedImages[1];
    await WaitForPinCheckAsync(() => Task.FromResult(first.SmokeDocumentReady && second.SmokeDocumentReady), "Static pins not ready.");
    var observedScopes = new List<string>();
    commandHandler.StateChanged += state => observedScopes.Add(state.Scope);
    try
    {
      if (lifecycle)
      {
        await VerifyPinsLifecycleSelfCheckAsync(first, second);
        VerifyPinImageFilters();
        return;
      }
      byte[] beforeSetupFailure = await File.ReadAllBytesAsync(first.CurrentImagePath);
      first.SmokeEditorSetupStep = () => throw new IOException("smoke editor setup before host initialization");
      try { await EnterPinEditAsync(first); }
      catch (IOException) { }
      byte[] afterSetupFailure = await File.ReadAllBytesAsync(first.CurrentImagePath);
      if (pinEditing is not null || first.Editing || first.SmokeHasEditorOverlay ||
        commandHandler.InitialStates.OfType<PinEditWorkbenchState>().Single().ScreenshotSession is not null ||
        !beforeSetupFailure.SequenceEqual(afterSetupFailure))
        throw new InvalidOperationException("Failed editor setup retained its native slot/UI or changed the image.");
      await EnterPinEditAsync(second);
      await WaitForPinEditorAsync(second);
      await ExitPinEditAsync(second);
      await WaitForPinCheckAsync(() => Task.FromResult(!second.Editing), "Other pin could not leave its editor after setup failure.");
      CaptureUiSmokeTrace.Stage("pins.editor-setup-rollback");
      CaptureUiSmokeTrace.Stage("pins.first-edit");
      var oldTextIdentity = (first.SessionId, first.Revision);
      WorkbenchAnnotationLease sharedLease = await annotationStore.UploadPngAsync(new MemoryStream(png), CancellationToken.None);
      PinScreenshot(annotationStore.Take(sharedLease.ResourceUri), first.SessionId, first.Revision, null, first.CurrentExcludeBoxes);
      PinnedImageWindow shared = pinnedImages.Last();
      await VerifySmokePinTextAsync(first);
      await VerifySmokePinTextAsync(shared);
      if (pinTextTasks.Count != 1) throw new InvalidOperationException("Shared pin text was not cached once.");
      first.SmokeSnapshotDisplayStep = () => Task.FromException(new IOException("Injected static display swap failure."));
      await EnterPinEditAsync(first);
      await WaitForPinEditorAsync(first);
      PinEditSlot failedDisplaySlot = pinEditing!;
      await RotateSmokePinAsync(first);
      CaptureUiSmokeTrace.Stage("pins.switch-save");
      await EnterPinEditAsync(second);
      await WaitForPinEditorAsync(second);
      if (first.Editing || !second.Editing || pinSnapshotStore!.GetSnapshotProjectPath(first.PinId) is null ||
        first.SmokeImageSize != (32, 64)) throw new InvalidOperationException($"Switch did not commit: firstEditing={first.Editing}, secondEditing={second.Editing}, size={first.SmokeImageSize}, project={pinSnapshotStore!.GetSnapshotProjectPath(first.PinId)}, body={await first.SmokeEditorEvaluateAsync("document.body.textContent")}");

      if (failedDisplaySlot.Swap?.IsFaulted == true || !first.SmokeStatus.Contains("显示更新失败") || !pinTextTasks.ContainsKey(oldTextIdentity))
        throw new InvalidOperationException("Committed display failure lost the slot, saved image, or shared OCR task.");
      shared.ForceClose();
      if (pinTextTasks.ContainsKey(oldTextIdentity)) throw new InvalidOperationException("Last shared pin did not release old OCR task.");
      await RotateSmokePinAsync(second);
      string blocker = Path.Combine(PinSnapshotStore.RootFor(layout.DataRoot), second.PinId.ToString("N"), "current.json");
      Directory.CreateDirectory(blocker);
      CaptureUiSmokeTrace.Stage("pins.failed-save-retains-editor");
      await EnterPinEditAsync(first);
      if (!second.Editing || first.Editing || second.SmokeImageSize != (64, 32))
        throw new InvalidOperationException("Failed save discarded the editor or replaced its static image.");
      Directory.Delete(blocker);
      await EnterPinEditAsync(first);
      await WaitForPinEditorAsync(first);
      await WaitForPinCheckAsync(async () => (await first.SmokeEditorEvaluateAsync(
        "document.querySelector('.canvas-operation-message')?.textContent?.includes('工程已恢复') ?? false")) == "true" ||
        (await first.SmokeEditorEvaluateAsync("document.body.textContent.includes('工程已恢复')")) == "true",
        "Saved project did not restore its editable state.");
      CaptureUiSmokeTrace.Stage("pins.restore-editable-project");
      await RotateSmokePinAsync(first);
      if (!await first.SaveEditAsync()) throw new InvalidOperationException("Restored project could not save.");
      if (first.SmokeImageSize != (64, 32)) throw new InvalidOperationException("Restored rotation was lost or flattened.");
      for (int cycle = 0; cycle < 3; cycle++)
      {
        await VerifySmokePinTextAsync(first);
        if (pinTextTasks.Count != 1) throw new InvalidOperationException("OCR cache accumulated before rebind.");
        await EnterPinEditAsync(first); await WaitForPinEditorAsync(first);
        await RotateSmokePinAsync(first); await RotateSmokePinAsync(first);
        if (!await first.SaveEditAsync() || pinEditing is not null ||
            pinTextTasks.Keys.Any(key => key != (first.SessionId, first.Revision)))
          throw new InvalidOperationException("Repeated text/edit/save leaked its old OCR task or editor slot.");
      }
      await VerifySmokePinTextAsync(first);

      CaptureUiSmokeTrace.Stage("pins.button-commit-unmounted-native-switch");
      await EnterPinEditAsync(first);
      await WaitForPinEditorAsync(first);
      await RotateSmokePinAsync(first);
      var buttonReceiptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var releaseButtonReceipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      first.SmokeDelaySnapshotReceipt(() => { buttonReceiptEntered.TrySetResult(); return releaseButtonReceipt.Task; });
      int buttonAppliedBefore = SmokePinSnapshotAppliedCount;
      try
      {
        if (await first.SmokeEditorEvaluateAsync(
          "(()=>{const b=Array.from(document.querySelectorAll('button')).find(b=>b.textContent==='完成钉图');if(!b||b.disabled)return false;b.click();return true})()") != "true")
          throw new InvalidOperationException("Real pin completion button was unavailable.");
        await buttonReceiptEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForPinCheckAsync(async () => await first.SmokeEditorEvaluateAsync(
          "!document.querySelector('.canvas-editor[data-screenshot-session]') && document.body.textContent.includes('等待图片')") == "true",
          "Successful button commit did not unmount its editor before the receipt.");
        Task switching = EnterPinEditAsync(second);
        releaseButtonReceipt.TrySetResult();
        try { await switching.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException error)
        {
          throw new InvalidOperationException("Native switch waited for a new request after the button commit unmounted its listener.", error);
        }
        if (first.Editing || pinEditing?.Window != second || !second.Editing ||
          SmokePinSnapshotAppliedCount - buttonAppliedBefore != 1)
          throw new InvalidOperationException("Joining a committed button save failed to switch exactly once.");
      }
      finally { releaseButtonReceipt.TrySetResult(); }
      await ExitPinEditAsync(second);
      await WaitForPinCheckAsync(() => Task.FromResult(!second.Editing), "Button switch target did not discard.");

      CaptureUiSmokeTrace.Stage("pins.idle-recovery-normal-switch");
      await EnterPinEditAsync(first);
      await WaitForPinEditorAsync(first);
      await first.SmokeResetIdleEditorAsync();
      await WaitForPinEditorAsync(first);
      PinEditSlot recoveredIdleSlot = pinEditing!;
      bool swapFinishedBeforeReceipt = false;
      first.SmokeDelaySnapshotReceipt(async () =>
      {
        await WaitForPinCheckAsync(() => Task.FromResult(recoveredIdleSlot.Swap is not null),
          "Fresh save did not start its committed display swap.");
        await recoveredIdleSlot.Swap!;
        swapFinishedBeforeReceipt = true;
      });
      await RotateSmokePinAsync(first);
      await EnterPinEditAsync(second);
      if (!swapFinishedBeforeReceipt || first.Editing || pinEditing?.Window != second || !second.Editing)
        throw new InvalidOperationException("Idle renderer recovery made a later successful save fail or blocked switching pins.");
      await ExitPinEditAsync(second);
      await WaitForPinCheckAsync(() => Task.FromResult(!second.Editing), "Switch target did not discard.");

      // A13-02：提交后 renderer 重置且回执丢失：已落盘提交为权威结果，槽幂等
      // 收尾不重做保存；同窗重开新代后旧回调不得拆新编辑器；再开新钉图后旧会
      // 迟到确认不得清除新槽；单次提交由真实提交事件计数验证。
      CaptureUiSmokeTrace.Stage("pins.committed-receipt-loss");
      int appliedBefore = SmokePinSnapshotAppliedCount;
      SmokeCommittedResetProbe = win => win.SmokeResetEditorDocument();
      await EnterPinEditAsync(first);
      await WaitForPinEditorAsync(first);
      Func<Task> oldConfirmed = first.SmokeCaptureSnapshotConfirmation();
      await RotateSmokePinAsync(first);
      await first.SaveEditAsync(); // 回执丢失下返回值不可靠；权威提交已落盘
      SmokeCommittedResetProbe = null;
      await WaitForPinCheckAsync(() => Task.FromResult(!first.Editing && pinEditing is null),
        "Committed pin with lost receipt left the edit slot open.");
      if (SmokePinSnapshotAppliedCount - appliedBefore != 1)
        throw new InvalidOperationException($"Committed pin was written {SmokePinSnapshotAppliedCount - appliedBefore} times instead of once.");
      if (pinSnapshotStore!.GetSnapshotPngPath(first.PinId) is null)
        throw new InvalidOperationException("Committed snapshot was not persisted.");
      // 同窗重开新代：旧窗口迟到确认回调不得拆除新编辑器。
      await EnterPinEditAsync(first);
      await WaitForPinEditorAsync(first);
      if (pinEditing is not { } reentered || reentered.Window != first)
        throw new InvalidOperationException("Same-window re-entry did not open a new slot.");
      await oldConfirmed();
      if (!first.Editing || pinEditing is not { } intact || !ReferenceEquals(intact, reentered))
        throw new InvalidOperationException("Late same-window confirmation tore down the new edit generation.");
      var displayEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var releaseDisplay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      first.SmokeSnapshotDisplayStep = () => { displayEntered.TrySetResult(); return releaseDisplay.Task; };
      await RotateSmokePinAsync(first);
      Task<bool> newSave = first.SaveEditAsync();
      await displayEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
      try
      {
        Task lateOldConfirmation = oldConfirmed();
        if (!lateOldConfirmation.IsCompleted)
          throw new InvalidOperationException("Old host acknowledgement waited for the new generation's committed display swap.");
        await lateOldConfirmation;
        if (!first.Editing || !ReferenceEquals(pinEditing, reentered))
          throw new InvalidOperationException("Old host acknowledgement ended the new committed generation.");
      }
      finally { releaseDisplay.TrySetResult(); }
      if (!await newSave) throw new InvalidOperationException("Current generation could not finish after a stale callback.");
      await EnterPinEditAsync(first);
      await WaitForPinEditorAsync(first);
      // Native apply 已验证贡献且即将进入真实 writer：在安全 await 卡住后重置旧文档。
      await RotateSmokePinAsync(first);
      var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var releaseCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      VibpProjectManifest? acceptedManifest = null;
      byte[]? acceptedPng = null;
      int preparedCommits = 0;
      commandHandler.Image.SmokeBeforePinSnapshotCommit = (manifest, finalPng) =>
      {
        preparedCommits++;
        acceptedManifest = manifest;
        acceptedPng = finalPng.ToArray();
        applyEntered.TrySetResult();
        return releaseCommit.Task;
      };
      appliedBefore = SmokePinSnapshotAppliedCount;
      Task<bool> resetSave = first.SaveEditAsync();
      try
      {
        await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (SmokePinSnapshotAppliedCount != appliedBefore)
          throw new InvalidOperationException("Native save committed before the controlled renderer reset.");
        first.SmokeResetEditorDocument();
      }
      finally { releaseCommit.TrySetResult(); commandHandler.Image.SmokeBeforePinSnapshotCommit = null; }
      await resetSave;
      await WaitForPinCheckAsync(() => Task.FromResult(!first.Editing && pinEditing is null),
        "Committed pin after an in-flight renderer reset retained its edit slot.");
      if (preparedCommits != 1 || SmokePinSnapshotAppliedCount - appliedBefore != 1 || acceptedManifest is null)
        throw new InvalidOperationException("In-flight renderer reset did not produce exactly one real native commit.");
      using (var archive = System.IO.Compression.ZipFile.OpenRead(pinSnapshotStore.GetSnapshotProjectPath(first.PinId)!))
      using (Stream savedManifest = archive.GetEntry(VibpProjectLimits.ManifestEntryName)!.Open())
      {
        VibpProjectManifest saved = JsonSerializer.Deserialize<VibpProjectManifest>(savedManifest, VibpProjectRules.ManifestJson)!;
        if (JsonSerializer.Serialize(saved.State, VibpProjectRules.ManifestJson) != JsonSerializer.Serialize(acceptedManifest.State, VibpProjectRules.ManifestJson) ||
          pinSnapshotStore.ReadSnapshotPng(first.PinId) is not { } committedImage ||
          (committedImage.Width, committedImage.Height) != first.SmokeImageSize ||
          acceptedPng is null || !committedImage.Png.SequenceEqual(acceptedPng))
          throw new InvalidOperationException("In-flight reset changed the committed project or its final image.");
      }
      if (!await first.PrepareEditExitAsync() || !await PreparePinsExitAsync())
        throw new InvalidOperationException("Recovered commit blocked window close or application exit.");
      CancelPinsExitPreparation();
      CaptureUiSmokeTrace.Stage("pins.native-inflight-reset-committed-once");
      // 新钉图新槽：旧会话迟到确认不得清除新槽。
      await EnterPinEditAsync(second);
      await WaitForPinEditorAsync(second);
      await oldConfirmed();
      if (pinEditing?.Window != second)
        throw new InvalidOperationException("Late old-session confirmation cleared the new edit slot.");
      await ExitPinEditAsync(second);
      await WaitForPinCheckAsync(() => Task.FromResult(!second.Editing), "New slot did not exit after discard.");
      await VerifySmokePinTextAsync(first);
      if (observedScopes.Any(scope => scope is "recognition" or "imageEdit"))
        throw new InvalidOperationException("Pin editing polluted a main image channel.");

      TogglePinGroup(first); TogglePinGroup(second);
      var firstBefore = first.SmokePosition; var secondBefore = second.SmokePosition;
      MovePinGroup(first, 30, -20);
      if (first.SmokePosition != firstBefore || second.SmokePosition.X != secondBefore.X + 30 ||
        second.SmokePosition.Y != secondBefore.Y - 20) throw new InvalidOperationException("Group movement did not use physical deltas.");
      first.SmokeInvokeMaximize();
      first.SetPassThrough(true);
      if (!first.PassThrough || !first.SmokeRestoreHint.Contains("Ctrl+Shift+F"))
        throw new InvalidOperationException("No shortcut advertised for the pass-through pin.");
      _ = PaddleSmokeNative.SendMessageW(first.Handle, 0x0312, 1, 0); // WM_HOTKEY
      if (first.PassThrough || !string.IsNullOrEmpty(first.SmokeRestoreHint) ||
          ((long)PaddleSmokeNative.GetWindowLongPtr(first.Handle, -20) & 0x20) != 0)
        throw new InvalidOperationException("Pin hotkey did not restore native clickability.");
      first.SetPassThrough(true);
      ShowPinManagerFromTray();
      if (pinManager is null) throw new InvalidOperationException("Tray did not open the manager.");
      for (nint above = GetPinSmokeWindow(pinManager.Handle, 3); above != 0; above = GetPinSmokeWindow(above, 3))
        if (above == first.Handle) throw new InvalidOperationException("Pass-through pin covers its recovery manager in native z-order.");
      if (!pinManager.SmokeInvokeRestoreClickability(first.PinId))
        throw new InvalidOperationException("Manager restore action was unavailable.");
      await WaitForPinCheckAsync(() => Task.FromResult(!first.PassThrough &&
        ((long)PaddleSmokeNative.GetWindowLongPtr(first.Handle, -20) & 0x20) == 0), "Manager did not restore native clickability.");
      first.SmokeInvokeMaximize();
      CaptureUiSmokeTrace.Stage("pins.manager-above-pass-through");
      first.SetCollapsed(true); first.SetCollapsed(false);

      foreach (var pin in pinnedImages.ToArray()) pin.ForceClose();
      foreach (var pin in typedPins.ToArray()) pin.ForceClose();
      pinManager?.ForceClose();
      VerifyPinImageFilters();
    }
    finally
    {
      if (pinEditing is { } slot) await ExitPinEditAsync(slot.Window);
      foreach (var pin in pinnedImages.ToArray()) pin.ForceClose();
      foreach (var pin in typedPins.ToArray()) pin.ForceClose();
      pinManager?.ForceClose();
    }
  }

  private static void VerifyPinImageFilters()
  {
    // 图片过滤注册真实调用配对（按 WebView2 实例分组）：每实例每 URI
    // add−remove ≤1（多次换装不累积），移除的 URI 必曾被注册。
    foreach (var group in Features.Recognition.PinnedImageWindow.SmokeFilterEvents
      .GroupBy(item => item.Instance))
    {
      Dictionary<string, int> adds = [];
      Dictionary<string, int> removes = [];
      foreach ((_, string uri, bool added) in group)
      {
        if (added) adds[uri] = adds.GetValueOrDefault(uri) + 1;
        else removes[uri] = removes.GetValueOrDefault(uri) + 1;
      }
      if (adds.Keys.Concat(removes.Keys).Any(uri =>
          adds.GetValueOrDefault(uri) - removes.GetValueOrDefault(uri) > 1) ||
        removes.Keys.Any(uri => adds.GetValueOrDefault(uri) == 0))
        throw new InvalidOperationException($"Image filter registrations accumulated or removed an unregistered URI (instance {group.Key}): {string.Join("; ", group.Select(item => $"{(item.Added ? "add" : "remove")}({item.Uri})"))}");
    }
  }

  private async Task VerifyPinsLifecycleSelfCheckAsync(PinnedImageWindow first, PinnedImageWindow second)
  {
    // 生命周期必须从真实编辑并保存的钉图开始，保留原长场景的工程/屏蔽前置。
    foreach (PinnedImageWindow pin in new[] { first, second })
    {
      await EnterPinEditAsync(pin);
      await WaitForPinEditorAsync(pin);
      await RotateSmokePinAsync(pin);
      if (!await pin.SaveEditAsync() || pinSnapshotStore!.GetSnapshotProjectPath(pin.PinId) is null ||
        pin.SmokeImageSize != (32, 64))
        throw new InvalidOperationException("Lifecycle fixture did not commit its real edited pin project.");
    }
    await VerifySmokePinTextAsync(first);
    CaptureUiSmokeTrace.Stage("pins.lifecycle-edited-fixture");
    CaptureUiSmokeTrace.Stage("pins.formula-render");
    var formula = CreateTypedPin(TypedPinWindow.ContentKind.Formula);
    formula.SmokeInputText(new string('中', 1366));
    if (formula.RecoveryState().Content.Length != 0 || !formula.StatusText.Contains("4096"))
      throw new InvalidOperationException("Formula input accepted an over-budget UTF-8 source without guidance.");
    string emojiBoundary = string.Concat(Enumerable.Repeat("😀", 1024));
    formula.SmokeInputText(emojiBoundary);
    if (formula.RecoveryState().Content != emojiBoundary)
      throw new InvalidOperationException("Formula input split or rejected valid emoji at the byte boundary.");
    string legacyFormula = new('中', 4096);
    var legacyRecovery = new PinSnapshotStore.Recovery(formula.PinId, "Formula", legacyFormula,
      formula.SmokePosition.X, formula.SmokePosition.Y, 640, 400);
    string legacyDirectory = Path.Combine(PinSnapshotStore.RootFor(layout.DataRoot), formula.PinId.ToString("N"));
    Directory.CreateDirectory(legacyDirectory);
    File.WriteAllText(Path.Combine(legacyDirectory, "window.json"), JsonSerializer.Serialize(legacyRecovery));
    formula.Restore(legacyRecovery);
    if (formula.RecoveryState().Content != legacyFormula || !formula.StatusText.Contains("完整恢复"))
      throw new InvalidOperationException("Legacy oversized formula text was silently dropped.");
    await formula.RenderFormulaAsync();
    if (!await PreparePinsExitAsync().WaitAsync(TimeSpan.FromSeconds(10)))
      throw new InvalidOperationException("Unchanged legacy oversized formula blocked actual exit preparation.");
    if (pinSnapshotStore!.LoadRecovery().Single(record => record.Id == formula.PinId).Content != legacyFormula)
      throw new InvalidOperationException("Legacy exit preparation dropped the original formula text.");
    CancelPinsExitPreparation();
    formula.SmokeInputText(legacyFormula[..^1]);
    if (formula.RecoveryState().Content.Length != legacyFormula.Length - 1)
      throw new InvalidOperationException("Legacy formula cannot be shortened while still beyond the byte budget.");
    if (!await PreparePinsExitAsync().WaitAsync(TimeSpan.FromSeconds(10)))
      throw new InvalidOperationException("Shortened legacy formula still above the byte budget blocked exit preparation.");
    if (pinSnapshotStore!.LoadRecovery().Single(record => record.Id == formula.PinId).Content != legacyFormula[..^1])
      throw new InvalidOperationException("Legacy formula shortening did not persist through actual exit preparation.");
    CancelPinsExitPreparation();
    CaptureUiSmokeTrace.Stage("pins.legacy-formula-exit-preserved");
    CaptureUiSmokeTrace.Stage("pins.formula-utf8-budget");
    formula.SetText("\\frac{x^2+1}{2}");
    SmokeFailFormulaInitialization = true;
    await formula.RenderFormulaAsync();
    if (SmokeFailedFormulaHost is not { IsDisposed: true } || formula.HasFormulaImage ||
      !formula.RecoveryState().Content.Contains("x^2+1"))
      throw new InvalidOperationException("Failed formula initialization leaked its host or lost its source.");
    CaptureUiSmokeTrace.Stage("pins.formula-initialization-rollback");
    bool failedHostNavigated = false;
    SmokeFailedFormulaHost.StateChanged += state =>
    {
      if (state.StartsWith("navigation-", StringComparison.Ordinal)) failedHostNavigated = true;
    };
    // 真实并发/迟到回归（闸门注入）：挂起创建 + 第二次调用只创建一次，
    // 挂起期间修改源文本 → 迟到结果不套用且无旧内容展示，随后重试成功。
    SmokeFormulaHostGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task suspendedRender = formula.RenderFormulaAsync();
    await WaitForPinCheckAsync(() => Task.FromResult(SmokeFormulaHosts.Count == 1), "Formula host creation did not start.");
    await formula.RenderFormulaAsync();
    if (SmokeFormulaHosts.Count != 1) throw new InvalidOperationException("Concurrent render created a second formula host.");
    formula.SetText("\\frac{x^2+5}{9}");
    SmokeFormulaHostGate.TrySetResult();
    await suspendedRender;
    if (formula.HasFormulaImage) throw new InvalidOperationException("Stale formula render installed an old image.");
    if (!formula.StatusText.Contains("未套用")) throw new InvalidOperationException($"Stale render did not surface discard guidance: {formula.StatusText}");
    // 重试（无闸门，复用同一宿主）：新源文本渲染成功且源保留。
    await formula.RenderFormulaAsync();
    if (!formula.HasFormulaImage || !formula.RecoveryState().Content.Contains("x^2+5"))
      throw new InvalidOperationException($"Formula retry after discard failed: {formula.StatusText}");
    if (SmokeFormulaHosts.Count != 1) throw new InvalidOperationException("Formula retry created another host instead of reusing.");
    if (failedHostNavigated) throw new InvalidOperationException("Failed formula host retained a native navigation handler.");
    formula.SetText("\\unknownCommand{");
    await formula.RenderFormulaAsync();
    if (formula.HasFormulaImage || !formula.RecoveryState().Content.Contains("unknownCommand"))
      throw new InvalidOperationException("Failed formula inserted an image or lost its source.");
    // 失败后重试成功：换新有效公式重新渲染，图片恢复且新源保留。
    formula.SetText("\\sqrt{a^2+b^2}");
    await formula.RenderFormulaAsync();
    if (!formula.HasFormulaImage || !formula.RecoveryState().Content.Contains("sqrt"))
      throw new InvalidOperationException($"Formula retry after failure did not recover: {formula.StatusText}");
    formula.ForceClose();
    // 创建期间关闭：迟到宿主必须释放，不得接管字段泄漏。
    var closing = CreateTypedPin(TypedPinWindow.ContentKind.Formula);
    closing.SetText("x+1");
    SmokeFormulaHostGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task lateRender = closing.RenderFormulaAsync();
    await WaitForPinCheckAsync(() => Task.FromResult(SmokeFormulaHosts.Count == 2), "Late formula host creation did not start.");
    closing.ForceClose();
    SmokeFormulaHostGate.TrySetResult();
    await lateRender;
    if (!SmokeFormulaHosts[1].IsDisposed) throw new InvalidOperationException("Late formula host after close was leaked.");
    SmokeFormulaHostGate = null;

    CaptureUiSmokeTrace.Stage("pins.close-cancel-discard");
    if (!SmokeRecoveryInjectionConsumed) throw new InvalidOperationException("Injected recovery root failure never ran at startup.");
    await EnterPinEditAsync(second);
    await WaitForPinEditorAsync(second);
    await RotateSmokePinAsync(second);
    second.Close();
    await WaitForPinCheckAsync(() => Task.FromResult(second.SmokeInvokeEditDecision("取消")), "Close decision was absent.");
    if (second.Disposed || !second.Editing) throw new InvalidOperationException("Cancel closed a dirty pin.");
    await WaitForPinCheckAsync(() => Task.FromResult(!second.SmokeEditDecisionPending), "Cancel decision did not finish.");
    second.Close();
    await WaitForPinCheckAsync(() => Task.FromResult(second.SmokeInvokeEditDecision("放弃更改")), "Discard decision was absent.");
    await WaitForPinCheckAsync(() => Task.FromResult(second.Disposed), "Discard did not close the pin.");
    if (pinSnapshotStore!.GetSnapshotPngPath(second.PinId) is not null)
      throw new InvalidOperationException("Closing a single pin did not delete its owned recovery record.");

    CaptureUiSmokeTrace.Stage("pins.exit-recovery");
    var expanded = first.SmokeClientSize;
    first.SetCollapsed(true);
    var exitText = CreateTypedPin(TypedPinWindow.ContentKind.Text);
    var exitColor = CreateTypedPin(TypedPinWindow.ContentKind.Color);
    var exitFormula = CreateTypedPin(TypedPinWindow.ContentKind.Formula);
    exitText.SetText("saved-before-exit"); exitColor.SetText("#123456"); exitFormula.SetText("x+1");
    exitColor.SmokeSetNativeEnabled(false);
    var lateReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var lateReadReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    exitText.SmokeBeforeFileTextApply = () => { lateReadStarted.TrySetResult(); return lateReadReleased.Task; };
    string lateTextPath = Path.Combine(resourceRoot, "pins-exit-late-text.txt");
    File.WriteAllText(lateTextPath, "late-file-text");
    Task lateTextLoad = exitText.LoadFileAsync(lateTextPath);
    await lateReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    bool gapReached = false, preserved = false;
    await (SmokeExitCoordinatorFailureProbe ?? throw new InvalidOperationException("No exit coordinator probe."))(async () =>
    {
      gapReached = true;
      lateReadReleased.TrySetResult();
      await lateTextLoad;
      exitText.SmokeInputText("late-text"); exitColor.SmokeInputText("#ABCDEF"); exitFormula.SmokeInputText("late-formula");
      first.SetCollapsed(false);
      exitText.Close();
      preserved = exitText.Kind == TypedPinWindow.ContentKind.Text &&
        exitText.RecoveryState().Content == "saved-before-exit" &&
        exitColor.RecoveryState().Content == "#123456" && exitFormula.RecoveryState().Content == "x+1" &&
        !exitText.Disposed && !exitText.SmokeNativeEnabled && first.Collapsed;
      await Task.Yield();
      throw new IOException("smoke injected failure after pin exit preparation");
    });
    if (!gapReached || !preserved)
      throw new InvalidOperationException("Prepared pin contents or close state changed during the real shutdown await gap.");
    exitText.SmokeInputText("resumed-after-failure");
    if (pinsExitReview || !exitText.SmokeNativeEnabled || exitText.RecoveryState().Content != "resumed-after-failure")
      throw new InvalidOperationException("Failed application exit did not restore pin editing.");
    if (exitColor.SmokeNativeEnabled) throw new InvalidOperationException("Exit cancellation enabled a previously disabled window.");
    exitColor.SmokeSetNativeEnabled(true);
    exitText.ForceClose(); exitColor.ForceClose(); exitFormula.ForceClose();
    if (!await PreparePinsExitAsync()) throw new InvalidOperationException("Exit recovery could not persist pins.");
    var recovered = pinSnapshotStore.LoadRecovery();
    if (recovered.Count != 1 || !recovered.Any(item => item.Id == first.PinId && item.X == first.SmokePosition.X))
      throw new InvalidOperationException("Pin recovery did not retain content and physical position.");
    // Simulate the same shutdown disposal and fresh recovery path, preserving owned records.
    shuttingDown = true;
    first.ForceClose();
    shuttingDown = false;
    CancelPinsExitPreparation();
    RestorePins();
    first = pinnedImages.Single();
    await WaitForPinCheckAsync(() => Task.FromResult(first.SmokeDocumentReady), "Recovered static pin not ready.");
    if (!first.Collapsed) throw new InvalidOperationException("Recovery lost the collapsed state.");
    first.SetCollapsed(false);
    if (first.SmokeClientSize.Width != expanded.Width || first.SmokeClientSize.Height != expanded.Height)
      throw new InvalidOperationException($"Recovery lost expanded size: expected={expanded.Width}x{expanded.Height}, actual={first.SmokeClientSize.Width}x{first.SmokeClientSize.Height}, record={JsonSerializer.Serialize(recovered.Single())}");
    await VerifySmokePinTextAsync(first);

    // 启动显示瞬时失败≠用户关闭：失败窗口释放但恢复快照保留，重试恢复成功。
    CaptureUiSmokeTrace.Stage("pins.show-failure-retain");
    shuttingDown = true;
    first.ForceClose();
    shuttingDown = false;
    Features.Recognition.PinnedImageWindow.SmokeFailNextShow = true;
    RestorePins();
    await WaitForPinCheckAsync(() => Task.FromResult(pinnedImages.Count == 0), "Failed show window was not released.");
    if (pinSnapshotStore!.LoadRecovery().Count != 1)
      throw new InvalidOperationException("Startup show failure deleted the recovery snapshot.");
    RestorePins();
    first = pinnedImages.Single();
    await WaitForPinCheckAsync(() => Task.FromResult(first.SmokeDocumentReady), "Retry after startup failure did not restore.");
    await VerifySmokePinTextAsync(first);

    // 拓扑变更回归：自身窗口的屏外恢复记录，用当前工作区验证 image 与
    // typed 钉图至少顶部可拖 band 可见，且位置不再停在屏外记录上。
    CaptureUiSmokeTrace.Stage("pins.offscreen-recovery");
    var typed = CreateTypedPin(Features.Pins.TypedPinWindow.ContentKind.Text);
    typed.SetText("offscreen-restore");
    var workAreas = Features.Pins.PinSnapshotStore.CurrentWorkAreas();
    int offscreenX = checked((int)(workAreas.Max(area => (long)area.X + area.Width) + 4000));
    int offscreenY = checked((int)(workAreas.Max(area => (long)area.Y + area.Height) + 4000));
    pinSnapshotStore!.SaveRecovery(first.RecoveryState() with { X = offscreenX, Y = offscreenY });
    pinSnapshotStore.SaveRecovery(typed.RecoveryState() with { X = offscreenX, Y = offscreenY });
    shuttingDown = true;
    first.ForceClose();
    typed.ForceClose();
    shuttingDown = false;
    RestorePins();
    var recoveredImage = pinnedImages.Single(pin => pin.RecoveryState().X != offscreenX);
    var recoveredTyped = typedPins.Single(pin => pin.RecoveryState().X != offscreenX);
    if (!BandVisibleOnCurrentDesktop(recoveredImage.SmokePosition.X, recoveredImage.SmokePosition.Y,
        recoveredImage.RecoveryState().Width) ||
      !BandVisibleOnCurrentDesktop(recoveredTyped.SmokePosition.X, recoveredTyped.SmokePosition.Y,
        recoveredTyped.RecoveryState().Width))
      throw new InvalidOperationException($"Offscreen recovery did not keep a draggable band visible: image=({recoveredImage.SmokePosition.X},{recoveredImage.SmokePosition.Y}), typed=({recoveredTyped.SmokePosition.X},{recoveredTyped.SmokePosition.Y}), areas={string.Join(";", Features.Pins.PinSnapshotStore.CurrentWorkAreas())}");
    first = recoveredImage;
    first.Close(); second.Close(); recoveredTyped.ForceClose();
    if (pinSnapshotStore.LoadRecovery().Count != 0) throw new InvalidOperationException("Closing a pin kept its owned recovery entry.");
  }

  private async Task VerifyRecoveryBeforeCleanupAsync(byte[] png)
  {
    Guid id = Guid.NewGuid();
    pinSnapshotStore!.SaveRecovery(new(id, "Image", "", 100, 100, 300, 200), png);
    var manifest = new VibpProjectManifest
    {
      SchemaVersion = VibpProjectLimits.SchemaVersion,
      Canvas = new VibpCanvas { Width = 64, Height = 32 },
      Source = new VibpSourceResource { MediaType = "image/png", Width = 64, Height = 32, Length = png.LongLength },
      State = new VibpEditorState { Rotation = 0, Marks = [] },
      Assets = [],
    };
    await pinSnapshotStore.WriteSnapshotAsync(id, manifest,
      (VibpProjectEntry[])[new("source.png", png.LongLength, () => new MemoryStream(png, writable: false))], png, CancellationToken.None);
    string obsolete = Path.Combine(Path.GetDirectoryName(pinSnapshotStore.GetSnapshotPngPath(id))!, Guid.NewGuid().ToString("N") + ".png");
    File.WriteAllBytes(obsolete, png);
    var validationStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var validationReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    pinSnapshotStore.BeforeCleanupValidation = () =>
    {
      validationStarted.TrySetResult(pinnedImages.Any(pin => pin.PinId == id));
      return validationReleased.Task;
    };
    try
    {
      RestorePins();
      if (!await validationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)))
        throw new InvalidOperationException("Cleanup validated the project before restoring its native pin window.");
      if (await WorkbenchWebView.ExecuteScriptAsync("true") != "true")
        throw new InvalidOperationException("Workbench was unavailable during paused background recovery cleanup.");
      await WaitForPinCheckAsync(() => Task.FromResult(pinnedImages.Single(pin => pin.PinId == id).SmokeDocumentReady),
        "Restored native pin did not render while cleanup validation was paused.");
    }
    finally
    {
      validationReleased.TrySetResult();
      await pinRecoveryCleanup;
      pinSnapshotStore.BeforeCleanupValidation = null;
    }
    if (File.Exists(obsolete)) throw new InvalidOperationException("Background cleanup did not remove the obsolete generation.");
    pinnedImages.Single(pin => pin.PinId == id).Close();
    await WaitForPinCheckAsync(() => Task.FromResult(!pinnedImages.Any(pin => pin.PinId == id)), "Recovery scheduling pin did not close.");
    CaptureUiSmokeTrace.Stage("pins.recovery-before-background-cleanup");
  }

  private static bool BandVisibleOnCurrentDesktop(int x, int y, int width) =>
    Features.Pins.PinSnapshotStore.CurrentWorkAreas().Any(area =>
      Math.Min((long)x + width, (long)area.X + area.Width) - Math.Max(x, area.X) >= 16 &&
      Math.Min((long)y + 36, (long)area.Y + area.Height) - Math.Max(y, area.Y) >= 16);

  private static async Task VerifySmokePinTextAsync(PinnedImageWindow pin)
  {
    if (pin.CurrentExcludeBoxes.Count == 0) throw new InvalidOperationException("Pin lost its OCR exclusions.");
    await WaitForPinCheckAsync(() => Task.FromResult(pin.SmokeLayerTexts.Count > 0), "Pin did not automatically prepare its text.");
    if (pin.SmokeLayerTexts.Count != 1 || pin.SmokeLayerTexts[0] != "visible")
      throw new InvalidOperationException("Pin text layer resurrected an excluded line.");
  }

  internal async Task<RecognitionTextLayerState?> VerifyMaskedPinOcrInputAsync(
    Guid session, long revision, string input, CancellationToken token)
  {
    PinnedImageWindow pin = pinnedImages.First(item => item.SessionId == session);
    if (pin.CurrentExcludeBoxes.Count == 0) return null;
    if (input == pin.CurrentImagePath) throw new InvalidOperationException("OCR received the ordinary unmasked pin.");
    using var memory = new MemoryStream(await File.ReadAllBytesAsync(input, token));
    using var random = memory.AsRandomAccessStream();
    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(random);
    byte[] pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
      new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
    WorkbenchExclusionBox box = pin.CurrentExcludeBoxes[0];
    double centerX = box.X + box.Width / 2, centerY = box.Y + box.Height / 2;
    int x = (int)(centerX / 1000 * decoder.PixelWidth), y = (int)(centerY / 1000 * decoder.PixelHeight);
    int offset = (y * (int)decoder.PixelWidth + x) * 4;
    if (!pixels.AsSpan(offset, 4).SequenceEqual(new byte[] { 255, 255, 255, 255 }))
      throw new InvalidOperationException("Excluded glyph pixels reached OCR.");
    using var ordinary = new MemoryStream(await File.ReadAllBytesAsync(pin.CurrentImagePath, token));
    using var ordinaryRandom = ordinary.AsRandomAccessStream();
    BitmapDecoder ordinaryDecoder = await BitmapDecoder.CreateAsync(ordinaryRandom);
    byte[] ordinaryPixels = (await ordinaryDecoder.GetPixelDataAsync()).DetachPixelData();
    if (ordinaryPixels.AsSpan(offset, 4).SequenceEqual(new byte[] { 255, 255, 255, 255 }))
      throw new InvalidOperationException("OCR masking modified the ordinary display/copy/save image.");
    double safeX = centerX < 500 ? 800 : 100, safeY = centerY < 500 ? 800 : 100;
    return new RecognitionTextLayerState("textlayer.ready", null, new(session.ToString("N"), revision),
      "paddle_text", "pins-smoke", null,
      (RecognitionTextLayerLine[])[new("hidden", centerX - 1, centerY - 1, centerX + 1, centerY + 1),
       new("visible", safeX, safeY, safeX + 5, safeY + 5)]);
  }

  private int CountSmokeAppWindows()
  {
    int count = 0;
    string windowClass = PaddleSmokeNative.GetWindowClassName(WinRT.Interop.WindowNative.GetWindowHandle(this));
    var probe = new PaddleSmokeNative.EnumWindowsProc((hwnd, _) =>
    {
      PaddleSmokeNative.GetWindowThreadProcessId(hwnd, out uint processId);
      if (processId == Environment.ProcessId && PaddleSmokeNative.GetWindowClassName(hwnd) == windowClass) count++;
      return true;
    });
    PaddleSmokeNative.EnumWindows(probe, nint.Zero);
    GC.KeepAlive(probe);
    return count;
  }

  [DllImport("user32.dll", EntryPoint = "GetWindow")]
  private static extern nint GetPinSmokeWindow(nint window, uint command);

  private static Task WaitForPinEditorAsync(PinnedImageWindow pin) => WaitForPinCheckAsync(
    async () => (await pin.SmokeEditorEvaluateAsync(
      "!!document.querySelector('.canvas-editor[data-screenshot-session]') && !!document.querySelector('canvas[aria-label=\"图片检查画布\"]') && /原图 [0-9]+×[0-9]+/.test(document.body.textContent) && !Array.from(document.querySelectorAll('button')).find(b=>b.getAttribute('aria-label')==='旋转 90°')?.disabled")) == "true",
    "Pin editor did not decode its input.");

  private static async Task RotateSmokePinAsync(PinnedImageWindow pin)
  {
    string result = await pin.SmokeEditorEvaluateAsync(
      "(()=>{const b=Array.from(document.querySelectorAll('button')).find(b=>b.getAttribute('aria-label')==='旋转 90°');if(!b||b.disabled)return false;b.click();return true})()");
    if (result != "true") throw new InvalidOperationException("Pin rotation entry is unavailable.");
    await Task.Delay(50);
  }
}
