using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class WorkbenchResourcesOwnerTests
{
  [Fact]
  public async Task AQueuedPreviewGetsItsOwnDeadlineWhenASlowFetchTimesOut()
  {
    string root = Path.Combine(Path.GetTempPath(), $"vibeocr-queued-previews-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    using var broker = new WorkbenchResourceBroker(root);
    var operations = new WorkbenchOperations();
    var deadlines = new List<CancellationTokenSource>();
    var owner = new WorkbenchResourcesOwner(broker, root, operations, (_, timeout) => deadlines.Add(timeout));
    CancellationToken token = TestContext.Current.CancellationToken;
    try
    {
      async Task<byte[]> Slow(CancellationToken cancellationToken)
      {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return InferenceClientStub.TestPng;
      }

      Task<WorkbenchResourceResponse> Open(Func<CancellationToken, Task<byte[]>> fetch)
      {
        WorkbenchResourceReference image = owner.LeasePreviewImage(fetch, "image/png");
        return broker.OpenAsync(new Uri(image.Url), token).AsTask();
      }

      Task<WorkbenchResourceResponse>[] slow = Enumerable.Range(0, 3).Select(_ => Open(Slow)).ToArray();
      Task<WorkbenchResourceResponse> queued = Open(_ => Task.FromResult(InferenceClientStub.TestPng));
      Assert.Equal(3, deadlines.Count);
      Assert.False(queued.IsCompleted);
      await deadlines[0].CancelAsync();
      await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => slow[0]);
      await using (WorkbenchResourceResponse response = await queued.WaitAsync(token))
        Assert.Equal(InferenceClientStub.TestPng.Length, response.ContentLength);
      Assert.Equal(4, deadlines.Count);

      operations.BeginDispose();
      await operations.DrainAsync();
      foreach (Task<WorkbenchResourceResponse> remaining in slow.Skip(1))
        await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => remaining);
    }
    finally
    {
      operations.BeginDispose();
      await operations.DrainAsync();
      owner.Release();
      operations.Release();
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task UnadoptedPreviewWithLockedFileIsReclaimedOnLaterRelease()
  {
    string root = Path.Combine(Path.GetTempPath(), $"vibeocr-locked-preview-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    using var broker = new WorkbenchResourceBroker(root);
    var operations = new WorkbenchOperations();
    FileStream? locked = null;
    var owner = new WorkbenchResourcesOwner(broker, root, operations, (path, _) =>
      locked = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
    try
    {
      WorkbenchResourceReference preview = owner.LeasePreviewImage(
        _ => Task.FromResult(InferenceClientStub.TestPng), "image/png");
      CancellationToken token = TestContext.Current.CancellationToken;
      await Assert.ThrowsAsync<WorkbenchResourceAccessException>(async () =>
        await broker.OpenAsync(new Uri(preview.Url), token));
      Assert.NotNull(locked);
      Assert.False(owner.TryReleaseResource(preview));
      string path = locked.Name;
      Assert.True(File.Exists(path));
      await locked.DisposeAsync();
      locked = null;
      Assert.True(owner.TryReleaseResource(preview));
      Assert.False(File.Exists(path));
      Assert.Equal(0, broker.ActiveResourceCount);
    }
    finally
    {
      if (locked is not null) await locked.DisposeAsync();
      operations.BeginDispose();
      await operations.DrainAsync();
      owner.Release();
      operations.Release();
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task ConcurrentRetirementAndPublishingKeepOnlySurvivingResources()
  {
    string root = Path.Combine(Path.GetTempPath(), $"vibeocr-resource-retirement-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
      using var broker = new WorkbenchResourceBroker(root);
      var owner = new WorkbenchResourcesOwner(broker, root, new WorkbenchOperations());
      byte[] bytes = [1, 2, 3, 4];
      var previous = new List<WorkbenchResourceReference>();
      for (int i = 0; i < 16; i++)
        previous.Add(await owner.PublishBytesAsync(bytes, "image/png", ".png", TestContext.Current.CancellationToken));
      var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      Task[] retirements = previous.Select(resource => Task.Run(async () =>
      {
        await start.Task;
        owner.ReleaseResource(resource);
      })).ToArray();
      Task<WorkbenchResourceReference>[] publications = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
      {
        await start.Task;
        return await owner.PublishBytesAsync(bytes, "image/png", ".png", TestContext.Current.CancellationToken);
      })).ToArray();
      start.SetResult();
      await Task.WhenAll(retirements.Concat<Task>(publications));
      Assert.Equal(16, Directory.GetFiles(Path.Combine(root, "session")).Length);
      foreach (WorkbenchResourceReference retired in previous)
        await Assert.ThrowsAsync<WorkbenchResourceAccessException>(async () =>
          await broker.OpenAsync(new Uri(retired.Url), TestContext.Current.CancellationToken));
      foreach (Task<WorkbenchResourceReference> publication in publications)
      {
        WorkbenchResourceReference resource = await publication;
        await using WorkbenchResourceResponse live = await broker.OpenAsync(new Uri(resource.Url), TestContext.Current.CancellationToken);
        using var copy = new MemoryStream();
        await live.Content.CopyToAsync(copy, TestContext.Current.CancellationToken);
        Assert.Equal(bytes, copy.ToArray());
      }
      owner.Release();
      Assert.Empty(Directory.GetFiles(Path.Combine(root, "session")));
    }
    finally { Directory.Delete(root, recursive: true); }
  }
}