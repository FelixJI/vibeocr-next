using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Automation;
using VibeOCR.App.Workbench;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using VibeOCR.Platform.Windows;
using VibeOCR.App.Services;
using Windows.Graphics;
using Windows.Storage.Streams;
using Windows.System;

namespace VibeOCR.App.Features.Recognition;

public sealed record ScreenRegionSelection(
    PhysicalRectangle Bounds,
    byte[] Bgra,
    int Stride,
    int? PixelHeight = null,
    int? PixelWidth = null)
{
    internal ScreenshotCaptureScene? CaptureScene { get; init; }

    internal LastRegionCapture? FrozenRegion { get; init; }

    /// <summary>
    /// 普通截图入口动作栏选择的显式动作；null 或 <see cref="ScreenshotSelectionAction.Edit"/>
    /// 表示沿用既有确认语义（现场编辑宿主）。专用直接入口不设置该值。
    /// </summary>
    internal ScreenshotSelectionAction? SelectionAction { get; init; }

    /// <summary>动作栏识别菜单显式选择的 typed 模式/引擎 id；仅 Recognize 动作携带。</summary>
    internal string? RecognitionModeId { get; init; }
    internal ScreenshotRecognitionIntent? RecognitionIntent { get; init; }
}

/// <summary>A cold screenshot retains category intent until the Runtime catalog is ready.</summary>
public enum ScreenshotRecognitionIntent { Text, Table, Formula }

/// <summary>普通截图选区动作阶段可选动作；沿 selection/input 一路承载到宿主，不新增服务抽象。</summary>
public enum ScreenshotSelectionAction
{
    /// <summary>进入既有现场编辑宿主（普通入口的可见主动作）。</summary>
    Edit,

    /// <summary>按动作栏菜单显式选择的 typed 识别模式提交一次识别。</summary>
    Recognize,

    /// <summary>
    /// 长截图：复用当前已固化的选区直接开始滚动采集，不再让用户二次框选；
    /// 由 picker 内部完成拼接，返回结果不再携带显式动作（与专用长截图
    /// 入口同一后续语义）。
    /// </summary>
    ScrollCapture,

    /// <summary>复制选区像素（复用既有会话本地输出）。</summary>
    Copy,

    /// <summary>保存选区像素（复用既有会话本地输出）。</summary>
    Save,

    /// <summary>把选区像素钉到桌面钉图（复用既有会话本地输出）。</summary>
    Pin,

    /// <summary>放弃本次截图并显式进入现有设置页。</summary>
    OpenSettings,
}

/// <summary>
/// 动作栏识别命令及其可用性。文字/表格是稳定分类；当前默认文字模式不可用时，
/// 宿主还提供绑定到具体模式的当次选项。名称与提示供原生和 Web 编辑入口共享。
/// </summary>
public sealed record ScreenshotRecognitionModeEntry(
    string ModeId,
    string DisplayName,
    string Availability,
    string? ReasonCode = null,
    string IconKey = ScreenshotToolbarIcons.DefaultKey,
    string? Hint = null,
    ScreenshotRecognitionIntent? Intent = null);

/// <summary>
/// 普通截图入口的选区动作请求（宿主当前目录投影）。null 表示专用直接
/// 入口：保留既有立即确认语义，不显示动作栏。
/// </summary>
public sealed record ScreenshotSelectionActions(
    IReadOnlyList<ScreenshotRecognitionModeEntry> Modes,
    WorkbenchTheme Theme = WorkbenchTheme.System,
    IReadOnlyList<string>? Tools = null)
{
  internal Func<byte[], CancellationToken, Task<IReadOnlyList<RecognitionTextLayerLine>?>>? ReadText { get; init; }
}

/// <summary>持有本次截图窗口，供现场编辑或选区保存使用。</summary>
internal sealed class ScreenshotCaptureScene : IDisposable
{
    private byte[]? background;
    private readonly ScreenshotOwnerRestoration ownerRestoration = new();
    private bool closed;
    internal ScreenshotCaptureScene(Window window, Grid root,
        PhysicalRectangle desktop, PhysicalRectangle bounds)
    {
        Window = window;
        Root = root;
        Desktop = desktop;
        Bounds = bounds;
        Window.Closed += OnClosed;
    }
    internal Window Window { get; }
    internal nint Handle => closed ? throw new InvalidOperationException("截图窗口已关闭。") :
      WinRT.Interop.WindowNative.GetWindowHandle(Window);
    internal Grid Root { get; }
    internal PhysicalRectangle Desktop { get; private set; }
    internal PhysicalRectangle Bounds { get; private set; }
    internal bool Scrolling { get; private set; }

    internal void ShowScrollingResult(ScreenRegionSelection result)
    {
        PhysicalRectangle region = result.Bounds;
        RectInt32 display = DisplayArea.GetFromPoint(
            new PointInt32(region.X + region.Width / 2, region.Y + region.Height / 2),
            DisplayAreaFallback.Nearest).OuterBounds;
        Desktop = new(display.X, display.Y, display.Width, display.Height);
        Bounds = new(display.X, display.Y, result.PixelWidth!.Value, result.PixelHeight!.Value);
        Scrolling = true;
        Root.Children.Clear();
        Root.Children.Add(new TextBlock
        {
            Text = "正在打开长截图…",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Window.Content = Root;
        Window.AppWindow.MoveAndResize(display);
        Window.Activate();
    }
    internal string? InitialTool { get; init; }
    internal FrameworkElement? ToolLoadingHint { get; init; }
    internal void SetBackground(byte[] value) => background = value;
    internal byte[]? TakeBackground() => Interlocked.Exchange(ref background, null);

    internal void RestoreOwnerOnClose(Action restore)
    {
        ownerRestoration.Set(restore);
    }

    internal void TransferOwnerRestorationTo(ScreenshotCaptureScene successor) =>
        ownerRestoration.TransferTo(successor.ownerRestoration);

    private void OnClosed(object sender, WindowEventArgs args)
    {
        Window.Closed -= OnClosed;
        closed = true;
        background = null;
        Root.Children.Clear();
        ownerRestoration.Restore();
    }

    public void Dispose()
    {
        if (closed) return;
        Window.Close();
    }
}

internal sealed class ScreenshotOwnerRestoration
{
    private Action? restore;
    private bool restored;

    internal void Set(Action callback)
    {
        if (restored) { callback(); return; }
        restore = callback;
    }

    internal void TransferTo(ScreenshotOwnerRestoration successor)
    {
        if (ReferenceEquals(this, successor)) return;
        if (Interlocked.Exchange(ref restore, null) is { } callback) successor.Set(callback);
    }

    internal void Restore()
    {
        restored = true;
        Interlocked.Exchange(ref restore, null)?.Invoke();
    }
}

public interface IScreenRegionPicker
{
    Task<ScreenRegionSelection?> PickAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 普通入口：携带动作栏目录投影调用。默认回落到直接入口行为，
    /// 供专用识别/选字与自检 picker 保持既有立即确认语义。
    /// </summary>
    Task<ScreenRegionSelection?> PickAsync(
        ScreenshotSelectionActions actions,
        CancellationToken cancellationToken) => PickAsync(cancellationToken);
}

/// <summary>
/// Lightweight region selector for the WinUI screenshot workflow.  It takes a
/// single frozen snapshot after hiding the main window, then crops from that
/// snapshot so the application cannot reappear in the final OCR input.
/// </summary>
public sealed class ScreenRegionPicker(
    Func<nint> ownerWindow,
    bool scrolling = false,
    ICapturePreferencesStore? preferences = null) : IScreenRegionPicker
{
    private readonly ICapturePreferencesStore? _preferences = preferences;
    private readonly Func<IReadOnlyList<ScreenMonitorTarget>> _queryMonitors = ScreenTargetQuery.EnumerateMonitors;
    private readonly IScreenCaptureNativeMethods? _captureNative;
    private readonly bool _automaticSelection;

    // 仅内部合成 smoke 注入像素/布局，确认复用已有 automaticSelection；不改真实显示器。
    internal ScreenRegionPicker(Func<nint> ownerWindow, IScreenCaptureNativeMethods captureNative,
        Func<IReadOnlyList<ScreenMonitorTarget>> queryMonitors) : this(ownerWindow)
    {
        _captureNative = captureNative;
        _queryMonitors = queryMonitors;
        _automaticSelection = true;
    }
    private sealed class SelectionCanvas : Canvas
    {
      public void SetCursor(InputSystemCursorShape shape)
      {
        // Pointer capture can change the native cursor without changing the requested shape.
        ProtectedCursor = InputSystemCursor.Create(shape);
      }
    }

    internal static InputSystemCursorShape PointerCursor(int handle, bool overToolbar, bool insideSelection) =>
      // 用户要求：悬停工具栏（含识别/工具按钮）显示手型光标；选区/手柄
      // 保持尺寸/十字/移动光标。ProtectedCursor 在 WinUI 3 是 protected，
      // 不能从外部按按钮设置，统一由 canvas 级游标在工具栏区域呈现 Hand。
      overToolbar ? InputSystemCursorShape.Hand : handle switch
      {
        0 or 7 => InputSystemCursorShape.SizeNorthwestSoutheast,
        2 or 5 => InputSystemCursorShape.SizeNortheastSouthwest,
        1 or 6 => InputSystemCursorShape.SizeNorthSouth,
        3 or 4 => InputSystemCursorShape.SizeWestEast,
        _ => insideSelection ? InputSystemCursorShape.SizeAll : InputSystemCursorShape.Cross,
      };

    /// <summary>
    /// 普通入口动作栏：编辑工具按钮全集（label、进入现场编辑的
    /// initialTool、tooltip）。tool 取值与 Web ImageCanvasEditor 的工具
    /// id 跨语言契约一致，不得随意改名（未知 id 会被 Web 静默回退到
    /// 选择工具）。动作栏按钮全部以简短中文文字呈现，不渲染图标。
    /// </summary>
    internal static readonly (string Label, string Tool, string Tip)[] SelectionEditToolRow =
    [
      ("矩形", "rectangle", "矩形：拖拽绘制矩形框"),
      ("椭圆", "ellipse", "椭圆：拖拽绘制椭圆"),
      ("箭头", "arrow", "箭头：拖拽绘制箭头"),
      ("画笔", "pen", "画笔：自由手绘线条"),
      ("荧光笔", "highlighter", "荧光笔：半透明涂抹高亮"),
      ("文字", "text", "文字：点击后输入文字标注"),
      ("序号", "numbering", "序号：依次点击标注编号"),
      ("马赛克", "mosaic", "马赛克：像素块遮挡"),
      ("模糊", "blur", "模糊：高斯模糊遮挡"),
      ("屏蔽", "exclude", "屏蔽：白块遮挡敏感区域（不进识别）"),
      ("去水印", "inpaint", "去水印：框选后智能修补"),
    ];

    /// <summary>
    /// 动作栏默认展示的编辑工具（矩形/椭圆/荧光笔/箭头/文字/马赛克/
    /// 序号）：完整全集见 <see cref="SelectionEditToolRow"/>，其余工具
    /// （画笔/模糊/屏蔽/去水印）经编辑现场族菜单可达。全集合的可配置
    /// 显隐与排序由后续设置项提供；当前为固定默认序列。
    /// </summary>
    internal static readonly string[] DefaultSelectionTools =
    [
      "rectangle",
      "ellipse",
      "highlighter",
      "arrow",
      "text",
      "mosaic",
      "numbering",
    ];

    private const long MaximumCaptureBytes = 256L << 20;
    private const int VirtualScreenX = 76;
    private const int VirtualScreenY = 77;
    private const int VirtualScreenWidth = 78;
    private const int VirtualScreenHeight = 79;
    private readonly Func<nint> _ownerWindow = ownerWindow ?? throw new ArgumentNullException(nameof(ownerWindow));

  internal static ScreenRegionSelection CreateScrollingSelection(PhysicalRectangle bounds, CapturedFrame frame) =>
      new(bounds, frame.Pixels, frame.Stride, PixelHeight: frame.Height, PixelWidth: frame.Width);
    public Task<ScreenRegionSelection?> PickAsync(CancellationToken cancellationToken) =>
        PickAsyncCore(null, cancellationToken);

    public Task<ScreenRegionSelection?> PickAsync(
        ScreenshotSelectionActions actions,
        CancellationToken cancellationToken) =>
        PickAsyncCore(actions ?? throw new ArgumentNullException(nameof(actions)), cancellationToken);

    private async Task<ScreenRegionSelection?> PickAsyncCore(
        ScreenshotSelectionActions? selectionActions,
        CancellationToken cancellationToken)
    {
        nint owner = _ownerWindow();
        bool visible = IsWindowVisible(owner);
        bool minimized = IsIconic(owner);
        nint foreground = GetForegroundWindow();
        ScreenshotCaptureScene? scene = null;
        ShowWindow(owner, 0);
        try
        {
            await Task.Delay(180, cancellationToken);
            PhysicalRectangle desktop = GetVirtualDesktop();
            LastRegionCapture frozenLayout = CapturePreferencesStore.SnapshotRegion(desktop, _queryMonitors());
            SmartScreenCandidates candidates = SmartScreenCandidates.Capture(desktop);
            await using var capture = new ScreenCaptureService(
                Guid.NewGuid(), _captureNative, new GdiScreenCursorOverlay());
            // #236 光标选项对框选/延时链路同样生效：冻结底图即最终裁剪来源。
            CapturedFrame? frame = capture.Capture(
                desktop,
                TimeSpan.FromMinutes(1),
                _preferences?.Load().IncludeCursor ?? false);
            byte[] desktopBgra = capture.Read(frame);
            EnsureFrozenLayoutCurrent(frozenLayout, _queryMonitors);
            byte[] desktopBmp = EncodeTopDownBmp(
                desktopBgra,
                desktop.Width,
                desktop.Height,
                frame.Stride);
            BitmapImage? background = await LoadBitmapAsync(
                desktopBmp,
                desktop.Width,
                desktop.Height);
            OverlaySelection? selection = await ShowOverlayAsync(
                desktop,
                background,
                desktopBgra,
                desktopBmp,
                candidates,
                keepForEditing: !scrolling,
                cancellationToken,
                automaticSelection: _automaticSelection,
                selectionActions: selectionActions,
                frozenLayout: frozenLayout,
                queryMonitors: _queryMonitors);
            if (selection is null)
            {
                return null;
            }

            PhysicalRectangle selected = selection.Bounds;
            scene = selection.Scene;
            EnsureFrozenLayoutCurrent(frozenLayout, _queryMonitors);
            // 长截图（专用入口或动作栏 ScrollCapture）都复用当前已固化的选区
            // 直接滚动采集，不再弹二次框选；冻结桌面只用于选区，拼接前释放。
            if (scrolling || selection.SelectionAction is ScreenshotSelectionAction.ScrollCapture)
            {
                // The frozen desktop is only for selection, not a scrolling history.
                frame = null;
                desktopBgra = [];
                desktopBmp = [];
                background = null;
                ScreenRegionSelection? stitched = await ScrollCaptureSession.CaptureAsync(
                    owner, selected, cancellationToken, selection.ScrollOverlay);
                if (stitched is null) return null;
                EnsureFrozenLayoutCurrent(frozenLayout, _queryMonitors);
                scene!.ShowScrollingResult(stitched);
                // The scene backdrop is a solid matte, never a second copy of the desktop.
                scene.SetBackground(EncodeTopDownBmp([40, 33, 29, 255], 1, 1, 4));
                return stitched with
                {
                    CaptureScene = scene,
                    FrozenRegion = frozenLayout with { Bounds = stitched.Bounds },
                };
            }

            byte[] cropped = CropBgra(desktopBgra, desktop, selected);
            return new ScreenRegionSelection(
                selected,
                cropped,
                selected.Width * 4)
            {
                CaptureScene = scene,
                FrozenRegion = frozenLayout with { Bounds = selected },
                SelectionAction = selection.SelectionAction,
                RecognitionModeId = selection.RecognitionModeId,
                RecognitionIntent = selection.RecognitionIntent,
            };
        }
        catch
        {
            scene?.Dispose();
            scene = null;
            throw;
        }
        finally
        {
            void RestoreOwner() => RestoreOwnerState(owner, visible, minimized, foreground);
            // 现场编辑与选区保存接管现有窗口，结束后再恢复截图前的桌面。
            if (scene is null) RestoreOwner();
            else scene.RestoreOwnerOnClose(RestoreOwner);
        }
    }

    /// <summary>
    /// 截图后恢复宿主窗口原状态的实际执行路径：可见→按原形态显示（最小化
    /// SW_SHOWMINNOACTIVE=7；非最小化时，原本前台用 SW_SHOW=5 激活，其余用
    /// SW_SHOWNA=8 不激活）；原本隐藏
    /// （托盘）→保持隐藏；截图前前台非空句柄时恢复其前台。production
    /// finally 与无 Runtime 的窗口恢复自检共用同一方法。
    /// </summary>
    internal static void RestoreOwnerState(nint owner, bool visible, bool minimized, nint foreground)
    {
        // 原本就是前台的宿主应在显示时激活；先 SHOWNA 再抢前台可能被 Windows 拒绝。
        if (visible) ShowWindow(owner, minimized ? 7 : foreground == owner ? 5 : 8);
        if (foreground != 0) SetForegroundWindow(foreground);
    }

    /// <summary>
    /// 无 Runtime 的窗口恢复自检（web-ready 隔离 smoke 调用）：只创建并操作
    /// 自检自身的 WinUI 窗口（初次显示会激活该自建窗口），依次验证普通
    /// 可见、最小化、原本隐藏三态经 <see cref="RestoreOwnerState"/> 的真实
    /// IsWindowVisible/IsIconic 恢复。不采样用户桌面；恢复方法前台传 0，
    /// 不恢复/检查任何外部窗口前台（前台物理一致性 UNVERIFIED）。
    /// </summary>
    internal static async Task VerifyOwnerRestoreSelfCheckAsync(CancellationToken cancellationToken)
    {
        var window = new Window { Content = new Grid() };
        try
        {
            window.AppWindow.Resize(new SizeInt32(240, 160));
            window.Activate();
            nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
            await WaitForSelfCheckStateAsync(
                () => IsWindowVisible(handle) && !IsIconic(handle), "自检窗口初始可见", cancellationToken);

            // 原本可见+普通：隐藏后按 SW_SHOWNA 恢复为可见非最小化。
            ShowWindow(handle, 0);
            await WaitForSelfCheckStateAsync(() => !IsWindowVisible(handle), "自检窗口隐藏", cancellationToken);
            RestoreOwnerState(handle, visible: true, minimized: false, foreground: 0);
            await WaitForSelfCheckStateAsync(
                () => IsWindowVisible(handle) && !IsIconic(handle), "普通可见状态恢复", cancellationToken);

            // 原本可见+最小化：隐藏后按 SW_SHOWMINNOACTIVE 恢复为可见且最小化。
            ShowWindow(handle, 6);
            await WaitForSelfCheckStateAsync(() => IsIconic(handle), "自检窗口最小化", cancellationToken);
            ShowWindow(handle, 0);
            await WaitForSelfCheckStateAsync(() => !IsWindowVisible(handle), "自检窗口再次隐藏", cancellationToken);
            RestoreOwnerState(handle, visible: true, minimized: true, foreground: 0);
            await WaitForSelfCheckStateAsync(
                () => IsWindowVisible(handle) && IsIconic(handle), "最小化状态恢复", cancellationToken);

            // 原本隐藏（托盘）：恢复调用后保持隐藏。准备阶段用 SW_RESTORE
            // 明确解除最小化回到普通可见（SW_SHOWNA 不保证解除最小化），
            // 以便“保持隐藏”结果可区分于未变化；仅自检准备，生产恢复语义
            // 仍保留最小化形态，仅原本前台的非最小化宿主随显示激活。
            ShowWindow(handle, 9);
            await WaitForSelfCheckStateAsync(
                () => IsWindowVisible(handle) && !IsIconic(handle), "自检窗口回到普通可见", cancellationToken);
            ShowWindow(handle, 0);
            await WaitForSelfCheckStateAsync(() => !IsWindowVisible(handle), "自检窗口第三次隐藏", cancellationToken);
            RestoreOwnerState(handle, visible: false, minimized: false, foreground: 0);
            await WaitForSelfCheckStateAsync(() => !IsWindowVisible(handle), "托盘隐藏保持隐藏", cancellationToken);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task WaitForSelfCheckStateAsync(
        Func<bool> state, string description, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if (state()) return;
            await Task.Delay(100, cancellationToken);
        }
        throw new InvalidOperationException($"窗口恢复自检未达到预期状态：{description}。");
    }

  private sealed record OverlaySelection(
    PhysicalRectangle Bounds,
    ScreenshotCaptureScene? Scene,
    ScreenshotSelectionAction? SelectionAction = null,
    string? RecognitionModeId = null,
    ScreenshotRecognitionIntent? RecognitionIntent = null,
    Window? ScrollOverlay = null);

  // 自检仅复用已经捕获的 synthetic 子窗口像素，不采样其他桌面区域。
  internal static async Task<ScreenshotCaptureScene> CreateSyntheticSceneAsync(
    PhysicalRectangle bounds, byte[] pixels, int stride, CancellationToken cancellationToken,
    Action<string>? recordStage = null)
  {
    byte[] desktopBmp = EncodeTopDownBmp(pixels, bounds.Width, bounds.Height, stride);
    BitmapImage background = await LoadBitmapAsync(desktopBmp, bounds.Width, bounds.Height);
    recordStage?.Invoke("background_loaded");
    SmartScreenCandidates candidates = SmartScreenCandidates.Capture(bounds);
    recordStage?.Invoke("candidates_ready");
    OverlaySelection? selected = await ShowOverlayAsync(bounds, background, pixels, desktopBmp,
      candidates, keepForEditing: true, cancellationToken,
      automaticSelection: true);
    ScreenshotCaptureScene scene = selected?.Scene ??
      throw new InvalidOperationException("Synthetic screenshot overlay was cancelled.");
    scene.RestoreOwnerOnClose(static () => { });
    return scene;
  }

  internal static async Task VerifyFrozenBackgroundHandoffSelfCheckAsync()
  {
    var bounds = new PhysicalRectangle(40, 40, 320, 120);
    byte[] pixels = new byte[bounds.Width * bounds.Height * 4];
    for (int offset = 0; offset < pixels.Length; offset += 4)
    {
      pixels[offset] = (byte)(offset % 251);
      pixels[offset + 1] = 67;
      pixels[offset + 2] = 191;
      pixels[offset + 3] = (byte)(offset % 256);
    }
    byte[] bmp = EncodeTopDownBmp(pixels, bounds.Width, bounds.Height, bounds.Width * 4);
    BitmapImage background = await LoadBitmapAsync(bmp, bounds.Width, bounds.Height);
    OverlaySelection? selected = await ShowOverlayAsync(bounds, background, pixels, bmp,
      SmartScreenCandidates.Capture(bounds), keepForEditing: true, CancellationToken.None,
      automaticSelection: true);
    using ScreenshotCaptureScene scene = selected?.Scene ??
      throw new InvalidOperationException("Frozen background scene was cancelled.");
    byte[] claimed = scene.TakeBackground() ??
      throw new InvalidOperationException("Frozen background was not transferred.");
    int buffers = ReferenceEquals(bmp, claimed) ? 1 : 2;
    CaptureUiSmokeTrace.Stage($"frozen-background.buffers={buffers}.bytes={bmp.Length * buffers}");
    if (buffers != 1)
      throw new InvalidOperationException($"Frozen background handoff allocated {buffers} BMP buffers ({bmp.Length * buffers} bytes).");
    if (!claimed.AsSpan(54).SequenceEqual(pixels) || background.PixelWidth != bounds.Width ||
        background.PixelHeight != bounds.Height || scene.TakeBackground() is not null)
      throw new InvalidOperationException("Frozen pixels, physical resolution or single transfer changed.");
    scene.SetBackground(bmp);
    scene.Dispose();
    if (scene.TakeBackground() is not null || scene.Root.Children.Count != 0)
      throw new InvalidOperationException("Closed capture retained its background.");
  }

  internal static async Task VerifySaveOwnerHandoffSelfCheckAsync()
  {
    var bounds = new PhysicalRectangle(40, 40, 320, 120);
    byte[] pixels = new byte[bounds.Width * bounds.Height * 4];
    byte[] bmp = EncodeTopDownBmp(pixels, bounds.Width, bounds.Height, bounds.Width * 4);
    BitmapImage background = await LoadBitmapAsync(bmp, bounds.Width, bounds.Height);
    OverlaySelection? selected = await ShowOverlayAsync(bounds, background, pixels, bmp,
      SmartScreenCandidates.Capture(bounds), keepForEditing: true, CancellationToken.None,
      automaticSelection: true, automaticAction: ScreenshotSelectionAction.Save);
    using ScreenshotCaptureScene scene = selected?.Scene ??
      throw new InvalidOperationException("Save did not retain the selection window as its picker owner.");
    nint handle = scene.Handle;
    if (selected?.SelectionAction is not ScreenshotSelectionAction.Save || !IsWindowVisible(handle) ||
        scene.TakeBackground() is not null || scene.Root.Children.Count != 1 ||
        scene.Root.Children[0] is not Image)
      throw new InvalidOperationException("The save handoff must keep a visible window with only the frozen image.");

    int restores = 0;
    scene.RestoreOwnerOnClose(() => restores++);
    scene.Dispose();
    scene.Dispose();
    if (IsWindowVisible(handle) || scene.Root.Children.Count != 0 || restores != 1)
      throw new InvalidOperationException("Closing the save owner did not release its background and restore its owner once.");
  }

  internal static void EnsureFrozenLayoutCurrent(
      LastRegionCapture frozen, Func<IReadOnlyList<ScreenMonitorTarget>> queryMonitors)
  {
    if (!CapturePreferencesStore.IsLastRegionUsable(frozen, queryMonitors(), GetVirtualDesktop()))
      throw new CaptureValidationException(
        CaptureRefusal.LayoutChanged, "截图期间显示器布局已变化，请重新框选。");
  }

  private static async Task<OverlaySelection?> ShowOverlayAsync(
    PhysicalRectangle desktop,
    BitmapImage background,
    byte[] pixels,
    byte[] desktopBmp,
    SmartScreenCandidates candidates,
    bool keepForEditing,
    CancellationToken cancellationToken,
    bool automaticSelection = false,
    ScreenshotSelectionActions? selectionActions = null,
    LastRegionCapture? frozenLayout = null,
    Func<IReadOnlyList<ScreenMonitorTarget>>? queryMonitors = null,
    ScreenshotSelectionAction automaticAction = ScreenshotSelectionAction.Edit)
  {
    // 普通入口：稳定选区后显示动作栏；专用直接入口保持既有立即确认。
    bool ordinary = selectionActions is not null;
    IReadOnlyList<ScreenshotRecognitionModeEntry> modeEntries =
      selectionActions?.Modes ?? [];
    var completion = new TaskCompletionSource<OverlaySelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
    Windows.Foundation.TypedEventHandler<object, WindowEventArgs> closeHandler =
      (_, _) => completion.TrySetResult(null);
    var session = new ScreenSelectionSession(desktop.Width, desktop.Height);
    string? initialTool = null;
    var overlay = new Window();
    var root = new Grid { RequestedTheme = selectionActions?.Theme switch
    {
      WorkbenchTheme.Light => ElementTheme.Light,
      WorkbenchTheme.Dark => ElementTheme.Dark,
      _ => ElementTheme.Default,
    } };
    root.Children.Add(new Image { Source = background, Stretch = Stretch.Fill });
    var canvas = new SelectionCanvas { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    root.Children.Add(canvas);
    // Four shades leave the selected pixels unobscured.
    Rectangle[] shades = Enumerable.Range(0, 4).Select(_ => new Rectangle
    {
      Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(90, 0, 0, 0)),
      IsHitTestVisible = false,
    }).ToArray();
    foreach (Rectangle shade in shades) canvas.Children.Add(shade);
    var contrast = new Rectangle
    {
      Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(220, 0, 37, 65)),
      StrokeThickness = 3,
      IsHitTestVisible = false,
      Visibility = Visibility.Collapsed,
    };
    canvas.Children.Add(contrast);
    var selection = new Rectangle
    {
      Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 224, 255)),
      StrokeThickness = 2,
      IsHitTestVisible = false,
      Visibility = Visibility.Collapsed,
    };
    canvas.Children.Add(selection);
    Rectangle[] handles = Enumerable.Range(0, 8).Select(_ => new Rectangle
    {
      Width = 7,
      Height = 7,
      Fill = new SolidColorBrush(Microsoft.UI.Colors.White),
      IsHitTestVisible = false,
      Visibility = Visibility.Collapsed,
    }).ToArray();
    foreach (Rectangle handle in handles) canvas.Children.Add(handle);
    var sizeLabel = new TextBlock();
    // 控件依可用宽度换行；选中工具进入 Web 编辑后，才出现对应属性。
    var toolbarRowMain = new SelectionToolbarPanel();
    var toolbarScroll = new ScrollViewer
    {
      Content = toolbarRowMain,
      HorizontalScrollMode = ScrollMode.Disabled,
      HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
      VerticalScrollMode = ScrollMode.Enabled,
      VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
    var panelBorder = new Border
    {
      Padding = new Thickness(6),
      CornerRadius = new CornerRadius(8),
      BorderThickness = new Thickness(1),
      BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(80, 128, 128, 128)),
      Child = toolbarScroll,
    };
    sizeLabel.IsHitTestVisible = false;
    canvas.Children.Add(panelBorder);
    Button AddButton(string name, Action action, Panel row, string? tooltip = null)
    {
      var button = new Button
      {
        Content = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis },
        Height = 32,
        FontSize = 14,
        CornerRadius = new CornerRadius(6),
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        Padding = new Thickness(8, 0, 8, 0),
      };
      AutomationProperties.SetName(button, name);
      ToolTipService.SetToolTip(button, tooltip ?? name);
      button.Click += (_, _) => action();
      row.Children.Add(button);
      return button;
    }
    void AddSeparator(Panel row)
    {
      row.Children.Add(new Rectangle
      {
        Width = 1,
        Height = 18,
        Margin = new Thickness(5, 7, 5, 7),
        Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(110, 128, 128, 128)),
        IsHitTestVisible = false,
      });
    }
    uint? activePointerId = null;
    Button confirm = null!;
    Button undo = null!;
    Button redo = null!;
    SmartScreenCandidates.Window? hoveredWindow = null;
    PhysicalPoint hoveredPoint = default;
    long hoverGeneration = 0;
    var motion = new SmartPreviewMotion();
    bool animationsEnabled = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
    bool watchingMotion = false;
    bool diagnoseSmartQueries = Environment.GetEnvironmentVariable("VIBEOCR_SELF_TEST_SMOKE") == "native-actions-e2e";
    bool queryWaiting = false;
    bool uiaTimedOut = false;
    bool confirming = false;
    IReadOnlyList<SmartControlCandidate> previewControls = [];
    IReadOnlyList<PhysicalRectangle> previewEdges = [];
    List<SmartControlCandidate> VisibleControls(
      SmartScreenCandidates.Window window, IReadOnlyList<SmartControlCandidate> controls)
    {
      var visible = new List<SmartControlCandidate>();
      foreach (SmartControlCandidate control in controls)
      {
        if (candidates.ClipToCapture(control.Bounds, window) is { } clipped)
          visible.Add(control with { Bounds = clipped });
      }
      return visible;
    }
    void QueueControlQuery()
    {
      if (queryWaiting || uiaTimedOut || confirming || completion.Task.IsCompleted ||
          hoveredWindow is null || session.ManualOnly ||
          session.Selection is not null || session.IsPointerActive)
      {
        if (diagnoseSmartQueries)
          AppLog.Info($"Smart query skipped: window={hoveredWindow?.Handle} point={hoveredPoint} generation={hoverGeneration} waiting={queryWaiting} timedOut={uiaTimedOut} confirming={confirming} completed={completion.Task.IsCompleted} manual={session.ManualOnly} selection={session.Selection} pointerActive={session.IsPointerActive}");
        return;
      }
      _ = QueryControlsAsync();
    }
    async Task QueryControlsAsync()
    {
      SmartScreenCandidates.Window window = hoveredWindow!;
      PhysicalPoint point = hoveredPoint;
      long generation = hoverGeneration;
      queryWaiting = true;
      if (diagnoseSmartQueries)
        AppLog.Info($"Smart query started: window={window.Handle} bounds={window.Bounds} point={point} generation={generation}");
      System.Diagnostics.Stopwatch? queryTimer = diagnoseSmartQueries ? System.Diagnostics.Stopwatch.StartNew() : null;
      IReadOnlyList<SmartControlCandidate> controls;
      bool timedOut = false;
      try
      {
        controls = await SmartControlQuery.Shared
          .QueryAsync(window.Handle, point, window.Bounds)
          .WaitAsync(TimeSpan.FromMilliseconds(200));
      }
      catch (TimeoutException)
      {
        timedOut = true;
        controls = [];
      }
      queryTimer?.Stop();
      if (diagnoseSmartQueries)
        AppLog.Info($"Smart query completed: window={window.Handle} point={point} generation={generation} elapsedMs={queryTimer!.Elapsed.TotalMilliseconds:F3} count={controls.Count} timedOut={timedOut}");
      root.DispatcherQueue.TryEnqueue(() =>
      {
        queryWaiting = false;
        bool accepted = false;
        if (timedOut) uiaTimedOut = true;
        if (!timedOut && generation == hoverGeneration && !confirming &&
            !completion.Task.IsCompleted && !session.ManualOnly &&
            session.Selection is null && !session.IsPointerActive &&
            candidates.IsCurrent(window, SmartScreenCandidates.CurrentDesktop(),
              SmartScreenCandidates.TryReadWindowBounds) &&
            candidates.ClipToCapture(window.Bounds, window) is { } clippedWindow)
        {
          var regions = new List<PhysicalRectangle>(previewEdges) { candidates.ToLocal(clippedWindow) };
          previewControls = VisibleControls(window, controls);
          foreach (SmartControlCandidate control in previewControls)
            regions.Add(candidates.ToLocal(control.Bounds));
          session.SetPreview(regions);
          accepted = true;
          Render();
        }
        if (diagnoseSmartQueries)
        {
          string reason = accepted ? "accepted" : timedOut ? "timeout" :
            generation != hoverGeneration ? "generation-changed" : confirming ? "confirming" :
            completion.Task.IsCompleted ? "completed" : session.ManualOnly ? "manual-only" :
            session.Selection is not null ? "manual-selection" : session.IsPointerActive ? "pointer-active" :
            "window-stale-or-unclippable";
          AppLog.Info($"Smart query callback: window={window.Handle} point={point} generation={generation} currentGeneration={hoverGeneration} elapsedMs={queryTimer!.Elapsed.TotalMilliseconds:F3} count={controls.Count} visibleCount={previewControls.Count} timedOut={timedOut} accepted={accepted} reason={reason}");
        }
        if (generation != hoverGeneration) QueueControlQuery();
      });
    }
    void UpdateSmartPreview(PhysicalPoint local)
    {
      PhysicalPoint point = new(checked(local.X + desktop.X), checked(local.Y + desktop.Y));
      SmartScreenCandidates.Window? window = candidates.Hit(point);
      PhysicalRectangle? clipped = window is not null &&
        candidates.IsCurrent(window, SmartScreenCandidates.CurrentDesktop(),
          SmartScreenCandidates.TryReadWindowBounds)
        ? candidates.ClipToCapture(window.Bounds, window) : null;
      // Repeated PointerMoved events must not discard the current Tab-selected control.
      if ((window is null || clipped is not null) && window == hoveredWindow &&
          point == hoveredPoint && session.ActiveSelection is not null) return;
      hoverGeneration++;
      previewControls = [];
      hoveredPoint = point;
      previewEdges = ScreenEdgeCandidates.Find(pixels, desktop.Width, desktop.Height, desktop.Width * 4, local);
      if (clipped is { } windowBounds)
        previewEdges = previewEdges.Where(region => region != candidates.ToLocal(windowBounds)).ToArray();
      session.ClearPreview();
      if (window is null || clipped is not { } bounds)
      {
        hoveredWindow = null;
        session.SetPreview(previewEdges);
      }
      else
      {
        hoveredWindow = window;
        session.SetPreview((VibeOCR.Platform.Windows.PhysicalRectangle[])[.. previewEdges, candidates.ToLocal(bounds)]);
        QueueControlQuery();
      }
    }
    void Finish(
        bool accept,
        ScreenshotSelectionAction action = ScreenshotSelectionAction.Edit,
        string? recognitionModeId = null,
        ScreenshotRecognitionIntent? recognitionIntent = null) =>
      _ = FinishAsync(accept, action, recognitionModeId, recognitionIntent: recognitionIntent);
    void CompleteSelection(
        bool accept,
        ScreenshotSelectionAction action = ScreenshotSelectionAction.Edit,
        string? recognitionModeId = null,
        ScreenshotRecognitionIntent? recognitionIntent = null)
    {
      if (completion.Task.IsCompleted) return;
      if (accept && frozenLayout is not null)
      {
        try
        {
          EnsureFrozenLayoutCurrent(frozenLayout, queryMonitors ?? ScreenTargetQuery.EnumerateMonitors);
        }
        catch (CaptureValidationException error)
        {
          completion.TrySetException(error);
          overlay.Close();
          return;
        }
      }
      if (accept && motion.Animating) Render(snap: true);
      PhysicalRectangle? result = accept && session.ActiveSelection is { } rect
          ? rect with { X = rect.X + desktop.X, Y = rect.Y + desktop.Y } : null;
      if (result is { } bounds && action is ScreenshotSelectionAction.Edit && keepForEditing)
      {
        overlay.Closed -= closeHandler;
        canvas.ReleasePointerCaptures();
        // 保留已呈现的冻结背景及其父级，避免编辑交接时重新挂载整屏纹理。
        Grid sceneRoot = root;

        var sceneShade = new Canvas { IsHitTestVisible = false };
        foreach (Rectangle shade in shades.Append(selection))
        {
          canvas.Children.Remove(shade);
          sceneShade.Children.Add(shade);
        }
        sceneRoot.Children.Remove(canvas);
        sceneRoot.Children.Add(sceneShade);
        if (initialTool is not null)
        {
          string label = SelectionEditToolRow.First(row => row.Tool == initialTool).Label;
          canvas.Children.Remove(panelBorder);
          panelBorder.Child = new TextBlock { Text = $"正在打开{label}工具…" };
          sceneShade.Children.Add(panelBorder);
        }
        var scene = new ScreenshotCaptureScene(overlay, sceneRoot, desktop, bounds)
        {
          InitialTool = initialTool,
          ToolLoadingHint = initialTool is null ? null : panelBorder,
        };
        // 初次编码的冻结底图仅移交所有权，不再构造第二个等价整屏 BMP。
        scene.SetBackground(desktopBmp);
        completion.TrySetResult(new OverlaySelection(bounds, scene));
      }
      else if (result is { } scrollingBounds && (action is ScreenshotSelectionAction.ScrollCapture || !keepForEditing))
      {
        // 长截图把同一选区窗口移交给实时工具栏，冻结背景不再留在屏幕上。
        overlay.Closed -= closeHandler;
        canvas.ReleasePointerCaptures();
        root.Children.Clear();
        var scrollScene = new ScreenshotCaptureScene(overlay, root, desktop, scrollingBounds);
        completion.TrySetResult(new OverlaySelection(scrollingBounds, scrollScene, action,
          recognitionModeId, recognitionIntent, overlay));
      }
      else if (result is { } saveBounds && action is ScreenshotSelectionAction.Save)
      {
        // 保持发起保存的窗口在场，供系统对话框使用；只保留已呈现的底图。
        overlay.Closed -= closeHandler;
        var saveScene = new ScreenshotCaptureScene(overlay, root, desktop, saveBounds);
        completion.TrySetResult(new OverlaySelection(saveBounds, saveScene, action));
        canvas.ReleasePointerCaptures();
        root.Children.Remove(canvas);
      }
      else if (result is { } accepted)
      {
        // 非编辑动作不需要冻结现场：直接关闭选区窗口，交回截图前的桌面。
        completion.TrySetResult(new OverlaySelection(accepted, null,
          action is ScreenshotSelectionAction.Edit ? null : action, recognitionModeId, recognitionIntent));
        overlay.Close();
      }
      else
      {
        completion.TrySetResult(null);
        overlay.Close();
      }
    }
    async Task FinishAsync(
      bool accept,
      ScreenshotSelectionAction action = ScreenshotSelectionAction.Edit,
      string? recognitionModeId = null,
      bool fixSelectionOnly = false,
      ScreenshotRecognitionIntent? recognitionIntent = null)
    {
      if (completion.Task.IsCompleted || (accept && (confirming || !session.CanConfirm))) return;
      // 普通入口的单击确认只固化候选进入动作阶段；直接入口完成选区。
      void Confirmed()
      {
        if (fixSelectionOnly)
        {
          session.ConfirmPreview();
          Render();
        }
        else
        {
          CompleteSelection(true, action, recognitionModeId, recognitionIntent);
        }
      }
      if (accept && SmartScreenCandidates.CurrentDesktop() != desktop)
      {
        Finish(false);
        return;
      }
      if (accept && session.Selection is null && hoveredWindow is { } window &&
          !candidates.IsCurrent(window, desktop, SmartScreenCandidates.TryReadWindowBounds))
      {
        session.ClearPreview();
        Render();
        return;
      }
      if (accept && session.Selection is null && session.PreviewIndex > previewEdges.Count &&
          hoveredWindow is { } controlWindow)
      {
        confirming = true;
        Render();
        long generation = hoverGeneration;
        int selectedIndex = session.PreviewIndex - previewEdges.Count - 1;
        PhysicalRectangle? expected = session.ActiveSelection;
        IReadOnlyList<SmartControlCandidate> before = previewControls;
        IReadOnlyList<SmartControlCandidate> refreshed;
        bool timedOut = false;
        try
        {
          refreshed = await SmartControlQuery.Shared
            .QueryAsync(controlWindow.Handle, hoveredPoint, controlWindow.Bounds)
            .WaitAsync(TimeSpan.FromMilliseconds(200));
        }
        catch (TimeoutException)
        {
          timedOut = true;
          refreshed = [];
        }
        root.DispatcherQueue.TryEnqueue(() =>
        {
          confirming = false;
          if (timedOut) uiaTimedOut = true;
          if (completion.Task.IsCompleted || generation != hoverGeneration ||
              session.Selection is not null || session.ManualOnly ||
              session.ActiveSelection != expected)
            return;
          IReadOnlyList<SmartControlCandidate> after = VisibleControls(controlWindow, refreshed);
          if (!candidates.IsCurrent(controlWindow, SmartScreenCandidates.CurrentDesktop(),
                SmartScreenCandidates.TryReadWindowBounds) ||
              !SmartControlCandidate.SamePathThrough(before, after, selectedIndex))
          {
            hoverGeneration++;
            hoveredWindow = null;
            session.ReturnToManual();
            Render();
            return;
          }
          Confirmed();
        });
        return;
      }
      if (fixSelectionOnly)
      {
        Confirmed();
        return;
      }
      CompleteSelection(accept, action, recognitionModeId, recognitionIntent);
    }
    void Back()
    {
      motion.CancelPending();
      if (session.Back()) Finish(false);
      hoverGeneration++;
      hoveredWindow = null;
      previewControls = [];
      activePointerId = null;
      canvas.ReleasePointerCaptures();
    }
    var magnifierCanvas = new Canvas { Width = 99, Height = 99 };
    // 放大镜可见前不需要 121 个像素图元。首次实际取样再创建，随后原位更新。
    SolidColorBrush[] CreateMagnifierPixels()
    {
      SolidColorBrush[] pixelBrushes = Enumerable.Range(0, 121).Select(_ => new SolidColorBrush()).ToArray();
      for (int i = 0; i < pixelBrushes.Length; i++)
      {
        var pixel = new Rectangle { Width = 9, Height = 9, Fill = pixelBrushes[i] };
        Canvas.SetLeft(pixel, i % 11 * 9);
        Canvas.SetTop(pixel, i / 11 * 9);
        magnifierCanvas.Children.Add(pixel);
      }
      var crosshair = new Rectangle
      {
        Width = 11,
        Height = 11,
        Stroke = new SolidColorBrush(Microsoft.UI.Colors.Red),
        StrokeThickness = 2,
      };
      Canvas.SetLeft(crosshair, 44);
      Canvas.SetTop(crosshair, 44);
      magnifierCanvas.Children.Add(crosshair);
      return pixelBrushes;
    }
    var colorLabel = new TextBlock();
    var magnifierPanel = new StackPanel { Spacing = 4 };
    magnifierPanel.Children.Add(magnifierCanvas);
    magnifierPanel.Children.Add(colorLabel);
    var magnifier = new Border
    {
      Child = magnifierPanel,
      Padding = new Thickness(8),
      IsHitTestVisible = false,
      Background = new SolidColorBrush(Windows.UI.Color.FromArgb(245, 24, 24, 24)),
      Visibility = Visibility.Collapsed,
    };
    canvas.Children.Add(magnifier);
    void ApplyTheme()
    {
      var colors = VibeOCR.App.Features.FloatingToolbar.FloatingToolbarWindow.ResolveChromeColors(
        root.ActualTheme == ElementTheme.Dark);
      bool dark = root.ActualTheme == ElementTheme.Dark;
      toolbarRowMain.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(
        dark ? Windows.UI.Color.FromArgb(255, 30, 64, 175) : Windows.UI.Color.FromArgb(255, 219, 234, 254));
      toolbarRowMain.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(
        dark ? Microsoft.UI.Colors.White : Windows.UI.Color.FromArgb(255, 30, 64, 175));
      toolbarRowMain.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(
        dark ? Windows.UI.Color.FromArgb(255, 29, 78, 216) : Windows.UI.Color.FromArgb(255, 191, 219, 254));
      toolbarRowMain.Resources["ButtonForegroundPressed"] = toolbarRowMain.Resources["ButtonForegroundPointerOver"];
      panelBorder.Background = new SolidColorBrush(colors.Background);
      magnifier.Background = new SolidColorBrush(colors.Background);
    }
    void OnPickerThemeChanged(FrameworkElement sender, object args) => ApplyTheme();
    root.ActualThemeChanged += OnPickerThemeChanged;
    ApplyTheme();
    SolidColorBrush[]? magnifierPixels = null;
    bool showMagnifier = true;
    string? colorHex = null;
    Windows.Foundation.Point? lastPoint = null;
    Border Caption(TextBlock label)
    {
      label.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
      label.FontSize = 13;
      var caption = new Border
      {
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(242, 22, 27, 36)),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 5, 10, 5),
        Child = label,
        IsHitTestVisible = false,
      };
      canvas.Children.Add(caption);
      return caption;
    }
    var shortcuts = new TextBlock
    {
      Text = $"Esc 退出    Enter {(ordinary ? "编辑" : "确认")}    Tab 智能候选    M 放大镜    方向键微调    右键重选",
      TextWrapping = TextWrapping.Wrap,
      TextAlignment = TextAlignment.Center,
    };
    Border shortcutBar = Caption(shortcuts);
    AutomationProperties.SetName(shortcutBar, shortcuts.Text);
    Border sizeBadge = Caption(sizeLabel);
    // 文字层位于动作栏下方，只参与命中与复制，不进入冻结截图。
    var textSurface = new Canvas { RenderTransform = new ScaleTransform() };
    canvas.Children.Insert(canvas.Children.IndexOf(panelBorder), textSurface);
    PhysicalRectangle? reading = null;
    CancellationTokenSource? readCancellation = null;

    async Task ReadSelectionAsync(PhysicalRectangle area, CancellationTokenSource request)
    {
      using (request)
      {
        try
        {
          await Task.Delay(400, request.Token);
          if (completion.Task.IsCompleted) return;
          byte[] source = pixels;
          byte[] bmp = await Task.Run(() => EncodeTopDownBmp(
            CropBgra(source, desktop with { X = 0, Y = 0 }, area),
            area.Width, area.Height, checked(area.Width * 4)), request.Token);
          request.Token.ThrowIfCancellationRequested();
          var lines = await selectionActions!.ReadText!(bmp, request.Token);
          if (request.IsCancellationRequested || completion.Task.IsCompleted || lines is null) return;
          foreach (var line in lines)
          {
            var label = new TextBlock
            {
              Text = line.Text,
              Foreground = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
              IsTextSelectionEnabled = true,
              IsTextScaleFactorEnabled = false,
            };
            var box = new Viewbox
            {
              Stretch = Stretch.Fill, Child = label,
              Width = (line.X2 - line.X1) * area.Width / 1000,
              Height = (line.Y2 - line.Y1) * area.Height / 1000,
            };
            Canvas.SetLeft(box, line.X1 * area.Width / 1000);
            Canvas.SetTop(box, line.Y1 * area.Height / 1000);
            textSurface.Children.Add(box);
          }
          if (lines.Count > 0) Render();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
          AppLog.Info($"Selection text unavailable: {error.GetType().Name}");
        }
        finally
        {
          if (readCancellation == request) readCancellation = null;
        }
      }
    }
    // 编辑工具和宿主提供的识别模式直接展示，选择工具后原位进入对应编辑状态。
    // 按钮一律以简短中文文字区分语义并携带 tooltip 补充说明；
    // 复制/保存/钉图复用既有本地输出。直接入口保持旧工具条。
    // 动作栏默认仅展示 DefaultSelectionTools（高频子集）；画笔/模糊/
    // 屏蔽/去水印经编辑现场的族菜单可达，不占框选动作栏宽度。
    List<Button> selectionActionButtons = [];
    if (ordinary)
    {
      // 宿主配置的有序子集优先（设置项驱动）；未配置回默认高频序列。
      IEnumerable<string> toolbarTools = selectionActions?.Tools is { Count: > 0 } configured
        ? configured : DefaultSelectionTools;
      foreach (string toolId in toolbarTools)
      {
        (string label, string tool, string tip) = SelectionEditToolRow
          .SingleOrDefault(row => row.Tool == toolId);
        if (tool is null) continue; // 未知 id 静默跳过（词汇表契约保护）。
        selectionActionButtons.Add(
          AddButton(label, () => { initialTool = tool; Finish(true); }, toolbarRowMain, tip));
      }
      AddSeparator(toolbarRowMain);
      if (modeEntries.Count == 0)
      {
        // 防御性兜底：宿主正常下发文字与表格两个分类条目。
        var unavailable = AddButton("识别模式未就绪", () => { }, toolbarRowMain);
        unavailable.IsEnabled = false;
      }
      else
      {
        foreach (ScreenshotRecognitionModeEntry entry in modeEntries)
        {
          bool ready = string.Equals(entry.Availability, "ready", StringComparison.Ordinal) || entry.Intent is not null;
          string modeId = entry.ModeId;
          Button item = AddButton(
            entry.DisplayName, () => Finish(true, ScreenshotSelectionAction.Recognize, modeId, entry.Intent),
            toolbarRowMain);
          item.IsEnabled = ready;
          if (ready) selectionActionButtons.Add(item);
          // 提示/高亮清晰：可点击时用宿主 Hint（文字按钮携带引擎名），
          // 禁用时同时携带名称与原因，指明在设置中修复。
          if (entry.Hint is { } hint && ready) ToolTipService.SetToolTip(item, hint);
          else if (!ready)
          {
            toolbarRowMain.Children.Remove(item);
            toolbarRowMain.Children.Add(ExplainUnavailableAction(item,
              entry.Hint ?? $"{entry.DisplayName}：{UnavailableReason(entry.Availability, entry.ReasonCode)}"));
          }
        }
      }
      // 长截图复用当前选区，不再二次框选。
      selectionActionButtons.Add(AddButton("长截图",
        () => Finish(true, ScreenshotSelectionAction.ScrollCapture), toolbarRowMain,
        "长截图：滚动截取当前所选区域"));
      AddSeparator(toolbarRowMain);
      selectionActionButtons.Add(AddButton("复制", () => Finish(true, ScreenshotSelectionAction.Copy),
        toolbarRowMain, "复制：复制所选区域图像"));
      selectionActionButtons.Add(AddButton("保存", () => Finish(true, ScreenshotSelectionAction.Save),
        toolbarRowMain, "保存：保存所选区域图像"));
      selectionActionButtons.Add(AddButton("钉图", () => Finish(true, ScreenshotSelectionAction.Pin),
        toolbarRowMain, "钉图：将所选区域钉在桌面"));
    }
    else
    {
      confirm = AddButton("确认", () => Finish(true), toolbarRowMain);
      undo = AddButton("撤销", session.Undo, toolbarRowMain);
      redo = AddButton("重做", session.Redo, toolbarRowMain);
    }
    // 会话尾部：重选/退出/放大镜开关已移除按钮——右键重选、Esc 退出、
    // M 键切换放大镜均保留，可发现性由统一快捷键提示条
    // 承接，动作栏收敛到 编辑工具+识别+输出。
    foreach (Button button in toolbarRowMain.Children.OfType<Button>())
      button.Click += (_, _) => Render();

    PhysicalPoint ToPhysical(Windows.Foundation.Point point) => new(
        (int)Math.Round(point.X * desktop.Width / Math.Max(1, canvas.ActualWidth)),
        (int)Math.Round(point.Y * desktop.Height / Math.Max(1, canvas.ActualHeight)));
    bool IsOverToolbar(Windows.Foundation.Point point) =>
      !session.IsPointerActive && panelBorder.Visibility == Visibility.Visible &&
      point.X >= Canvas.GetLeft(panelBorder) && point.X < Canvas.GetLeft(panelBorder) + panelBorder.ActualWidth &&
      point.Y >= Canvas.GetTop(panelBorder) && point.Y < Canvas.GetTop(panelBorder) + panelBorder.ActualHeight;
    void UpdateMagnifier(Windows.Foundation.Point point)
    {
      lastPoint = point;
      double pixelsPerDipX = desktop.Width / Math.Max(1, canvas.ActualWidth);
      double pixelsPerDipY = desktop.Height / Math.Max(1, canvas.ActualHeight);
      int handle = session.IsPointerActive ? session.ActiveHandle :
        session.HitHandle(new(point.X, point.Y), pixelsPerDipX, pixelsPerDipY);
      bool overToolbar = IsOverToolbar(point);
      PhysicalPoint local = ToPhysical(point);
      bool inside = session.Selection is { } selected && local.X >= selected.X && local.X < selected.Right &&
        local.Y >= selected.Y && local.Y < selected.Bottom;
      canvas.SetCursor(PointerCursor(handle, overToolbar, inside));
      magnifier.Visibility = showMagnifier && !overToolbar && (!inside || handle >= 0)
        ? Visibility.Visible : Visibility.Collapsed;
      if (magnifier.Visibility != Visibility.Visible) return;
      SolidColorBrush[] pixelBrushes = magnifierPixels ??= CreateMagnifierPixels();
      PhysicalPoint location = session.SamplePoint(ToPhysical(point), handle);
      int x = Math.Clamp(location.X, 0, desktop.Width - 1);
      int y = Math.Clamp(location.Y, 0, desktop.Height - 1);
      for (int i = 0; i < pixelBrushes.Length; i++)
      {
        int px = Math.Clamp(x + i % 11 - 5, 0, desktop.Width - 1);
        int py = Math.Clamp(y + i / 11 - 5, 0, desktop.Height - 1);
        int offset = (py * desktop.Width + px) * 4;
        pixelBrushes[i].Color = Windows.UI.Color.FromArgb(255, pixels[offset + 2], pixels[offset + 1], pixels[offset]);
      }
      Windows.UI.Color color = pixelBrushes[60].Color;
      colorHex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
      colorLabel.Text = $"{desktop.X + x}, {desktop.Y + y}\n{colorHex}\nRGB {color.R}, {color.G}, {color.B}";
      Canvas.SetLeft(magnifier, Math.Max(0, point.X + 24 + 180 > canvas.ActualWidth ? point.X - 180 : point.X + 24));
      Canvas.SetTop(magnifier, Math.Max(0, point.Y + 24 + 190 > canvas.ActualHeight ? point.Y - 190 : point.Y + 24));
    }
    void Place(Rectangle rectangle, double x, double y, double w, double h)
    {
      Canvas.SetLeft(rectangle, x); Canvas.SetTop(rectangle, y);
      rectangle.Width = Math.Max(0, w); rectangle.Height = Math.Max(0, h);
    }
    void WatchMotion(bool active)
    {
      if (active == watchingMotion) return;
      watchingMotion = active;
      if (active) CompositionTarget.Rendering += OnMotionFrame;
      else CompositionTarget.Rendering -= OnMotionFrame;
    }
    void OnMotionFrame(object? sender, object args)
    {
      if (completion.Task.IsCompleted) { WatchMotion(false); return; }
      bool changed = motion.Pending && lastPoint is { } point && Probe(point);
      if (changed) Render();
      else if (motion.Animating) DrawFrame();
      else WatchMotion(motion.Pending);
    }
    bool Probe(Windows.Foundation.Point point, bool immediate = false)
    {
      if (confirming || session.ManualOnly || session.Selection is not null ||
          session.IsPointerActive || IsOverToolbar(point))
      {
        motion.CancelPending();
        return false;
      }
      PhysicalPoint local = ToPhysical(point);
      bool outside = session.ActiveSelection is { } bounds &&
        (local.X < bounds.X || local.X >= bounds.Right || local.Y < bounds.Y || local.Y >= bounds.Bottom);
      if (!motion.ShouldProbe(new(point.X, point.Y), Environment.TickCount64, immediate, outside)) return false;
      UpdateSmartPreview(local);
      return true;
    }
    void DrawFrame(bool snap = false)
    {
      double w = canvas.ActualWidth, h = canvas.ActualHeight;
      double sx = w / desktop.Width, sy = h / desktop.Height;
      PhysicalRectangle? rect = session.ActiveSelection;
      PhysicalRectangle? frame = motion.Frame(rect, Environment.TickCount64,
        animationsEnabled && !snap && !confirming && !session.IsPointerActive && session.Selection is null);
      WatchMotion(motion.Pending || motion.Animating);
      double left = frame?.X * sx ?? 0, top = frame?.Y * sy ?? 0;
      double right = frame?.Right * sx ?? 0, bottom = frame?.Bottom * sy ?? 0;
      Place(shades[0], 0, 0, w, top);
      Place(shades[1], 0, top, left, bottom - top);
      Place(shades[2], right, top, w - right, bottom - top);
      Place(shades[3], 0, bottom, w, h - bottom);
      contrast.Visibility = selection.Visibility = rect is null ? Visibility.Collapsed : Visibility.Visible;
      Place(contrast, left, top, right - left, bottom - top);
      Place(selection, left, top, right - left, bottom - top);
      (double X, double Y)[] points = frame is { } bounds
        ? ScreenSelectionSession.HandlePoints(bounds) : new (double, double)[8];
      for (int i = 0; i < handles.Length; i++)
      {
        handles[i].Visibility = rect is null ? Visibility.Collapsed : Visibility.Visible;
        Canvas.SetLeft(handles[i], points[i].X * sx - 3.5);
        Canvas.SetTop(handles[i], points[i].Y * sy - 3.5);
      }
    }
    void Render(bool snap = false)
    {
      // 交接后的按钮/SizeChanged 回调不得重绘已移交的遮罩。
      if (completion.Task.IsCompleted) return;
      DrawFrame(snap);
      // 工具栏和尺寸标签直接定位到目标区域，避免动画途中扫过鼠标。
      double w = canvas.ActualWidth, h = canvas.ActualHeight;
      double sx = w / desktop.Width, sy = h / desktop.Height;
      PhysicalRectangle? rect = session.ActiveSelection;
      double left = rect?.X * sx ?? 0, top = rect?.Y * sy ?? 0;
      double bottom = rect?.Bottom * sy ?? 0;
      string source = session.Selection is not null ? "手动" :
        session.ActiveSelection is null ? "" :
        session.PreviewIndex < previewEdges.Count ? "边界区域" :
        session.PreviewIndex == previewEdges.Count ? "窗口候选" : $"控件候选 · 层级 {session.PreviewIndex - previewEdges.Count}";
      // 尺寸标签末尾的 Enter 提示是原生 e2e 的 UIA 探针契约
      // （' · W × H px · Enter'），也向用户说明确认方式。
      sizeLabel.Text = rect is { } r
        ? $"{source} · {r.Width} × {r.Height} px · " +
          (ordinary ? "Enter 编辑 / 动作栏选择动作" : "Enter 确认 / 单击")
        : "拖动框选 · 悬停智能取框 · Tab 切换候选";
      if (ordinary)
      {
        // 动作栏仅在选区已固化（拖拽松开或单击确认智能候选）后可操作；
        // 悬停候选不触发动作，避免鼠标移动换图导致选错。
        bool actionable = session.Selection is not null && !confirming;
        foreach (Button button in selectionActionButtons) button.IsEnabled = actionable;
      }
      else
      {
        confirm.IsEnabled = session.CanConfirm && !confirming;
        undo.IsEnabled = session.CanUndo;
        redo.IsEnabled = session.CanRedo;
      }
      PhysicalRectangle? stable = session.IsDragging || selectionActions?.ReadText is null
        ? null : session.Selection;
      if (reading != stable)
      {
        readCancellation?.Cancel();
        textSurface.Children.Clear();
        reading = stable;
        if (stable is { } area)
        {
          readCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
          _ = ReadSelectionAsync(area, readCancellation);
        }
      }
      Canvas.SetLeft(textSurface, left);
      Canvas.SetTop(textSurface, top);
      var textScale = (ScaleTransform)textSurface.RenderTransform;
      textScale.ScaleX = sx;
      textScale.ScaleY = sy;
      if (textSurface.Children.Count > 0) sizeLabel.Text += " · 拖选文字后 Ctrl+C";
      panelBorder.MaxWidth = Math.Max(1, w - 16);
      panelBorder.MaxHeight = Math.Max(1, h - 16);
      panelBorder.Measure(new Windows.Foundation.Size(w, h));
      double pw = panelBorder.DesiredSize.Width, ph = panelBorder.DesiredSize.Height;
      Canvas.SetLeft(panelBorder, Math.Clamp(left, 0, Math.Max(0, w - pw)));
      Canvas.SetTop(panelBorder, rect is null ? Math.Max(0, h - ph - 20) :
          bottom + ph + 12 <= h ? bottom + 12 : Math.Max(0, top - ph - 12));
      // 虚拟桌面下沿可能跨越显示器间的空白区域。按指针所在屏幕居中。
      double x = (lastPoint?.X ?? left) / Math.Max(sx, double.Epsilon) + desktop.X;
      double y = (lastPoint?.Y ?? top) / Math.Max(sy, double.Epsilon) + desktop.Y;
      var monitors = frozenLayout?.Monitors;
      var monitor = monitors?.FirstOrDefault(m => x >= m.X && x < m.X + m.Width &&
        y >= m.Y && y < m.Y + m.Height) ?? monitors?.FirstOrDefault(m => m.IsPrimary);
      double screenLeft = monitor is null ? 0 : (monitor.X - desktop.X) * sx;
      double screenTop = monitor is null ? 0 : (monitor.Y - desktop.Y) * sy;
      double screenWidth = monitor is null ? w : monitor.Width * sx;
      double screenBottom = screenTop + (monitor is null ? h : monitor.Height * sy);
      sizeBadge.MaxWidth = shortcutBar.MaxWidth = Math.Max(1, screenWidth - 16);
      sizeBadge.Measure(new Windows.Foundation.Size(w, h));
      Canvas.SetLeft(sizeBadge, Math.Clamp(left, 0, Math.Max(0, w - sizeBadge.DesiredSize.Width)));
      double panelY = Canvas.GetTop(panelBorder);
      double badgeHeight = sizeBadge.DesiredSize.Height;
      double badgeY = Math.Max(0, top - badgeHeight - 4);
      if (badgeY < panelY + ph && badgeY + badgeHeight > panelY)
        badgeY = panelY >= badgeHeight + 4 ? panelY - badgeHeight - 4 : panelY + ph + 4;
      Canvas.SetTop(sizeBadge, badgeY);
      panelBorder.Visibility = session.IsDragging ? Visibility.Collapsed : Visibility.Visible;
      shortcutBar.Measure(new Windows.Foundation.Size(w, h));
      double barHeight = shortcutBar.DesiredSize.Height;
      double barY = Math.Max(screenTop, screenBottom - barHeight - 12);
      if (panelY + ph + 8 > barY || bottom > barY)
      {
        barY = screenTop + 12;
        if (barY + barHeight > panelY) barY = panelY + ph + 8;
        if (barY < badgeY + badgeHeight && barY + barHeight > badgeY)
          barY = badgeY + badgeHeight + 8;
      }
      Canvas.SetLeft(shortcutBar, screenLeft + Math.Max(0, (screenWidth - shortcutBar.DesiredSize.Width) / 2));
      Canvas.SetTop(shortcutBar, Math.Clamp(barY, screenTop, Math.Max(screenTop, screenBottom - barHeight)));
      if (lastPoint is { } point) UpdateMagnifier(point);
    }
    void UpdateGesture(Windows.Foundation.Point point)
    {
      bool wasDragging = session.IsDragging;
      session.Move(ToPhysical(point), new(point.X, point.Y));
      if (!wasDragging && session.IsDragging)
      {
        hoverGeneration++;
        hoveredWindow = null;
        previewControls = [];
      }
    }
    // WinUI can route stale pointer events from another window to the overlay.
    bool IsPickerPointer(PointerRoutedEventArgs args) =>
      args.OriginalSource is UIElement source && source.XamlRoot == root.XamlRoot;
    void CancelPointer(PointerRoutedEventArgs args)
    {
      if (completion.Task.IsCompleted || !IsPickerPointer(args)) return;
      if (activePointerId != args.Pointer.PointerId) return;
      activePointerId = null;
      session.CancelDrag();
      Render();
    }
    void OnCanvasPointerPressed(object sender, PointerRoutedEventArgs args)
    {
      if (!IsPickerPointer(args)) return;
      if (!args.GetCurrentPoint(canvas).Properties.IsLeftButtonPressed || args.Handled ||
          confirming || completion.Task.IsCompleted || activePointerId is not null) return;
      // Child buttons and the help panel must not start or confirm a selection.
      if (args.OriginalSource is DependencyObject source)
      {
        for (DependencyObject? node = source; node is not null; node = VisualTreeHelper.GetParent(node))
          if (node == panelBorder || node == textSurface) return;
      }
      Windows.Foundation.Point point = args.GetCurrentPoint(canvas).Position;
      lastPoint = point;
      // 快速点击按落点刷新，但保留当前手柄的拖拽命中。
      if ((motion.Pending || session.ActiveSelection is null) && session.HitHandle(new(point.X, point.Y),
          desktop.Width / Math.Max(1, canvas.ActualWidth),
          desktop.Height / Math.Max(1, canvas.ActualHeight)) < 0)
        Probe(point, immediate: true);
      motion.CancelPending();
      session.Begin(ToPhysical(point), new(point.X, point.Y),
        desktop.Width / Math.Max(1, canvas.ActualWidth),
        desktop.Height / Math.Max(1, canvas.ActualHeight));
      activePointerId = args.Pointer.PointerId;
      if (!canvas.CapturePointer(args.Pointer))
      {
        activePointerId = null;
        session.CancelDrag();
      }
      Render();
      args.Handled = true;
    }
    PointerEventHandler rootPointerPressed = (_, args) =>
    {
      if (completion.Task.IsCompleted || !IsPickerPointer(args)) return;
      if (!args.GetCurrentPoint(canvas).Properties.IsRightButtonPressed) return;
      Back(); Render(); args.Handled = true;
    };
    PointerEventHandler canvasPointerMoved = (_, args) =>
    {
      if (completion.Task.IsCompleted || !IsPickerPointer(args)) return;
      if (activePointerId is { } id && id != args.Pointer.PointerId) return;
      Windows.Foundation.Point point = args.GetCurrentPoint(canvas).Position;
      lastPoint = point;
      if (IsOverToolbar(point)) { motion.CancelPending(); UpdateMagnifier(point); return; }
      UpdateGesture(point);
      Probe(point);
      Render();
    };
    void OnCanvasPointerReleased(object sender, PointerRoutedEventArgs args)
    {
      if (completion.Task.IsCompleted || !IsPickerPointer(args)) return;
      if (activePointerId != args.Pointer.PointerId ||
          args.GetCurrentPoint(canvas).Properties.IsLeftButtonPressed) return;
      Windows.Foundation.Point point = args.GetCurrentPoint(canvas).Position;
      lastPoint = point;
      UpdateGesture(point);
      bool confirmClick = session.End(ToPhysical(point), new(point.X, point.Y));
      activePointerId = null;
      canvas.ReleasePointerCapture(args.Pointer);
      Render();
      args.Handled = true;
      // 普通入口：单击确认智能候选只固化选区/进入动作阶段（不完成、不
      // OCR）；手动选区内单击维持动作阶段。直接入口保留单击完成。
      if (confirmClick && ordinary) _ = FinishAsync(true, fixSelectionOnly: true);
      else if (confirmClick) Finish(true);
    }
    void OnCanvasPointerCanceled(object sender, PointerRoutedEventArgs args) => CancelPointer(args);
    var keyboardSink = new Button
    {
      Width = 1,
      Height = 1,
      Opacity = 0,
      IsTabStop = true,
      HorizontalAlignment = HorizontalAlignment.Left,
      VerticalAlignment = VerticalAlignment.Top
    };
    // 选区结束时随 canvas 移除，不把不可见 Tab stop 留给编辑器。
    canvas.Children.Add(keyboardSink);
    KeyEventHandler pickerKeyDown = (_, args) =>
        {
          if (completion.Task.IsCompleted) return;
          bool control = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
          bool shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
          int step = shift ? 10 : 1;
          if (args.Key is VirtualKey.Enter or VirtualKey.Tab && motion.Pending && lastPoint is { } pendingPoint)
          {
            Probe(pendingPoint, immediate: true);
            Render(snap: true);
          }
          switch (args.Key)
          {
            case VirtualKey.Escape:
              // 普通动作阶段 Esc 取消截图；右键与直接入口保留逐级返回。
              if (ordinary) Finish(false);
              else Back();
              break;
            case VirtualKey.Enter: Finish(true); break;
            case VirtualKey.Tab: session.CyclePreview(); break;
            case VirtualKey.Z when control && shift: session.Redo(); break;
            case VirtualKey.Z when control: session.Undo(); break;
            case VirtualKey.Y when control: session.Redo(); break;
            case VirtualKey.Left: session.Adjust(-step, 0, control); break;
            case VirtualKey.Right: session.Adjust(step, 0, control); break;
            case VirtualKey.Up: session.Adjust(0, -step, control); break;
            case VirtualKey.Down: session.Adjust(0, step, control); break;
            case VirtualKey.M when !control:
              showMagnifier = !showMagnifier;
              if (lastPoint is { } point) UpdateMagnifier(point);
              break;
            case VirtualKey.C when control && textSurface.Children.OfType<Viewbox>()
                .Any(box => box.Child is TextBlock { SelectedText.Length: > 0 }):
              return; // Let the focused TextBlock copy its selection.
            case VirtualKey.C when control && colorHex is not null:
              try
              {
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                data.SetText(colorHex);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
                colorLabel.Text += "\n已复制";
              }
              catch (COMException) { colorLabel.Text += "\n剪贴板暂不可用"; }
              break;
            default: return;
          }
          Render(); args.Handled = true;
        };
    void OnCanvasSizeChanged(object sender, SizeChangedEventArgs args) => Render();
    root.AddHandler(UIElement.PointerPressedEvent, rootPointerPressed, true);
    root.AddHandler(UIElement.PreviewKeyDownEvent, pickerKeyDown, true);
    canvas.PointerPressed += OnCanvasPointerPressed;
    canvas.AddHandler(UIElement.PointerMovedEvent, canvasPointerMoved, true);
    canvas.PointerReleased += OnCanvasPointerReleased;
    canvas.PointerCaptureLost += OnCanvasPointerCanceled;
    canvas.PointerCanceled += OnCanvasPointerCanceled;
    canvas.SizeChanged += OnCanvasSizeChanged;
    overlay.Content = root;
    overlay.Closed += closeHandler;
    OverlappedPresenter presenter = OverlappedPresenter.Create();
    presenter.SetBorderAndTitleBar(false, false);
    presenter.IsAlwaysOnTop = true;
    presenter.IsResizable = false;
    overlay.AppWindow.SetPresenter(presenter);
    overlay.AppWindow.IsShownInSwitchers = false;
    overlay.AppWindow.MoveAndResize(new RectInt32(desktop.X, desktop.Y, desktop.Width, desktop.Height));
    nint overlayHandle = WinRT.Interop.WindowNative.GetWindowHandle(overlay);
    var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int renderedFrames = 0;
    void OnRendering(object? sender, object args)
    {
      // 第二次 Rendering 时上一帧已提交；窗口仍透明，避免露出未绘制的黑色表面。
      if (root.IsLoaded && ++renderedFrames >= 2) firstFrame.TrySetResult();
    }
    try
    {
      if (overlayHandle == nint.Zero)
        throw new InvalidOperationException("无法获取截图选区窗口。");
      nint style = GetWindowLongPtrW(overlayHandle, -20);
      SetWindowLongPtrW(overlayHandle, -20, (nint)((long)style | 0x80000));
      if (!SetLayeredWindowAttributes(overlayHandle, 0, 0, 2))
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
      CompositionTarget.Rendering += OnRendering;
      overlay.Activate();
      // A borderless overlapped window can still have non-client insets. Match
      // the frozen desktop to the client area, where XAML pointer positions live.
      overlay.AppWindow.ResizeClient(new SizeInt32(desktop.Width, desktop.Height));
      NativePoint origin = new();
      if (!ClientToScreen(overlayHandle, ref origin))
        throw new InvalidOperationException("无法读取截图选区客户区原点。");
      PointInt32 position = overlay.AppWindow.Position;
      overlay.AppWindow.Move(new PointInt32(
        checked(position.X + desktop.X - origin.X),
        checked(position.Y + desktop.Y - origin.Y)));
      origin = new();
      if (!ClientToScreen(overlayHandle, ref origin) ||
          !GetClientRect(overlayHandle, out NativeRect client))
        throw new InvalidOperationException("无法校验截图选区客户区。");
      if (origin.X != desktop.X || origin.Y != desktop.Y ||
          client.Right - client.Left != desktop.Width ||
          client.Bottom - client.Top != desktop.Height)
        throw new InvalidOperationException("截图选区客户区与虚拟桌面不一致。");
      await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
      if (!SetLayeredWindowAttributes(overlayHandle, 0, 255, 2))
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
    catch
    {
      overlay.Close();
      throw;
    }
    finally
    {
      CompositionTarget.Rendering -= OnRendering;
    }
    // A hotkey can open this window while another application remains foreground.
    // WinUI activation alone does not transfer keyboard focus across processes.
    // Synthetic smoke confirms its selection without input; hidden test launches
    // cannot acquire foreground permission and do not need keyboard ownership.
    if (!automaticSelection &&
        !SetForegroundWindow(overlayHandle) && GetForegroundWindow() != overlayHandle)
    {
      overlay.Close();
      throw new InvalidOperationException("无法将截图选区置于前台，请重试截图。");
    }
    if (!automaticSelection) keyboardSink.Focus(FocusState.Programmatic);
    using WindowMessageService? cursorQuery = diagnoseSmartQueries
      ? InstallCursorQuery(overlayHandle, root)
      : null;
    using CancellationTokenRegistration registration = cancellationToken.Register(() =>
    root.DispatcherQueue.TryEnqueue(() =>
    {
      if (completion.TrySetCanceled(cancellationToken)) overlay.Close();
    }));
    try
    {
      if (automaticSelection)
      {
        session.Begin(new(0, 0));
        session.End(new(desktop.Width, desktop.Height));
        Render();
        // 子窗口 synthetic scene 沿用直接交接；带完整布局的 picker smoke
        // 与用户确认共用 FinishAsync，验证冻结后的布局变化检查。
        if (frozenLayout is null) CompleteSelection(true, automaticAction);
        else Finish(true, automaticAction);
      }
      return await completion.Task;
    }
    finally
    {
      WatchMotion(false);
      // 移交后 root 仍由编辑/保存/滚动现场持有，解除其到旧 picker 视觉树的引用。
      readCancellation?.Cancel();
      root.ActualThemeChanged -= OnPickerThemeChanged;
      root.RemoveHandler(UIElement.PointerPressedEvent, rootPointerPressed);
      root.RemoveHandler(UIElement.PreviewKeyDownEvent, pickerKeyDown);
      canvas.PointerPressed -= OnCanvasPointerPressed;
      canvas.RemoveHandler(UIElement.PointerMovedEvent, canvasPointerMoved);
      canvas.PointerReleased -= OnCanvasPointerReleased;
      canvas.PointerCaptureLost -= OnCanvasPointerCanceled;
      canvas.PointerCanceled -= OnCanvasPointerCanceled;
      canvas.SizeChanged -= OnCanvasSizeChanged;
      // 已完成的选区回调不再持有用于命中、放大镜和交接的整屏缓冲。
      pixels = [];
      desktopBmp = [];
      // 已移交的窗口继续持有底图；其余路径立即释放。
      if (!completion.Task.IsCompletedSuccessfully || completion.Task.Result?.Scene is null)
        root.Children.Clear();
    }
  }

  // native-actions-e2e 光标验收：App 外 GetCursorInfo 与 WinUI island 光标可
  // 不一致（cursor-source-diagnostic1108），故同步消息读 ContentIsland 的
  // InputPointerSource.Cursor；LRESULT=1+(int)shape，0=不可用/异常 fail closed。
  private static WindowMessageService? InstallCursorQuery(nint overlayHandle, Grid root)
  {
    uint queryMessage = RegisterWindowMessageW("VibeOCR.ScreenRegionPicker.CursorProbe");
    if (queryMessage == 0) return null;
    WindowMessageService messages;
    try
    {
      messages = new WindowMessageService(overlayHandle);
    }
    catch (InvalidOperationException)
    {
      return null;
    }
    messages.MessageHandled += message =>
    {
      if (message.Id != queryMessage) return null;
      try
      {
        var island = root.XamlRoot?.ContentIsland;
        if (island is null) return 0;
        InputPointerSource? pointerSource = InputPointerSource.GetForIsland(island);
        if (pointerSource?.Cursor is not InputSystemCursor cursor) return 0;
        int shape = (int)cursor.CursorShape;
        return shape >= 0 ? 1 + shape : 0;
      }
      catch
      {
        return 0;
      }
    };
    return messages;
  }

    internal static Border ExplainUnavailableAction(Button button, string message)
    {
      button.IsEnabled = false;
      AutomationProperties.SetHelpText(button, message);
      ToolTipService.SetToolTip(button, null);
      // Disabled controls cannot receive the pointer events that open a tooltip.
      var host = new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Child = button };
      ToolTipService.SetToolTip(host, new ToolTip { Content = message });
      return host;
    }

    private sealed class SelectionToolbarPanel : Panel
    {
      private const double Spacing = 4;

      protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize) =>
        LayoutRows(availableSize.Width, arrange: false);

      protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
      {
        LayoutRows(finalSize.Width, arrange: true);
        return finalSize;
      }

      private Windows.Foundation.Size LayoutRows(double width, bool arrange)
      {
        double rowWidth = 0, rowHeight = 0, maxWidth = 0, y = 0;
        foreach (UIElement child in Children)
        {
          if (!arrange) child.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
          Windows.Foundation.Size size = child.DesiredSize;
          double x = rowWidth == 0 ? 0 : rowWidth + Spacing;
          if (x > 0 && x + size.Width > width)
          {
            maxWidth = Math.Max(maxWidth, rowWidth);
            y += rowHeight + Spacing;
            x = 0;
            rowHeight = 0;
          }
          if (arrange) child.Arrange(new Windows.Foundation.Rect(x, y, size.Width, size.Height));
          rowWidth = x + size.Width;
          rowHeight = Math.Max(rowHeight, size.Height);
        }
        return new Windows.Foundation.Size(Math.Max(maxWidth, rowWidth), y + rowHeight);
      }
    }

    // 只映射目录投影的 availability；不可用时解释原因，目录已就绪的其他模式
    // 可作为当次选项显式选择。
    internal static string UnavailableReason(string availability, string? reasonCode = null) =>
      reasonCode == VibeOCR.Platform.Inference.InferenceClientException.ProductRuntimeDamagedReason
        ? "VibeOCR 随包运行组件损坏；请通过应用内更新或重新获取完整安装包修复。应用不会在线安装依赖。"
        : availability switch
    {
        "preparation_required" => "需要先准备依赖（可在设置中准备）",
        "unavailable" => "当前运行环境不可用",
        "default_missing" => "尚未配置默认识别类型；如有就绪选项，可选择本次识别方式",
        "default_invalid" => "当前默认识别类型不能用作文字识别；如有就绪选项，可选择本次识别方式",
        "default_retired" => "当前默认识别模式已退役；如有就绪选项，可选择本次识别方式",
        "catalog_unavailable" => "识别模式目录尚未加载；请先在设置中检查运行环境后重试",
        _ => "暂不可用",
    };

    public static PhysicalRectangle ScaleSelection(
        PhysicalRectangle desktop,
        double left,
        double top,
        double width,
        double height,
        double canvasWidth,
        double canvasHeight)
    {
        int x = desktop.X + (int)Math.Round(left * desktop.Width / canvasWidth);
        int y = desktop.Y + (int)Math.Round(top * desktop.Height / canvasHeight);
        int right = desktop.X + (int)Math.Round((left + width) * desktop.Width / canvasWidth);
        int bottom = desktop.Y + (int)Math.Round((top + height) * desktop.Height / canvasHeight);
        return new PhysicalRectangle(x, y, Math.Max(1, right - x), Math.Max(1, bottom - y));
    }

    private static byte[] CropBgra(
        byte[] source,
        PhysicalRectangle desktop,
        PhysicalRectangle selected)
    {
        int sourceStride = checked(desktop.Width * 4);
        int targetStride = checked(selected.Width * 4);
        byte[] cropped = new byte[checked(targetStride * selected.Height)];
        int offsetX = selected.X - desktop.X;
        int offsetY = selected.Y - desktop.Y;
        for (int row = 0; row < selected.Height; row++)
        {
            System.Buffer.BlockCopy(
                source,
                checked((offsetY + row) * sourceStride + offsetX * 4),
                cropped,
                row * targetStride,
                targetStride);
        }

        return cropped;
    }

    private static async Task<BitmapImage> LoadBitmapAsync(byte[] data, int physicalWidth, int physicalHeight)
    {
        using var stream = new InMemoryRandomAccessStream();
        // 独立写游标直接填充原生流。解码游标从 0 开始，也不持有托管 BMP。
        using (Stream output = stream.CloneStream().AsStreamForWrite(bufferSize: 0))
        {
            await output.WriteAsync(data);
            await output.FlushAsync();
        }
        var bitmap = new BitmapImage
        {
            // Pin the decode size to the captured physical pixels and interpret it
            // in physical units. Without this, WinUI 3 defaults to
            // DecodePixelType=Logical and auto-scales the decoded bitmap to the
            // effective/logical layout size — so on a >100% DPI display the frozen
            // desktop backdrop is downsampled then stretched back by Stretch.Fill,
            // producing the blurry overlay the screenshot workflow used to show.
            DecodePixelType = DecodePixelType.Physical,
            DecodePixelWidth = physicalWidth,
            DecodePixelHeight = physicalHeight,
        };
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private static byte[] EncodeTopDownBmp(byte[] bgra, int width, int height, int stride)
    {
        int pixelBytes = checked(stride * height);
        byte[] bmp = new byte[checked(54 + pixelBytes)];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(bmp.Length).CopyTo(bmp, 2);
        BitConverter.GetBytes(54).CopyTo(bmp, 10);
        BitConverter.GetBytes(40).CopyTo(bmp, 14);
        BitConverter.GetBytes(width).CopyTo(bmp, 18);
        BitConverter.GetBytes(-height).CopyTo(bmp, 22);
        BitConverter.GetBytes((short)1).CopyTo(bmp, 26);
        BitConverter.GetBytes((short)32).CopyTo(bmp, 28);
        BitConverter.GetBytes(pixelBytes).CopyTo(bmp, 34);
        bgra.CopyTo(bmp, 54);
        return bmp;
    }

    private static PhysicalRectangle GetVirtualDesktop()
    {
        var desktop = new PhysicalRectangle(
            GetSystemMetrics(VirtualScreenX),
            GetSystemMetrics(VirtualScreenY),
            GetSystemMetrics(VirtualScreenWidth),
            GetSystemMetrics(VirtualScreenHeight));
        desktop.Validate();
        if (checked((long)desktop.Width * desktop.Height * 4) > MaximumCaptureBytes)
        {
            throw new CaptureValidationException(
                CaptureRefusal.TooLarge, "虚拟桌面截图超过 256 MiB 上限。");
        }
        return desktop;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string message);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint window, ref NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetWindowLongPtrW(nint window, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint window, int index, nint value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(nint window, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

}
