using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using VibeOCR.App.Services;
using VibeOCR.App.Workbench;

namespace VibeOCR.App;

public sealed partial class MainWindow
{
  private async Task<object> MeasurePdfRotationAsync(string mode, int timeoutMinutes)
  {
    var ready = await WaitForPaddlePdfAsync(s => !s.IsBusy && s.PageCount >= 100 &&
      s.DetectedCount == s.PageCount, TimeSpan.FromMinutes(timeoutMinutes));
    string session = ready.SessionId ?? throw new InvalidOperationException("Missing PDF session.");
    await WaitForPaddleModeAsync("#pdf-task-engine", mode);
    await SelectSmokeValueAsync("#pdf-task-engine", mode);
    await SelectSmokeValueAsync("#pdf-operation-range", "selected");
    if (ready.SelectedPages is { Count: > 0 })
    {
      await ClickWorkbenchSmokeButtonAsync("取消选择");
      await WaitForPaddlePdfAsync(s => s.SelectedPages?.Count == 0, TimeSpan.FromSeconds(10));
    }
    await ClickWorkbenchSmokeButtonAsync("状态格");
    const string pageButton = ".pdf-status-grid [data-page-index='0'] > button";
    await WaitForSmokeDomAsync($"!!document.querySelector({JsonSerializer.Serialize(pageButton)})", TimeSpan.FromSeconds(30));
    await WorkbenchWebView.CoreWebView2.ExecuteScriptAsync(
      $"document.querySelector({JsonSerializer.Serialize(pageButton)}).dispatchEvent(new MouseEvent('click', {{ bubbles: true, ctrlKey: true }}))");
    await WaitForPaddlePdfAsync(s => s.SelectedPages is [0], TimeSpan.FromSeconds(10));

    async Task<object> Measure(string label, string button, Func<PdfWorkbenchState, bool> done)
    {
      RecordPaddleSmokeStage(label);
      using var traffic = new RotationTraffic(session);
      using var subscription = DiagnosticListener.AllListeners.Subscribe(traffic);
      await WorkbenchWebView.CoreWebView2.ExecuteScriptAsync(
        "window.__rotationGaps=[]; window.__rotationLast=performance.now();" +
        "window.__rotationTimer=setInterval(()=>{const t=performance.now();" +
        "window.__rotationGaps.push(t-window.__rotationLast);window.__rotationLast=t},50)");
      List<int> modelSizes = [], appliedPages = [];
      var observedModel = commandHandler.Pdf.ActivePdf ?? throw new InvalidOperationException("Missing active model");
      observedModel.ModelAppliedSmokeProbe = modelSizes.Add;
      observedModel.PageAppliedSmokeProbe = appliedPages.Add;
      long start = Stopwatch.GetTimestamp();
      PdfWorkbenchState result;
      string gaps;
      try
      {
        await ClickWorkbenchSmokeButtonAsync(button);
        result = await WaitForPaddlePdfAsync(s => s.SessionId == session && !s.IsBusy && done(s),
          TimeSpan.FromMinutes(timeoutMinutes));
      }
      finally
      {
        observedModel.ModelAppliedSmokeProbe = null;
        observedModel.PageAppliedSmokeProbe = null;
        gaps = await WorkbenchWebView.CoreWebView2.ExecuteScriptAsync(
          "clearInterval(window.__rotationTimer); window.__rotationGaps");
      }
      var intervals = JsonSerializer.Deserialize<double[]>(gaps) ?? [];
      return new { label, elapsed_ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
        web_timer_intervals_ms = intervals, applied_model_sizes = modelSizes, applied_page_indices = appliedPages, result.Revision, result.Summary, requests = traffic.Complete() };
    }
    var manual = await Measure("single page rotation", "顺时针 90°", s => s.Revision > ready.Revision &&
      s.IsModified && s.Pages?.First().Rotation == 90);
    var rotated = await WaitForPaddlePdfAsync(s => s.IsModified, TimeSpan.FromSeconds(10));
    await OpenPdfToolsSmokeAsync();
    var automatic = await Measure("correct selected page orientation", "自动文字朝向",
      s => s.Revision > rotated.Revision && s.Pages?.First().Rotation == 0);
    var saved = await RunPaddlePdfSaveAsync("rotation-baseline");
    return new { input_kind = "pdf_rotation", ready.PageCount, manual, automatic, saved };
  }

  // Observe actual loopback HTTP responses only for the owned synthetic session.
  private sealed class RotationTraffic(string session) : IObserver<DiagnosticListener>,
    IObserver<KeyValuePair<string, object?>>, IDisposable
  {
    private readonly string prefix = $"/v2/pdf/sessions/{Uri.EscapeDataString(session)}/";
    private readonly List<(string Operation, long? Bytes)> responses = [];
    private IDisposable? listener;
    public void OnNext(DiagnosticListener value)
    {
      if (value.Name == "HttpHandlerDiagnosticListener") listener = value.Subscribe(this);
    }
    public void OnNext(KeyValuePair<string, object?> value)
    {
      if (value.Key != "System.Net.Http.HttpRequestOut.Stop" ||
        value.Value?.GetType().GetProperty("Response")?.GetValue(value.Value) is not HttpResponseMessage response ||
        response.RequestMessage?.RequestUri is not { IsLoopback: true } uri ||
        !uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) return;
      string operation = uri.AbsolutePath[prefix.Length..];
      if (operation is "model" or "rotate")
        lock (responses) responses.Add((operation, response.Content.Headers.ContentLength));
    }
    public object Complete()
    {
      lock (responses)
      {
        if (!responses.Any(row => row.Operation == "rotate") || responses.Any(row => row.Bytes is null))
          throw new InvalidOperationException("Rotation HTTP response evidence incomplete.");
        return responses.Select(row => new { operation = row.Operation, body_bytes = row.Bytes }).ToArray();
      }
    }
    public void OnCompleted() { }
    public void OnError(Exception error) => AppLog.Warn($"Rotation HTTP observer: {error.Message}");
    public void Dispose() => listener?.Dispose();
  }
}
