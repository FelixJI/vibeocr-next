using VibeOCR.App.Services;

namespace VibeOCR.App.Workbench;

// The capture guard admits one producer at a time. Accepted BMPs already belong to
// the app, so the queue can retain their buffers without copying or leasing a file.
internal sealed class ScreenshotHistoryQueue(WorkbenchOperations operations)
{
  internal const int MaximumPending = 4;
  internal const long MaximumBytes = (256L << 20) + 54; // 最大原始屏幕像素预算与 BMP 文件头。
  private readonly object gate = new();
  private Task tail = Task.CompletedTask;
  private TaskCompletionSource changed = NewSignal();
  private readonly Dictionary<Guid, TaskCompletionSource> reveal = [];
  private int pending;
  private long pendingBytes;
  private bool sealedForExit;

  internal Task Drain { get { lock (gate) return tail; } }

  internal async Task<bool> TryEnqueueAsync(
    PinHistoryCapture capture, long bytes, bool waitForReveal, Func<Task> write, CancellationToken cancellationToken)
  {
    if (bytes < 1 || bytes > MaximumBytes)
      throw new InvalidDataException("截图超出历史记录原始数据预算。");
    while (true)
    {
      Task space;
      lock (gate)
      {
        if (sealedForExit || operations.IsDisposed || cancellationToken.IsCancellationRequested) return false;
        if (pending < MaximumPending && bytes <= MaximumBytes - pendingBytes)
        {
          pending++;
          pendingBytes += bytes;
          capture.OriginalPending = true;
          Task presented = Task.CompletedTask;
          if (waitForReveal)
          {
            TaskCompletionSource signal = NewSignal();
            reveal.Add(capture.Id, signal);
            presented = signal.Task;
          }
          Task previous = tail;
          tail = Task.Run(() => WriteAsync(previous, presented, capture, bytes, write));
          operations.Track(tail);
          return true;
        }
        space = changed.Task;
      }
      try { await space.WaitAsync(cancellationToken); }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return false; }
    }
  }

  private async Task WriteAsync(Task previous, Task presented, PinHistoryCapture capture, long bytes, Func<Task> write)
  {
    try
    {
      await previous.ConfigureAwait(false);
      try { await presented.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
      catch (TimeoutException) { AppLog.Warn("Screenshot history started after the editor presentation deadline."); }
      await write().ConfigureAwait(false);
    }
    catch (Exception error) { AppLog.Error("Screenshot history queue failed", error); }
    finally
    {
      lock (gate)
      {
        capture.OriginalPending = false;
        reveal.Remove(capture.Id);
        pending--;
        pendingBytes -= bytes;
        SignalChange();
      }
    }
  }

  internal Task Seal()
  {
    lock (gate)
    {
      sealedForExit = true;
      foreach (TaskCompletionSource signal in reveal.Values) signal.TrySetResult();
      SignalChange();
      return tail;
    }
  }

  internal bool HoldsForReveal(Guid session)
  {
    lock (gate) return reveal.ContainsKey(session);
  }

  internal void ReleaseReveal(Guid session)
  {
    lock (gate)
      if (reveal.Remove(session, out TaskCompletionSource? signal)) signal.TrySetResult();
  }

  internal void Resume()
  {
    lock (gate)
    {
      sealedForExit = operations.IsDisposed;
      SignalChange();
    }
  }

  private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

  private void SignalChange()
  {
    changed.TrySetResult();
    changed = NewSignal();
  }
}
