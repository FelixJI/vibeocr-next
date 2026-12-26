using VibeOCR.App.Features.Configuration;
using VibeOCR.App.Workbench;
using VibeOCR.Platform.Bootstrap;

namespace VibeOCR.App;

public sealed partial class App
{
  private async Task VerifyImageConversionRetryUiAsync(PortableLayout layout)
  {
    string folder = Directory.CreateDirectory(Path.Combine(layout.DataRoot, $"conversion-{Guid.NewGuid():N}")).FullName;
    EditorPreferencesStore.Save(layout, new(EditorPreferences.Default with { Output = new(NameTemplate: "result-{index}") }, folder));
    MainWindow main = CreateSmokeWorkbench(layout);
    bool passed = false;
    try
    {
      await main.ActivateWorkbenchSmokeAsync("conversion");
      await main.VerifyImageConversionRetryAsync(folder);
      passed = true;
    }
    finally { await main.ShutdownWorkbenchSmokeAsync("conversion", passed); }
  }
}

public sealed partial class MainWindow
{
  internal async Task VerifyImageConversionRetryAsync(string folder)
  {
    await NavigateSmokeAsync("图像转换", ".conversion-output");
    string[] paths = [Path.Combine(folder, "a.png"), Path.Combine(folder, "b.png"), Path.Combine(folder, "c.png")];
    byte[] png = App.SmokePng();
    await File.WriteAllBytesAsync(paths[0], png);
    await File.WriteAllBytesAsync(paths[1], new byte[] { 1, 2, 3, 4 });
    await File.WriteAllBytesAsync(paths[2], png);
    var dropped = new AddDroppedImageConversionFilesCommand(paths);
    if (!(await application.ExecuteAsync(new WorkbenchCommandEnvelope(Guid.NewGuid(), dropped), CancellationToken.None)).Ok)
      throw new InvalidOperationException("The conversion queue rejected the synthetic images.");

    await ClickWorkbenchSmokeButtonAsync("开始转换");
    await ClickWorkbenchSmokeButtonAsync("定位失败项 #2");
    await WaitForSmokeDomAsync(
      """document.activeElement?.dataset.outcome === 'decodeUnavailable' && document.activeElement.textContent.includes('b.png')""",
      TimeSpan.FromSeconds(5));
    IEnumerable<string?> Outputs() => Directory.GetFiles(folder, "result-*").Select(Path.GetFileName).Order();
    if (!Outputs().SequenceEqual((string[])["result-1.png", "result-3.png"]))
      throw new InvalidOperationException("Only the first and third outputs should exist before repairing the second input.");
    CaptureUiSmokeTrace.Stage("conversion.located-failed-second.output-count=2");
    await File.WriteAllBytesAsync(paths[1], png);
    await ClickWorkbenchSmokeButtonAsync("仅重试失败项（1）");
    await WaitForSmokeDomAsync(
      """document.querySelectorAll('.batch-item[data-outcome="succeeded"]').length === 3""", TimeSpan.FromSeconds(10));
    if (!Outputs().SequenceEqual((string[])["result-1.png", "result-2.png", "result-3.png"]) ||
        paths.Any(path => !File.ReadAllBytes(path).SequenceEqual(png)))
      throw new InvalidOperationException("Retry changed an original or produced missing or duplicate output.");
    CaptureUiSmokeTrace.Stage("conversion.retry-only-second.output-count=3");
  }
}
