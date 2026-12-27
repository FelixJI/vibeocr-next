using System.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using VibeOCR.App.Services;

namespace VibeOCR.App.Features.Pins;

internal sealed partial class TypedPinWindow
{
  private Button? saveTextButton;
  private Flyout? textDecision;
  private string? savedText;
  private bool textSaveStatusCurrent;
  private bool savingText;
  private bool closingWithDecision;

  internal Func<Task<string?>>? SmokePickTextPath { get; set; }
  internal Grid SmokeRoot => root;
  internal Flyout? SmokeTextDecision => textDecision;
  internal nint SmokeHandle => WinRT.Interop.WindowNative.GetWindowHandle(window);

  private bool HasUnsavedText => kind == ContentKind.Text &&
      !string.IsNullOrWhiteSpace(editor.Text) && editor.Text != savedText;

  private void UpdateTextSaveState()
  {
    if (disposed || saveTextButton is null) return;
    saveTextButton.IsEnabled = !savingText && !string.IsNullOrWhiteSpace(editor.Text);
    if (!savingText && !textSaveStatusCurrent) status.Text = editor.Text == savedText ? "已另存" : "";
  }

  internal bool CanPrepareTextExit()
  {
    if (!savingText) return true;
    status.Text = "请先完成或取消另存，再退出应用。";
    return false;
  }

  private async Task<string?> PickTextPathAsync()
  {
    if (SmokePickTextPath is { } pick) return await pick();
    var picker = new FileSavePicker(window.AppWindow.Id)
    {
      SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
      SuggestedFileName = "VibeOCR-文字",
    };
    picker.FileTypeChoices.Add("UTF-8 文本", [".txt"]);
    return (await picker.PickSaveFileAsync())?.Path;
  }

  private async Task SaveTextAsync(bool closeAfterSave)
  {
    if (disposed || exitFrozen || savingText || kind != ContentKind.Text || string.IsNullOrWhiteSpace(editor.Text)) return;
    string text = editor.Text;
    savingText = true;
    UpdateTextSaveState();
    status.Text = "正在选择保存位置…";
    try
    {
      string? path = await PickTextPathAsync();
      if (disposed || exitFrozen) return;
      if (path is null)
      {
        status.Text = "已取消另存";
        return;
      }
      if (!string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
      {
        status.Text = "请选择 .txt 文件";
        return;
      }
      if (editor.Text != text)
      {
        status.Text = "文字有变动，请重新另存";
        return;
      }

      // 系统选择器负责已有文件的替换确认。选取新文件后出现的同名目标不能覆盖。
      bool replace = File.Exists(path);
      status.Text = "正在保存…";
      await Task.Run(() => AtomicFile.Write(path, stream =>
      {
        using var writer = new StreamWriter(stream, new UTF8Encoding(false, true), leaveOpen: true);
        writer.Write(text.ReplaceLineEndings("\r\n"));
      }, overwrite: replace));
      if (disposed || exitFrozen) return;
      savedText = text;
      if (editor.Text != text)
      {
        status.Text = "已保存之前的版本，当前有新修改";
        return;
      }
      status.Text = $"已另存为 {Path.GetFileName(path)}";
      if (closeAfterSave) CloseWithDecision();
    }
    catch (Exception error)
    {
      AppLog.Warn($"Text pin save failed: {error.GetType().Name}");
      if (!disposed) status.Text = "另存失败，文字已保留，请换位置重试";
    }
    finally
    {
      savingText = false;
      textSaveStatusCurrent = true;
      UpdateTextSaveState();
    }
  }

  private void CloseWithDecision()
  {
    if (disposed || exitFrozen) return;
    DismissTextDecision();
    closingWithDecision = true;
    try { window.Close(); }
    finally { closingWithDecision = false; }
  }

  private void DismissTextDecision()
  {
    Flyout? decision = textDecision;
    textDecision = null;
    decision?.Hide();
  }

  // 系统关闭、钉图管理和窗口按钮共用同一决策。轻关弹层等于继续编辑。
  private bool HoldCloseForText()
  {
    if (exitFrozen || savingText) return true;
    if (!HasUnsavedText) return false;
    if (textDecision is not null) return true;
    try
    {
      if (presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
      window.Activate();
      string requested = editor.Text;
      var panel = new StackPanel { Spacing = 6 };
      var prompt = new Flyout { Content = panel, ShouldConstrainToRootBounds = false };
      textDecision = prompt;
      panel.Children.Add(new TextBlock { Text = "文字还未另存，关闭后将丢失。" });
      AddChoice("继续编辑", () =>
      {
        editor.Focus(FocusState.Programmatic);
        return Task.CompletedTask;
      });
      AddChoice("另存并关闭", () => SaveTextAsync(closeAfterSave: true));
      AddChoice("放弃并关闭", () =>
      {
        CloseWithDecision();
        return Task.CompletedTask;
      });
      prompt.Closed += (_, _) => { if (textDecision == prompt) textDecision = null; };
      prompt.ShowAt(band);

      void AddChoice(string label, Func<Task> apply)
      {
        Button button = AddBandButton(panel, label, () =>
        {
          if (disposed || exitFrozen || textDecision != prompt) return Task.CompletedTask;
          DismissTextDecision();
          if (editor.Text == requested) return apply();
          status.Text = "文字有变动，请重新确认";
          return Task.CompletedTask;
        });
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
      }
    }
    catch (Exception error)
    {
      textDecision = null;
      AppLog.Warn($"Text pin close prompt failed: {error.GetType().Name}");
      status.Text = "暂时无法确认关闭，文字已保留";
    }
    return true;
  }
}
