using VibeOCR.App.Workbench;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class ScreenshotCaptureLifecycleTests
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

  [Fact]
  public async Task OverlappingCapturesShareOneWaitAndRestoreOnce()
  {
    var lifecycle = new ScreenshotCaptureLifecycle();
    int restores = 0;
    void Restore() => restores++;
    Assert.True(lifecycle.WaitAsync().IsCompleted);

    // 第一张截图在途；其终态回调里重入第二张：只有首个需要隐藏，两者共享同一个等待。
    Assert.True(lifecycle.Starting());
    Task first = lifecycle.WaitAsync();
    Assert.False(lifecycle.Starting());
    Task second = lifecycle.WaitAsync();

    // 旧截图先收尾：不恢复窗口，也不唤醒任何等待者。
    lifecycle.Finished(Restore);
    Assert.Equal(0, restores);
    Assert.False(first.IsCompleted);
    Assert.False(second.IsCompleted);

    // 最后一个结束：恢复一次后才唤醒。
    lifecycle.Finished(Restore);
    await Task.WhenAll(first, second).WaitAsync(Timeout, TestContext.Current.CancellationToken);
    Assert.Equal(1, restores);
    Assert.True(lifecycle.WaitAsync().IsCompleted);

    // restore 内同步 Starting 开启的新周期：不被旧收尾清除或唤醒；WaitAsync
    // 复查到新周期后继续等待，而非提前返回。
    lifecycle.Starting();
    Task next = lifecycle.WaitAsync();
    lifecycle.Finished(() => { restores++; lifecycle.Starting(); });
    Assert.Equal(2, restores);
    Assert.False(next.IsCompleted);
    Assert.False(lifecycle.WaitAsync().IsCompleted);
    lifecycle.Finished(Restore);
    await next.WaitAsync(Timeout, TestContext.Current.CancellationToken);
    Assert.Equal(3, restores);
    Assert.True(lifecycle.WaitAsync().IsCompleted);
  }

  [Fact]
  public async Task UnpairedAndLateFinishedDoNothing()
  {
    var lifecycle = new ScreenshotCaptureLifecycle();
    int restores = 0;
    void Restore() => restores++;
    // Starting 处理前抛错导致的补发、或重复的 Finished：不恢复窗口。
    lifecycle.Finished(Restore);
    lifecycle.Starting();
    Task waiter = lifecycle.WaitAsync();
    lifecycle.Finished(Restore);
    lifecycle.Finished(Restore);
    Assert.Equal(1, restores);
    await waiter.WaitAsync(Timeout, TestContext.Current.CancellationToken);

    // 关窗唤醒等待者；之后迟到的收尾不恢复窗口。
    lifecycle.Starting();
    lifecycle.Starting();
    Task draining = lifecycle.WaitAsync();
    lifecycle.Reset();
    await draining.WaitAsync(Timeout, TestContext.Current.CancellationToken);
    lifecycle.Finished(Restore);
    Assert.Equal(1, restores);
    Assert.True(lifecycle.WaitAsync().IsCompleted);
  }

  [Fact]
  public async Task RestoreFailureStillWakesWaiters()
  {
    var lifecycle = new ScreenshotCaptureLifecycle();
    lifecycle.Starting();
    Task waiter = lifecycle.WaitAsync();
    Assert.Throws<InvalidOperationException>(() =>
      lifecycle.Finished(() => throw new InvalidOperationException("Synthetic restore failure.")));
    await waiter.WaitAsync(Timeout, TestContext.Current.CancellationToken);
    // 在途计数已归零：下一张截图重新建立等待。
    Assert.True(lifecycle.Starting());
    Assert.False(lifecycle.WaitAsync().IsCompleted);
    lifecycle.Reset();
  }
}
