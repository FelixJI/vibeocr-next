using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Windowing;
using VibeOCR.App.Features.Pins;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace VibeOCR.App;

public sealed partial class MainWindow
{
  /// <summary>模拟 Supervisor 重启，使读取中的文字层失效。</summary>
  internal string SmokeServiceInstance = "pins-smoke";

  private static async Task WaitSelectionFinishedAsync(PinnedImageWindow pin, int before)
  {
    await WaitForPinCheckAsync(() => Task.FromResult(pin.SmokeSelectionPinFinished > before),
      $"Selection pin action did not finish: status={pin.SmokeStatus}");
    if (pin.SmokeSelectionReadStep is not null)
      throw new InvalidOperationException("Selection pin action never reached its read step.");
  }

  /// <summary>与复制所选同一真实 CDP 鼠标路径：按行内偏移拖选，返回实际选区原文。</summary>
  private static async Task<string> SelectPinRangeAsync(
    PinnedImageWindow pin, int fromLine, int fromOffset, int toLine, int toOffset)
  {
    // FitLinesScript 在首帧缩放字形。缩放前测得的坐标不能用于缩放后的鼠标拖选。
    await WaitForPinCheckAsync(async () => await pin.SmokeEvaluateAsync("""
      [...document.querySelectorAll('.line')].every(line => {
        const span = line.firstElementChild;
        return line.clientWidth > 0 && (span.scrollWidth <= line.clientWidth || !!span.style.transform);
      }) && document.fonts.status === 'loaded'
      """) == "true", "Pinned glyph layout did not settle.");
    string geometryJson = await pin.SmokeEvaluateAsync($$"""
      (() => {
        const lines = [...document.querySelectorAll('.line span')].map(span => span.firstChild);
        if (lines.length < {{Math.Max(fromLine, toLine) + 1}}) return null;
        if (!lines[{{fromLine}}] || lines[{{fromLine}}].textContent.length < {{fromOffset}} ||
            !lines[{{toLine}}] || lines[{{toLine}}].textContent.length < {{toOffset}}) return null;
        const point = (node, offset) => {
          const range = document.createRange();
          range.setStart(node, offset); range.collapse(true);
          const box = range.getBoundingClientRect();
          return {x:box.x, y:box.y + box.height / 2};
        };
        return {start: point(lines[{{fromLine}}], {{fromOffset}}), end: point(lines[{{toLine}}], {{toOffset}})};
      })()
      """);
    if (geometryJson == "null")
      throw new InvalidOperationException($"Selection pin lines are missing: requested={Math.Max(fromLine, toLine)}");
    using JsonDocument geometry = JsonDocument.Parse(geometryJson);
    JsonElement start = geometry.RootElement.GetProperty("start"), end = geometry.RootElement.GetProperty("end");
    double sx = start.GetProperty("x").GetDouble(), sy = start.GetProperty("y").GetDouble();
    double ex = end.GetProperty("x").GetDouble(), ey = end.GetProperty("y").GetDouble();
    await pin.SmokeDispatchMouseAsync("mouseMoved", sx, sy, 0);
    await pin.SmokeDispatchMouseAsync("mousePressed", sx, sy, 1);
    await pin.SmokeDispatchMouseAsync("mouseMoved", ex, ey, 1);
    await pin.SmokeDispatchMouseAsync("mouseReleased", ex, ey, 0);
    return JsonSerializer.Deserialize<string>(
      await pin.SmokeEvaluateAsync("window.getSelection()?.toString() ?? ''")) ?? string.Empty;
  }

  private static async Task RevealPinActionsAsync(PinnedImageWindow pin)
  {
    pin.SmokeRevealActions();
    await UntilPinStateAsync(() => pin.SmokeActionsFlyoutOpen && pin.SmokeMoreButtonOpacity == 1
      ? null : $"flyoutOpen={pin.SmokeActionsFlyoutOpen}",
      "Selection pin actions menu did not reach its fully visible open state");
  }

  private static async Task InvokePinSelectionAsync(PinnedImageWindow pin)
  {
    pin.Activate();
    await RevealPinActionsAsync(pin);
    int before = pin.SmokeSelectionPinFinished;
    pin.SmokeInvokePinSelection();
    await WaitSelectionFinishedAsync(pin, before);
    await pin.SmokeDismissActionsAsync();
  }

  private async Task<WorkbenchAnnotationFile> CreateSelectionPinImageAsync(int width, int height)
  {
    using var encoded = new InMemoryRandomAccessStream();
    BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
    byte[] pixels = new byte[width * height * 4];
    Array.Fill(pixels, (byte)255);
    // 被遮挡行位置画黑色字形块：若钉图重取字，smoke OCR 输入校验仍能区分遮罩。
    for (int y = height / 2; y < height * 5 / 8; y++)
      for (int x = width / 20; x < width * 19 / 20; x++)
      { int at = (y * width + x) * 4; pixels[at] = pixels[at + 1] = pixels[at + 2] = 0; }
    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
      (uint)width, (uint)height, 96, 96, pixels);
    await encoder.FlushAsync();
    encoded.Seek(0);
    WorkbenchAnnotationLease lease = await annotationStore.UploadPngAsync(
      encoded.AsStreamForRead(), CancellationToken.None);
    return annotationStore.Take(lease.ResourceUri);
  }

  private static RecognitionTextLayerState SelectionPinLayer(Guid session, string label = "运单") =>
    new("textlayer.ready", null,
    new(session.ToString("N"), 0), "paddle_text", "pins-smoke", null,
    (RecognitionTextLayerLine[])[new($"{label} WB2024123456", 100, 225, 900, 290),
      new("收件人 张三 上海市浦东新区", 100, 355, 900, 420),
      new("机密遮挡行", 100, 500, 900, 600),
      new("\u3000\u3000", 100, 700, 900, 800)]);

  /// <summary>第三行（y 500–600）与排除矩形正面积相交：不进文字层也不进 DOM。</summary>
  private static readonly WorkbenchExclusionBox[] SelectionPinExclusion = [new(50, 450, 900, 200)];

  private async Task<PinnedImageWindow> OpenSelectionPinAsync(bool atRightEdge)
  {
    WorkbenchAnnotationFile image = await CreateSelectionPinImageAsync(216, 344);
    Guid session = Guid.NewGuid();
    PinScreenshot(image, session, 0, SelectionPinLayer(session), SelectionPinExclusion);
    PinnedImageWindow pin = pinnedImages.Single(item => item.SessionId == session);
    if (atRightEdge)
    {
      var display = DisplayArea.GetFromWindowId(
        Microsoft.UI.Win32Interop.GetWindowIdFromWindow(pin.Handle), DisplayAreaFallback.Nearest);
      var work = display.WorkArea;
      pin.RestoreGeometry(pin.RecoveryState() with { X = work.X + work.Width - image.Width - 8, Y = work.Y + 80 });
    }
    await WaitForPinCheckAsync(() => Task.FromResult(pin.SmokeDocumentReady && pin.SmokePinSelectionEnabled),
      "Selection pin did not become ready.");
    return pin;
  }

  /// <summary>
  /// 真实 WinUI/WebView2 验证：贴近工作区右缘的窄钉图上，“更多”里的新按钮真实鼠标可点
  /// 且不溢出；选区原文（中文/编号/跨行）进入独立可编辑文字钉图，遮挡行不进入，
  /// 剪贴板序列号不变；无选区/纯空白/满额给出提示，关闭一张后可重试；读取途中退出冻结、
  /// 进入编辑、服务变化、关闭均不发布迟到结果。trace 与日志不输出所选原文。
  /// </summary>
  internal async Task VerifyPinSelectionToTextPinAsync(Task bridgeReady)
  {
    await bridgeReady;
    CaptureUiSmokeTrace.Stage("pins.selection.main-ready");
    PinnedImageWindow pin = await OpenSelectionPinAsync(atRightEdge: true);
    if (pin.SmokeLayerTexts.Count != 3 || pin.SmokeLayerTexts.Any(text => text.Contains("机密")) ||
        await pin.SmokeEvaluateAsync("document.body.textContent.includes('机密')") != "false")
      throw new InvalidOperationException("Excluded line reached the pinned text layer.");
    uint clipboardSequence = GetClipboardSequenceNumber();
    static async Task<string> SelectWaybillAsync(PinnedImageWindow source)
    {
      string selected = await SelectPinRangeAsync(source, 0, 3, 1, 6);
      if (selected != "WB2024123456\n收件人 张三")
        throw new InvalidOperationException($"Cross-line mouse selection mismatch: length={selected.Length}");
      return selected;
    }

    // WinUI TextBox 使用 CR，WebView2 选区使用 LF。保留所有文字、空白和换行位置。
    static string PinText(TypedPinWindow window) => window.RecoveryState().Content.ReplaceLineEndings("\n");
    try
    {
      // 1. 真实鼠标点击：菜单比窄钉图更宽，按钮必须留在工作区内且点击点属于本进程。
      await pin.SmokeActivateForSelectionAsync();
      string selected = await SelectWaybillAsync(pin);
      await pin.SmokeClickMoreAsync();
      await pin.SmokeClickPinSelectionAsync();
      await WaitForPinCheckAsync(() => Task.FromResult(typedPins.Count == 1),
        $"Real mouse click on 钉住所选 did not create a text pin: {pin.SmokeStatus}");
      TypedPinWindow created = typedPins.Single();
      string content = PinText(created);
      if (created.Kind != TypedPinWindow.ContentKind.Text || content != selected || pin.Disposed ||
          !pin.SmokeDocumentReady || pin.SmokeLayerTexts.Count != 3)
        throw new InvalidOperationException($"Selection pin content mismatch: kind={created.Kind}, " +
          $"contentLength={content.Length}, selectionLength={selected.Length}, pinDisposed={pin.Disposed}, " +
          $"ready={pin.SmokeDocumentReady}, lines={pin.SmokeLayerTexts.Count}, sameText={content == selected}");
      await pin.SmokeDismissActionsAsync();
      CaptureUiSmokeTrace.Stage("pins.selection-pin-created");

      // 2. 编辑新窗与关闭任一窗口互不影响。
      created.SmokeInputText("校正后");
      if (PinText(created) != "校正后" || pin.Disposed)
        throw new InvalidOperationException("Text pin edit leaked into its source pin.");
      created.ForceClose();
      if (typedPins.Count != 0 || pin.Disposed || !pin.SmokePinSelectionEnabled)
        throw new InvalidOperationException("Closing the text pin changed its source pin.");
      string again = await SelectWaybillAsync(pin);
      await InvokePinSelectionAsync(pin);
      if (typedPins.Count != 1 || PinText(typedPins[0]) != again)
        throw new InvalidOperationException($"Second selection pin failed: {pin.SmokeStatus}");
      pin.Close();
      await WaitForPinCheckAsync(() => Task.FromResult(pin.SmokeDisposed), "Source pin did not close.");
      if (typedPins.Count != 1 || typedPins[0].Disposed || PinText(typedPins[0]) != again)
        throw new InvalidOperationException("Closing the source pin changed its text pin.");
      typedPins[0].ForceClose();
      CaptureUiSmokeTrace.Stage("pins.selection-windows-independent");

      // 3. 新建源钉图继续失败路径。
      pin = await OpenSelectionPinAsync(atRightEdge: false);
      pin.Activate();
      await pin.SmokeEvaluateAsync("window.getSelection().removeAllRanges()");
      await InvokePinSelectionAsync(pin);
      if (typedPins.Count != 0 || pin.SmokeStatus != "请先在图片上选中文字")
        throw new InvalidOperationException($"Missing selection was not refused: {pin.SmokeStatus}");
      CaptureUiSmokeTrace.Stage("pins.selection-empty-refused");

      // 4. 四张满额：可操作反馈，不建窗；关闭一张后重试成功。
      TypedPinWindow[] fillers = [.. Enumerable.Range(0, 3).Select(_ => CreateTypedPin(TypedPinWindow.ContentKind.Text))];
      string retry = await SelectWaybillAsync(pin);
      await InvokePinSelectionAsync(pin);
      if (typedPins.Count != 3 || !pin.SmokeStatus.Contains("四张"))
        throw new InvalidOperationException($"Capacity did not surface guidance: {pin.SmokeStatus}");
      fillers[0].ForceClose();
      await SelectWaybillAsync(pin);
      await InvokePinSelectionAsync(pin);
      if (typedPins.Count != 3 || PinText(typedPins.Except(fillers).Single()) != retry)
        throw new InvalidOperationException($"Retry after closing one pin failed: {pin.SmokeStatus}");
      foreach (TypedPinWindow filler in typedPins.ToArray()) filler.ForceClose();
      CaptureUiSmokeTrace.Stage("pins.selection-capacity-retry");

      // 先确认成功回执，再检查纯空白，防止误读上一次无选区的提示。
      if (pin.SmokeStatus != "已钉住所选文字")
        throw new InvalidOperationException($"Missing success feedback after retry: {pin.SmokeStatus}");
      string blank = await SelectPinRangeAsync(pin, 2, 0, 2, 2);
      if (blank != "\u3000\u3000")
        throw new InvalidOperationException($"Whitespace line selection mismatch: length={blank.Length}");
      await InvokePinSelectionAsync(pin);
      if (typedPins.Count != 0 || pin.SmokeStatus != "请先在图片上选中文字")
        throw new InvalidOperationException($"Blank selection was not refused: {pin.SmokeStatus}");
      CaptureUiSmokeTrace.Stage("pins.selection-blank-refused");

      // 5. 在选区读回到创建窗口之间改变状态，确保旧结果无法落入新的文档。
      async Task VerifyLateAsync(Func<Task> during)
      {
        await SelectWaybillAsync(pin);
        Task? change = null;
        pin.SmokeSelectionReadStep = () => change = during();
        await InvokePinSelectionAsync(pin);
        // Click 分支会捕获异常并提示，单独观察状态转换，确保异常不能使“不建窗”误通过。
        await (change ?? throw new InvalidOperationException("Missing selection transition."));
        if (typedPins.Count != 0) throw new InvalidOperationException("Late selection result published a text pin.");
      }
      await VerifyLateAsync(() => { pin.SetExitFrozen(true); return Task.CompletedTask; });
      pin.SetExitFrozen(false);
      await VerifyLateAsync(() =>
      {
        pin.SetExitFrozen(true);
        pin.SetExitFrozen(false);
        return Task.CompletedTask;
      });
      CaptureUiSmokeTrace.Stage("pins.selection-late-exit-frozen");
      await VerifyLateAsync(async () =>
      {
        pin.Update(SelectionPinLayer(pin.SessionId, "单号"));
        await WaitForPinCheckAsync(() => Task.FromResult(pin.SmokeDocumentReady && pin.SmokePinSelectionEnabled),
          "Replacement text layer did not become ready.");
      });
      CaptureUiSmokeTrace.Stage("pins.selection-late-layer-replaced");
      await VerifyLateAsync(async () =>
      {
        await EnterPinEditAsync(pin);
        await WaitForPinEditorAsync(pin);
      });
      await ExitPinEditAsync(pin);
      await WaitForPinCheckAsync(() => Task.FromResult(!pin.Editing), "Selection pin did not leave edit mode.");
      CaptureUiSmokeTrace.Stage("pins.selection-late-edit-entered");
      await VerifyLateAsync(() => { SmokeServiceInstance = "pins-smoke-rotated"; return Task.CompletedTask; });
      SmokeServiceInstance = "pins-smoke";
      // 服务变化沿用既有规则：文字层失效后按钮禁用（文字层不可用 → 禁用）。
      await WaitForPinCheckAsync(() => Task.FromResult(pin.SmokeDocumentReady && !pin.SmokePinSelectionEnabled),
        "Service change did not disable selection actions.");
      if (typedPins.Count != 0)
        throw new InvalidOperationException("Service change published a text pin.");
      CaptureUiSmokeTrace.Stage("pins.selection-late-service-change");

      // 6. 读取途中关闭：迟到结果不建窗。
      PinnedImageWindow closing = await OpenSelectionPinAsync(atRightEdge: false);
      closing.Activate();
      await SelectWaybillAsync(closing);
      await RevealPinActionsAsync(closing);
      int closingBefore = closing.SmokeSelectionPinFinished;
      closing.SmokeSelectionReadStep = () => { closing.ForceClose(); return Task.CompletedTask; };
      closing.SmokeInvokePinSelection();
      await WaitSelectionFinishedAsync(closing, closingBefore);
      if (!closing.SmokeDisposed || typedPins.Count != 0)
        throw new InvalidOperationException("Closed selection pin published a late text pin.");
      CaptureUiSmokeTrace.Stage("pins.selection-late-closed");
      if (GetClipboardSequenceNumber() != clipboardSequence)
        throw new InvalidOperationException("Clipboard changed during selection pin smoke.");
    }
    finally
    {
      if (pinEditing is { } slot) await ExitPinEditAsync(slot.Window);
      foreach (var typed in typedPins.ToArray()) typed.ForceClose();
      foreach (var open in pinnedImages.ToArray()) open.ForceClose();
    }
  }

  [DllImport("user32.dll")]
  private static extern uint GetClipboardSequenceNumber();
}
