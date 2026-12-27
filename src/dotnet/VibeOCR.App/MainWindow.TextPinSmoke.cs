using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VibeOCR.App.Features.Pins;
using VibeOCR.Platform.Bootstrap;

namespace VibeOCR.App;

public sealed partial class App
{
  private async Task VerifyTextPinUiAsync(PortableLayout layout)
  {
    MainWindow main = CreateSmokeWorkbench(layout);
    bool passed = false;
    try
    {
      await main.ActivateWorkbenchSmokeAsync("text-pin");
      await main.VerifyTextPinSaveAsync(Directory.CreateDirectory(Path.Combine(layout.DataRoot, "text-exports")).FullName);
      passed = true;
    }
    finally { await main.ShutdownWorkbenchSmokeAsync("text-pin", passed); }
  }
}

public sealed partial class MainWindow
{
  private static Button TextPinButton(DependencyObject root, string label)
  {
    static Button? Find(DependencyObject parent, string name)
    {
      if (parent is Button button && Equals(button.Content, name)) return button;
      for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        if (Find(VisualTreeHelper.GetChild(parent, i), name) is { } result) return result;
      return null;
    }
    return Find(root, label) ?? throw new InvalidOperationException($"Missing text pin action: {label}");
  }

  private static bool TextPinActionReady(Button button) =>
      button.IsEnabled && button.IsLoaded && button.ActualWidth > 0 && button.ActualHeight > 0;

  private static void InvokeTextPinAction(DependencyObject root, string label)
  {
    Button button = TextPinButton(root, label);
    if (!TextPinActionReady(button))
      throw new InvalidOperationException($"Text pin action unavailable: {label}");
    var peer = new ButtonAutomationPeer(button);
    ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
  }

  private static Task WaitForTextPinAsync(Func<bool> ready, string step) =>
      WaitForPinCheckAsync(() => Task.FromResult(ready()), $"Text pin did not {step}.");

  private static async Task ChooseTextCloseAsync(TypedPinWindow pin, string choice)
  {
    await WaitForTextPinAsync(() => pin.SmokeTextDecision is
        { IsOpen: true, Content: FrameworkElement { IsLoaded: true, ActualHeight: > 0 } panel } &&
        TextPinActionReady(TextPinButton(panel, choice)), $"enable {choice}");
    var decision = pin.SmokeTextDecision!;
    InvokeTextPinAction((DependencyObject)decision.Content, choice);
    await WaitForTextPinAsync(() => pin.Disposed || !decision.IsOpen, $"accept {choice}");
  }

  internal async Task VerifyTextPinSaveAsync(string folder)
  {
    const string edited = "  校正 03\n第二行 🧾\n\n尾行  ";
    string path = Path.Combine(folder, "pin.txt");
    string other = Path.Combine(folder, "revised.txt");
    string guard = Path.Combine(folder, "locked.txt");
    var pin = CreateTypedPin(TypedPinWindow.ContentKind.Text, initialText: "合成文本 01");
    try
    {
      await WaitForTextPinAsync(() => pin.SmokeRoot.IsLoaded && pin.SmokeRoot.ActualWidth > 0, "load");
      foreach (string label in new[] { "另存为", "关闭" })
      {
        Button button = TextPinButton(pin.SmokeRoot, label);
        var bounds = button.TransformToVisual(pin.SmokeRoot).TransformBounds(
            new Windows.Foundation.Rect(0, 0, button.ActualWidth, button.ActualHeight));
        if (!button.IsEnabled || bounds.X < 0 || bounds.Width <= 0 || bounds.Right > pin.SmokeRoot.ActualWidth + 1)
          throw new InvalidOperationException($"Narrow note clipped {label}: {bounds}.");
        CaptureUiSmokeTrace.Stage($"pins.text-button {label} width={pin.SmokeRoot.ActualWidth} scale={pin.SmokeRoot.XamlRoot.RasterizationScale} rect={bounds}");
      }

      pin.SmokeInputText("校正 02\n第二行 🧾");
      if (!await PreparePinsExitAsync())
        throw new InvalidOperationException("Could not stage recovery for the edited text.");
      CancelPinsExitPreparation();
      var saved = pinSnapshotStore!.LoadRecovery().Single(item => item.Id == pin.PinId);
      if (saved.Content.ReplaceLineEndings("\n") != "校正 02\n第二行 🧾")
        throw new InvalidOperationException("The recovery fixture lost text before the close request.");
      pin.SmokeInputText(edited);
      pin.Close();
      bool recoverable = pinSnapshotStore.LoadRecovery().Any(item => item.Id == pin.PinId);
      CaptureUiSmokeTrace.Stage($"pins.text-close disposed={pin.Disposed}, open={typedPins.Count}, recovery={recoverable}");
      if (pin.Disposed || typedPins.Count != 1 || !recoverable)
        throw new InvalidOperationException("Closing an edited text pin discarded the note without a decision.");
      await ChooseTextCloseAsync(pin, "继续编辑");

      pin.SmokePickTextPath = () => Task.FromResult<string?>(null);
      if (!PaddleSmokeNative.PostMessageW(pin.SmokeHandle, 0x0112, 0xF060, 0))
        throw new InvalidOperationException("The owned text pin rejected SC_CLOSE.");
      await ChooseTextCloseAsync(pin, "另存并关闭");
      await WaitForTextPinAsync(() => pin.StatusText.Contains("已取消") && !pin.Disposed, "retain the cancelled note");

      // 选择时目标不存在；选择器返回后、UI 续体执行前，另一个保存操作占用了同名文件。
      var competing = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
      bool choosing = false;
      pin.SmokePickTextPath = () => { choosing = true; return competing.Task; };
      pin.Close();
      await ChooseTextCloseAsync(pin, "另存并关闭");
      await WaitForTextPinAsync(() => choosing, "start choosing a new file");
      competing.SetResult(guard);
      File.WriteAllText(guard, "keep");
      await WaitForTextPinAsync(() => pin.Disposed || pin.SmokeTextDecision?.IsOpen == true, "ask before replacing a late file");
      string existing = await File.ReadAllTextAsync(guard);
      if (pin.Disposed || existing != "keep" || pin.RecoveryState().Content.ReplaceLineEndings("\n") != edited ||
          !pinSnapshotStore.LoadRecovery().Any(item => item.Id == pin.PinId))
        throw new InvalidOperationException($"Late file overwritten or draft discarded: disposed={pin.Disposed}, retained={existing == "keep"}.");
      await ChooseTextCloseAsync(pin, "保留原文件");
      await WaitForTextPinAsync(() => pin.StatusText.Contains("已取消") && !pin.Disposed, "retain both the note and the late file");
      if (await File.ReadAllTextAsync(guard) != "keep" || Directory.EnumerateFiles(folder, "*.tmp").Any())
        throw new InvalidOperationException("Declining a replacement must not commit anything.");
      CaptureUiSmokeTrace.Stage("pins.text-race retained draft, recovery and competing file");

      using (File.Open(guard, FileMode.Open, FileAccess.Read, FileShare.None))
      {
        pin.SmokePickTextPath = () => Task.FromResult<string?>(guard);
        InvokeTextPinAction(pin.SmokeRoot, "关闭");
        await ChooseTextCloseAsync(pin, "另存并关闭");
        await ChooseTextCloseAsync(pin, "替换文件");
        await WaitForTextPinAsync(() => pin.StatusText.Contains("另存失败"), "report the locked file");
      }
      if (await File.ReadAllTextAsync(guard) != "keep" || Directory.EnumerateFiles(folder, "*.tmp").Any() ||
          File.Exists(path) || pin.Disposed || pin.RecoveryState().Content.ReplaceLineEndings("\n") != edited)
        throw new InvalidOperationException("Failed save changed the target, left a temporary file or discarded the note.");

      var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
      int requests = 0;
      pin.SmokePickTextPath = () => { requests++; return pending.Task; };
      InvokeTextPinAction(pin.SmokeRoot, "另存为");
      await WaitForTextPinAsync(() => requests == 1, "open one picker");
      pin.Close();
      if (await PreparePinsExitAsync() || pinsExitReview || pin.Disposed || pin.SmokeTextDecision is not null ||
          TextPinButton(pin.SmokeRoot, "另存为").IsEnabled || requests != 1)
        throw new InvalidOperationException("Save, close and exit must not race for the note.");
      pin.SmokeInputText("选择期间修改");
      pending.SetResult(path);
      await WaitForTextPinAsync(() => pin.StatusText.Contains("变动"), "reject stale text");
      if (File.Exists(path)) throw new InvalidOperationException("A late picker wrote stale text.");
      pin.SmokeInputText(edited);
      pin.SmokePickTextPath = () => Task.FromResult<string?>(path);
      InvokeTextPinAction(pin.SmokeRoot, "另存为");
      await WaitForTextPinAsync(() => pin.StatusText.StartsWith("已另存为", StringComparison.Ordinal), "save the note");
      string expected = edited.ReplaceLineEndings("\r\n");
      if (pin.Disposed || await File.ReadAllTextAsync(path) != expected)
        throw new InvalidOperationException("Save As must retain the exact multiline note and the open editor.");

      pin.SmokeInputText("再修改");
      ShowPinManager();
      await WaitForTextPinAsync(() => pinManager!.SmokeRoot.IsLoaded, "open pin manager");
      InvokeTextPinAction(pinManager!.SmokeRoot, "关闭");
      pin.SmokePickTextPath = () => Task.FromResult<string?>(other);
      await ChooseTextCloseAsync(pin, "另存并关闭");
      await WaitForTextPinAsync(() => pin.Disposed, "close after saving");
      if (await File.ReadAllTextAsync(other) != "再修改" || await File.ReadAllTextAsync(path) != expected ||
          pinSnapshotStore.LoadRecovery().Any(item => item.Id == pin.PinId))
        throw new InvalidOperationException("Saving a new version must preserve the earlier export and retire recovery.");
      CaptureUiSmokeTrace.Stage("pins.text-export read-back, cancelled, locked, late, manager");

      var restored = CreateTypedPin(TypedPinWindow.ContentKind.Text, saved.Id);
      restored.Restore(saved);
      await WaitForTextPinAsync(() => restored.SmokeRoot.IsLoaded, "load recovery");
      restored.Close();
      await WaitForTextPinAsync(() => restored.SmokeTextDecision?.IsOpen == true, "protect the recovered note");
      if (!await PreparePinsExitAsync() || restored.SmokeTextDecision is not null ||
          pinSnapshotStore.LoadRecovery().Single(item => item.Id == saved.Id).Content != saved.Content)
        throw new InvalidOperationException("Application exit must freeze the prompt and recover the unchanged note.");
      CancelPinsExitPreparation();
      restored.Close();
      await ChooseTextCloseAsync(restored, "放弃并关闭");
      await WaitForTextPinAsync(() => restored.Disposed, "discard the restored text on request");
      var blank = CreateTypedPin(TypedPinWindow.ContentKind.Text);
      blank.Close();
      if (typedPins.Count != 0 || Directory.GetFiles(folder).Length != 3)
        throw new InvalidOperationException("Blank or explicitly discarded notes must close without new files.");

      var clean = CreateTypedPin(TypedPinWindow.ContentKind.Text, initialText: "原文");
      clean.SmokePickTextPath = () => Task.FromResult<string?>(Path.Combine(folder, "clean.txt"));
      await WaitForTextPinAsync(() => clean.SmokeRoot.IsLoaded && clean.SmokeRoot.ActualWidth > 0, "load new text");
      if (clean.RecoveryState().Content != "原文" || !TextPinButton(clean.SmokeRoot, "另存为").IsEnabled)
        throw new InvalidOperationException("Saving must be available for initial text before the first edit.");
      InvokeTextPinAction(clean.SmokeRoot, "另存为");
      await WaitForTextPinAsync(() => clean.StatusText.StartsWith("已另存为", StringComparison.Ordinal), "save clean text");
      clean.SmokeInputText("中间修订");
      clean.SmokePickTextPath = () => Task.FromResult<string?>(guard);
      InvokeTextPinAction(clean.SmokeRoot, "另存为");
      await WaitForTextPinAsync(() => clean.SmokeTextDecision?.IsOpen == true, "confirm replacement");
      clean.SmokeInputText("原文");
      await ChooseTextCloseAsync(clean, "替换文件");
      await WaitForTextPinAsync(() => clean.StatusText.Contains("变动"), "refuse stale replacement");
      if (await File.ReadAllTextAsync(guard) != "keep")
        throw new InvalidOperationException("A late replacement wrote stale text.");
      InvokeTextPinAction(clean.SmokeRoot, "另存为");
      await ChooseTextCloseAsync(clean, "替换文件");
      await WaitForTextPinAsync(() => clean.StatusText.StartsWith("已另存为", StringComparison.Ordinal), "replace on request");
      if (await File.ReadAllTextAsync(guard) != "原文")
        throw new InvalidOperationException("Explicit replacement did not save the current text.");
      clean.SmokeInputText("已另存之后再修改");
      clean.SmokeInputText("原文");
      clean.Close();
      if (!clean.Disposed || await File.ReadAllTextAsync(Path.Combine(folder, "clean.txt")) != "原文")
        throw new InvalidOperationException("Returning to the exported text must allow closing without another prompt.");
    }
    finally
    {
      CancelPinsExitPreparation();
      pinManager?.ForceClose();
      foreach (var typed in typedPins.ToArray()) typed.ForceClose();
    }
  }
}
