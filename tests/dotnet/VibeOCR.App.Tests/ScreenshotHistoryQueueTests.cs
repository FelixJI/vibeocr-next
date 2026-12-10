using VibeOCR.App.Workbench;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class ScreenshotHistoryQueueTests
{
  [Fact]
  public async Task SealRejectsWaitingAdmissionAndDrainsAlreadyAcceptedWrite()
  {
    var operations = new WorkbenchOperations();
    var queue = new ScreenshotHistoryQueue(operations);
    var accepted = new PinHistoryCapture(Guid.NewGuid(), 0);
    var denied = new PinHistoryCapture(Guid.NewGuid(), 0);
    var encoderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var encoderRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken token = TestContext.Current.CancellationToken;
    Assert.True(await queue.TryEnqueueAsync(accepted, ScreenshotHistoryQueue.MaximumBytes, true, () =>
    {
      encoderStarted.TrySetResult();
      return encoderRelease.Task;
    }, token));
    Task<bool> waiting = queue.TryEnqueueAsync(denied, 1, true, () => throw new InvalidOperationException(), token);
    Task drain = queue.Seal();
    try
    {
      await encoderStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
      Assert.False(drain.IsCompleted);
      Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(5), token));
    }
    finally { encoderRelease.TrySetResult(); }
    await drain.WaitAsync(TimeSpan.FromSeconds(5), token);
    await operations.DrainAsync();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task HeldWritesApplyBackpressureAndCommitInOrder(bool saturateBytes)
  {
    var operations = new WorkbenchOperations();
    var queue = new ScreenshotHistoryQueue(operations);
    // Exercise accounting without allocating giant fixtures.
    int capacity = saturateBytes ? 1 : ScreenshotHistoryQueue.MaximumPending;
    long size = saturateBytes ? ScreenshotHistoryQueue.MaximumBytes : 1;
    var accepted = Enumerable.Range(0, capacity + 1).Select(_ => new PinHistoryCapture(Guid.NewGuid(), 0)).ToArray();
    var order = new List<int>();
    CancellationToken token = TestContext.Current.CancellationToken;
    Task<bool> Enqueue(int index) => queue.TryEnqueueAsync(accepted[index], size, true, () =>
    {
      order.Add(index);
      return Task.CompletedTask;
    }, token);
    for (int i = 0; i < capacity; i++) Assert.True(await Enqueue(i));
    Task<bool> waiting = Enqueue(capacity);
    Assert.False(waiting.IsCompleted);
    // Releasing newer reveals cannot let their writes pass the accepted head.
    for (int i = capacity - 1; i >= 0; i--) queue.ReleaseReveal(accepted[i].Id);
    Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(5), token));
    await queue.Seal().WaitAsync(TimeSpan.FromSeconds(5), token);
    Assert.Equal(Enumerable.Range(0, capacity + 1), order);
    Assert.False(await Enqueue(capacity));
    await operations.DrainAsync();
  }
}
