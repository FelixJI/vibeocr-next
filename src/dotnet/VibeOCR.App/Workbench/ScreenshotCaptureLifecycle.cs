namespace VibeOCR.App.Workbench;

/// <summary>
/// 宿主侧的截图生命周期等待。上一张截图的终态同步回调里可以重入下一张截图，
/// 两个生命周期因此重叠：它们共享同一个等待——首个 Starting 建立等待，最后一个
/// Finished 才恢复一次窗口并在恢复后唤醒等待者，中间的 Finished 既不恢复窗口
/// 也不唤醒。未配对的 Finished（订阅者在 Starting 处理前抛错、关窗后迟到）无事可做。
/// </summary>
internal sealed class ScreenshotCaptureLifecycle
{
  private readonly object sync = new();
  private TaskCompletionSource? finished;
  private int depth;

  /// <summary>当前全部在途截图结束时完成；没有在途截图时已完成。</summary>
  private Task Completion
  {
    get { lock (sync) return finished?.Task ?? Task.CompletedTask; }
  }

  /// <summary>截图开始；返回是否为首个在途截图（只有它需要隐藏编辑窗）。</summary>
  internal bool Starting()
  {
    lock (sync)
    {
      if (++depth > 1) return false;
      finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
      return true;
    }
  }

  /// <summary>
  /// 截图收尾。仍有在途截图或未配对时直接返回；最后一个结束时执行一次
  /// <paramref name="restore"/>，之后唤醒旧周期的等待者。等待句柄在 restore
  /// 之前就已摘下：restore 内同步 Starting 开启的新周期不受旧收尾影响。
  /// </summary>
  internal void Finished(Action restore)
  {
    TaskCompletionSource? source;
    lock (sync)
    {
      if (depth == 0) return;
      if (--depth > 0) return;
      source = finished;
      finished = null;
    }
    try { restore(); }
    finally { source?.TrySetResult(); }
  }

  /// <summary>等待全部在途截图结束；等待期间又有新截图开始时继续等新的。</summary>
  internal async Task WaitAsync()
  {
    while (Completion is { IsCompleted: false } pending) await pending;
  }

  /// <summary>关窗：丢弃在途计数并唤醒等待者（事件已解绑，不再有后续收尾）。</summary>
  internal void Reset()
  {
    TaskCompletionSource? source;
    lock (sync) { depth = 0; source = finished; finished = null; }
    source?.TrySetResult();
  }
}
