using System.Diagnostics;
using VibeOCR.App.Features.Settings;
using VibeOCR.App.Workbench;

namespace VibeOCR.App;

public sealed partial class MainWindow
{
  private async Task<object> AttachCaptureCatalogSupervisorAsync()
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
    long started = Stopwatch.GetTimestamp();
    WorkbenchCommandReceipt receipt = await application.ExecuteAsync(
      new WorkbenchCommandEnvelope(Guid.NewGuid(), new RefreshRuntimeCommand()), timeout.Token);
    if (!receipt.Ok || smokeManagedSession?.Invoke() is not { } session ||
        smokeInferenceAttached?.Invoke() != true || smokeStartupEnsureAttempts?.Invoke() != 1 ||
        session.Process.ProcessId is not { } pid || pid <= 0)
      throw new InvalidOperationException($"Busy catalog smoke did not attach the packaged Supervisor. {receipt.Error}");
    return new { instance_id = session.InstanceId, pid,
      prepared_ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds };
  }

  private sealed class CaptureCatalogGate : IAsyncDisposable
  {
    private readonly SettingsViewModel model;
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(25));
    private readonly TaskCompletionSource<long> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task<long> refresh;

    private CaptureCatalogGate(SettingsViewModel model)
    {
      this.model = model;
      model.SmokeBeforeSelectionRead = HoldAsync;
      refresh = RefreshAsync();
    }

    internal static async Task<CaptureCatalogGate> EnterAsync(SettingsViewModel model)
    {
      var gate = new CaptureCatalogGate(model);
      try
      {
        await gate.entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // 只冻结当前刷新。候选的后续请求仍需排在真实门之后。
        model.SmokeBeforeSelectionRead = null;
        return gate;
      }
      catch
      {
        await gate.DisposeAsync();
        throw;
      }
    }

    private async Task HoldAsync(CancellationToken cancellationToken)
    {
      entered.TrySetResult(Stopwatch.GetTimestamp());
      await release.Task.WaitAsync(cancellationToken);
    }

    private async Task<long> RefreshAsync()
    {
      if (!await model.RefreshSelectionAsync(lifetime.Token) || model.RecognitionSelection is null)
        throw new InvalidOperationException("The real catalog refresh did not publish a snapshot after release.");
      return Stopwatch.GetTimestamp();
    }

    internal async Task<object> ObserveAsync(ImageEditWindow editor)
    {
      var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      void Observe(string state)
      {
        if (state == "bootstrap-received") received.TrySetResult();
      }
      editor.Host.StateChanged += Observe;
      try
      {
        if (editor.BootstrapReceivedTimestamp is null)
          await received.Task.WaitAsync(TimeSpan.FromSeconds(10), lifetime.Token);
      }
      finally { editor.Host.StateChanged -= Observe; }
      long bootstrap = editor.BootstrapReceivedTimestamp ??
        throw new InvalidOperationException("The real editor did not receive bootstrap.");
      // 未解耦的候选最多等待五秒；在其超时前主动放行，并保留真实首帧。
      TimeSpan remaining = TimeSpan.FromSeconds(4) - Stopwatch.GetElapsedTime(bootstrap);
      if (remaining > TimeSpan.Zero)
        await Task.WhenAny(editor.Presented, Task.Delay(remaining, lifetime.Token));
      lifetime.Token.ThrowIfCancellationRequested();
      long released = Stopwatch.GetTimestamp();
      release.TrySetResult();
      long completed = await refresh.WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token);
      long presented = await editor.Presented.WaitAsync(TimeSpan.FromSeconds(10), lifetime.Token);
      long enteredAt = await entered.Task;
      double Elapsed(long timestamp) => Stopwatch.GetElapsedTime(enteredAt, timestamp).TotalMilliseconds;
      return new
      {
        bootstrap_after_enter_ms = Elapsed(bootstrap),
        barrier_release_after_enter_ms = Elapsed(released),
        refresh_completed_after_enter_ms = Elapsed(completed),
        native_reveal_after_enter_ms = Elapsed(presented),
        native_reveal_while_held = presented < released,
      };
    }

    public async ValueTask DisposeAsync()
    {
      model.SmokeBeforeSelectionRead = null;
      release.TrySetResult();
      lifetime.Cancel();
      try { await refresh; }
      catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
      finally { lifetime.Dispose(); }
    }
  }
}
