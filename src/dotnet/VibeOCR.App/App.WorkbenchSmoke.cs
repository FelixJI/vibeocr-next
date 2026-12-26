using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Features.Pins;
using VibeOCR.App.Features.Settings;
using VibeOCR.App.Features.Shell;
using VibeOCR.App.Services;
using VibeOCR.App.ViewModels;
using VibeOCR.Platform.Bootstrap;

namespace VibeOCR.App;

public sealed partial class App
{
  private sealed class SmokeHotkeys : IHotkeyRegistrar
  {
    public bool Register(string hotkey, out string? conflict) { conflict = null; return true; }
    public void Unregister() { }
  }
  private sealed class SmokeStartup : IStartupRegistrar
  {
    public bool IsEnabled => false;
    public bool SetEnabled(bool enabled) => true;
  }

  internal static byte[] SmokePng() =>
    Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

  private MainWindow CreateSmokeWorkbench(PortableLayout layout, Func<string, PinHistoryStore>? pinHistoryFactory = null)
  {
    layout = layout with { WebAssetsRoot = Path.Combine(AppContext.BaseDirectory, "WebAssets") };
    MainWindow? main = null;
    string service = pinHistoryFactory is null ? "workbench-smoke" : "pins-smoke";
    main = new MainWindow(new DiagnosticsViewModel(service, new PrerequisiteReport([])), layout,
      () => new RecognitionViewModel(_inferenceGateway, new InputService(() => WinRT.Interop.WindowNative.GetWindowHandle(main!))),
      static () => throw new InvalidOperationException(), static () => throw new InvalidOperationException(),
      static () => throw new InvalidOperationException(), () => new SettingsViewModel(_inferenceGateway),
      () => new ShellViewModel(new SmokeHotkeys(), new SmokeStartup()),
      static () => throw new InvalidOperationException(), new WindowLayoutStore(Path.Combine(layout.DataRoot, "layout.json")),
      inferenceAttached: () => false, supervisorInstanceId: () => main?.SmokeServiceInstance ?? service,
      preparePinnedTextLayer: pinHistoryFactory is null ? null :
        (session, revision, path, token) => main!.VerifyMaskedPinOcrInputAsync(session, revision, path, token),
      pinHistoryFactory: pinHistoryFactory);
    return main;
  }
}
