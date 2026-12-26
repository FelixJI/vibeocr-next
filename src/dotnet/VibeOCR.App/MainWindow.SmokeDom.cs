using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Windows.Storage;
using Windows.Storage.Streams;
using VibeOCR.App.Workbench;
using VibeOCR.App.Services;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;

namespace VibeOCR.App;

public sealed partial class MainWindow
{

  // 在 Activate 之前订阅，避免错过早到的首帧。冷启动和场景操作共享外层
  // 30 秒进程预算，订阅任务存在本身并不表示首次快照已经发完。
  internal async Task ActivateWorkbenchSmokeAsync(string scope)
  {
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void Observe(string state)
    {
      CaptureUiSmokeTrace.Stage($"{scope}.host.{state}");
      if (state == "bridge-ready") ready.TrySetResult();
    }
    webHost.StateChanged += Observe;
    try
    {
      Activate();
      await ready.Task;
      if (!webHost.HasSubscription)
        throw new InvalidOperationException("Workbench subscription ended during bootstrap.");
    }
    finally { webHost.StateChanged -= Observe; }
  }

  internal async Task ShutdownWorkbenchSmokeAsync(string scope, bool verifyBrowserExit)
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
        throw new InvalidOperationException("Smoke WebView2 browser process is missing.");
      WorkbenchWebView.Close();
      CoreWebView2BrowserProcessExitKind exitKind = await browserExited.Task.WaitAsync(TimeSpan.FromSeconds(10));
      if (exitKind != CoreWebView2BrowserProcessExitKind.Normal)
        throw new InvalidOperationException($"Smoke WebView2 process {browserPid} exited with {exitKind}.");
      CaptureUiSmokeTrace.Stage($"{scope}.browser-exited");
    }
    finally
    {
      if (environment is not null) environment.BrowserProcessExited -= OnBrowserExited;
    }
  }

  private async Task NavigateSmokeAsync(string label, string selector)
  {
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    TimeSpan budget = TimeSpan.FromSeconds(30);
    string query = "document.querySelector('a[aria-label=" + JsonSerializer.Serialize(label) + "]')";
    // bridge-ready acknowledges bootstrap delivery, before React commits navigation.
    await WaitForSmokeDomAsync($"!!{query}", budget);
    string script = "(() => { const a=" + query +
      "; if(!a) return false; a.click(); return true; })()";
    if (await WorkbenchWebView.CoreWebView2.ExecuteScriptAsync(script) != "true")
      throw new InvalidOperationException($"Smoke navigation unavailable: {label}");
    TimeSpan remaining = budget - elapsed.Elapsed;
    await WaitForSmokeDomAsync($"!!document.querySelector({JsonSerializer.Serialize(selector)})",
      remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
  }

  private async Task EnterSmokeTextAsync(string selector, string value)
  {
    string script = "(() => { const e=document.querySelector(" + JsonSerializer.Serialize(selector) +
      "); if(!e) return false; const proto=e instanceof HTMLTextAreaElement?HTMLTextAreaElement.prototype:e instanceof HTMLInputElement?HTMLInputElement.prototype:null; if(!proto) return false; const setter=Object.getOwnPropertyDescriptor(proto,'value').set; " +
      "setter.call(e," + JsonSerializer.Serialize(value) + "); e.dispatchEvent(new Event('input',{bubbles:true})); return true; })()";
    if (await WorkbenchWebView.CoreWebView2.ExecuteScriptAsync(script) != "true")
      throw new InvalidOperationException($"Smoke input unavailable: {selector}");
    await Task.Delay(100);
  }

  private async Task ClickWorkbenchSmokeButtonAsync(string label, string selector = "button")
  {
    await WaitForSmokeDomAsync(
      "(() => { const b=Array.from(document.querySelectorAll(" +
      JsonSerializer.Serialize(selector) + ")).find(b => " +
      "b.textContent?.trim() === " + JsonSerializer.Serialize(label) +
      " && !b.disabled); if (!b) return false; b.click(); return true; })()",
      TimeSpan.FromSeconds(30));
  }

  private async Task SelectSmokeValueAsync(string selector, string value, bool waitForSelection = true)
  {
    // 设置页刷新期间 Select 合法禁用；就绪（存在+option+enabled）与赋值+change
    // 在同一 DOM turn 完成，避免两次 ExecuteScript 之间的竞态。
    await WaitForSmokeDomAsync(
      "(() => { const e=document.querySelector(" + JsonSerializer.Serialize(selector) +
      "); if(!e || e.disabled || !Array.from(e.options).some(o => o.value === " +
      JsonSerializer.Serialize(value) + ")) return false; e.value=" + JsonSerializer.Serialize(value) +
      "; e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()",
      TimeSpan.FromMinutes(2));
    if (!waitForSelection) return;
    await Task.Delay(100);
    // 后置等待：选择触发的 invalidate 会同步清空兼容结果，自动 compat 查询
    // 可能在选择之后补发并重新 busy 禁用控件；等待控件保持目标值且可交互。
    await WaitForSmokeDomAsync(
      "(() => { const e=document.querySelector(" + JsonSerializer.Serialize(selector) +
      "); return !!e && e.value === " + JsonSerializer.Serialize(value) +
      " && !e.disabled; })()",
      TimeSpan.FromMinutes(2));
  }

  private async Task WaitForSmokeDomAsync(string predicate, TimeSpan timeout,
    bool editorSurface = false)
  {
    using var cancellation = new CancellationTokenSource(timeout);
    while (true)
    {
      // 现场面逐次读取：scene 窗口由 DispatcherQueue 异步创建，早绑定会冻结
      // fallback；CoreWebView2 未初始化时继续轮询，不当作 DOM 证据。
      if ((editorSurface ? SmokeEditorWebView : WorkbenchWebView).CoreWebView2 is { } view &&
          await view.ExecuteScriptAsync($"(() => !!({predicate}))()") == "true")
        return;
      try { await Task.Delay(100, cancellation.Token); }
      catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
      {
        // 最小超时诊断：predicate + 该 surface 下 managed Select 值/disabled 与
        // 按钮标签/disabled 概览；不含整页 body 或凭据类内容。
        string probe = "probe-unavailable";
        if ((editorSurface ? SmokeEditorWebView : WorkbenchWebView).CoreWebView2 is { } failed)
          probe = await failed.ExecuteScriptAsync(
            "(() => { const s=document.querySelector('#paddle-backend-select'); " +
            "return { managedSelect: s ? { value: s.value, disabled: s.disabled } : null, " +
            "buttons: Array.from(document.querySelectorAll('button')).map(b => " +
            "({ label: (b.textContent || '').trim(), disabled: b.disabled })) }; })()");
        throw new TimeoutException(
          $"Smoke DOM wait timed out after {timeout} on " +
          $"{(editorSurface ? "editor" : "workbench")} surface; predicate={predicate}; probe={probe}");
      }
    }
  }
}
