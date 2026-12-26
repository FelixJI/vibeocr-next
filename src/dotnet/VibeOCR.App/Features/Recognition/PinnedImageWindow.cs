using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using VibeOCR.App.Services;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using VibeOCR.Platform.Windows;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Streams;

namespace VibeOCR.App.Features.Recognition;

/// <summary>
/// 独立钉图窗口：原大小图片加窄边框贴屏。窗口无原生标题栏，右上角悬浮
/// 置顶/原大小/最小化/最大化/关闭五个窗口控制；自动取字，复制所选、钉住所选、复制图片、
/// 保存、缩放与透明度收进左上角“更多”按钮的原生 Flyout，不占布局空间；
/// 顶部窄条是拖动把手。文字选择/复制/保存能力保持不变。
/// </summary>
internal sealed class PinnedImageWindow : IDisposable
{
  private const string FitLinesScript =
    "requestAnimationFrame(()=>{for(const line of document.querySelectorAll('.line')){" +
    "const glyphs=line.querySelector('span');" +
    "const width=glyphs?.scrollWidth||0;" +
    "if(line.clientWidth>0&&width>line.clientWidth)glyphs.style.transform=`scaleX(${line.clientWidth/width})`;" +
    "}" +
    "});";
  private const int GwlExStyle = -20;
  private const long WsExLayered = 0x00080000;
  private const uint LwaAlpha = 0x00000002;
  private const uint MouseEventFLeftDown = 0x0002;
  private const uint MouseEventFLeftUp = 0x0004;
  private const int SmCxSizeFrame = 32;
  private const int SmCySizeFrame = 33;
  private const int SmCxPaddedBorder = 92;
  private const int SmCxDoubleClick = 36;
  private const int SmCyDoubleClick = 37;
  private const uint GaRoot = 2;
  private const uint SwpNoSize = 0x0001;
  private const uint SwpNoZOrder = 0x0004;
  private const uint SwpNoActivate = 0x0010;

  /// <summary>顶部拖动把手高度（DIP），同时是右上角窗口控制所在条带。</summary>
  internal const double BandHeightDip = 36;
  private const double BandButtonWidthDip = 34;
  private const double BandButtonHeightDip = 28;

  private const string PinGlyph = "\uE718";
  private const string UnpinGlyph = "\uE77A";
  private const string MoreGlyph = "\uE10C";
  private const string ChromeMinimizeGlyph = "\uE921";
  private const string ChromeMaximizeGlyph = "\uE922";
  private const string ChromeRestoreGlyph = "\uE923";
  private const string ChromeCloseGlyph = "\uE8BB";

  private string imageUrl;
  /// <summary>当前实际注册到 WebView2 的图片过滤 URI；未注册为 null。
  /// 换装只移除真正注册过的旧 URI 并按需注册新 URI，重复换装不累积。</summary>
  private string? registeredImageUrl;
  private readonly Window window = new();
  private readonly OverlappedPresenter presenter = OverlappedPresenter.Create();
  private readonly Grid root = new();
  private readonly Grid band = new();
  private readonly WebView2 view = new();
  /// <summary>#238 编辑态覆盖层：独立授权 WebView，仅编辑期间存在（单槽）。</summary>
  private WebView2? editorView;
  private VibeOCR.App.Web.WebWorkbenchHost? editorHost;
  private SizeInt32? beforeEditSize;
  private bool editing;
  private Guid editingSessionId;
  private Func<Task>? editorSnapshotAcknowledged;
  /// <summary>当前编辑代际凭证：窗口是否正以指定会话编辑（终态绑定旧代）。</summary>
  internal bool IsEditingSession(Guid session) => editing && editingSessionId == session;
  private bool closingAfterEditDecision;
  private bool closeDialogShowing;
  private ContentDialog? activeEditDialog;

  /// <summary>#238 折叠：收起为只剩顶部把手条；展开恢复折叠前客户区。</summary>
  private bool collapsed;
  private Windows.Graphics.SizeInt32? expandedClientSize;
  /// <summary>#238 穿透：点击穿过钉图；临时全局快捷键或管理入口恢复。</summary>
  private bool passThrough;
  private const long WsExTransparent = 0x00000020;
  private readonly TextBlock status = new()
  {
    FontSize = 12,
    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
    TextWrapping = TextWrapping.Wrap,
  };
  private readonly Border statusChip = new()
  {
    HorizontalAlignment = HorizontalAlignment.Left,
    VerticalAlignment = VerticalAlignment.Bottom,
    Margin = new Thickness(4),
    Padding = new Thickness(8, 4, 8, 4),
    CornerRadius = new CornerRadius(6),
    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(178, 32, 32, 32)),
    Visibility = Visibility.Collapsed,
    IsHitTestVisible = false,
    MaxWidth = 420,
  };
  /// <summary>左上角“更多”Flyout：原生开关/焦点/轻量关闭，不自建悬停。</summary>
  // 窄截图也要能完整显示操作菜单，不能让按钮被钉图客户区裁掉。
  private readonly Flyout actionsFlyout = new()
  {
    Placement = FlyoutPlacementMode.Bottom,
    ShouldConstrainToRootBounds = false,
  };
  private readonly Button copySelectionButton;
  private readonly Button pinSelectionButton;
  private Windows.Foundation.IAsyncOperation<string>? pendingSelection;
  private readonly WindowMessageService messages;
  private readonly GlobalHotkeyService hotkeys;
  private IDisposable? restoreShortcut;
  private const int RestoreHotkeyId = 1;
  private bool fitToWindow;
  private readonly TextBlock shortcutHint = new()
  {
    HorizontalAlignment = HorizontalAlignment.Center,
    VerticalAlignment = VerticalAlignment.Bottom,
    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
    IsHitTestVisible = false,
  };
  private readonly Button zoomInButton;
  private readonly Button topmostButton;
  private readonly Button originalSizeButton;
  private readonly Button minimizeButton;
  private readonly Button maximizeButton;
  private readonly Button closeButton;
  private readonly Button moreButton;
  private Button? editButton;
  private readonly FontIcon topmostIcon = new() { Glyph = UnpinGlyph, FontSize = 14 };
  private readonly FontIcon maximizeIcon = new() { Glyph = ChromeMaximizeGlyph, FontSize = 14 };
  private readonly Slider opacitySlider;
  /// <summary>导航后把 stage 宽固定为图片像素/devicePixelRatio，保持 1:1。</summary>
  private string stageScaleScript;
  private WorkbenchAnnotationFile image;
  private readonly IAnnotatedImagePlatform platform;
  private readonly Func<Task<RecognitionTextLayerState?>> prepareText;
  private IReadOnlyList<WorkbenchExclusionBox> excludeBoxes = [];
  private readonly Func<string?> currentServiceInstance;
  private readonly List<IRandomAccessStream> responseStreams = [];
  private Guid sessionId;
  private long revision;
  private int imageWidth;
  private int imageHeight;
  /// <summary>apply/重开后的 owned 存储路径；非空时显示源为该文件且关闭不删除。</summary>
  private string? ownedImagePath;
  private RecognitionTextLayerState? layer;
  /// <summary>#238 钉图身份：编辑槽/快照目录/编组的稳定键。</summary>
  internal Guid PinId { get; }
  internal nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(window);
  internal event Func<PinnedImageWindow, Guid, Task>? SnapshotConfirmed;

  /// <summary>成功提交对应的文档已失效，协调器可在本次换装后免回执收尾。</summary>
  internal event Action<PinnedImageWindow, Guid>? SnapshotReceiptLost;

  /// <summary>按冻结的归一化排除矩形丢弃正面积相交行；无层/无矩形原样返回。</summary>
  private static RecognitionTextLayerState? FilterExcludedLines(
    RecognitionTextLayerState? layer, IReadOnlyList<WorkbenchExclusionBox> boxes)
  {
    if (layer is null || boxes.Count == 0 || layer.Lines is not { Count: > 0 }) return layer;
    List<RecognitionTextLayerLine> kept = [];
    foreach (RecognitionTextLayerLine line in layer.Lines)
    {
      bool intersects = boxes.Any(box =>
        WorkbenchExclusionBox.LineIntersectsBox(line, box));
      if (!intersects) kept.Add(line);
    }
    return kept.Count == layer.Lines.Count ? layer : layer with { Lines = kept };
  }

  /// <summary>
  /// 原大小客户区换算：WebView2 的 CSS 像素随显示器 DPI 栅格化，客户区物理
  /// 尺寸等于图片像素尺寸时图片按 1:1 显示；图片超出可用工作区时窗口钳制到
  /// 工作区，图片内容仍保持 1:1（可滚动查看）。
  /// </summary>
  internal static (int Width, int Height) ComputeOriginalClientSize(
    int imageWidth, int imageHeight, int maxWidth, int maxHeight) =>
    (Math.Clamp(imageWidth, 1, Math.Max(1, maxWidth)),
      Math.Clamp(imageHeight, 1, Math.Max(1, maxHeight)));

  /// <summary>钉图缩放范围：与既有 缩小/放大 步进一致。</summary>
  internal static double ClampZoom(double zoom) => Math.Clamp(zoom, 0.25, 4);

  private bool loaded;
  private bool documentReady;
  private bool disposed;
  private bool exitFrozen;
  private bool previousHitTestVisible;
  private bool previousWindowEnabled;
  internal void SetExitFrozen(bool frozen)
  {
    if (disposed || exitFrozen == frozen) return;
    if (frozen) { previousHitTestVisible = root.IsHitTestVisible; previousWindowEnabled = IsWindowEnabled(Handle); }
    exitFrozen = frozen;
    SyncSelectionButtons();
    root.IsHitTestVisible = frozen ? false : previousHitTestVisible;
    EnableWindow(Handle, frozen ? false : previousWindowEnabled);
    dragOrigin = null;
  }
  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool IsWindowEnabled(nint window);
  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool EnableWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool enabled);
  private CoreWebView2? core;
  private ulong activeNavigation;
  private string navigationState = "not_started";
  private string? documentUri;
  private double zoom = 1;
  private long textGeneration;
  private bool oldSnapshot;
  private uint appliedStageDpi;
  private Windows.Foundation.Point? dragOrigin;

  public event Action<PinnedImageWindow>? Closed;
  /// <summary>#238 请求进入钉图编辑（单槽仲裁由 MainWindow 协调器负责）。</summary>
  internal event Func<PinnedImageWindow, Task>? EditRequested;
  /// <summary>#238 请求放弃编辑并退出（宿主关闭 pinEdit 会话后回调 ExitEditMode）。</summary>
  internal event Func<PinnedImageWindow, Task>? ExitEditRequested;

  internal string SmokeImagePath => CurrentImagePath;
  internal string SmokeNavigationState => $"loaded={loaded}; lines={layer?.Lines?.Count}; {navigationState}";
  internal bool SmokeDisposed => disposed;
  internal bool SmokeDocumentReady => documentReady;
  internal bool SmokeAlwaysOnTop => presenter.IsAlwaysOnTop;
  internal double SmokeZoom => zoom;
  internal bool SmokeIsMaximized => IsZoomed(WinRT.Interop.WindowNative.GetWindowHandle(window));
  internal bool SmokeIsMinimized => IsIconic(WinRT.Interop.WindowNative.GetWindowHandle(window));
  internal (int Width, int Height) SmokeImageSize => (imageWidth, imageHeight);
  internal SizeInt32 SmokeClientSize
  {
    get
    {
      if (!GetClientRect(WinRT.Interop.WindowNative.GetWindowHandle(window), out RectL rect) ||
          rect.Right <= rect.Left || rect.Bottom <= rect.Top)
        throw new InvalidOperationException("Pin client bounds are unavailable.");
      return new SizeInt32(rect.Right - rect.Left, rect.Bottom - rect.Top);
    }
  }
  internal SizeInt32 SmokeExpectedOriginalClientSize
  {
    get
    {
      (int width, int height) = ComputeOriginalClientSize(
        imageWidth, imageHeight, AvailableClientWidth(), AvailableClientHeight());
      return new SizeInt32(width, height);
    }
  }
  internal byte SmokeNativeAlpha
  {
    get
    {
      if (!GetLayeredWindowAttributes(
        WinRT.Interop.WindowNative.GetWindowHandle(window), out _, out byte alpha, out _))
        throw new Win32Exception(Marshal.GetLastWin32Error());
      return alpha;
    }
  }
  internal PointInt32 SmokePosition => window.AppWindow.Position;
  internal bool SmokeMouseInputReleased => dragOrigin is null && band.PointerCaptures is not { Count: > 0 } &&
    (GetAsyncKeyState(1) & 0x8000) == 0;
  internal string SmokeMouseInputState
  {
    get
    {
      nint handle = Handle;
      bool hasBounds = GetWindowRect(handle, out RectL bounds);
      PointInt32 position = SmokePosition;
      return $"pin={PinId}, handle=0x{(long)handle:X}, position=({position.X},{position.Y}), " +
        $"nativeBounds={hasBounds}:({bounds.Left},{bounds.Top},{bounds.Right},{bounds.Bottom}), " +
        $"origin={dragOrigin}, captures={band.PointerCaptures?.Count ?? 0}, leftDown={(GetAsyncKeyState(1) & 0x8000) != 0}";
    }
  }
  internal Guid SessionId => sessionId;
  internal long Revision => revision;
  internal bool Editing => editing;
  internal bool Disposed => disposed;
  internal string CurrentImagePath => ownedImagePath ?? image.Path;
  internal IReadOnlyList<WorkbenchExclusionBox> CurrentExcludeBoxes => excludeBoxes;
  internal Func<Task>? SmokeSnapshotDisplayStep { get; set; }
  internal Action? SmokeEditorSetupStep { get; set; }
  internal bool SmokeHasEditorOverlay => editorView is not null || editorHost is not null;
  internal string SmokeStatus => status.Text;
  internal double SmokeMoreButtonOpacity => moreButton.Opacity;
  internal bool SmokeActionsFlyoutOpen => actionsFlyout.IsOpen;
  private TaskCompletionSource? smokeActionsClosed;
  internal bool SmokeEditDecisionPending => closeDialogShowing;
  /// <summary>smoke：对当前编辑宿主注入 renderer 失败，覆盖空闲与保存交错。</summary>
  internal void SmokeResetEditorDocument() =>
    editorHost?.HandleRendererFailure("smoke-injected-renderer-failure");
  internal async Task SmokeResetIdleEditorAsync()
  {
    var host = editorHost ?? throw new InvalidOperationException("No editor host.");
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void Observe(string state) { if (state == "bridge-ready") ready.TrySetResult(); }
    host.StateChanged += Observe;
    try
    {
      SmokeResetEditorDocument();
      await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
    finally { host.StateChanged -= Observe; }
  }
  internal void SmokeDelaySnapshotReceipt(Func<Task> delay) =>
    (editorHost ?? throw new InvalidOperationException("No editor host.")).SmokeBeforePinSnapshotReceipt = delay;
  internal Func<Task> SmokeCaptureSnapshotConfirmation() => editorSnapshotAcknowledged ??
    throw new InvalidOperationException("No editor acknowledgement is registered.");

  /// <summary>smoke 注入：下一次 ShowAsync 抛瞬时启动失败（一次性，消费即清）。</summary>
  internal static bool SmokeFailNextShow;
  /// <summary>初始化失败关闭 ≠ 用户关闭：Closed 处置保留恢复快照供下次重试。</summary>
  internal bool RetainSnapshotOnClose { get; set; }
  /// <summary>smoke 观察：真实 Add/RemoveWebResourceRequestedFilter 调用记录
  /// （实例序号, Uri, added）；仅 SmokeFilterRecording 时记录，生产为 false
  /// 不参与逻辑。过滤器按 WebView2 实例独立，配对断言按实例分组。</summary>
  internal static readonly List<(int Instance, string Uri, bool Added)> SmokeFilterEvents = [];
  internal static bool SmokeFilterRecording;
  private static int smokeFilterInstanceCounter;
  private readonly int smokeFilterInstance = ++smokeFilterInstanceCounter;
  private void RecordFilterEvent(string uri, bool added)
  {
    if (SmokeFilterRecording) SmokeFilterEvents.Add((smokeFilterInstance, uri, added));
  }

  internal bool SmokeInvokeEditDecision(string text)
  {
    static Button? Find(DependencyObject parent, string label)
    {
      if (parent is Button button && button.Content as string == label) return button;
      for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        if (Find(VisualTreeHelper.GetChild(parent, i), label) is { } found) return found;
      return null;
    }
    if (activeEditDialog is not { } dialog || Find(dialog, text) is not { } action) return false;
    new ButtonAutomationPeer(action).Invoke();
    return true;
  }

  internal async Task<string> SmokeEditorEvaluateAsync(string script) =>
    editorView is { } editor ? await editor.ExecuteScriptAsync(script) : "null";

  internal async Task<string> SmokeEvaluateAsync(string script) =>
    await view.ExecuteScriptAsync(script);
  internal async Task<string> SmokeDispatchMouseAsync(string type, double x, double y, int buttons) =>
    await view.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
      JsonSerializer.Serialize(new { type, x, y, button = "left", buttons, clickCount = 1 }));
  internal void SmokeInvokeCopySelection() =>
    new ButtonAutomationPeer(copySelectionButton).Invoke();
  internal void SmokeInvokePinSelection() => new ButtonAutomationPeer(pinSelectionButton).Invoke();
  internal bool SmokePinSelectionEnabled => pinSelectionButton.IsEnabled;
  /// <summary>smoke 注入：选区已读回、尚未校验/建窗之间的挂起点（一次性）。</summary>
  internal Func<Task>? SmokeSelectionReadStep { get; set; }
  // 在拖选前完成激活，之后再用激活点击会清除 WebView2 选区。
  internal async Task SmokeActivateForSelectionAsync()
  {
    bool wasForeground = GetForegroundWindow() == Handle;
    await App.ActivateAndWaitForegroundAsync(window, Handle);
    if (GetForegroundWindow() != Handle) throw new InvalidOperationException("The selection pin lost foreground.");
    CaptureUiSmokeTrace.Stage($"pins.selection-foreground ready=true, alreadyActive={wasForeground}");
  }

  internal async Task SmokeClickMoreAsync()
  {
    var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void OnOpened(object? sender, object args) => opened.TrySetResult();
    actionsFlyout.Opened += OnOpened;
    try
    {
      await SmokeClickSelectionActionAsync(moreButton);
      await opened.Task.WaitAsync(TimeSpan.FromSeconds(2));
      if (!actionsFlyout.IsOpen || moreButton.Opacity != 1)
        throw new InvalidOperationException("More click did not leave the actions menu visible.");
      WatchSmokeActionsClosed();
    }
    finally { actionsFlyout.Opened -= OnOpened; }
  }

  internal Task SmokeClickPinSelectionAsync() => SmokeClickSelectionActionAsync(pinSelectionButton);

  // 窄钉图的菜单可超出窗口。先核对弹层命中与屏幕边界，再在按下前复核 HWND 和光标。
  private async Task SmokeClickSelectionActionAsync(Button button)
  {
    bool inFlyout = button == pinSelectionButton;
    string action = inFlyout ? "pin" : "more";
    root.UpdateLayout();
    var dip = button.TransformToVisual(root).TransformBounds(
      new Windows.Foundation.Rect(0, 0, button.ActualWidth, button.ActualHeight));
    var center = new Windows.Foundation.Point(dip.X + dip.Width / 2, dip.Y + dip.Height / 2);
    double scale = GetDpiForWindow(Handle) / 96.0;
    PointL origin = new();
    if (!ClientToScreen(Handle, ref origin)) throw new Win32Exception(Marshal.GetLastWin32Error());
    var target = new PointL
    {
      X = origin.X + (int)Math.Round(center.X * scale),
      Y = origin.Y + (int)Math.Round(center.Y * scale),
    };
    RectInt32 work = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
    bool onScreen = dip.Width > 0 && dip.Height > 0 && scale > 0 &&
      origin.X + dip.X * scale >= work.X - 1 && origin.Y + dip.Y * scale >= work.Y - 1 &&
      origin.X + (dip.X + dip.Width) * scale <= work.X + work.Width + 1 &&
      origin.Y + (dip.Y + dip.Height) * scale <= work.Y + work.Height + 1;
    nint hitRoot = GetAncestor(WindowFromPoint(target), GaRoot);
    _ = GetWindowThreadProcessId(hitRoot, out uint owner);
    bool Ready() => GetForegroundWindow() == Handle && actionsFlyout.IsOpen == inFlyout &&
      button.IsEnabled && App.HeldSmokeInput().Length == 0;
    if (!onScreen || hitRoot == 0 || owner != Environment.ProcessId || (!inFlyout && hitRoot != Handle) || !Ready())
      throw new InvalidOperationException($"Selection action {action} is not hittable: dip={dip}, " +
        $"point=({target.X},{target.Y}), onScreen={onScreen}, ownWindow={owner == Environment.ProcessId}.");
    if (!GetCursorPos(out PointL original)) throw new Win32Exception(Marshal.GetLastWin32Error());
    // 窗口外的弹层有独立的命中树。光标可能已经在中心，先从按钮内另一点移入。
    int pointerX = target.X - (int)(dip.Width * scale / 4);
    bool clicked = false;
    void OnClicked(object sender, RoutedEventArgs args) => clicked = true;
    button.Click += OnClicked;
    try
    {
      App.SmokeMovePointer(hitRoot, pointerX, target.Y);
      // 用两次独立的鼠标移动模拟滑向按钮中心。同一帧提交两次时，弹层可能收不到移入。
      await Task.Delay(60);
      if (!Ready() || !GetCursorPos(out PointL here) || here.X != pointerX || here.Y != target.Y ||
          GetAncestor(WindowFromPoint(here), GaRoot) != hitRoot)
        throw new InvalidOperationException($"Selection action {action} lost its hover target.");
      pointerX = target.X;
      App.SmokeMovePointer(hitRoot, pointerX, target.Y);
      for (int i = 0; i < 40 && !button.IsPointerOver; i++) await Task.Delay(25);
      if (!Ready() || !button.IsPointerOver ||
          !GetCursorPos(out PointL actual) || actual.X != target.X || actual.Y != target.Y ||
          GetAncestor(WindowFromPoint(actual), GaRoot) != hitRoot)
        throw new InvalidOperationException($"Pointer did not reach selection action {action}: " +
          $"over={button.IsPointerOver}, enabled={button.IsEnabled}, " +
          $"open={actionsFlyout.IsOpen}, foreground={GetForegroundWindow() == Handle}.");
      try { MouseEvent(MouseEventFLeftDown, 0, 0, 0, 0); }
      finally { MouseEvent(MouseEventFLeftUp, 0, 0, 0, 0); }
      for (int i = 0; i < 40 && !clicked; i++) await Task.Delay(25);
      if (!clicked) throw new InvalidOperationException($"Selection action {action} did not receive the click.");
      CaptureUiSmokeTrace.Stage($"pins.selection-mouse-{action} clicked=true, scale={scale}");
    }
    finally
    {
      button.Click -= OnClicked;
      if (GetCursorPos(out PointL current) && current.Y == target.Y && current.X == pointerX &&
          App.HeldSmokeInput().Length == 0)
        SetCursorPos(original.X, original.Y);
    }
  }

  [DllImport("user32.dll")]
  private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

  /// <summary>smoke 观察：选区钉图流程完成次数（含迟到丢弃）。</summary>
  internal int SmokeSelectionPinFinished { get; private set; }
  internal string SmokeRestoreHint => shortcutHint.Text;
  internal string SmokeTopmostLabel => AutomationProperties.GetName(topmostButton);
  internal void SmokeInvokeZoomIn() => new ButtonAutomationPeer(zoomInButton).Invoke();
  internal void SmokeSetOpacity(double value)
  {
    var peer = new SliderAutomationPeer(opacitySlider);
    ((IRangeValueProvider)peer.GetPattern(PatternInterface.RangeValue)).SetValue(value);
  }
  internal void SmokeInvokeToggleTopmost() => new ButtonAutomationPeer(topmostButton).Invoke();
  internal void SmokeInvokeOriginalSize() => new ButtonAutomationPeer(originalSizeButton).Invoke();
  internal void SmokeInvokeMinimize() => new ButtonAutomationPeer(minimizeButton).Invoke();
  internal void SmokeInvokeMaximize() => new ButtonAutomationPeer(maximizeButton).Invoke();
  private void WatchSmokeActionsClosed()
  {
    if (smokeActionsClosed is { Task.IsCompleted: false })
      throw new InvalidOperationException("Previous pinned actions menu has not closed.");
    smokeActionsClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    actionsFlyout.Closed += OnSmokeActionsClosed;
  }
  internal void SmokeRevealActions()
  {
    WatchSmokeActionsClosed();
    try { actionsFlyout.ShowAt(moreButton); }
    catch
    {
      actionsFlyout.Closed -= OnSmokeActionsClosed;
      smokeActionsClosed = null;
      throw;
    }
  }
  private void OnSmokeActionsClosed(object? sender, object args)
  {
    actionsFlyout.Closed -= OnSmokeActionsClosed;
    smokeActionsClosed?.TrySetResult();
  }
  internal async Task SmokeDismissActionsAsync()
  {
    if (smokeActionsClosed is not { } closed || closed.Task.IsCompleted) return;
    // IsOpen becomes false before Closed; reopening during that gap is ignored.
    try
    {
      actionsFlyout.Hide();
      await closed.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }
    finally { actionsFlyout.Closed -= OnSmokeActionsClosed; }
  }
  /// <summary>模拟任务栏还原：最小化后由系统还原路径回到正常状态。</summary>
  internal void SmokeRestoreFromMinimized() => presenter.Restore();
  internal Action SmokeObserveDoubleTap(Action observed)
  {
    DoubleTappedEventHandler handler = (_, _) => observed();
    band.DoubleTapped += handler;
    return () => band.DoubleTapped -= handler;
  }
  private static void SmokePositionMouseForPress(nint handle, PointL target)
  {
    if (!SetCursorPos(target.X, target.Y) || !GetCursorPos(out PointL current))
      throw new Win32Exception(Marshal.GetLastWin32Error());
    nint hitRoot = GetAncestor(WindowFromPoint(current), GaRoot);
    if (current.X != target.X || current.Y != target.Y || hitRoot != handle)
      throw new InvalidOperationException($"Pin mouse position changed before the press: " +
        $"target=({target.X},{target.Y}), actual=({current.X},{current.Y}), " +
        $"handle=0x{(long)handle:X}, hitRoot=0x{(long)hitRoot:X}.");
  }
  private async Task<int> SmokePrepareMouseActionAsync(PointL actionPoint, nint foregroundSibling = 0)
  {
    nint handle = Handle;
    int readyAttempts = 40;
    bool LeftDown() => (GetAsyncKeyState(1) & 0x8000) != 0;
    while ((dragOrigin is not null || LeftDown()) && readyAttempts > 0)
    {
      readyAttempts--;
      await Task.Delay(25);
    }
    if (dragOrigin is not null || LeftDown())
      throw new InvalidOperationException("Previous pin mouse input has not released.");
    if (foregroundSibling != 0)
    {
      if (foregroundSibling == handle || GetForegroundWindow() != foregroundSibling)
        throw new InvalidOperationException("Pin activation branch requires its inactive target and foreground sibling.");
    }
    else if (GetForegroundWindow() == handle) return readyAttempts;

    root.UpdateLayout();
    var dip = band.TransformToVisual(root).TransformBounds(new Windows.Foundation.Rect(0, 0, band.ActualWidth, band.ActualHeight));
    uint dpi = GetDpiForWindow(handle);
    if (dpi == 0 || dip.Width <= 0 || dip.Height <= 0)
      throw new InvalidOperationException("Pin activation band has no physical layout.");
    PointL origin = new();
    if (!ClientToScreen(handle, ref origin) || !GetWindowRect(handle, out RectL before))
      throw new Win32Exception(Marshal.GetLastWin32Error());
    bool wasMaximized = IsZoomed(handle);
    var activationDip = new Windows.Foundation.Point(dip.X + dip.Width * 0.75, dip.Y + dip.Height / 2);
    DependencyObject? hit = VisualTreeHelper.FindElementsInHostCoordinates(activationDip, root).FirstOrDefault();
    while (hit != band)
    {
      if (hit is null or ButtonBase or Slider or ScrollBar or TextBox)
        throw new InvalidOperationException("Pin activation point is not its empty band.");
      hit = VisualTreeHelper.GetParent(hit);
    }
    var activationPoint = new PointL
    {
      X = origin.X + (int)Math.Round(activationDip.X * dpi / 96.0),
      Y = origin.Y + (int)Math.Round(activationDip.Y * dpi / 96.0),
    };
    int doubleWidth = GetSystemMetricsForDpi(SmCxDoubleClick, dpi);
    int doubleHeight = GetSystemMetricsForDpi(SmCyDoubleClick, dpi);
    if (doubleWidth <= 0 || doubleHeight <= 0 ||
        (Math.Abs(activationPoint.X - actionPoint.X) <= doubleWidth && Math.Abs(activationPoint.Y - actionPoint.Y) <= doubleHeight))
      throw new InvalidOperationException("Pin activation and action points overlap the double-click area.");
    nint hitRoot = GetAncestor(WindowFromPoint(activationPoint), GaRoot);
    if (hitRoot != handle)
      throw new InvalidOperationException($"Pin activation point is covered: handle=0x{(long)handle:X}, hitRoot=0x{(long)hitRoot:X}.");

    bool doubleTapped = false, activationReleased = false;
    DoubleTappedEventHandler tapped = (_, _) => doubleTapped = true;
    PointerEventHandler released = (_, args) =>
    {
      var point = args.GetCurrentPoint(root);
      if (!point.Properties.IsLeftButtonPressed &&
          Math.Abs(origin.X + point.Position.X * dpi / 96.0 - activationPoint.X) <= 1 &&
          Math.Abs(origin.Y + point.Position.Y * dpi / 96.0 - activationPoint.Y) <= 1)
        activationReleased = true;
    };
    root.AddHandler(UIElement.PointerReleasedEvent, released, true);
    band.DoubleTapped += tapped;
    try
    {
      // The first click can only activate WinUI; keep it separate from the action.
      bool down = false;
      try
      {
        SmokePositionMouseForPress(handle, activationPoint);
        MouseEvent(MouseEventFLeftDown, 0, 0, 0, 0);
        down = true;
        // Keep the press held until the band consumes it, before injecting release.
        while ((GetForegroundWindow() != handle || dragOrigin is null || !LeftDown()) && readyAttempts > 0)
        {
          readyAttempts--;
          await Task.Delay(25);
        }
        if (GetForegroundWindow() != handle || dragOrigin is null || !LeftDown())
          throw new InvalidOperationException("Pin activation press was not acknowledged by its band.");
      }
      finally { if (down) MouseEvent(MouseEventFLeftUp, 0, 0, 0, 0); }
      while ((!activationReleased || GetForegroundWindow() != handle || dragOrigin is not null || LeftDown()) && readyAttempts > 0)
      {
        readyAttempts--;
        await Task.Delay(25);
      }
      if (!activationReleased || GetForegroundWindow() != handle || dragOrigin is not null || LeftDown())
        throw new InvalidOperationException($"Pin activation release did not arrive: released={activationReleased}, " +
          $"target=0x{(long)handle:X}, fg=0x{(long)GetForegroundWindow():X}, origin={dragOrigin}, leftDown={LeftDown()}.");
      if (!GetWindowRect(handle, out RectL after)) throw new Win32Exception(Marshal.GetLastWin32Error());
      if (doubleTapped || before.Left != after.Left || before.Top != after.Top || before.Right != after.Right || before.Bottom != after.Bottom ||
          IsZoomed(handle) != wasMaximized || GetDpiForWindow(handle) != dpi)
        throw new InvalidOperationException("Pin activation click changed geometry or maximized state.");
      CaptureUiSmokeTrace.Stage($"pins.mouse-activation-ready: handle=0x{(long)handle:X}, activation=({activationPoint.X},{activationPoint.Y}), " +
        $"action=({actionPoint.X},{actionPoint.Y}), unchanged=True, doubleTapped=False, pollsLeft={readyAttempts}");
      return readyAttempts;
    }
    finally
    {
      root.RemoveHandler(UIElement.PointerReleasedEvent, released);
      band.DoubleTapped -= tapped;
    }
  }
  internal async Task SmokeDragTitleBarAsync(int dx, int dy, PinnedImageWindow? foregroundSibling = null)
  {
    // Use the laid-out band: estimating from the outer frame can hit a button.
    // PointerPressed must capture the live cursor before the mouse moves.
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
    if (foregroundSibling is null) window.Activate();
    if (!GetWindowRect(handle, out RectL bounds))
      throw new Win32Exception(Marshal.GetLastWin32Error());
    uint dpi = GetDpiForWindow(handle);
    if (dpi == 0) throw new InvalidOperationException("Pin DPI is unavailable.");
    root.UpdateLayout();
    Windows.Foundation.Rect bandDip = band.TransformToVisual(root).TransformBounds(
      new Windows.Foundation.Rect(0, 0, band.ActualWidth, band.ActualHeight));
    if (bandDip.Width <= 0 || bandDip.Height <= 0)
      throw new InvalidOperationException("Pin drag band has no layout.");
    PointL clientOrigin = new();
    if (!ClientToScreen(handle, ref clientOrigin))
      throw new Win32Exception(Marshal.GetLastWin32Error());
    var dragPoint = new Windows.Foundation.Point(bandDip.X + bandDip.Width / 2, bandDip.Y + bandDip.Height / 2);
    DependencyObject? hit = VisualTreeHelper.FindElementsInHostCoordinates(dragPoint, root).FirstOrDefault();
    while (hit != band)
    {
      if (hit is null or ButtonBase or Slider or ScrollBar or TextBox)
        throw new InvalidOperationException($"Pin band center {dragPoint} hits {hit?.GetType().Name} instead of its drag surface.");
      hit = VisualTreeHelper.GetParent(hit);
    }
    int x = clientOrigin.X + (int)Math.Round(dragPoint.X * dpi / 96.0);
    int y = clientOrigin.Y + (int)Math.Round(dragPoint.Y * dpi / 96.0);
    int readyAttempts = await SmokePrepareMouseActionAsync(new PointL { X = x, Y = y }, foregroundSibling?.Handle ?? 0);
    string geometry = $"handle=0x{(long)handle:X}, rect=({bounds.Left},{bounds.Top}," +
      $"{bounds.Right},{bounds.Bottom}), band={bandDip}, dpi={dpi}, point=({x},{y})";
    nint hitRoot = GetAncestor(WindowFromPoint(new PointL { X = x, Y = y }), GaRoot);
    if (hitRoot != handle)
      throw new InvalidOperationException($"Pin drag point is not its band: " +
        $"{geometry}, hitRoot=0x{(long)hitRoot:X}.");
    SmokePositionMouseForPress(handle, new PointL { X = x, Y = y });
    bool down = false;
    try
    {
      MouseEvent(MouseEventFLeftDown, 0, 0, 0, 0);
      down = true;
      while ((GetForegroundWindow() != handle || dragOrigin is null) && readyAttempts > 0)
      {
        readyAttempts--;
        await Task.Delay(25);
      }
      if (GetForegroundWindow() != handle || dragOrigin is null)
        throw new InvalidOperationException($"Pin press did not activate its band: " +
          $"{geometry}, fg=0x{(long)GetForegroundWindow():X}, dragOrigin={dragOrigin}.");
      if (!SetCursorPos(x + dx, y + dy))
        throw new Win32Exception(Marshal.GetLastWin32Error());
      // 等到窗口到达精确目标位移再松开鼠标：移动循环按 光标-按下点 增量
      // 推进窗口，光标停在目标后消息排空即收敛到 (dx,dy)。刚出现 1px 移动
      // 就 mouse-up 会把剩余位移截断（或读到滞后帧），实测出现 (37,26)/
      // (40,37) 这类偏差；按目标位置轮询消除该竞态。
      for (int attempt = 0; ; attempt++)
      {
        if (!GetWindowRect(handle, out RectL moved))
          throw new Win32Exception(Marshal.GetLastWin32Error());
        if (moved.Left == bounds.Left + dx && moved.Top == bounds.Top + dy) break;
        if (attempt >= 200)
          throw new InvalidOperationException($"Pin did not reach the exact drag delta: {geometry}, " +
            $"cursor=({x + dx},{y + dy}), now=({moved.Left},{moved.Top}), " +
            $"expected=({bounds.Left + dx},{bounds.Top + dy}).");
        await Task.Delay(25);
      }
    }
    finally
    {
      if (down) MouseEvent(MouseEventFLeftUp, 0, 0, 0, 0);
    }
    // The next window must not move the cursor while this band still owns capture.
    while (!SmokeMouseInputReleased && readyAttempts > 0)
    {
      readyAttempts--;
      await Task.Delay(25);
    }
    if (!SmokeMouseInputReleased)
      throw new InvalidOperationException($"Pin drag release was not acknowledged: {SmokeMouseInputState}.");
  }
  /// <summary>真实鼠标点击右上角关闭按钮：验证悬浮控件在 WebView2 之上可交互。</summary>
  internal async Task SmokeMouseClickCloseButtonAsync()
  {
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
    // A restored sibling can cover this pin even when both are topmost.
    window.Activate();
    root.UpdateLayout();
    Windows.Foundation.Rect dip = closeButton.TransformToVisual(root).TransformBounds(
      new Windows.Foundation.Rect(0, 0, closeButton.ActualWidth, closeButton.ActualHeight));
    uint dpi = GetDpiForWindow(handle);
    if (dpi == 0) throw new InvalidOperationException("Pin DPI is unavailable.");
    PointL origin = new();
    if (!ClientToScreen(handle, ref origin))
      throw new Win32Exception(Marshal.GetLastWin32Error());
    int x = origin.X + (int)Math.Round((dip.X + dip.Width / 2) * dpi / 96.0);
    int y = origin.Y + (int)Math.Round((dip.Y + dip.Height / 2) * dpi / 96.0);
    _ = await SmokePrepareMouseActionAsync(new PointL { X = x, Y = y });
    string geometry = $"handle=0x{(long)handle:X}, button=({dip.X:F1},{dip.Y:F1}," +
      $"{dip.Width:F1}x{dip.Height:F1}), dpi={dpi}, point=({x},{y})";
    nint hitRoot = GetAncestor(WindowFromPoint(new PointL { X = x, Y = y }), GaRoot);
    if (hitRoot != handle)
      throw new InvalidOperationException($"Pin close button is not hittable: " +
        $"{geometry}, hitRoot=0x{(long)hitRoot:X}, fg=0x{(long)GetForegroundWindow():X}.");
    bool down = false;
    try
    {
      SmokePositionMouseForPress(handle, new PointL { X = x, Y = y });
      MouseEvent(MouseEventFLeftDown, 0, 0, 0, 0);
      down = true;
    }
    finally
    {
      if (down) MouseEvent(MouseEventFLeftUp, 0, 0, 0, 0);
    }
  }
  internal async Task SmokeCapturePreviewAsync(string path)
  {
    File.Create(path).Dispose();
    StorageFile file = await StorageFile.GetFileFromPathAsync(path);
    using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.ReadWrite);
    await view.CoreWebView2.CapturePreviewAsync(
      CoreWebView2CapturePreviewImageFormat.Png, stream);
    await stream.FlushAsync();
  }

  public PinnedImageWindow(
    WorkbenchAnnotationFile image,
    Guid sessionId,
    long revision,
    RecognitionTextLayerState? layer,
    IReadOnlyList<WorkbenchExclusionBox> excludeBoxes,
    Func<Task<RecognitionTextLayerState?>> prepareText,
    Func<string?> currentServiceInstance, Guid? pinId = null)
  {
    PinId = pinId ?? Guid.NewGuid();
    this.image = image;
    imageUrl = "https://pin.vibeocr/image" + Path.GetExtension(image.Path);
    this.sessionId = sessionId;
    this.revision = revision;
    // 冻结的排除矩形：钉图重取字（含会话失效后的冻结路径）返回的行
    // 也按同一正面积相交策略过滤，不因重新识别找回跨边界行。
    this.excludeBoxes = excludeBoxes;
    this.layer = FilterExcludedLines(layer, excludeBoxes);
    this.prepareText = prepareText;
    this.currentServiceInstance = currentServiceInstance;
    platform = new AnnotatedImagePlatform(
      () => WinRT.Interop.WindowNative.GetWindowHandle(window));
    imageWidth = image.Width;
    imageHeight = image.Height;
    stageScaleScript =
      "(()=>{const s=document.getElementById('stage');" +
      "if(s)s.style.width=(" + imageWidth.ToString(CultureInfo.InvariantCulture) +
      "/window.devicePixelRatio)+'px';})();";

    var bandButtons = BuildBand();
    topmostButton = bandButtons.Topmost;
    originalSizeButton = bandButtons.OriginalSize;
    minimizeButton = bandButtons.Minimize;
    maximizeButton = bandButtons.Maximize;
    closeButton = bandButtons.Close;
    moreButton = bandButtons.More;
    var actionButtons = BuildActionsFlyout();
    copySelectionButton = actionButtons.CopySelection;
    pinSelectionButton = actionButtons.PinSelection;
    SyncSelectionButtons();
    zoomInButton = actionButtons.ZoomIn;
    opacitySlider = actionButtons.Opacity;
    SyncMaximizeButton();
    statusChip.IsHitTestVisible = false;
    statusChip.Child = status;
    status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
      statusChip.Visibility = string.IsNullOrEmpty(status.Text)
        ? Visibility.Collapsed : Visibility.Visible);
    root.Children.Add(view);
    root.Children.Add(band);
    root.Children.Add(statusChip);
    var shortcutChip = new Border
    {
      HorizontalAlignment = HorizontalAlignment.Center,
      VerticalAlignment = VerticalAlignment.Bottom,
      Background = new SolidColorBrush(Microsoft.UI.Colors.Black),
      Child = new Viewbox { Child = shortcutHint, StretchDirection = StretchDirection.DownOnly },
      IsHitTestVisible = false,
      Visibility = Visibility.Collapsed,
    };
    shortcutHint.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
      shortcutChip.Visibility = string.IsNullOrEmpty(shortcutHint.Text) ? Visibility.Collapsed : Visibility.Visible);
    root.Children.Add(shortcutChip);
    window.Content = root;
    window.Title = "VibeOCR 钉图";
    presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
    presenter.IsAlwaysOnTop = true;
    presenter.IsResizable = true;
    window.AppWindow.SetPresenter(presenter);
    SyncTopmostButton();
    messages = new WindowMessageService(Handle);
    messages.MessageHandled += OnPinMessage;
    hotkeys = new GlobalHotkeyService(windowHandle: Handle);
    view.PointerEntered += (_, _) => _ = EnsureTextAsync();
    ApplyWindowOpacity(1);
    // 原大小开窗：客户区物理尺寸等于图片像素；位置固定锚点并钳制在工作区内。
    (int availableWidth, int availableHeight) = ComputeAvailableClientSize();
    (int clientWidth, int clientHeight) = ComputeOriginalClientSize(
      imageWidth, imageHeight, availableWidth, availableHeight);
    RectInt32 work = DisplayArea.GetFromWindowId(
      window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
    window.AppWindow.Move(new PointInt32(
      work.X + Math.Min(160, Math.Max(0, work.Width - clientWidth)),
      work.Y + Math.Min(160, Math.Max(0, work.Height - clientHeight))));
    ResizePhysicalClient(new SizeInt32(clientWidth, clientHeight));
    window.AppWindow.Changed += OnAppWindowChanged;
    window.AppWindow.Closing += OnPinWindowClosing;
    window.Closed += (_, _) => Dispose();
  }

  private async void OnPinWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
  {
    if (exitFrozen && !closingAfterEditDecision) { args.Cancel = true; return; }
    if (!editing || closingAfterEditDecision) return;
    args.Cancel = true;
    if (await PrepareEditExitAsync()) Close();
  }

  // Only the application exit coordinator may bypass the decision, after it drained saves.
  internal void ForceClose()
  {
    closingAfterEditDecision = true;
    if (!disposed) window.Close();
  }

  internal async Task<bool> SaveEditAsync()
  {
    bool saved = !editing || editorHost is { } host && await host.FlushPinSnapshotAsync(editingSessionId);
    if (!saved && !disposed) status.Text = "未保存，编辑现场已保留；请检查错误或先完成文字编辑后重试。";
    return saved;
  }

  internal async Task<bool> PrepareEditExitAsync()
  {
    if (!editing) return true;
    if (closeDialogShowing) return false;
    closeDialogShowing = true;
    try
    {
      Activate();
      var dialog = new ContentDialog
      {
        Title = "保存钉图编辑？",
        Content = editorHost?.PinSnapshotInFlight == true
          ? "保存已开始，将等待结果；失败会保留编辑现场。" : "保存成功后再退出；放弃将恢复上次静态内容。",
        PrimaryButtonText = "保存", SecondaryButtonText = "放弃更改", CloseButtonText = "取消",
        IsSecondaryButtonEnabled = editorHost?.PinSnapshotInFlight != true,
        DefaultButton = ContentDialogButton.Primary, XamlRoot = root.XamlRoot,
      };
      activeEditDialog = dialog;
      ContentDialogResult decision = await dialog.ShowAsync();
      if (decision == ContentDialogResult.None) return false;
      // An already accepted save owns its transaction until its successful web ack.
      if (decision == ContentDialogResult.Primary || editorHost?.PinSnapshotInFlight == true)
        return await SaveEditAsync();
      if (ExitEditRequested is { } exit) await exit(this);
      return !editing;
    }
    catch (Exception error)
    {
      AppLog.Error("Pin exit decision failed", error);
      status.Text = "未保存；编辑现场已保留，请重试。";
      return false;
    }
    finally { closeDialogShowing = false; activeEditDialog = null; }
  }

  internal Features.Pins.PinSnapshotStore.Recovery RecoveryState() => new(
    PinId, "Image", "", window.AppWindow.Position.X, window.AppWindow.Position.Y,
    window.AppWindow.Size.Width, window.AppWindow.Size.Height, collapsed, passThrough, grouped,
    expandedClientSize?.Width, expandedClientSize?.Height, excludeBoxes);

  internal void RestoreGeometry(Features.Pins.PinSnapshotStore.Recovery recovery)
  {
    if (exitFrozen) return;
    // 显示拓扑变更后保存的绝对坐标可能完全落在当前虚拟桌面外：约束到当前
    // 工作区并保留至少顶部可拖 band 可见，已有合法坐标（含负值/跨屏）不乱挪。
    nint restoreHandle = WinRT.Interop.WindowNative.GetWindowHandle(window);
    int bandPhysical = (int)Math.Ceiling(BandHeightDip * GetDpiForWindow(restoreHandle) / 96.0);
    window.AppWindow.MoveAndResize(Features.Pins.PinSnapshotStore.ConstrainRestoredGeometry(
      new RectInt32(recovery.X, recovery.Y, recovery.Width, recovery.Height),
      Features.Pins.PinSnapshotStore.CurrentWorkAreas(), bandPhysical, 16));
    SetGrouped(recovery.Grouped);
    SetCollapsed(recovery.Collapsed);
    if (recovery.Collapsed)
    {
      (int width, int height) = ComputeOriginalClientSize(
        imageWidth, imageHeight, AvailableClientWidth(), AvailableClientHeight());
      // Legacy collapsed records have no expanded size; use image geometry, never the narrow band.
      expandedClientSize = recovery.ExpandedClientWidth is > 0 and <= 32768 &&
        recovery.ExpandedClientHeight is > 0 and <= 32768
        ? new SizeInt32(recovery.ExpandedClientWidth.Value, recovery.ExpandedClientHeight.Value)
        : new SizeInt32(width, height);
    }
    SetPassThrough(recovery.PassThrough);
  }

  private (Button Topmost, Button OriginalSize, Button Minimize, Button Maximize, Button Close,
    Button More) BuildBand()
  {
    band.Height = BandHeightDip;
    band.VerticalAlignment = VerticalAlignment.Top;
    band.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(64, 32, 32, 32));
    band.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
    band.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
    Button more = AddBandButton(band,
      new FontIcon { Glyph = MoreGlyph, FontSize = 14 }, "更多", () =>
    {
      actionsFlyout.ShowAt(moreButton);
      return Task.CompletedTask;
    });
    Grid.SetColumn(more, 0);
    more.HorizontalAlignment = HorizontalAlignment.Left;
    more.VerticalAlignment = VerticalAlignment.Center;
    more.Margin = new Thickness(2, 0, 0, 0);
    bool pointerOverMore = false;
    void UpdateMoreOpacity() => more.Opacity = pointerOverMore ||
      more.FocusState != FocusState.Unfocused || actionsFlyout.IsOpen ? 1 : 0.35;
    more.PointerEntered += (_, _) => { pointerOverMore = true; UpdateMoreOpacity(); };
    more.PointerExited += (_, _) => { pointerOverMore = false; UpdateMoreOpacity(); };
    more.GotFocus += (_, _) => UpdateMoreOpacity();
    more.LostFocus += (_, _) => UpdateMoreOpacity();
    actionsFlyout.Opened += (_, _) => UpdateMoreOpacity();
    actionsFlyout.Closed += (_, _) => UpdateMoreOpacity();
    UpdateMoreOpacity();
    var buttons = new StackPanel
    {
      Orientation = Orientation.Horizontal,
      VerticalAlignment = VerticalAlignment.Center,
      Margin = new Thickness(0, 0, 2, 0),
      Spacing = 2,
    };
    // #238 钉图内编辑入口：静态时进入编辑槽，编辑时确认放弃退出。
    Button editState = AddBandButton(buttons,
      new TextBlock { Text = "编辑", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
      "编辑钉图", () =>
    {
      if (editing)
      {
        ConfirmDiscardEditAsync();
        return Task.CompletedTask;
      }
      if (EditRequested is { } request) return request(this);
      status.Text = "钉图编辑不可用";
      return Task.CompletedTask;
    });
    editButton = editState;
    Button topmost = AddBandButton(buttons, topmostIcon, "取消置顶", () =>
    {
      ToggleTopmost();
      return Task.CompletedTask;
    });
    Button originalSize = AddBandButton(buttons,
      new TextBlock { Text = "1:1", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
      "原大小", RestoreOriginalSizeAsync);
    Button minimize = AddBandButton(buttons,
      new FontIcon { Glyph = ChromeMinimizeGlyph, FontSize = 14 }, "最小化", () =>
    {
      presenter.Minimize();
      return Task.CompletedTask;
    });
    Button maximize = AddBandButton(buttons, maximizeIcon, "最大化", () =>
    {
      ToggleMaximize();
      return Task.CompletedTask;
    });
    Button close = AddBandButton(buttons,
      new FontIcon { Glyph = ChromeCloseGlyph, FontSize = 14 }, "关闭", () =>
    {
      return RequestCloseAsync();
    });
    // 小图窗口窄于五键时顶部条可横向滚动，不放大图片显示比例。
    var scroller = new ScrollViewer
    {
      Content = buttons,
      HorizontalContentAlignment = HorizontalAlignment.Right,
      HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
      HorizontalScrollMode = ScrollMode.Enabled,
      VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
      VerticalScrollMode = ScrollMode.Disabled,
      IsTabStop = false,
    };
    Grid.SetColumn(scroller, 1);
    band.Children.Add(scroller);
    band.DoubleTapped += (_, args) => { ToggleMaximize(); args.Handled = true; };
    band.PointerPressed += OnBandPointerPressed;
    band.PointerMoved += OnBandPointerMoved;
    band.PointerReleased += OnBandPointerReleased;
    band.PointerCaptureLost += OnBandPointerEnded;
    return (topmost, originalSize, minimize, maximize, close, more);
  }

  private long? preparingGeneration;

  internal async Task EnsureTextAsync()
  {
    if (disposed || exitFrozen || !loaded || layer is not null || preparingGeneration == textGeneration) return;
    long generation = textGeneration;
    preparingGeneration = generation;
    status.Text = "正在准备文字层";
    try
    {
      RecognitionTextLayerState? prepared = await prepareText();
      if (disposed || generation != textGeneration || layer is not null) return;
      if (prepared is not null) Update(prepared, detached: true);
      else status.Text = string.Empty; // 活动截图会话通过事件发布文字层。
    }
    catch (Exception error)
    {
      if (disposed || generation != textGeneration || layer is not null) return;
      if (error is not PinnedTextPreparationException and not OperationCanceledException)
        AppLog.Error("Pinned text preparation failed", error);
      status.Text = error is PinnedTextPreparationException known
        ? known.Message : "文字层未就绪，移入图片重试";
    }
    finally
    {
      if (preparingGeneration == generation) preparingGeneration = null;
    }
  }

  internal IReadOnlyList<string> SmokeLayerTexts => layer?.Lines?.Select(line => line.Text).ToArray() ?? [];

  private (Button CopySelection, Button PinSelection, Button ZoomIn, Slider Opacity)
    BuildActionsFlyout()
  {
    var panel = new StackPanel { Spacing = 4 };
    var primary = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
    Button copySelection = AddButton(primary, "复制所选", () => UseSelectionAsync(pin: false));
    Button pinSelection = AddButton(primary, "钉住所选", () => UseSelectionAsync(pin: true));
    AddButton(primary, "复制图片", async () =>
    {
      await platform.CopyImageAsync(CurrentImagePath, CancellationToken.None);
      status.Text = "已复制图片";
    });
    AddButton(primary, "保存", async () =>
    {
      status.Text = await platform.SaveImageAsync(CurrentImagePath, CancellationToken.None)
        ? "已保存图片" : "已取消保存";
    });
    var secondary = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
    AddButton(secondary, "缩小", () => ChangeZoomAsync(-0.1));
    Button zoomIn = AddButton(secondary, "放大", () => ChangeZoomAsync(0.1));
    Slider opacity = new() { Minimum = 0.2, Maximum = 1, Value = 1, Width = 96 };
    ToolTipService.SetToolTip(opacity, "透明度");
    opacity.ValueChanged += (_, args) => ApplyWindowOpacity(args.NewValue);
    secondary.Children.Add(opacity);
    panel.Children.Add(primary);
    panel.Children.Add(secondary);
    // #238 交互行：折叠/穿透/编组 + 始终可达的钉图管理入口（穿透恢复）。
    var tertiary = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
    collapseButton = AddButton(tertiary, "折叠", () =>
    {
      CollapseToggleRequested?.Invoke(this);
      return Task.CompletedTask;
    });
    passThroughButton = AddButton(tertiary, "穿透", () =>
    {
      PassThroughToggleRequested?.Invoke(this);
      return Task.CompletedTask;
    });
    groupButton = AddButton(tertiary, "编组", () =>
    {
      GroupToggleRequested?.Invoke(this);
      return Task.CompletedTask;
    });
    AddButton(tertiary, "钉图管理", () =>
    {
      PinManagerRequested?.Invoke();
      return Task.CompletedTask;
    });
    panel.Children.Add(tertiary);
    actionsFlyout.Content = panel;
    return (copySelection, pinSelection, zoomIn, opacity);
  }

  private Button? collapseButton;
  private Button? passThroughButton;
  private Button? groupButton;
  private bool grouped;

  internal bool Collapsed => collapsed;
  internal bool PassThrough => passThrough;
  internal bool Grouped => grouped;

  /// <summary>折叠/展开：收起为把手条高度；展开恢复折叠前客户区尺寸。</summary>
  internal void SetCollapsed(bool value)
  {
    if (disposed || exitFrozen || collapsed == value) return;
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
    if (value)
    {
      if (IsZoomed(handle)) presenter.Restore();
      if (!GetClientRect(handle, out RectL client)) return;
      expandedClientSize = new SizeInt32(client.Right - client.Left, client.Bottom - client.Top);
      uint dpi = GetDpiForWindow(handle);
      int bandPhysical = (int)Math.Ceiling(BandHeightDip * dpi / 96.0);
      ResizePhysicalClient(new SizeInt32(expandedClientSize.Value.Width, bandPhysical));
      collapsed = true;
      status.Text = "已折叠；可从更多菜单展开";
    }
    else
    {
      (int restoreWidth, int restoreHeight) = ComputeOriginalClientSize(
        imageWidth, imageHeight, AvailableClientWidth(), AvailableClientHeight());
      SizeInt32 target = expandedClientSize ?? new SizeInt32(restoreWidth, restoreHeight);
      ResizePhysicalClient(target);
      collapsed = false;
    }
    SyncInteractionButtons();
  }

  private void ResizePhysicalClient(SizeInt32 target)
  {
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
    if (!GetWindowRect(handle, out RectL outer) || !GetClientRect(handle, out RectL client))
      throw new InvalidOperationException("Pin physical bounds are unavailable.");
    // ResizeClient counts the hidden WinUI title bar on restored windows. Use the actual native frame.
    window.AppWindow.Resize(new SizeInt32(target.Width + outer.Right - outer.Left - client.Right + client.Left,
      target.Height + outer.Bottom - outer.Top - client.Bottom + client.Top));
  }

  // WM_NCHITTEST 返回系统 HT*，由 Windows 显示方向光标并执行原生拖动。
  internal static int? ResizeHit(int x, int y, int width, int height, int edge)
  {
    if (x < 0 || y < 0 || x >= width || y >= height) return null;
    int horizontal = x < edge ? -1 : x >= width - edge ? 1 : 0;
    if (y < edge) return horizontal == 0 ? 12 : horizontal < 0 ? 13 : 14;
    if (y >= height - edge) return horizontal == 0 ? 15 : horizontal < 0 ? 16 : 17;
    return horizontal == 0 ? null : horizontal < 0 ? 10 : 11;
  }

  private nint? OnPinMessage(WindowMessage message)
  {
    if (disposed || exitFrozen) return null;
    if (message.Id == 0x0312 && message.WParam == RestoreHotkeyId && passThrough)
    {
      SetPassThrough(false);
      return 0;
    }
    if (passThrough || collapsed || editing) return null;
    if (message.Id == 0x0214 && !fitToWindow) // WM_SIZING
    {
      fitToWindow = true;
      if (documentReady) _ = ReapplyStageScaleAsync();
    }
    if (message.Id != 0x0084 || IsZoomed(Handle) || !GetWindowRect(Handle, out RectL bounds))
      return null;
    int x = unchecked((short)message.LParam) - bounds.Left;
    int y = unchecked((short)(message.LParam >> 16)) - bounds.Top;
    int edge = (int)Math.Ceiling(12 * GetDpiForWindow(Handle) / 96.0);
    return ResizeHit(x, y, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, edge);
  }

  /// <summary>穿透期间注册，恢复或关窗时释放。</summary>
  private string? RegisterRestoreShortcut()
  {
    // 每个穿透窗口各占一个空闲按键，不替换已有快捷键。
    for (uint key = 1; key <= 8; key++)
    {
      try
      {
        restoreShortcut = hotkeys.Register(RestoreHotkeyId,
          HotkeyModifiers.Control | HotkeyModifiers.Shift | HotkeyModifiers.NoRepeat, 0x70 + key - 1);
        return $"Ctrl+Shift+F{key}";
      }
      catch (HotkeyRegistrationException) { }
    }
    return null;
  }

  internal void SetPassThrough(bool value)
  {
    if (disposed || exitFrozen || passThrough == value) return;
    string? shortcut = value ? RegisterRestoreShortcut() : null;
    if (value && shortcut is null)
    {
      status.Text = "退出快捷键已占用，未开启穿透";
      return;
    }
    nint handle = Handle;
    long style = (long)GetWindowLongPtrW(handle, GwlExStyle);
    long target = value ? style | WsExTransparent : style & ~WsExTransparent;
    _ = SetWindowLongPtrW(handle, GwlExStyle, (nint)target);
    passThrough = ((long)GetWindowLongPtrW(handle, GwlExStyle) & WsExTransparent) != 0;
    if (!passThrough)
    {
      restoreShortcut?.Dispose();
      restoreShortcut = null;
      shortcutHint.Text = string.Empty;
    }
    else if (value) shortcutHint.Text = $"{shortcut} 退出穿透";
    status.Text = passThrough != value ? "无法更改穿透状态" : value ? string.Empty : "已恢复可点击";
    SyncInteractionButtons();
  }

  /// <summary>编组成员标记（同步移动由 MainWindow 按组分发）。</summary>
  internal void SetGrouped(bool value)
  {
    if (exitFrozen || grouped == value) return;
    grouped = value;
    status.Text = value ? "已加入编组：拖动任一成员同步移动" : "已退出编组";
    SyncInteractionButtons();
  }

  private void SyncInteractionButtons()
  {
    if (collapseButton is { } collapse)
    {
      string label = collapsed ? "展开" : "折叠";
      collapse.Content = label;
      AutomationProperties.SetName(collapse, label);
    }
    if (passThroughButton is { } pass)
    {
      string label = passThrough ? "取消穿透" : "穿透";
      pass.Content = label;
      AutomationProperties.SetName(pass, label);
    }
    if (groupButton is { } group)
    {
      string label = grouped ? "取消编组" : "编组";
      group.Content = label;
      AutomationProperties.SetName(group, label);
    }
  }

  private void ToggleTopmost()
  {
    presenter.IsAlwaysOnTop = !presenter.IsAlwaysOnTop;
    SyncTopmostButton();
  }

  private void ToggleMaximize()
  {
    if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
    else presenter.Maximize();
    SyncMaximizeButton();
  }

  /// <summary>原大小：缩放回到 1:1，窗口脱离最大化并恢复为图片像素客户区。</summary>
  private async Task RestoreOriginalSizeAsync()
  {
    zoom = 1;
    fitToWindow = false;
    if (disposed) return;
    if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
    (int availableWidth, int availableHeight) = ComputeAvailableClientSize();
    (int clientWidth, int clientHeight) = ComputeOriginalClientSize(
      imageWidth, imageHeight, availableWidth, availableHeight);
    ResizePhysicalClient(new SizeInt32(clientWidth, clientHeight));
    SyncMaximizeButton();
    if (loaded)
    {
      await view.ExecuteScriptAsync(
        $"document.body.style.zoom='{zoom.ToString(CultureInfo.InvariantCulture)}';" + StageScaleScript);
    }
  }

  private void SyncTopmostButton()
  {
    bool topmost = presenter.IsAlwaysOnTop;
    string glyph = topmost ? UnpinGlyph : PinGlyph;
    if (topmostIcon.Glyph == glyph) return;
    topmostIcon.Glyph = glyph;
    string label = topmost ? "取消置顶" : "置顶";
    AutomationProperties.SetName(topmostButton, label);
    ToolTipService.SetToolTip(topmostButton, label);
  }

  private void SyncMaximizeButton()
  {
    bool maximized = presenter.State == OverlappedPresenterState.Maximized;
    string glyph = maximized ? ChromeRestoreGlyph : ChromeMaximizeGlyph;
    if (maximizeIcon.Glyph == glyph) return;
    maximizeIcon.Glyph = glyph;
    string label = maximized ? "还原" : "最大化";
    AutomationProperties.SetName(maximizeButton, label);
    ToolTipService.SetToolTip(maximizeButton, label);
  }

  private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
  {
    SyncMaximizeButton();
    SyncTopmostButton();
    // 跨显示器 DPI 变化时重设 stage 宽，维持 1 图片像素 = 1 物理像素。
    uint dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
    if (dpi == 0 || dpi == appliedStageDpi || !documentReady || disposed) return;
    appliedStageDpi = dpi;
    _ = ReapplyStageScaleAsync();
  }

  private string StageScaleScript => fitToWindow
    ? $"document.getElementById('stage').style.width='min(100vw, calc(100vh * {imageWidth} / {imageHeight}))';"
    : stageScaleScript;

  private async Task ReapplyStageScaleAsync()
  {
    try { await view.ExecuteScriptAsync(StageScaleScript); }
    catch (Exception error)
    {
      if (!disposed) AppLog.Error("Pinned image stage rescale failed", error);
    }
  }

  /// <summary>当前显示器工作区扣除窗口边框后可用的客户区物理尺寸。</summary>
  private (int Width, int Height) ComputeAvailableClientSize()
  {
    RectInt32 work = DisplayArea.GetFromWindowId(
      window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
    uint dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
    int frameX = GetSystemMetricsForDpi(SmCxSizeFrame, dpi) +
      GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
    int frameY = GetSystemMetricsForDpi(SmCySizeFrame, dpi) +
      GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
    return (Math.Max(1, work.Width - frameX * 2), Math.Max(1, work.Height - frameY * 2));
  }

  private int AvailableClientWidth() => ComputeAvailableClientSize().Width;
  private int AvailableClientHeight() => ComputeAvailableClientSize().Height;

  private void OnBandPointerPressed(object sender, PointerRoutedEventArgs args)
  {
    if (exitFrozen) return;
    var point = args.GetCurrentPoint(band);
    if (!point.Properties.IsLeftButtonPressed) return;
    if (!TryGetCursorLocation(out Windows.Foundation.Point origin)) return;
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
    if (IsZoomed(handle)) presenter.Restore();
    dragOrigin = origin;
    band.CapturePointer(args.Pointer);
    args.Handled = true;
  }

  private void OnBandPointerMoved(object sender, PointerRoutedEventArgs args)
  {
    if (exitFrozen) return;
    if (dragOrigin is not { } origin || !TryGetCursorLocation(out Windows.Foundation.Point current))
      return;
    double deltaX = current.X - origin.X;
    double deltaY = current.Y - origin.Y;
    if (deltaX == 0 && deltaY == 0) return;
    dragOrigin = current;
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
    if (!GetWindowRect(handle, out RectL bounds)) return;
    SetWindowPos(handle, 0,
      checked(bounds.Left + (int)Math.Round(deltaX)),
      checked(bounds.Top + (int)Math.Round(deltaY)),
      0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    // #238 编组同步移动：同组成员跟随同一物理位移。
    MovedDelta?.Invoke((int)Math.Round(deltaX), (int)Math.Round(deltaY));
    args.Handled = true;
  }

  /// <summary>#238 编组同步移动通知：携带本窗口已应用的物理位移。</summary>
  internal event Action<int, int>? MovedDelta;
  /// <summary>#238 穿透/折叠/编组切换请求（由 MainWindow 持有状态）。</summary>
  internal event Action<PinnedImageWindow>? PassThroughToggleRequested;
  internal event Action<PinnedImageWindow>? CollapseToggleRequested;
  internal event Action<PinnedImageWindow>? GroupToggleRequested;
  /// <summary>#238 打开钉图管理入口（始终可达的穿透恢复路径）。</summary>
  internal event Action? PinManagerRequested;
  internal event Action<string>? SelectionPinRequested;

  private void OnBandPointerReleased(object sender, PointerRoutedEventArgs args)
  {
    if (dragOrigin is null) return;
    dragOrigin = null;
    band.ReleasePointerCapture(args.Pointer);
    args.Handled = true;
  }

  private void OnBandPointerEnded(object sender, PointerRoutedEventArgs args)
  {
    // 捕获丢失（Esc/窗口切换）视作拖动结束。
    dragOrigin = null;
  }

  private static bool TryGetCursorLocation(out Windows.Foundation.Point location)
  {
    if (!GetCursorPos(out PointL point))
    {
      location = default;
      return false;
    }
    location = new Windows.Foundation.Point(point.X, point.Y);
    return true;
  }

  public async Task ShowAsync()
  {
    if (SmokeFailNextShow)
    {
      SmokeFailNextShow = false;
      throw new InvalidOperationException("smoke injected WebView startup failure");
    }
    window.Activate();
    await VibeOCR.App.Web.WebView2ProductEnvironment.InitializeCoreWebView2Async(view);
    if (disposed) return;
    core = view.CoreWebView2;
    core.Settings.AreDevToolsEnabled = false;
    core.Settings.IsWebMessageEnabled = false;
    core.Settings.AreDefaultContextMenusEnabled = true;
    core.NewWindowRequested += OnNewWindowRequested;
    core.PermissionRequested += OnPermissionRequested;
    core.NavigationStarting += OnNavigationStarting;
    core.NavigationCompleted += OnNavigationCompleted;
    core.AddWebResourceRequestedFilter(imageUrl, CoreWebView2WebResourceContext.Image);
    registeredImageUrl = imageUrl;
    RecordFilterEvent(imageUrl, true);
    core.WebResourceRequested += OnImageRequested;
    loaded = true;
    Render();
    _ = EnsureTextAsync();
  }

  // ---- #238 钉图内编辑：独立授权 WebView 覆盖层 + 单槽生命周期。 ----

  /// <summary>进入编辑态：宿主已建立 pinEdit 会话后由协调器调用。</summary>
  internal async Task EnterEditModeAsync(
    VibeOCR.App.Workbench.IWorkbenchApplication application,
    WorkbenchResourceBroker resourceBroker,
    WorkbenchAnnotationStore annotations,
    VibeOCR.App.Web.WorkbenchProjectStore projectStore,
    string assetFolder, Guid editSessionId)
  {
    editingSessionId = editSessionId;
    if (disposed || editing) return;
    try
    {
      editing = true;
      SetCollapsed(false);
      SetPassThrough(false);
      beforeEditSize = window.AppWindow.Size;
      RectInt32 work = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
      window.AppWindow.Resize(new SizeInt32(Math.Min(work.Width, Math.Max(800, window.AppWindow.Size.Width)),
        Math.Min(work.Height, Math.Max(600, window.AppWindow.Size.Height))));
      SyncEditButton();
      status.Text = string.Empty;
      var overlay = new WebView2 { Margin = new Thickness(0, BandHeightDip, 0, 0) };
      editorView = overlay;
      Grid.SetRow(overlay, 0);
      overlay.VerticalAlignment = VerticalAlignment.Stretch;
      overlay.HorizontalAlignment = HorizontalAlignment.Stretch;
      // 编辑层覆盖静态图（含 band 之下全部区域）；band 保持在最上层可拖动/退出。
      overlay.SetValue(Canvas.ZIndexProperty, 1);
      band.SetValue(Canvas.ZIndexProperty, 2);
      statusChip.SetValue(Canvas.ZIndexProperty, 3);
      root.Children.Add(overlay);
      if (SmokeEditorSetupStep is { } setup)
      {
        SmokeEditorSetupStep = null;
        setup();
      }
      var host = new VibeOCR.App.Web.WebWorkbenchHost(
        application, resourceBroker, annotations,
        applicationOwner: false, fixedRoute: WorkbenchRoute.ImageEdit,
        projectStore: projectStore, pinEditHost: true);
      editorSnapshotAcknowledged = async () =>
      {
        if (SnapshotConfirmed is { } confirmed) await confirmed(this, editSessionId);
      };
      host.PinSnapshotAcknowledged += editorSnapshotAcknowledged;
      host.ProtocolViolation += error =>
        VibeOCR.App.Services.AppLog.Error("Pin editor bridge rejected a message", error);
      host.RecoveryRequired += () =>
      {
        if (!disposed && IsEditingSession(editSessionId))
        {
          status.Text = "钉图编辑器暂不可用；已保留当前钉图内容。";
        }
      };
      host.PinSnapshotReceiptLost += sourceSession =>
      {
        if (!disposed && sourceSession == editSessionId && IsEditingSession(editSessionId))
          SnapshotReceiptLost?.Invoke(this, editSessionId);
      };
      editorHost = host;
      await VibeOCR.App.Web.WebView2ProductEnvironment.InitializeCoreWebView2Async(overlay);
      if (disposed || !editing)
      {
        await TeardownEditorAsync();
        return;
      }
      overlay.CoreWebView2.Settings.AreDevToolsEnabled = false;
      await host.InitializeAsync(overlay, assetFolder);
    }
    catch (Exception error)
    {
      VibeOCR.App.Services.AppLog.Error("Pin editor initialization failed", error);
      await ExitEditModeAsync();
      // #321：随包 WebView2 可恢复初始化失败显示固定产品报修文案。
      status.Text = error is VibeOCR.App.Web.WebView2StartupException startup
        ? startup.Message
        : "钉图编辑器启动失败，请重试";
      throw;
    }
  }

  /// <summary>退出编辑态：applied=true 前调用方需先 ApplySnapshot 换装。</summary>
  internal async Task ExitEditModeAsync(Guid? sourceSession = null)
  {
    if (!editing || sourceSession is { } expected && editingSessionId != expected) return;
    Guid exiting = editingSessionId;
    SizeInt32? previousSize = beforeEditSize;
    beforeEditSize = null;
    await TeardownEditorAsync();
    if (editing || editingSessionId != exiting) return;
    if (previousSize is { } size && !disposed) window.AppWindow.Resize(size);
    if (!disposed)
    {
      status.Text = string.Empty;
    }
  }

  /// <summary>应用快照：显示源换为 owned PNG，尺寸/会话身份重绑，
  /// 旧文字层失效；退出最大化时按新像素恢复 1:1 客户区。</summary>
  internal async Task ApplySnapshotAsync(string ownedPngPath, int width, int height, Guid newSessionId,
    IReadOnlyList<WorkbenchExclusionBox> snapshotExclusions)
  {
    if (disposed) return;
    fitToWindow = false;
    ownedImagePath = ownedPngPath;
    imageWidth = width;
    imageHeight = height;
    sessionId = newSessionId;
    revision = 0;
    imageUrl = "https://pin.vibeocr/image.png";
    excludeBoxes = snapshotExclusions;
    layer = null;
    textGeneration++;
    oldSnapshot = false;
    if (SmokeSnapshotDisplayStep is { } probe)
    {
      SmokeSnapshotDisplayStep = null;
      await probe();
    }
    RebuildStageScaleScript();
    if (core is { } current && registeredImageUrl != imageUrl)
    {
      // 移除真正注册过的旧 URI（与 Add 同参同 context），再注册新 URI；
      // 同 URI 重复换装为无操作，不累积过滤器。
      if (registeredImageUrl is { } previous)
      {
        current.RemoveWebResourceRequestedFilter(previous, CoreWebView2WebResourceContext.Image);
        RecordFilterEvent(previous, false);
      }
      current.AddWebResourceRequestedFilter(imageUrl, CoreWebView2WebResourceContext.Image);
      registeredImageUrl = imageUrl;
      RecordFilterEvent(imageUrl, true);
    }
    if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
    (int availableWidth, int availableHeight) = ComputeAvailableClientSize();
    (int clientWidth, int clientHeight) = ComputeOriginalClientSize(
      imageWidth, imageHeight, availableWidth, availableHeight);
    ResizePhysicalClient(new SizeInt32(clientWidth, clientHeight));
    SyncMaximizeButton();
    if (loaded)
    {
      await view.ExecuteScriptAsync(
        $"document.body.style.zoom='{zoom.ToString(CultureInfo.InvariantCulture)}';" + StageScaleScript);
      Render();
      _ = EnsureTextAsync();
    }
  }

  internal void ReportSnapshotDisplayFailure()
  {
    if (!disposed) status.Text = "钉图已保存，但显示更新失败；可重新进入编辑或关闭后重新打开。";
  }

  private void RebuildStageScaleScript()
  {
    stageScaleScript =
      "(()=>{const s=document.getElementById('stage');" +
      "if(s)s.style.width=(" + imageWidth.ToString(CultureInfo.InvariantCulture) +
      "/window.devicePixelRatio)+'px';})();";
    appliedStageDpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
  }

  private void ConfirmDiscardEditAsync() => _ = PrepareEditExitAsync();

  private async Task TeardownEditorAsync()
  {
    editing = false;
    SyncEditButton();
    WebView2? overlay = editorView;
    editorView = null;
    VibeOCR.App.Web.WebWorkbenchHost? host = editorHost;
    editorHost = null;
    editorSnapshotAcknowledged = null;
    if (host is not null)
    {
      try { await host.DisposeAsync(); }
      catch (Exception error)
      {
        VibeOCR.App.Services.AppLog.Error("Pin editor host disposal failed", error);
      }
    }
    if (overlay is not null)
    {
      root.Children.Remove(overlay);
      try { overlay.Close(); }
      catch (Exception error)
      {
        VibeOCR.App.Services.AppLog.Error("Pin editor WebView close failed", error);
      }
    }
  }

  private void SyncEditButton()
  {
    SyncSelectionButtons();
    if (editButton is not { } button) return;
    if (button.Content is TextBlock label)
    {
      label.Text = editing ? "退出编辑" : "编辑";
    }
    string name = editing ? "退出编辑" : "编辑钉图";
    AutomationProperties.SetName(button, name);
    ToolTipService.SetToolTip(button, editing ? "放弃更改并退出编辑" : "编辑钉图");
  }

  private static void OnNewWindowRequested(CoreWebView2 sender,
    CoreWebView2NewWindowRequestedEventArgs args) => args.Handled = true;

  private static void OnPermissionRequested(CoreWebView2 sender,
    CoreWebView2PermissionRequestedEventArgs args)
  {
    args.State = CoreWebView2PermissionState.Deny;
    args.Handled = true;
  }

  private void OnNavigationStarting(CoreWebView2 sender,
    CoreWebView2NavigationStartingEventArgs args)
  {
    if (!IsDocumentNavigationAllowed(args.Uri, documentUri)) args.Cancel = true;
    else activeNavigation = args.NavigationId;
    navigationState = $"starting: scheme={new Uri(args.Uri).Scheme}, blank={args.Uri == "about:blank"}, user={args.IsUserInitiated}, cancelled={args.Cancel}, id={args.NavigationId}";
  }

  private async void OnNavigationCompleted(CoreWebView2 sender,
    CoreWebView2NavigationCompletedEventArgs args)
  {
    navigationState += $"; completed: success={args.IsSuccess}, status={args.WebErrorStatus}, id={args.NavigationId}, expected={activeNavigation}";
    if (disposed || args.NavigationId != activeNavigation) return;
    if (!args.IsSuccess)
    {
      status.Text = "钉图加载失败，请关闭后重新打开";
      AppLog.Warn($"Pinned image navigation failed: {args.WebErrorStatus}");
      return;
    }
    try
    {
      view.Opacity = 1;
      view.IsHitTestVisible = true;
      await view.ExecuteScriptAsync(
        $"document.body.style.zoom='{zoom.ToString(CultureInfo.InvariantCulture)}';" +
        StageScaleScript + FitLinesScript);
      if (disposed || args.NavigationId != activeNavigation) return;
      documentReady = true;
      appliedStageDpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
      SyncSelectionButtons();
    }
    catch (Exception error)
    {
      if (!disposed) AppLog.Error("Pinned image navigation failed", error);
    }
  }

  public void Update(RecognitionTextLayerState? next, bool detached = false)
  {
    if (disposed) return;
    if (next is not null && (next.Binding?.SessionId != sessionId.ToString("N") ||
        next.Binding.Revision != revision)) return;
    // 重取字结果与初始层同一过滤策略：正面积相交的行不进入钉图。
    next = FilterExcludedLines(next, excludeBoxes);
    RecognitionTextLayerState? valid = next is { Status: "textlayer.ready" } &&
      next.Binding?.SessionId == sessionId.ToString("N") &&
      next.Binding.Revision == revision ? next : null;
    if (valid is null)
    {
      textGeneration++;
      oldSnapshot = true;
    }
    string unavailable = next is { Status: "textlayer.unavailable", StatusMessage: { Length: > 0 } message }
      ? message : "文字层已失效，移入图片重新取字";
    if (ReferenceEquals(layer, valid))
    {
      if (valid is null) status.Text = unavailable;
      return;
    }
    layer = valid;
    status.Text = valid is null
      ? unavailable
      : detached || oldSnapshot
        ? "旧快照：可在钉图上选字复制"
        : string.Empty;
    if (loaded) Render();
  }

  public void MarkOldSnapshot()
  {
    if (disposed) return;
    oldSnapshot = true;
    status.Text = layer is null
      ? "移入图片自动取字"
      : "旧快照：可在钉图上选字复制";
  }

  private async void OnImageRequested(CoreWebView2 sender,
    CoreWebView2WebResourceRequestedEventArgs args)
  {
    if (disposed) return;
    var deferral = args.GetDeferral();
    try
    {
      if (disposed) return;
      StorageFile file = await StorageFile.GetFileFromPathAsync(CurrentImagePath);
      if (disposed) return;
      var stream = await file.OpenReadAsync();
      if (disposed)
      {
        stream.Dispose();
        return;
      }
      responseStreams.Add(stream);
      args.Response = sender.Environment.CreateWebResourceResponse(
        stream, 200, "OK", "Content-Type: " + image.MediaType);
    }
    catch (Exception error)
    {
      if (!disposed)
      {
        AppLog.Error("Pinned image resource failed", error);
        try
        {
          args.Response = sender.Environment.CreateWebResourceResponse(
            null, 404, "Not Found", "");
        }
        catch (Exception responseError)
        {
          AppLog.Error("Pinned image error response failed", responseError);
        }
      }
    }
    finally
    {
      try { deferral.Complete(); }
      catch (Exception error)
      {
        if (!disposed) AppLog.Error("Pinned image request completion failed", error);
      }
    }
  }

  private void Render()
  {
    documentReady = false;
    activeNavigation = 0;
    SyncSelectionButtons();
    // Keep WebView2 in the layout while navigation replaces a stale text layer.
    view.Opacity = 0;
    view.IsHitTestVisible = false;
    // OCR supplies line boxes only. Browser glyph layout allows substrings but is approximate.
    var html = new StringBuilder("<!doctype html><html><head><meta charset='utf-8'>")
      .Append("<meta http-equiv='Content-Security-Policy' content=\"default-src 'none'; img-src https://pin.vibeocr; style-src 'unsafe-inline'\">")
      .Append("<style>body{margin:0;background:#202020;overflow:auto}#stage{position:relative;width:100%;aspect-ratio:")
      .Append(imageWidth).Append('/').Append(imageHeight)
      .Append(";container-type:inline-size}img{width:100%;display:block}.line{position:absolute;overflow:hidden;color:transparent;white-space:pre;line-height:1;user-select:text;cursor:text}.line span{display:inline-block;transform-origin:left top}.line::selection{background:#1f6feb70}</style></head><body><div id='stage'><img src='")
      .Append(imageUrl).Append("' alt='钉图'>");
    foreach (RecognitionTextLayerLine line in layer?.Lines ?? [])
    {
      double fontCqw = (line.Y2 - line.Y1) / 10 * imageHeight / imageWidth;
      html.Append("<div class='line' style='left:")
        .Append(Percent(line.X1)).Append("%;top:").Append(Percent(line.Y1))
        .Append("%;width:").Append(Percent(line.X2 - line.X1))
        .Append("%;height:").Append(Percent(line.Y2 - line.Y1))
        .Append("%;font-size:").Append(fontCqw.ToString("F4", CultureInfo.InvariantCulture))
        .Append("cqw'><span>").Append(WebUtility.HtmlEncode(line.Text)).Append("</span>\n</div>");
    }
    html.Append("</div></body></html>");
    navigationState = $"requested: chars={html.Length}";
    documentUri = "data:text/html;charset=utf-8;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(html.ToString()));
    core!.Navigate(documentUri);
  }

  internal static bool IsDocumentNavigationAllowed(string uri, string? expected) =>
    expected is not null && string.Equals(uri, expected, StringComparison.Ordinal);

  private static string Percent(double normalized) =>
    (normalized / 10).ToString("F4", CultureInfo.InvariantCulture);

  private void SyncSelectionButtons()
  {
    bool enabled = loaded && documentReady && !editing && !exitFrozen &&
      layer is { Status: "textlayer.ready", Lines.Count: > 0 };
    copySelectionButton.IsEnabled = pinSelectionButton.IsEnabled = enabled;
    // 退出确认可能被取消，或编辑可能在异步回执前结束。恢复可用时，旧读取仍须失效。
    if (!enabled) pendingSelection = null;
  }

  private bool HasCurrentTextLayer()
  {
    if (layer is not null && layer.ServiceInstance != (currentServiceInstance() ?? string.Empty))
      Update(null);
    return layer is { Status: "textlayer.ready", Lines.Count: > 0 };
  }

  internal static string? SelectionPinFailure(string? text)
  {
    if (string.IsNullOrWhiteSpace(text)) return "请先在图片上选中文字";
    return text.Length > Pins.PinSnapshotStore.MaximumRecoveryCharacters
      ? "所选文字过长，请缩小选区后再试" : null;
  }

  private async Task UseSelectionAsync(bool pin)
  {
    if (pendingSelection is not null || disposed || exitFrozen || editing) return;
    if (!loaded || !documentReady || !HasCurrentTextLayer())
    {
      status.Text = "文字层尚未就绪";
      return;
    }

    var read = view.ExecuteScriptAsync("window.getSelection()?.toString() ?? ''");
    pendingSelection = read;
    try
    {
      string? text = JsonSerializer.Deserialize<string>(await read);
      if (SmokeSelectionReadStep is { } step)
      {
        SmokeSelectionReadStep = null;
        await step();
      }
      if (disposed || pendingSelection != read || !HasCurrentTextLayer()) return;
      if (pin)
      {
        actionsFlyout.Hide();
        if (SelectionPinFailure(text) is { } failure)
        {
          status.Text = failure;
          return;
        }
        if (SelectionPinRequested is not { } request)
        {
          status.Text = "文字钉图不可用";
          return;
        }
        request(text!);
        status.Text = "已钉住所选文字";
      }
      else if (!string.IsNullOrWhiteSpace(text))
      {
        await platform.CopyTextAsync(text, CancellationToken.None);
        if (!disposed && pendingSelection == read) status.Text = "已复制所选文字";
      }
      else status.Text = "请先在图片上选中文字";
    }
    finally
    {
      if (pendingSelection == read) pendingSelection = null;
      if (pin) SmokeSelectionPinFinished++;
    }
  }

  private async Task ChangeZoomAsync(double delta)
  {
    zoom = ClampZoom(zoom + delta);
    if (loaded)
    {
      await view.ExecuteScriptAsync($"document.body.style.zoom='{zoom.ToString(CultureInfo.InvariantCulture)}';" + StageScaleScript);
    }
  }

  private Button AddButton(StackPanel bar, string label, Func<Task> action) =>
    WireClick(new Button { Content = label }, label, action, addTo: bar);

  private Button AddBandButton(Panel bar, object content, string label, Func<Task> action)
  {
    var button = new Button
    {
      Content = content,
      Width = BandButtonWidthDip,
      Height = BandButtonHeightDip,
      Padding = new Thickness(0),
    };
    return WireClick(button, label, action, addTo: bar);
  }

  private Button WireClick(Button button, string label, Func<Task> action, Panel addTo)
  {
    AutomationProperties.SetName(button, label);
    ToolTipService.SetToolTip(button, label);
    button.Click += async (_, _) =>
    {
      try { await action(); }
      catch (PinLimitReachedException error)
      {
        if (!disposed) status.Text = error.Message;
      }
      catch (Exception error)
      {
        if (disposed) return;
        AppLog.Error($"Pinned image action failed: {label}", error);
        status.Text = error switch
        {
          ClipboardBusyException => "剪贴板被占用，请重试",
          PinnedTextPreparationException preparation => preparation.Message,
          _ => $"{label}失败，请重试",
        };
      }
    };
    addTo.Children.Add(button);
    return button;
  }

  public void Dispose()
  {
    if (disposed) return;
    disposed = true;
    textGeneration++;
    loaded = false;
    messages.Dispose();
    hotkeys.Dispose();
    window.AppWindow.Changed -= OnAppWindowChanged;
    window.AppWindow.Closing -= OnPinWindowClosing;
    if (core is { } current)
    {
      current.NewWindowRequested -= OnNewWindowRequested;
      current.PermissionRequested -= OnPermissionRequested;
      current.NavigationStarting -= OnNavigationStarting;
      current.NavigationCompleted -= OnNavigationCompleted;
      current.WebResourceRequested -= OnImageRequested;
      core = null;
    }
    try { view.Close(); }
    catch (Exception error) { AppLog.Error("Pinned WebView close failed", error); }
    foreach (IRandomAccessStream stream in responseStreams)
    {
      try { stream.Dispose(); }
      catch (Exception error) { AppLog.Error("Pinned image stream close failed", error); }
    }
    responseStreams.Clear();
    // 仅初始临时 annotation 在此删除；owned 存储路径由 store 清理负责。
    image.Dispose();
    // 编辑层异步拆除：fire-and-forget，不阻塞窗口销毁。
    _ = TeardownForDisposeAsync();
    Closed?.Invoke(this);
  }

  private async Task TeardownForDisposeAsync()
  {
    try { await TeardownEditorAsync(); }
    catch (Exception error)
    {
      AppLog.Error("Pin editor teardown failed", error);
    }
  }

  public void Close() => _ = RequestCloseAsync();

  private async Task RequestCloseAsync()
  {
    if (disposed || exitFrozen) return;
    if (editing && !closingAfterEditDecision && !await PrepareEditExitAsync()) return;
    if (disposed || exitFrozen) return;
    closingAfterEditDecision = true;
    window.Close();
  }

  internal void Activate() => window.Activate();

  private void ApplyWindowOpacity(double opacity)
  {
    if (disposed) return;
    nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
    nint style = GetWindowLongPtrW(handle, GwlExStyle);
    _ = SetWindowLongPtrW(handle, GwlExStyle, (nint)((long)style | WsExLayered));
    if (!SetLayeredWindowAttributes(handle, 0,
      (byte)Math.Round(Math.Clamp(opacity, 0.2, 1) * 255), LwaAlpha))
      throw new Win32Exception(Marshal.GetLastWin32Error());
  }

  [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
  private static extern nint GetWindowLongPtrW(nint window, int index);

  [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
  private static extern nint SetWindowLongPtrW(nint window, int index, nint value);

  [DllImport("user32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool SetLayeredWindowAttributes(
    nint window, uint colorKey, byte alpha, uint flags);

  [DllImport("user32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetLayeredWindowAttributes(
    nint window, out uint colorKey, out byte alpha, out uint flags);

  [DllImport("user32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool SetCursorPos(int x, int y);

  [DllImport("user32.dll", EntryPoint = "mouse_event")]
  private static extern void MouseEvent(uint flags, uint dx, uint dy, uint data, nuint extraInfo);

  [DllImport("user32.dll")]
  private static extern nint GetForegroundWindow();

  [DllImport("user32.dll")]
  private static extern short GetAsyncKeyState(int key);


  [DllImport("user32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetWindowRect(nint window, out RectL rect);

  [DllImport("user32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetClientRect(nint window, out RectL rect);

  [DllImport("user32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool ClientToScreen(nint window, ref PointL point);

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool IsZoomed(nint window);

  [DllImport("user32.dll")]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool IsIconic(nint window);

  [DllImport("user32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetCursorPos(out PointL point);

  [DllImport("user32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool SetWindowPos(
    nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

  [DllImport("user32.dll")]
  private static extern uint GetDpiForWindow(nint window);

  [DllImport("user32.dll")]
  private static extern int GetSystemMetricsForDpi(int index, uint dpi);

  [DllImport("user32.dll")]
  private static extern nint WindowFromPoint(PointL point);

  [DllImport("user32.dll")]
  private static extern nint GetAncestor(nint window, uint flags);

  [StructLayout(LayoutKind.Sequential)]
  private struct RectL
  {
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct PointL
  {
    public int X;
    public int Y;
  }
}
