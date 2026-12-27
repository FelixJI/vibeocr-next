using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using VibeOCR.App.Features.FloatingToolbar;
using VibeOCR.App.Features.Recognition;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Windows;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;

namespace VibeOCR.App;

public sealed partial class App
{
  // 独立应用进程具有 Program.Main 的 STA/XAML 初始化；不在 xunit 宿主内启动第二个 Application。
  private async Task RunCaptureUiSmokeAsync()
  {
    string root = Environment.GetEnvironmentVariable("VIBEOCR_CAPTURE_UI_ROOT")
        ?? throw new InvalidOperationException("Capture UI smoke requires its isolated root.");
    string result = Path.Combine(root, "result.txt");
    try
    {
      CaptureUiSmokeTrace.Stage("smoke-enter");
      string scenario = Environment.GetEnvironmentVariable("VIBEOCR_CAPTURE_UI_SCENARIO") ?? "";
      CaptureUiSmokeTrace.Stage("portable-state.begin");
      var layout = PortableLayout.Resolve(Path.Combine(root, "VibeOCR.exe"), "production");
      VibeOCR.App.Web.WebView2ProductEnvironment.Configure(layout);
      layout.EnsurePortableState();
      if (string.IsNullOrWhiteSpace(
              Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")))
      {
        Environment.SetEnvironmentVariable(
            "WEBVIEW2_USER_DATA_FOLDER", layout.WebView2Root);
      }
      var store = new CapturePreferencesStore(layout);
      CaptureUiSmokeTrace.Stage("scenario.begin");
      switch (scenario)
      {
        case "FloatingToolbarHighlightsOnlyHoveredButton":
          // 产品在主窗激活后才显示不抢焦点的悬浮栏。让测试进程先建立自己的 XAML 输入宿主。
          var owner = new Window { Content = new Microsoft.UI.Xaml.Controls.Grid() };
          try
          {
            var primary = DesktopScreenQuery.GetPrimaryMonitor();
            owner.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(primary.X + 100, primary.Y + 200, 400, 240));
            await ActivateAndWaitForegroundAsync(owner, WinRT.Interop.WindowNative.GetWindowHandle(owner));
            await VerifyFloatingToolbarHoverAsync(WinRT.Interop.WindowNative.GetWindowHandle(owner));
          }
          finally { owner.Close(); }
          break;
        case "DisabledCaptureActionShowsRepairOnHover":
          await VerifyDisabledCaptureActionHintAsync();
          break;
        case "PinsSaveSwitchAndRecover":
        case "PinsFormulaWindowLifecycleAndExitRecovery":
          await VerifyPinsUiAsync(layout, lifecycle: scenario == "PinsFormulaWindowLifecycleAndExitRecovery");
          break;
        case "PinsSelectionCreatesEditableTextPin":
          await VerifyPinsUiAsync(layout, lifecycle: false, selection: true);
          break;
        case "PinsTextSaveProtectsChangesOnClose":
          await VerifyTextPinUiAsync(layout);
          break;
        case "ImageConversionRetriesOnlyFailedOutput":
          await VerifyImageConversionRetryUiAsync(layout);
          break;
        case "WebResourceResponseStopsAfterWebViewCloses":
          await VerifyClosedWebResourceResponseAsync(layout, disposeBeforeResponse: true);
          await VerifyClosedWebResourceResponseAsync(layout, disposeBeforeResponse: false, waitForBrowserExit: true);
          break;
        case "ScrollCaptureCorrectionAuthorizationStaysWithItsPendingFrame":
          await ScrollCaptureSession.Session.VerifyCorrectionAuthorizationSelfCheckAsync();
          break;
        case "ScrollCaptureAmbiguousChoicesPreserveStateAndAllowFeasibleCorrection":
          await ScrollCaptureSession.Session.VerifyAmbiguousCorrectionsSelfCheckAsync();
          break;
        case "ScrollCaptureContinuousFramesAndMissingOverlapRecoverWithoutInventingPixels":
          await ScrollCaptureSession.Session.VerifyContinuousScrollRecoverySelfCheckAsync();
          break;
        case "ScrollCaptureKeepsFirstFailureAcrossDeadlineAndConcurrentStops":
          await ScrollCaptureSession.Session.VerifyFirstFailureSelfCheckAsync();
          break;
        case "ScrollCaptureAllowsNarrowHorizontalSelectionAndEnforcesAxisLimits":
          ScrollCaptureSession.Session.VerifySelectionGeometrySelfCheck();
          break;
        case "ScrollCaptureReverseFrameCanBeDiscardedBeforeForwardResume":
          await ScrollCaptureSession.Session.VerifyReverseRecoverySelfCheckAsync();
          break;
        case "ScrollCapturePendingPreviewBoundsBothDimensionsWithoutUpscaling":
          await ScrollCaptureSession.Session.VerifyPendingPreviewBoundsSelfCheckAsync();
          break;
        case "ScrollCaptureAcceptedPreviewSkipsBusyRendererAndBoundsAllocation":
          await ScrollCaptureSession.Session.VerifyAcceptedPreviewAllocationSelfCheckAsync();
          break;
        case "ScrollCapturePreviewResumeGetsFreshDynamicWindowWithoutResettingBudgets":
          await ScrollCaptureSession.Session.VerifyPreviewResumeStableWindowSelfCheckAsync();
          break;
        case "ScrollCapturePreviewPlacementRequiresVisibleGeometryBeforeConfirmation":
          await ScrollCaptureSession.Session.VerifyPreviewPlacementSelfCheckAsync();
          break;
        case "ScrollCapturePreviewWaitsForDecodeAndRejectsPendingEncodingFailure":
          await ScrollCaptureSession.Session.VerifyPreviewGateSelfCheckAsync();
          break;
        case "ScrollCaptureNoProgressBoundaryKeepsConfirmedSegment":
          await ScrollCaptureSession.Session.VerifyNoProgressBoundarySelfCheckAsync();
          break;
        case "ScrollCaptureStartsWithoutDirectionAndSwitchesToAutomatic":
        case "ScrollCaptureCancellationDiscardsFramesAndClosesController":
        case "ScrollCaptureVanishedSourceFailsWithoutReturningPartialFrame":
          await VerifyScrollCaptureUiAsync(scenario);
          break;
        case "OptionsDialogSavesMergedOptionsAndKeepsFreshLastRegion":
          VerifyCaptureOptionsMerge(store);
          break;
        case "OptionsDialogShowsSaveErrorsAndFallsBackForInvalidInput":
          VerifyCaptureOptionsErrors(store);
          break;
        case "DelayedOverlayCancelStopsCountdownAndReturnsFalse":
          await VerifyDelayedCaptureCancellationAsync();
          break;
        case "DelayedOverlayCompletesAfterConfiguredSeconds":
          await VerifyDelayedCaptureKeepsNewForegroundAsync();
          break;
        case "DelayedOverlayEscKeyCancelsAndRestoresForeground":
          await VerifyDelayedCaptureEscKeyAsync();
          break;
        case "RegionPickerRejectsChangedMonitorLayoutWithSameDesktopBounds":
          await VerifyRegionPickerLayoutChangeAsync();
          break;
        case "FrozenBackgroundMovesOnceWithoutReencodingAndReleasesOnClose":
          await ScreenRegionPicker.VerifyFrozenBackgroundHandoffSelfCheckAsync();
          break;
        case "SelectionSaveRetainsItsOwnerUntilRelease":
          await ScreenRegionPicker.VerifySaveOwnerHandoffSelfCheckAsync();
          break;
        case "CaptureRestoresVisibleMinimizedAndHiddenOwnerState":
          await ScreenRegionPicker.VerifyOwnerRestoreSelfCheckAsync(CancellationToken.None);
          break;
        default:
          throw new InvalidOperationException("Unknown capture UI smoke scenario.");
      }
      CaptureUiSmokeTrace.Stage("scenario.passed");
      File.WriteAllText(result, "passed");
      CaptureUiSmokeTrace.Stage("result-written.exit-0");
      Exit();
    }
    catch (Exception error)
    {
      CaptureUiSmokeTrace.Stage("scenario.failed");
      File.WriteAllText(result, error.ToString());
      CaptureUiSmokeTrace.Stage("result-written.exit-1");
      Environment.ExitCode = 1;
      Exit();
    }
  }

  private static async Task VerifyFloatingToolbarHoverAsync(nint ownerHandle)
  {
    using var toolbar = new FloatingToolbarWindow();
    await using var capture = new ScreenCaptureService(Guid.NewGuid());
    var monitor = DesktopScreenQuery.GetPrimaryMonitor();
    toolbar.ApplyTheme(FloatingToolbarTheme.Light);
    var size = toolbar.GetPreferredSize();
    toolbar.ShowAt(size with { X = monitor.X + (monitor.Width - size.Width) / 2, Y = monitor.Y });
    var bounds = toolbar.GetBounds();
    double scale = bounds.Width / FloatingToolbarWindow.DesignWidthDip;
    int X(int dip) => bounds.X + (int)Math.Round(dip * scale);
    int Y(int dip) => bounds.Y + (int)Math.Round(dip * scale);
    Check(GetCursorPos(out PointL original), "Cannot read cursor before toolbar smoke.");
    PointL target = original;
    try
    {
      foreach (var theme in new[] { FloatingToolbarTheme.Light, FloatingToolbarTheme.Dark })
      {
        toolbar.ApplyTheme(theme);
        foreach (int hovered in Enumerable.Range(0, toolbar.CommandButtonCount).Append(-1))
        {
          // 48 和 88 是前两个按钮的中心，16 位于把手。采样点避开图标和圆角。
          target = new PointL { X = X(hovered < 0 ? 16 : 48 + hovered * 40), Y = Y(22) };
          await WaitForCaptureUiAsync(() =>
          {
            nint hit = WindowFromPoint(target);
            if (GetAncestor(hit, 2) == ownerHandle) return false;
            MainWindow.PaddleSmokeNative.GetWindowThreadProcessId(hit, out uint owner);
            return owner == Environment.ProcessId;
          },
              "Toolbar hover point is outside the owned window.");
          Check(SetCursorPos(target.X, target.Y), "Cannot move cursor to toolbar.");
          bool HasExpectedOutline()
          {
            var frame = capture.Capture(bounds, TimeSpan.Zero);
            int Offset(int x, int y) => (Y(y) - bounds.Y) * frame.Stride + (X(x) - bounds.X) * 4;
            int Difference(int x) => Enumerable.Range(0, 3).Max(channel =>
                Math.Abs(frame.Pixels[Offset(x, 5) + channel] - frame.Pixels[Offset(x, 8) + channel]));
            return Enumerable.Range(0, toolbar.CommandButtonCount).All(i => i == hovered
                ? Difference(48 + i * 40) >= 35 : Difference(48 + i * 40) < 8);
          }
          await WaitForCaptureUiAsync(HasExpectedOutline, $"Toolbar did not visibly highlight only button {hovered} in {theme}.");
          if (hovered == 0)
          {
            long until = Environment.TickCount64 + 6000;
            while (Environment.TickCount64 < until)
            {
              await Task.Delay(50);
              Check(HasExpectedOutline(), $"Stationary hover outline disappeared in {theme}.");
            }
          }
        }
      }
    }
    finally
    {
      if (GetCursorPos(out PointL current) && current.X == target.X && current.Y == target.Y)
        SetCursorPos(original.X, original.Y);
    }
  }

  private static async Task VerifyClosedWebResourceResponseAsync(
    PortableLayout layout, bool disposeBeforeResponse, bool waitForBrowserExit = false)
  {
    using var broker = new WorkbenchResourceBroker(layout.DataRoot);
    using var annotations = new WorkbenchAnnotationStore(layout.DataRoot);
    await using var application = new WorkbenchApplication([], WorkbenchRoute.Recognition);
    await using var host = new WebWorkbenchHost(application, broker, annotations, applicationOwner: false);
    string resource = Path.Combine(layout.DataRoot, "held-response.txt");
    File.WriteAllText(resource, "held-resource");
    WorkbenchResourceLease lease = broker.Lease("held-response.txt", "text/plain", TimeSpan.FromMinutes(1));
    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var requestStarted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
    Windows.Storage.Streams.IRandomAccessStream? responseBuffer = null;
    host.SmokeResourceRequestStarted = (uri, task) => { if (uri == lease.Uri.AbsoluteUri) requestStarted.TrySetResult(task); };
    host.SmokeBeforeResourceResponse = (uri, buffer) =>
    {
      if (uri != lease.Uri) return Task.CompletedTask;
      responseBuffer = buffer;
      held.TrySetResult();
      return release.Task;
    };
    var view = new Microsoft.UI.Xaml.Controls.WebView2();
    var window = new Window { Content = view };
    CoreWebView2Environment? environment = null;
    uint browserPid = 0;
    var browserExited = new TaskCompletionSource<CoreWebView2BrowserProcessExitKind>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    bool responseChecksPassed = false;
    void OnBrowserExited(CoreWebView2Environment _, CoreWebView2BrowserProcessExitedEventArgs args)
    {
      if (args.BrowserProcessId == browserPid) browserExited.TrySetResult(args.BrowserProcessExitKind);
    }
    var queue = view.DispatcherQueue;
    Task NextTurnAsync()
    {
      var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      Check(queue.TryEnqueue(() => turn.TrySetResult()), "Resource smoke dispatcher rejected continuation.");
      return turn.Task;
    }
    window.Activate();
    try
    {
      await VibeOCR.App.Web.WebView2ProductEnvironment.InitializeCoreWebView2Async(view);
      if (waitForBrowserExit)
      {
        // 两轮共享独立的测试 profile。最后一个 WebView 关闭前订阅对应 PID 的事件，
        // 避免上轮退出通知提前放行。浏览器进程组退出后才可删除 profile。
        browserPid = view.CoreWebView2.BrowserProcessId;
        environment = view.CoreWebView2.Environment;
        environment.BrowserProcessExited += OnBrowserExited;
      }
      var navigation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      view.CoreWebView2.NavigationCompleted += (_, _) => navigation.TrySetResult();
      await host.InitializeAsync(view, Path.Combine(AppContext.BaseDirectory, "WebAssets"));
      await navigation.Task.WaitAsync(TimeSpan.FromSeconds(10));
      var forbidden = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
      view.CoreWebView2.WebResourceResponseReceived += (_, args) =>
      {
        if (args.Request.Uri == "https://app.vibeocr/denied-resource") forbidden.TrySetResult(args.Response.StatusCode);
      };
      await view.CoreWebView2.ExecuteScriptAsync("void fetch('/denied-resource').catch(() => {});");
      Check(await forbidden.Task.WaitAsync(TimeSpan.FromSeconds(5)) == 403, "Active unauthorized resource was not forbidden.");
      await view.CoreWebView2.ExecuteScriptAsync($"void fetch('{lease.Uri.AbsoluteUri}').catch(() => {{}});");
      await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
      Task request = await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
      CaptureUiSmokeTrace.Stage("resource-response-held");
      window.Close();
      if (disposeBeforeResponse)
      {
        await host.DisposeAsync();
        view.Close();
      }
      await NextTurnAsync();
      release.TrySetResult();
      await request.WaitAsync(TimeSpan.FromSeconds(5));
      if (disposeBeforeResponse)
      {
        if (responseBuffer is null) throw new InvalidOperationException("Held response buffer was not observed.");
        Exception? bufferError = null;
        try { _ = responseBuffer.Size; }
        catch (Exception error) { bufferError = error; }
        Check(bufferError is ObjectDisposedException || bufferError?.HResult == unchecked((int)0x80000013),
          "Closed resource response buffer was not released.");
      }
      CaptureUiSmokeTrace.Stage(disposeBeforeResponse ? "resource-response-disposed" : "resource-response-host-cleanup-pending");
      responseChecksPassed = true;
    }
    finally
    {
      release.TrySetResult();
      try
      {
        await host.DisposeAsync();
        view.Close();
        window.Close();
        if (environment is not null && responseChecksPassed)
        {
          CoreWebView2BrowserProcessExitKind exitKind = await browserExited.Task.WaitAsync(TimeSpan.FromSeconds(10));
          Check(exitKind == CoreWebView2BrowserProcessExitKind.Normal, $"Resource smoke WebView2 process {browserPid} exited with {exitKind}.");
          CaptureUiSmokeTrace.Stage("resource-browser-exited");
        }
      }
      finally
      {
        if (environment is not null) environment.BrowserProcessExited -= OnBrowserExited;
      }
    }
  }

  private static async Task VerifyDisabledCaptureActionHintAsync()
  {
    var button = new Microsoft.UI.Xaml.Controls.Button { Content = "文字识别" };
    string message = ScreenRegionPicker.UnavailableReason("unavailable", "product_runtime_damaged");
    var host = ScreenRegionPicker.ExplainUnavailableAction(button, message);
    bool pointerEntered = false;
    host.PointerEntered += (_, _) =>
    {
      pointerEntered = true;
      CaptureUiSmokeTrace.Stage("disabled-hint.pointer-entered");
    };
    host.PointerExited += (_, _) => CaptureUiSmokeTrace.Stage("disabled-hint.pointer-exited");
    host.Width = 200;
    host.Height = 40;
    host.HorizontalAlignment = HorizontalAlignment.Center;
    host.VerticalAlignment = VerticalAlignment.Center;
    var grid = new Microsoft.UI.Xaml.Controls.Grid
    {
      Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
    };
    grid.Children.Add(host);
    var window = new Window { Title = "Owned disabled capture hint", Content = grid };
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
    Check(GetCursorPos(out PointL original), "Cannot read cursor before hint smoke.");
    PointL target = original;
    try
    {
      var monitor = DesktopScreenQuery.GetPrimaryMonitor();
      window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(monitor.X + 80, monitor.Y + 80, 400, 240));
      await ActivateAndWaitForegroundAsync(window, handle);
      await WaitForCaptureUiAsync(() => host.IsLoaded && host.ActualWidth > 0);
      int frames = 0;
      void OnRendering(object? sender, object args) => frames++;
      Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnRendering;
      try { await WaitForCaptureUiAsync(() => frames >= 2, "The owned hint window did not present its first frame."); }
      finally { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRendering; }
      PhysicalRectangle client = ScreenTargetQuery.TryGetClientBounds(handle)
          ?? throw new InvalidOperationException("Hint smoke has no client bounds.");
      double scale = host.XamlRoot.RasterizationScale;
      double hostBottom = host.TransformToVisual(grid).TransformPoint(new Windows.Foundation.Point(0, host.ActualHeight)).Y;
      target = new PointL
      {
        X = client.X + (int)Math.Round(grid.ActualWidth * scale / 2),
        Y = client.Y + (int)Math.Round((hostBottom + grid.ActualHeight) * scale / 2),
      };
      if (GetCursorPos(out PointL current) && current.X == target.X && current.Y == target.Y)
        target.X += 4;
      // 从窗口外进入和在窗口内移动都能确认 XAML 已收到背景输入。
      // 只接受这次注入的目标点，排除前台激活期间排队的指针事件。
      PointL background = target;
      bool backgroundReached = false;
      void ObserveBackground(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
      {
        var point = args.GetCurrentPoint(grid).Position;
        CaptureUiSmokeTrace.Stage($"disabled-hint.background point={point}, source={args.OriginalSource.GetType().Name}");
        if (ReferenceEquals(args.OriginalSource, grid) && point.Y > hostBottom &&
            Math.Abs(point.X * scale - (background.X - client.X)) <= 1 &&
            Math.Abs(point.Y * scale - (background.Y - client.Y)) <= 1)
          backgroundReached = true;
      }
      grid.PointerEntered += ObserveBackground;
      grid.PointerMoved += ObserveBackground;
      try
      {
        CaptureUiSmokeTrace.Stage($"disabled-hint.background-target client={client}, scale={scale}, target=({target.X},{target.Y})");
        // 先进入同一窗口的空白区，再做窗口内移动。首次跨窗口命中可能只激活输入桥。
        // 入口点和断言点分开，前者不能满足下方的坐标检查。
        target = new PointL { X = background.X - client.Width / 4, Y = background.Y };
        MovePointer(target);
        await Task.Yield();
        target = background;
        MovePointer(target);
        await WaitForCaptureUiAsync(() => backgroundReached, "XAML did not acknowledge the background move before hover.");
      }
      finally
      {
        grid.PointerEntered -= ObserveBackground;
        grid.PointerMoved -= ObserveBackground;
      }
      pointerEntered = false;
      Windows.Foundation.Point center = button.TransformToVisual(grid).TransformPoint(
          new Windows.Foundation.Point(button.ActualWidth / 2, button.ActualHeight / 2));
      var hits = Microsoft.UI.Xaml.Media.VisualTreeHelper.FindElementsInHostCoordinates(center, grid).ToArray();
      CaptureUiSmokeTrace.Stage($"disabled-hint.hit-test point={center}, elements={string.Join(',', hits.Select(element => element.GetType().Name))}");
      Check(hits.Contains(host), "The disabled action must hit its enabled hint container.");
      target = new PointL
      {
        X = client.X + (int)Math.Round(center.X * scale),
        Y = client.Y + (int)Math.Round(center.Y * scale),
      };
      CaptureUiSmokeTrace.Stage($"disabled-hint.geometry client={client}, center={center}, scale={scale}, target=({target.X},{target.Y})");
      Check(GetAncestor(WindowFromPoint(target), 2) == handle, "Hint target is covered by another window.");
      Check(ScreenTargetQuery.GetForegroundWindowHandle() == handle, "Hint window lost foreground before mouse input.");
      MovePointer(target);
      var tooltip = (Microsoft.UI.Xaml.Controls.ToolTip)Microsoft.UI.Xaml.Controls.ToolTipService.GetToolTip(host);
      tooltip.Opened += (_, _) => CaptureUiSmokeTrace.Stage("disabled-hint.opened");
      await WaitForCaptureUiAsync(() => pointerEntered, "XAML acknowledged the background move but did not enter the hint target.");
      await WaitForScrollUiAsync(() => tooltip.IsOpen, CancellationToken.None);
      Check(!button.IsEnabled && Equals(tooltip.Content, message) && message.Contains("完整安装包修复", StringComparison.Ordinal),
          "Disabled capture action must show the product repair hint without becoming clickable.");
      Check(Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(button) == message,
          "The disabled action must expose the same repair reason to accessibility.");
    }
    catch
    {
      bool onTarget = GetCursorPos(out PointL cursor) && cursor.X == target.X && cursor.Y == target.Y;
      bool foreground = ScreenTargetQuery.GetForegroundWindowHandle() == handle;
      CaptureUiSmokeTrace.Stage($"disabled-hint.failed onTarget={onTarget}, foreground={foreground}");
      throw;
    }
    finally
    {
      if (GetCursorPos(out PointL current) && current.X == target.X && current.Y == target.Y)
        SetCursorPos(original.X, original.Y);
      window.Close();
    }

    void MovePointer(PointL point) => SmokeMovePointer(handle, point.X, point.Y);
  }

  internal static void SmokeMovePointer(nint handle, int x, int y)
  {
    Check(GetAncestor(WindowFromPoint(new PointL { X = x, Y = y }), 2) == handle,
        "Pointer target is outside the owned smoke window.");
    var move = new SmokeInput
    {
      MouseX = (int)((((long)x - GetSystemMetrics(76)) * 65536 + 32768) / GetSystemMetrics(78)),
      MouseY = (int)((((long)y - GetSystemMetrics(77)) * 65536 + 32768) / GetSystemMetrics(79)),
      MouseFlags = 0x0001 | 0x2000 | 0x4000 | 0x8000, // MOVE | MOVE_NOCOALESCE | VIRTUALDESK | ABSOLUTE
    };
    Check(SendInput(1, [move], Marshal.SizeOf<SmokeInput>()) == 1, "Cannot deliver hover input.");
    Check(GetCursorPos(out PointL positioned) && positioned.X == x && positioned.Y == y,
        "Hover input did not reach the owned target.");
  }

  private static async Task VerifyScrollCaptureUiAsync(string scenario)
  {
    var rows = new Microsoft.UI.Xaml.Controls.StackPanel();
    for (int index = 0; index < 50; index++)
      rows.Children.Add(new Microsoft.UI.Xaml.Controls.Border
      {
        Height = 24,
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            Windows.UI.Color.FromArgb(255, (byte)(index * 5), (byte)(255 - index * 3), (byte)(index * 2))),
        Child = new Microsoft.UI.Xaml.Controls.TextBlock { Text = $"synthetic scroll row {index:D3}" },
      });
    var viewer = new Microsoft.UI.Xaml.Controls.ScrollViewer
    {
      Content = rows,
      VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Hidden,
      HorizontalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Disabled,
    };
    int wheelEvents = 0;
    viewer.AddHandler(UIElement.PointerWheelChangedEvent,
        new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => wheelEvents++), handledEventsToo: true);
    var source = new Window { Title = "Owned synthetic scroll source", Content = viewer };
    var owner = new Window { Content = new Microsoft.UI.Xaml.Controls.Grid() };
    nint sourceHandle = WinRT.Interop.WindowNative.GetWindowHandle(source);
    nint ownerHandle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
    bool sourceClosed = false;
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    Task<CapturedFrame?>? capture = null;
    try
    {
      PhysicalRectangle monitor = DesktopScreenQuery.GetPrimaryMonitor();
      source.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(monitor.X + 80, monitor.Y + 80, 360, 320));
      await ActivateAndWaitForegroundAsync(source, sourceHandle);
      await WaitForScrollUiAsync(() => viewer.IsLoaded && rows.ActualHeight > 0, cancellation.Token);
      PhysicalRectangle client = ScreenTargetQuery.TryGetClientBounds(sourceHandle)
          ?? throw new InvalidOperationException("Owned scroll source has no client bounds.");
      var bounds = new PhysicalRectangle(client.X + 16, client.Y + 16, client.Width - 32, client.Height - 32);
      var expectedColors = rows.Children.Cast<Microsoft.UI.Xaml.Controls.Border>()
        .Select(row => ((Microsoft.UI.Xaml.Media.SolidColorBrush)row.Background).Color)
        .Select(color => (color.R << 16) | (color.G << 8) | color.B).ToHashSet();
      var strip = new PhysicalRectangle(bounds.Right - 8, bounds.Y, 1, bounds.Height);
      await using var probe = new ScreenCaptureService(Guid.NewGuid());
      async Task VerifySourceStripAsync(string phase, nint controller)
      {
        var observed = new HashSet<int>();
        int matchingColors = 0;
        try
        {
          await WaitForScrollUiAsync(() =>
          {
            nint foreground = ScreenTargetQuery.GetForegroundWindowHandle();
            Check(foreground == sourceHandle || (controller != 0 && foreground == controller),
                "Synthetic source or controller lost foreground.");
            CapturedFrame frame = probe.Capture(strip, TimeSpan.FromSeconds(1));
            observed.Clear();
            for (int offset = 0; offset < frame.Pixels.Length; offset += 4)
              observed.Add((frame.Pixels[offset + 2] << 16) | (frame.Pixels[offset + 1] << 8) | frame.Pixels[offset]);
            matchingColors = observed.Count(expectedColors.Contains);
            return matchingColors >= 2;
          }, cancellation.Token);
          CaptureUiSmokeTrace.Stage($"scroll.source-strip {phase} matches={matchingColors}");
        }
        catch (InvalidOperationException error)
        {
          var midpoint = new PointL { X = strip.X, Y = strip.Y + strip.Height / 2 };
          bool hitsSource = GetAncestor(WindowFromPoint(midpoint), 2) == sourceHandle;
          bool hasAffinity = GetWindowDisplayAffinity(sourceHandle, out uint affinity);
          string xaml = await DescribeScrollSourceAsync(viewer, client, strip, expectedColors);
          throw new InvalidOperationException(
              $"Synthetic scroll strip {phase}: matches={matchingColors}, distinct={observed.Count}, allBlack={observed.SetEquals((int[])[0])}, " +
              $"midpointHitsSource={hitsSource}, sourceAffinity={(hasAffinity ? affinity : null)}, {xaml}, strip={strip}.", error);
        }
      }
      // Establish the same desktop-pixel baseline before showing any capture masks.
      await VerifySourceStripAsync("before-controller", 0);
      var overlay = new Window { Content = new Microsoft.UI.Xaml.Controls.Grid() };
      using var scene = new ScreenshotCaptureScene(overlay, (Microsoft.UI.Xaml.Controls.Grid)overlay.Content, bounds, bounds);
      var session = new ScrollCaptureSession.Session(ownerHandle, bounds, cancellation.Token, overlay);
      capture = session.RunAsync();
      nint controllerHandle = WinRT.Interop.WindowNative.GetWindowHandle(session.ControlWindow);
      var root = (DependencyObject)session.ControlWindow.Content;
      await WaitForScrollUiAsync(() => root is FrameworkElement { IsLoaded: true }, cancellation.Token);
      await VerifySourceStripAsync("with-controller", controllerHandle);
      Microsoft.UI.Xaml.Controls.Button Button(string id) =>
          FindScrollSmokeControl<Microsoft.UI.Xaml.Controls.Button>(root, id);
      void Invoke(string id)
      {
        var button = Button(id);
        Check(button.IsEnabled, $"Control {id} is disabled; {session.DiagnosticState}");
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
      }
      bool success = scenario == "ScrollCaptureStartsWithoutDirectionAndSwitchesToAutomatic";
      var confirm = Button("scroll-capture-confirm");
      var finish = Button("scroll-capture-finish");
      var time = FindScrollSmokeControl<Microsoft.UI.Xaml.Controls.TextBlock>(root, "scroll-capture-time");
      void CheckTime(string phase)
      {
        var viewport = (FrameworkElement)root;
        foreach (FrameworkElement element in new FrameworkElement[] { time, finish, Button("scroll-capture-settings") })
        {
          var rect = element.TransformToVisual(viewport).TransformBounds(
              new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
          Check(element.Visibility == Visibility.Visible && rect.Width > 0 && rect.Height > 0 &&
              rect.X >= 0 && rect.Y >= 0 && rect.Right <= viewport.ActualWidth + 1 && rect.Bottom <= viewport.ActualHeight + 1,
              $"Scroll {phase} {element.GetType().Name} outside toolbar: {rect} in {viewport.ActualWidth}x{viewport.ActualHeight}.");
        }
        CaptureUiSmokeTrace.Stage($"scroll.time {phase} scale={viewport.XamlRoot.RasterizationScale}, value={time.Text}");
      }
      Check(time.Text.Contains("3 分钟", StringComparison.Ordinal), "The total time limit must be visible before capture.");
      var controlArea = (Microsoft.UI.Xaml.Controls.ScrollViewer)root;
      await WaitForScrollUiAsync(() => time.IsLoaded && controlArea.ExtentHeight > 0 &&
          controlArea.ExtentHeight <= controlArea.ViewportHeight + 1, cancellation.Token);
      CheckTime("ready");
      async Task WaitForFirstFrameAsync()
      {
        try
        {
          await WaitForScrollUiAsync(() => finish.IsEnabled || capture.IsCompleted, cancellation.Token);
          if (capture.IsCompleted) await capture;
          Check(finish.IsEnabled, "Capture ended before the first frame became finishable.");
          Check(time.Text.StartsWith("剩余 ", StringComparison.Ordinal), "The first frame must not hide remaining time.");
          CheckTime("manual");
        }
        catch (Exception error)
        {
          throw new InvalidOperationException(
            $"{error.Message} source={sourceHandle}, controller={controllerHandle}, " +
            $"foreground={ScreenTargetQuery.GetForegroundWindowHandle()}, finish={finish.IsEnabled}, " +
            $"offset={viewer.VerticalOffset}, wheelEvents={wheelEvents}; {session.DiagnosticState}", error);
        }
      }
      Check(!finish.IsEnabled, "Finishing must stay closed until the first frame is accepted.");
      Invoke("scroll-capture-manual");
      if (scenario == "ScrollCaptureCancellationDiscardsFramesAndClosesController")
      {
        await WaitForFirstFrameAsync();
        Invoke("scroll-capture-cancel");
        Check(await capture is null, "Cancellation after the first accepted frame must not return a partial image.");
      }
      else if (!success)
      {
        await WaitForFirstFrameAsync();
        source.Close();
        sourceClosed = true;
        await WaitForScrollUiAsync(() => !finish.IsEnabled && confirm.Visibility == Visibility.Collapsed,
            cancellation.Token);
        Invoke("scroll-capture-cancel");
        try { await capture; throw new InvalidOperationException("Vanished source returned a partial image."); }
        catch (InvalidOperationException error)
        {
          Check(error.Message.Contains("源窗口", StringComparison.Ordinal),
              $"Failure must identify the source window: {error.Message}; {session.DiagnosticState}");
        }
      }
      else
      {
        await WaitForFirstFrameAsync();
        Check(viewer.VerticalOffset == 0 && !capture.IsCompleted,
            "Manual capture must accept the first frame without sending wheel input.");
        Invoke("scroll-capture-automatic");
        try { await WaitForScrollUiAsync(() => viewer.VerticalOffset >= 32, cancellation.Token); }
        catch (InvalidOperationException error)
        {
          throw new InvalidOperationException(
              $"{error.Message} offset={viewer.VerticalOffset}, wheelEvents={wheelEvents}; {session.DiagnosticState}", error);
        }
        Check(wheelEvents > 0, "Automatic scrolling must enter the real XAML pointer wheel input pipeline.");
        await Task.Delay(1400, cancellation.Token);
        Check(time.Text.StartsWith("剩余 02:", StringComparison.Ordinal), "Automatic capture must keep counting down.");
        CheckTime("automatic");
        Invoke("scroll-capture-finish");
        CapturedFrame? output = await capture;
        Check(output is not null && output.Width == bounds.Width && output.Height > bounds.Height,
            "Finishing after automatic scrolling must deliver the multi-frame segment directly.");
      }
      Check(session.HasReleasedCaptureResources, "The capture loop and retained frames must be released before returning.");
      Check(!IsWindowVisible(controllerHandle),
          "The capture controls must be hidden before returning.");
      if (success)
      {
        var selection = ScreenRegionPicker.CreateScrollingSelection(bounds, (await capture)!);
        scene.ShowScrollingResult(selection);
        Check(session.HandedOff && scene.Handle == controllerHandle && IsWindowVisible(controllerHandle) &&
            scene.Scrolling && scene.Bounds.Height == selection.PixelHeight && overlay.Content == scene.Root,
            "The floating editor must reuse the selection window with the full stitched image.");
      }
      else Check(!session.HandedOff, "A failed or cancelled controller must not enter editing.");
    }
    finally
    {
      cancellation.Cancel();
      if (capture is not null) { try { await capture; } catch (Exception) { } }
      if (!sourceClosed) source.Close();
      ScreenRegionPicker.RestoreOwnerState(ownerHandle, visible: true, minimized: false, foreground: 0);
      Check(IsWindowVisible(ownerHandle), "Owner must be restorable after success, cancellation or failure.");
      owner.Close();
    }
  }

  private static T FindScrollSmokeControl<T>(DependencyObject root, string id) where T : FrameworkElement
  {
    if (root is T found && Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(found) == id) return found;
    // Collapsed confirmation controls need not have a realized visual subtree.
    IEnumerable<DependencyObject> children = root switch
    {
      Microsoft.UI.Xaml.Controls.Panel panel => panel.Children.Cast<DependencyObject>(),
      Microsoft.UI.Xaml.Controls.ContentControl { Content: DependencyObject content } => (DependencyObject[])[content],
      Microsoft.UI.Xaml.Controls.UserControl { Content: DependencyObject content } => (DependencyObject[])[content],
      Microsoft.UI.Xaml.Controls.Border { Child: DependencyObject child } => (DependencyObject[])[child],
      _ => [],
    };
    foreach (DependencyObject child in children)
    {
      try { return FindScrollSmokeControl<T>(child, id); }
      catch (KeyNotFoundException) { }
    }
    throw new KeyNotFoundException($"Owned scroll control was not found: {id}");
  }

  private static async Task<string> DescribeScrollSourceAsync(UIElement source, PhysicalRectangle client,
      PhysicalRectangle strip, HashSet<int> expectedColors)
  {
    try
    {
      var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
      await bitmap.RenderAsync(source).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
      if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) return "XAML raster empty";
      using var reader = Windows.Storage.Streams.DataReader.FromBuffer(
          await bitmap.GetPixelsAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
      byte[] pixels = new byte[reader.UnconsumedBufferLength];
      reader.ReadBytes(pixels);
      var colors = new HashSet<int>();
      int column = (strip.X - client.X) * bitmap.PixelWidth / client.Width;
      for (int screenY = strip.Y; screenY < strip.Bottom; screenY++)
      {
        int row = (screenY - client.Y) * bitmap.PixelHeight / client.Height;
        int i = (row * bitmap.PixelWidth + column) * 4;
        colors.Add((pixels[i + 2] << 16) | (pixels[i + 1] << 8) | pixels[i]);
      }
      return $"XAML distinct={colors.Count}, matches={colors.Count(expectedColors.Contains)}";
    }
    catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or TimeoutException)
    {
      return $"XAML raster unavailable ({error.GetType().Name})";
    }
  }

  private static async Task WaitForScrollUiAsync(Func<bool> ready, CancellationToken cancellationToken)
  {
    for (int attempt = 0; attempt < 120; attempt++)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (ready()) return;
      await Task.Delay(50, cancellationToken);
    }
    throw new InvalidOperationException("Owned scroll UI did not reach the expected state within 6 seconds.");
  }
  private static void VerifyCaptureOptionsMerge(CapturePreferencesStore store)
  {
    store.SaveLastRegion(new PhysicalRectangle(5, 6, 100, 80));
    var dialog = new CaptureOptionsDialog(store);
    try
    {
      dialog.Show(0);
      store.SaveLastRegion(new PhysicalRectangle(9, 9, 42, 24));
      dialog.DelayInput.Value = 8;
      dialog.CursorInput.IsOn = true;
      dialog.BoundsInput.SelectedIndex = 1;
      dialog.FixedXInput.Value = -12;
      dialog.FixedYInput.Value = -34;
      dialog.FixedWInput.Value = 320;
      dialog.FixedHInput.Value = 240;
      Check(dialog.TrySave() is null, "Valid options must save.");
      CapturePreferences loaded = store.Load();
      Check(loaded.EffectiveDelaySeconds == 8, "Delay must round-trip.");
      Check(loaded.IncludeCursor, "Cursor option must round-trip.");
      Check(loaded.EffectiveWindowBoundsMode == ScreenTargetQuery.WindowBoundsClient,
          "Client bounds option must round-trip.");
      Check(loaded.FixedRegion == new PhysicalRectangle(-12, -34, 320, 240),
          "Fixed region must retain negative coordinates.");
      Check(loaded.LastRegion?.Bounds == new PhysicalRectangle(9, 9, 42, 24),
          "Saving options must preserve a newer last region.");
    }
    finally { CloseSmokeDialog(dialog); }
  }

  private static void VerifyCaptureOptionsErrors(CapturePreferencesStore store)
  {
    CaptureUiSmokeTrace.Stage("options.construct-failing");
    var failing = new CaptureOptionsDialog(new CaptureSmokeFailingStore());
    CaptureUiSmokeTrace.Stage("options.construct-invalid");
    var invalid = new CaptureOptionsDialog(store);
    CaptureUiSmokeTrace.Stage("options.construct-nan");
    var nan = new CaptureOptionsDialog(store);
    CaptureUiSmokeTrace.Stage("options.constructed");
    try
    {
      CaptureUiSmokeTrace.Stage("options.show-failing.begin");
      failing.Show(0);
      CaptureUiSmokeTrace.Stage("options.show-failing.end");
      failing.DelayInput.Value = 9;
      CaptureUiSmokeTrace.Stage("options.save-failing.begin");
      Check(failing.TrySave() is not null, "Storage failure must be reported.");
      CaptureUiSmokeTrace.Stage("options.save-failing.end");
      Check(failing.ErrorText.Visibility == Visibility.Visible, "Storage error must be visible.");
      Check(failing.Window is not null && failing.DelayInput.Value == 9,
          "Failed save must preserve window and pending input.");

      CaptureUiSmokeTrace.Stage("options.show-invalid.begin");
      invalid.Show(0);
      CaptureUiSmokeTrace.Stage("options.show-invalid.end");
      invalid.DelayInput.Value = double.NaN;
      invalid.FixedWInput.Value = -5;
      CaptureUiSmokeTrace.Stage("options.save-invalid.begin");
      Check(invalid.TrySave() is not null && invalid.ErrorText.Text.Contains("正数", StringComparison.Ordinal),
          "Invalid region dimensions must be rejected visibly.");
      CaptureUiSmokeTrace.Stage("options.save-invalid.end");
      invalid.FixedWInput.Value = 100;
      invalid.FixedHInput.Value = 50;
      CaptureUiSmokeTrace.Stage("options.save-corrected.begin");
      Check(invalid.TrySave() is null, "Corrected region must save.");
      CaptureUiSmokeTrace.Stage("options.save-corrected.end");

      CaptureUiSmokeTrace.Stage("options.show-nan.begin");
      nan.Show(0);
      CaptureUiSmokeTrace.Stage("options.show-nan.end");
      nan.DelayInput.Value = double.NaN;
      CaptureUiSmokeTrace.Stage("options.save-nan.begin");
      Check(nan.TrySave() is null, "NaN delay must safely fall back.");
      CaptureUiSmokeTrace.Stage("options.save-nan.end");
      Check(store.Load().EffectiveDelaySeconds == 3, "NaN delay must use the default.");
    }
    finally
    {
      CaptureUiSmokeTrace.Stage("options.close-nan.begin");
      CloseSmokeDialog(nan);
      CaptureUiSmokeTrace.Stage("options.close-nan.end");
      CaptureUiSmokeTrace.Stage("options.close-invalid.begin");
      CloseSmokeDialog(invalid);
      CaptureUiSmokeTrace.Stage("options.close-invalid.end");
      CaptureUiSmokeTrace.Stage("options.close-failing.begin");
      CloseSmokeDialog(failing);
      CaptureUiSmokeTrace.Stage("options.close-failing.end");
    }
  }

  private static async Task VerifyDelayedCaptureKeepsNewForegroundAsync()
  {
    var original = new Window { Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "capture A" } };
    var target = new Window { Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "capture B" } };
    try
    {
      nint originalHandle = WinRT.Interop.WindowNative.GetWindowHandle(original);
      nint targetHandle = WinRT.Interop.WindowNative.GetWindowHandle(target);
      await ActivateAndWaitForegroundAsync(original, originalHandle);
      Task<bool> pending = DelayedCaptureOverlay.RunAsync(1, CancellationToken.None);
      target.Activate();
      await WaitForCaptureUiAsync(() => ScreenTargetQuery.GetForegroundWindowHandle() == targetHandle);
      Check(await pending, "Countdown must complete after its configured delay.");
      Check(ScreenTargetQuery.GetForegroundWindowHandle() == targetHandle,
          "Successful countdown must keep the user's newly selected foreground B.");
    }
    finally
    {
      target.Close();
      original.Close();
    }
  }

  private static async Task VerifyRegionPickerLayoutChangeAsync()
  {
    PhysicalRectangle desktop = ScreenTargetQuery.VirtualDesktop();
    int split = desktop.Width / 2;
    int shift = Math.Min(360, desktop.Height / 3);
    var primary = new ScreenMonitorTarget(new PhysicalRectangle(
        desktop.X, desktop.Y, split, desktop.Height), true, "synthetic-primary");
    var secondary = new ScreenMonitorTarget(new PhysicalRectangle(
        desktop.X + split, desktop.Y, desktop.Width - split, desktop.Height - shift),
        false, "synthetic-secondary");
    ScreenMonitorTarget[] before = [primary, secondary];
    ScreenMonitorTarget[] after = [primary, secondary with { Bounds = secondary.Bounds with { Y = desktop.Y + shift } }];
    var owner = new Window { Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "capture layout owner" } };
    owner.Activate();
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
    int queries = 0;
    var native = new SyntheticCapturePixels();
    var picker = new ScreenRegionPicker(() => handle, native, () => ++queries <= 2 ? before : after);
    try
    {
      Check(ScreenTargetQuery.VirtualDesktop() == desktop, "Synthetic fixture must not reconfigure the desktop.");
      ScreenRegionSelection? selection = null;
      try
      {
        selection = await picker.PickAsync(CancellationToken.None);
        throw new InvalidOperationException("Region picker accepted a changed monitor layout with unchanged outer bounds.");
      }
      catch (CaptureValidationException error)
      {
        Check(error.Message.Contains("显示器布局", StringComparison.Ordinal), "Picker must report layout changes.");
        Check(error.StatusCode == "recognition.captureRefused.layoutChanged",
            "Picker layout refusal must carry a stable status code.");
        Check(queries >= 3 && native.Captures == 1, "Regression must reach real picker confirmation after freezing.");
        Check(IsWindowVisible(handle), "Rejected region must restore owner visibility.");
      }
      finally { selection?.CaptureScene?.Dispose(); }
    }
    finally { owner.Close(); }
  }

  private sealed class SyntheticCapturePixels : IScreenCaptureNativeMethods
  {
    internal int Captures;
    public byte[] CaptureBgra(PhysicalRectangle bounds)
    {
      Captures++;
      return new byte[checked(bounds.Width * bounds.Height * 4)];
    }
  }

  private static async Task VerifyDelayedCaptureCancellationAsync()
  {
    var owner = new Window { Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "capture smoke owner" } };
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
    try
    {
      await ActivateAndWaitForegroundAsync(owner, handle);
      Check(ScreenTargetQuery.GetForegroundWindowHandle() == handle,
          "Activation cleanup must preserve owned foreground.");
      var input = new InputService(() => handle);
      try
      {
        await input.CaptureAreaAsync(new ScreenshotCaptureRequest(
            ScreenshotCaptureKind.ActiveWindow, TargetWindow: unchecked((nint)0xDEAD)),
            CancellationToken.None);
        throw new InvalidOperationException("Vanished capture target was accepted.");
      }
      catch (CaptureValidationException error)
      {
        Check(error.ReasonCode == CaptureRefusal.WindowUnavailable, "Vanished target must report WindowUnavailable.");
        Check(IsWindowVisible(handle), "Invalid direct capture must preserve owner visibility.");
        Check(ScreenTargetQuery.GetForegroundWindowHandle() == handle,
            $"Invalid direct capture must preserve owned foreground; owner={handle}, current={ScreenTargetQuery.GetForegroundWindowHandle()}.");
      }
      using (var stopped = new CancellationTokenSource())
      {
        stopped.Cancel();
        try
        {
          await input.CaptureAreaAsync(new ScreenshotCaptureRequest(ScreenshotCaptureKind.Fullscreen),
              stopped.Token);
          throw new InvalidOperationException("Cancelled capture was accepted.");
        }
        catch (OperationCanceledException)
        {
          Check(IsWindowVisible(handle), "Pre-cancelled direct capture must preserve owner visibility.");
          Check(ScreenTargetQuery.GetForegroundWindowHandle() == handle,
              "Pre-cancelled direct capture must preserve owned foreground.");
        }
      }
      var overlay = new DelayedCaptureOverlay(30);
      Task<bool> pending = overlay.ShowAsync(CancellationToken.None);
      await WaitForCaptureUiAsync(() => overlay.CancelButton.IsLoaded);
      var peer = new ButtonAutomationPeer(overlay.CancelButton);
      ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
      Check(!await pending, "Cancel button must stop countdown.");
      Check(ScreenTargetQuery.GetForegroundWindowHandle() == handle, "Cancel must restore owned foreground.");

      var closed = new DelayedCaptureOverlay(30);
      Task<bool> closing = closed.ShowAsync(CancellationToken.None);
      closed.Window.Close();
      Check(!await closing, "Closing the countdown window must cancel.");
      Check(ScreenTargetQuery.GetForegroundWindowHandle() == handle, "Close must restore owned foreground.");

      using var token = new CancellationTokenSource();
      Task<bool> cancelled = DelayedCaptureOverlay.RunAsync(30, token.Token);
      token.Cancel();
      Check(!await cancelled, "Cancellation token must stop countdown.");
      Check(ScreenTargetQuery.GetForegroundWindowHandle() == handle, "Token cancellation must restore foreground.");
    }
    finally { owner.Close(); }
  }

  /// <summary>
  /// #245 C2：真实键盘路径验证——SendInput 注入真实 ESC 按下/抬起（倒计时
  /// 窗为前台），断言取消生效并恢复宿主前台；不调用任何内部取消方法。
  /// </summary>
  private static async Task VerifyDelayedCaptureEscKeyAsync()
  {
    var owner = new Window { Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "capture esc owner" } };
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
    try
    {
      await ActivateAndWaitForegroundAsync(owner, handle);
      var overlay = new DelayedCaptureOverlay(30);
      Task<bool> pending = overlay.ShowAsync(CancellationToken.None);
      await WaitForCaptureForegroundAsync(overlay);
      Check(SendRealEscapeKey() == 2, "Both real ESC keydown and keyup must be accepted.");
      Check(!await pending.WaitAsync(TimeSpan.FromSeconds(10)), "Real ESC key must cancel the countdown.");
      await WaitForCaptureUiAsync(() => ScreenTargetQuery.GetForegroundWindowHandle() == handle);
    }
    finally { owner.Close(); }
  }

  private static async Task WaitForCaptureForegroundAsync(DelayedCaptureOverlay overlay)
  {
    for (int attempt = 0; attempt < 200; attempt++)
    {
      if (ScreenTargetQuery.GetForegroundWindowHandle() == overlay.Handle && overlay.CancelButton.IsLoaded)
        return;
      await Task.Delay(25);
    }
    throw new InvalidOperationException("Countdown window never became the foreground target.");
  }

  private static uint SendRealEscapeKey()
  {
    const uint keyEventfKeyUp = 0x0002;
    var down = new SmokeInput { Type = 1, VirtualKey = 0x1B };
    var up = new SmokeInput { Type = 1, VirtualKey = 0x1B, Flags = keyEventfKeyUp };
    return SendInput(2, [down, up], Marshal.SizeOf<SmokeInput>());
  }

  [StructLayout(LayoutKind.Explicit)]
  private struct SmokeInput
  {
    [FieldOffset(0)] public uint Type;
    [FieldOffset(8)] public int MouseX;
    [FieldOffset(12)] public int MouseY;
    [FieldOffset(8)] public ushort VirtualKey;
    [FieldOffset(10)] public ushort Scan;
    [FieldOffset(12)] public uint Flags;
    [FieldOffset(16)] public uint Time;
    [FieldOffset(20)] public uint MouseFlags;
    [FieldOffset(24)] public nint ExtraInfo;
    [FieldOffset(32)] private readonly long _padding;
  }

  [DllImport("user32.dll", SetLastError = true)]
  private static extern uint SendInput(uint count, SmokeInput[] inputs, int size);

  [DllImport("user32.dll")]
  private static extern int GetSystemMetrics(int index);

  internal static int[] HeldSmokeInput() =>
    [.. new[] { 0x01, 0x02, 0x04, 0x05, 0x06, 0x10, 0x11, 0x12 }.Where(key => (GetAsyncKeyState(key) & 0x8000) != 0)];

  [StructLayout(LayoutKind.Sequential)]
  internal struct SmokeCursorBounds
  {
    public int Left, Top, Right, Bottom;

    internal readonly bool Contains(int x, int y) =>
      x >= Left && x < Right && y >= Top && y < Bottom;
  }

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetClipCursor(out SmokeCursorBounds bounds);

  // 同一串输入只取一次起点。移动被拒时仍按上一次成功的位置还原，用户接管则不再移动。
  internal sealed class SmokePointer : IDisposable
  {
    private readonly Func<(int X, int Y)?> read;
    private readonly Func<SmokeCursorBounds?> readBounds;
    private readonly Action<int, int> restore;
    private readonly (int X, int Y) original;
    private (int X, int Y) expected;
    private bool released;

    internal SmokePointer(Func<(int X, int Y)?> read, Func<SmokeCursorBounds?> readBounds, Action<int, int> restore)
    {
      this.read = read;
      this.readBounds = readBounds;
      this.restore = restore;
      expected = original = read() ?? throw new InvalidOperationException("Cannot acquire an idle smoke pointer.");
    }

    internal void Verify()
    {
      if (!released && read() == expected) return;
      released = true;
      throw new InvalidOperationException("Pointer input changed during the smoke sequence.");
    }

    internal void MoveTo(int x, int y, Action<int, int> move)
    {
      // SetCursorPos 即使返回成功，也可能只到达系统限制区的边缘。绝不解除其他应用的限制。
      Check(readBounds() is { } bounds && bounds.Contains(x, y) && bounds.Contains(original.X, original.Y),
        "Smoke pointer target or return position is outside the available cursor area.");
      Verify();
      move(x, y);
      expected = (x, y);
    }

    public void Dispose()
    {
      if (released) return;
      released = true;
      if (expected == original || read() != expected) return;
      Check(readBounds()?.Contains(original.X, original.Y) == true,
        "Cannot safely return the smoke pointer to the original position.");
      if (read() == expected) restore(original.X, original.Y);
    }
  }

  internal static SmokePointer CaptureSmokePointer() => new(
    () => HeldSmokeInput().Length == 0 && GetCursorPos(out PointL point) ? (point.X, point.Y) : null,
    () => GetClipCursor(out SmokeCursorBounds bounds) ? bounds : null,
    (x, y) => Check(SetCursorPos(x, y), "Cannot restore the smoke pointer."));

  private static async Task ActivateAndWaitForegroundAsync(Window window, nint handle)
  {
    using var pointer = CaptureSmokePointer();
    await ActivateAndWaitForegroundAsync(window, handle, pointer);
  }

  /// <summary>
  /// 点击本测试窗口取得真实前台，避免后台 testhost 依赖 Windows 的抢焦点许可。
  /// 点击前后验证命中归属，离开后恢复置顶与光标；前台断言仍按真实 HWND 判断。
  /// </summary>
  internal static async Task ActivateAndWaitForegroundAsync(Window window, nint handle, SmokePointer pointer)
  {
    window.Activate();
    Check(WinRT.Interop.WindowNative.GetWindowHandle(window) == handle,
        "Activation must target this smoke window.");
    var presenter = window.AppWindow.Presenter as OverlappedPresenter
        ?? throw new InvalidOperationException("Smoke window requires an overlapped presenter.");
    bool wasTopmost = presenter.IsAlwaysOnTop;
    try
    {
      presenter.IsAlwaysOnTop = true;
      PhysicalRectangle client = ScreenTargetQuery.TryGetClientBounds(handle)
          ?? throw new InvalidOperationException("Smoke activation requires a visible client area.");
      var target = new PointL { X = client.X + client.Width / 2, Y = client.Y + client.Height / 2 };
      nint HitRoot() => GetAncestor(WindowFromPoint(target), 2);
      // 新窗口呈现后才会参与命中测试；只等待就绪，不重复发送点击。
      await WaitForCaptureUiAsync(() => HitRoot() == handle);
      pointer.Verify();
      // Activate() may already have handed the foreground to this window.
      if (ScreenTargetQuery.GetForegroundWindowHandle() == handle) return;
      pointer.MoveTo(target.X, target.Y, (x, y) =>
      {
        Check(HitRoot() == handle, "The smoke activation target is obscured.");
        Check(SetCursorPos(x, y), "Cannot position the cursor for smoke activation.");
      });
      nint hit = HitRoot();
      int[] held = HeldSmokeInput();
      bool cursorRead = GetCursorPos(out PointL positioned);
      if (!(hit == handle && held.Length == 0 && cursorRead && positioned.X == target.X && positioned.Y == target.Y))
      {
        Check(false,
            $"Smoke activation point changed before the click. hit={hit}, expected={handle}, " +
            $"held=[{string.Join(',', held)}], cursorRead={cursorRead}, " +
            $"cursor=({positioned.X},{positioned.Y}), target=({target.X},{target.Y}), " +
            $"initialClient={client}, currentClient={ScreenTargetQuery.TryGetClientBounds(handle)}.");
      }
      try
      {
        Check(SendInput(1, [new SmokeInput { MouseFlags = 0x0002 }], Marshal.SizeOf<SmokeInput>()) == 1,
            "Smoke activation press was rejected.");
        await WaitForCaptureUiAsync(() => (GetAsyncKeyState(0x01) & 0x8000) != 0);
      }
      finally
      {
        Check(SendInput(1, [new SmokeInput { MouseFlags = 0x0004 }], Marshal.SizeOf<SmokeInput>()) == 1,
            "Smoke activation release was rejected.");
        // 激活点击可能被窗口消费而不产生 XAML 事件；失败路径也先确认抬键再恢复光标。
        await WaitForCaptureUiAsync(() => (GetAsyncKeyState(0x01) & 0x8000) == 0);
      }
      for (int poll = 0; poll < 40; poll++)
      {
        pointer.Verify();
        if (ScreenTargetQuery.GetForegroundWindowHandle() == handle) return;
        await Task.Delay(25);
      }
    }
    finally
    {
      presenter.IsAlwaysOnTop = wasTopmost;
    }

    nint current = ScreenTargetQuery.GetForegroundWindowHandle();
    throw new InvalidOperationException(
        $"Capture UI foreground activation was denied; owner={handle} current={current} " +
        $"title='{(current == 0 ? "" : GetWindowTextDiagnostics(current))}'.");
  }

  [DllImport("user32.dll")]
  private static extern nint WindowFromPoint(PointL point);

  [DllImport("user32.dll")]
  private static extern nint GetAncestor(nint window, uint flags);

  [DllImport("user32.dll")]
  private static extern short GetAsyncKeyState(int key);

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool SetCursorPos(int x, int y);

  private static string GetWindowTextDiagnostics(nint window)
  {
    MainWindow.PaddleSmokeNative.GetWindowThreadProcessId(window, out uint owner);
    if (owner != Environment.ProcessId) return "<outside smoke process>";
    var buffer = new System.Text.StringBuilder(256);
    return GetWindowTextW(window, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "<no title>";
  }

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern int GetWindowTextW(nint window, System.Text.StringBuilder text, int capacity);

  private static async Task WaitForCaptureUiAsync(Func<bool> ready, string failure = "Capture UI did not reach its expected state.")
  {
    for (int attempt = 0; attempt < 40; attempt++)
    {
      if (ready()) return;
      await Task.Delay(25);
    }
    throw new InvalidOperationException(failure);
  }

  private static void CloseSmokeDialog(CaptureOptionsDialog dialog)
  {
    try { dialog.Window?.Close(); } catch (COMException) { }
  }

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool IsWindowVisible(nint window);

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

  private static void Check(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }

  private sealed class CaptureSmokeFailingStore : ICapturePreferencesStore
  {
    public CapturePreferences Load() => new();
    public void Save(CapturePreferences preferences) => throw new IOException("simulated disk full");
    public void SaveLastRegion(PhysicalRectangle bounds) =>
        throw new InvalidOperationException("Options dialog must not save last region.");
  }
}

// 只为隔离 capture-ui 子进程保留有界阶段；不启用正式应用日志或改变 UI 调度。
internal static class CaptureUiSmokeTrace
{
  internal static void Stage(string stage)
  {
    if (Environment.GetEnvironmentVariable("VIBEOCR_SELF_TEST_SMOKE") != "capture-ui") return;
    string? root = Environment.GetEnvironmentVariable("VIBEOCR_CAPTURE_UI_ROOT");
    if (string.IsNullOrWhiteSpace(root)) return;
    try
    {
      string path = Path.Combine(root, "stages.txt");
      if (File.Exists(path) && new FileInfo(path).Length >= 8192) return;
      File.AppendAllText(path, $"{Environment.TickCount64}ms pid={Environment.ProcessId} {stage}\n");
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
      // 诊断写失败不能代替自检的原始结果；父夹具会显示缺失/不可读的阶段。
    }
  }
}
