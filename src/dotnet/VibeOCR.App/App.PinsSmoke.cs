using VibeOCR.App.Features.Pins;
using VibeOCR.Platform.Bootstrap;

namespace VibeOCR.App;

public sealed partial class App
{
  private async Task VerifyPinsUiAsync(PortableLayout layout, bool lifecycle, bool selection = false)
  {
    var decodeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var decodeReleased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var seed = new PinHistoryStore(layout.DataRoot);
    seed.SetEnabled(true);
    seed.RecordSuccessfulCapture("startup-probe", SmokePng());
    seed.SetEnabled(false);
    MainWindow main = CreateSmokeWorkbench(layout, dataRoot => new PinHistoryStore(dataRoot, validateLoadedImage: async png =>
    {
      decodeStarted.TrySetResult();
      await decodeReleased.Task;
      await PinSnapshotStore.ValidatePngAsync(png, CancellationToken.None);
      return true;
    }));
    // 真实启动链验证：恢复根枚举抛存储异常（一次性，消费后还原），
    // MainWindow 仍应正常就绪，不因不可读而启动失败。
    main.SmokeInjectRecoveryRootFailure();
    main.SmokeExitCoordinatorFailureProbe = async probe =>
    {
      MainWindow? previous = _window;
      _window = main;
      SmokeBeforePinShutdown = probe;
      try { await RequestAppExitAsync(main.AppWindow); }
      finally { SmokeBeforePinShutdown = null; _window = previous; }
    };
    Task bridgeReady = main.ActivateWorkbenchSmokeAsync("pins");
    bool scenarioPassed = false;
    try
    {
      await decodeStarted.Task;
      if (selection)
      {
        decodeReleased.TrySetResult(true);
        await main.SmokeHistoryInitialization;
        await main.VerifyPinSelectionToTextPinAsync(bridgeReady);
      }
      else
      {
        if (!main.AppWindow.IsVisible || !main.SmokeHistoryInitializing)
          throw new InvalidOperationException("Main window activation waited for history decoding.");
        await main.VerifyLoadingHistoryQueryAsync(() => decodeReleased.TrySetResult(true));
        await main.SmokeHistoryInitialization;
        await main.VerifyPinsSelfCheckAsync(lifecycle, bridgeReady);
      }
      scenarioPassed = true;
    }
    finally
    {
      CaptureUiSmokeTrace.Stage("pins.main-shutdown.begin");
      decodeReleased.TrySetResult(true);
      await main.ShutdownWorkbenchSmokeAsync("pins", scenarioPassed);
      CaptureUiSmokeTrace.Stage("pins.main-shutdown.end");
    }
  }
}
