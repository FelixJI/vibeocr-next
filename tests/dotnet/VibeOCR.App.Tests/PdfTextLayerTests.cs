using System.Buffers.Binary;
using System.Text.Json;
using VibeOCR.App.Features.Pdf;
using VibeOCR.App.Inference;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class PdfTextLayerTests
{
  [Fact]
  public async Task WholeBookBeyondWindowSkipsExistingAndBoundsUploadsWritesAndResults()
  {
    var client = new PdfClient(70);
    client.Layered.UnionWith((int[])[0, 69]);
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", CancellationToken.None);
    Assert.Equal(70, model.DetectedCount);
    await model.StartOcrAsync(Enumerable.Range(0, 70).ToArray(), false, CancellationToken.None, true);
    Assert.Equal(Enumerable.Range(1, 68), client.Written);
    Assert.All(client.BatchSizes, size => Assert.InRange(size, 1, 4));
    Assert.All(client.UploadSizes, size => Assert.InRange(size, 1, 4));
    Assert.Equal(17, client.UploadSizes.Count);
    Assert.All(client.Dpis, dpi => Assert.Equal(300, dpi));
    Assert.Equal(70, model.TextLayerCount);
    Assert.Equal(68, model.AddedCount);
    Assert.True(model.IsModified);
    Assert.True(model.Pages.Count(page => page.Result is not null) <= 64);
    await model.PrepareResultsAsync(0, 64, CancellationToken.None);
    Assert.NotNull(model.Pages[1].Result);
    Assert.Null(model.Pages[68].Result);
    int before = client.Written.Count;
    await model.StartOcrAsync(Enumerable.Range(0, 70).ToArray(), false, CancellationToken.None, true);
    Assert.Equal(before, client.Written.Count);
    await model.StartOcrAsync([1], true, CancellationToken.None, true);
    Assert.Equal(before + 1, client.Written.Count);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ResultReadbackCannotReviveRetiredWindowsAndCanReloadOnReturn(bool switchedAway)
  {
    var client = new PdfClient(192);
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic-192.pdf", CancellationToken.None);
    await model.StartOcrAsync(Enumerable.Range(0, 192).ToArray(), false, CancellationToken.None);
    Assert.Equal(192, model.Pages.Count(page => page.ResultReference is not null));
    Assert.Equal(64, model.Pages.Count(page => page.Result is not null));
    string job0 = model.Pages[0].ResultReference!.JobId, job64 = model.Pages[64].ResultReference!.JobId;
    var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    client.BeforeObserve = id => id == job0 ? first.Task : id == job64 ? second.Task : Task.CompletedTask;
    Task old0 = model.PrepareResultsAsync(0, 64, CancellationToken.None);
    Task old64 = model.PrepareResultsAsync(64, 64, CancellationToken.None);
    try
    {
      await model.PrepareResultsAsync(128, 64, CancellationToken.None);
      Assert.Equal(64, model.Pages.Count(page => page.Result is not null));
      // AddPdfPath/Activate 切走实际调用同一 Trim(0,0) seam。
      if (switchedAway) model.TrimResultCache(0, 0);
    }
    finally { first.TrySetResult(); second.TrySetResult(); await Task.WhenAll(old0, old64); }
    Assert.All(model.Pages.Where(page => switchedAway || page.Index < 128), page => { Assert.Null(page.Result); Assert.Equal("", page.OcrText); });
    Assert.Equal(switchedAway ? 0 : 64, model.Pages.Count(page => page.Result is not null));
    Assert.Equal(192, model.Pages.Count(page => page.ResultReference is not null));
    client.BeforeObserve = null;
    await model.PrepareResultsAsync(0, 64, CancellationToken.None);
    Assert.All(model.Pages.Take(64), page => { Assert.NotNull(page.Result); Assert.Equal($"中文 page-{page.Index}", page.OcrText); });
    Assert.All(model.Pages.Skip(64), page => Assert.Null(page.Result));
  }

  [Fact]
  public async Task ResultReadbackDoesNotUseAReplacedReferenceAfterObserve()
  {
    var client = new PdfClient(1); var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", CancellationToken.None);
    await model.StartOcrAsync([0], false, CancellationToken.None);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    client.BeforeObserve = _ => release.Task;
    Task pending = model.PrepareResultsAsync(0, 0, CancellationToken.None);
    await pending;
    pending = model.PrepareResultsAsync(0, 1, CancellationToken.None);
    model.Pages[0].ResultReference = null; // 清引用入口的最小边界：不能把旧 job 回填到新归属。
    release.TrySetResult(); await pending;
    Assert.Null(model.Pages[0].Result); Assert.Equal("", model.Pages[0].OcrText);
  }

  [Fact]
  public async Task ClosingAndReplacingDocumentReleaseWorkerSession()
  {
    var client = new PdfClient(1);
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("first.pdf", CancellationToken.None);
    await model.OpenPathAsync("second.pdf", CancellationToken.None);
    Assert.Equal(1, client.CloseCalls);
    await model.CloseSessionAsync(CancellationToken.None);
    Assert.Equal(2, client.CloseCalls);
    Assert.Empty(model.Pages);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RetiringDocumentDrainsReadbackBeforeForgettingItsJob(bool replace)
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var client = new PdfClient(1);
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", ct);
    await model.StartOcrAsync([0], false, ct, addTextLayer: true);
    model.TrimResultCache(0, 0);
    string job = model.Pages[0].ResultReference!.JobId;
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    client.BeforeObserve = _ => release.Task;
    Task read = model.PrepareResultsAsync(0, 1, ct);
    try
    {
      Assert.False(read.IsCompleted);
      Task retire = replace ? model.OpenPathAsync("replacement.pdf", ct) : model.CloseSessionAsync(ct);
      try
      {
        Assert.False(retire.IsCompleted);
        Assert.Empty(client.Forgotten);
        Assert.Equal(0, client.CloseCalls);
        Assert.True(model.IsModified);
      }
      finally { release.TrySetResult(); }
      await retire.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.Equal(job, Assert.Single(client.Forgotten));
      Assert.Equal(1, client.CloseCalls);
      Assert.Equal(replace, model.HasSession);
      Assert.False(model.IsSettling);
    }
    finally { release.TrySetResult(); await read; }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ReplacementWaitsForRetryableJobRelease(bool requestAlreadyCommitted)
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var client = new PdfClient(1);
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("first.pdf", ct);
    await model.StartOcrAsync([0], false, ct, addTextLayer: true);
    client.ForgetError = new IOException("injected forget response loss");
    client.RemoveJobBeforeError = requestAlreadyCommitted;

    await model.OpenPathAsync("replacement.pdf", ct);
    Assert.Equal(1, client.OpenCalls);
    Assert.Equal(1, client.CloseCalls);
    Assert.Null(model.SessionId);
    Assert.True(model.HasPendingResultCleanup);
    Assert.True(model.IsModified);
    Assert.Equal(PdfPageState.Done, Assert.Single(model.Pages).State);

    client.ForgetError = null;
    await model.OpenPathAsync("replacement.pdf", ct);
    Assert.Equal(2, client.OpenCalls);
    Assert.Equal(1, client.CloseCalls);
    Assert.Equal(0, client.OwnedJobs);
    Assert.Equal(new[] { "job-1", "job-1" }, client.ForgetAttempts);
    Assert.False(model.HasPendingResultCleanup);
    Assert.True(model.HasSession);
  }

  [Fact]
  public async Task OcrRejectsAnOversizedSingletonWithoutSubmittingItOrDroppingOtherPages()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    byte[] oversized = InferenceClientStub.TestPng.ToArray();
    BinaryPrimitives.WriteInt32BigEndian(oversized.AsSpan(16), 4001);
    BinaryPrimitives.WriteInt32BigEndian(oversized.AsSpan(20), 4000);
    var client = new PdfClient(2) { PageImage = page => page == 0 ? oversized : InferenceClientStub.TestPng };
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", ct);
    await model.StartOcrAsync([0, 1], false, ct, addTextLayer: true);
    Assert.Equal(1, Assert.Single(client.UploadSizes));
    Assert.Equal(1, Assert.Single(client.Written));
    Assert.Equal(PdfPageState.Failed, model.Pages[0].State);
    Assert.Equal(PdfPageState.Done, model.Pages[1].State);
    Assert.Contains("渲染预算", model.Summary);
  }

  [Fact]
  public async Task RecognitionYieldsAfterUnchangedObservationAndDrainsPagedOutcomes()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var client = new PdfClient(1);
    var cursors = new List<int>();
    int waits = 0;
    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    client.OnObservation = (sequence, terminal) =>
    {
      cursors.Add(sequence);
      if (cursors.Count <= 2)
        return terminal with { ThroughSequence = sequence, Snapshot = terminal.Snapshot with { State = JobState.Running }, Outcomes = [] };
      if (sequence == 0) return terminal with { More = true };
      return terminal with { Outcomes = [] };
    };
    var runner = new InferenceJobRunner(client, token => { waits++; return resume.Task.WaitAsync(token); });
    Task<InferenceJobRun> run = runner.RunRecognitionAsync("OCR", JobPriority.Background,
      (InferenceUploadInput[])[new("page-0", "page-1.png", "image/png", InferenceClientStub.TestPng)], options: null, cancellationToken: ct);
    try
    {
      Assert.False(run.IsCompleted);
      Assert.Equal(new[] { 0, 0 }, cursors);
      Assert.Equal(1, waits);
    }
    finally { resume.TrySetResult(); }
    InferenceJobRun result = await run.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Equal(new[] { 0, 0, 0, 1 }, cursors);
    Assert.Equal(1, waits);
    Assert.Equal(ItemState.Succeeded, result.OutcomesByClientItemKey["page-0"].State);
  }

  [Fact]
  public async Task CancelWaitsForWriteAndCancellationSignalAndRetainsCommittedPage()
  {
    var client = new PdfClient(2) { WriteGate = new(), CancelGate = new() };
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", CancellationToken.None);
    Task adding = model.StartOcrAsync([0, 1], false, CancellationToken.None, true);
    Assert.True(model.IsSettling);
    model.Cancel();
    await model.RotateAsync([0], 90, CancellationToken.None);
    await model.StartOcrAsync([0], false, CancellationToken.None, true);
    Assert.Equal(0, client.RotateCalls);
    Assert.Single(client.UploadSizes);
    client.WriteGate.SetResult();
    await Task.Yield();
    Assert.True(model.IsSettling);
    client.CancelGate.SetResult();
    await adding;
    Assert.False(model.IsSettling);
    Assert.True(model.Pages[0].AddedThisSession);
    Assert.Equal(PdfPageState.Done, model.Pages[0].State);
    Assert.True(model.IsModified);
  }

  [Fact]
  public async Task CancellationKeepsGateUntilRecognitionWorkerIsTerminal()
  {
    var client = new PdfClient(1) { TerminalGate = new() };
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", CancellationToken.None);
    Task adding = model.StartOcrAsync([0], false, CancellationToken.None, true);
    model.Cancel();
    await model.SaveAsync("copy.pdf", CancellationToken.None);
    Assert.Null(client.SaveSettings);
    Assert.True(model.IsSettling);
    client.TerminalGate.SetResult();
    await adding;
    Assert.True(client.JobCancelRequested);
    Assert.False(model.IsSettling);
    Assert.Empty(client.Written);
    Assert.Empty(client.Forgotten);
    await model.CloseSessionAsync(TestContext.Current.CancellationToken);
    Assert.Equal("job-1", Assert.Single(client.Forgotten));
  }

  [Fact]
  public async Task CloseWaitsForCommittedSubmitReplyAndReleasesTheCancelledJob()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var observingTerminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var client = new PdfClient(1)
    {
      BeforeSubmitReply = token => { committed.TrySetResult(); return reply.Task.WaitAsync(token); },
      BeforeObserve = _ => { observingTerminal.TrySetResult(); return Task.CompletedTask; },
      TerminalGate = terminal,
    };
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", ct);
    Task running = model.StartOcrAsync([0], false, ct, addTextLayer: true);
    try
    {
      await committed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.Equal(1, client.OwnedJobs);
      model.Cancel();
      Task close = model.CloseSessionAsync(ct);
      Assert.False(close.IsCompleted);
      Assert.Equal(0, client.CloseCalls);

      reply.TrySetResult();
      await observingTerminal.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.Equal(1, client.JobCancelCommands);
      Assert.False(close.IsCompleted);
      Assert.Equal(0, client.CloseCalls);
      Assert.Empty(client.ForgetAttempts);

      terminal.TrySetResult();
      await Task.WhenAll(running, close).WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.Equal(1, client.CloseCalls);
      Assert.Equal("job-1", Assert.Single(client.Forgotten));
      Assert.Equal(0, client.OwnedJobs);
      Assert.Empty(client.Written);
      Assert.False(model.HasSession);
    }
    finally { reply.TrySetResult(); terminal.TrySetResult(); }
  }

  [Fact]
  public async Task CancelledOpenWaitsForResourceAndClosesLateSession()
  {
    var client = new PdfClient(1) { OpenGate = new() };
    var model = new PdfViewModel(client, new Source());
    Task opening = model.OpenPathAsync("late.pdf", CancellationToken.None);
    model.Cancel();
    Assert.True(model.IsSettling);
    client.OpenGate.SetResult();
    await opening;
    Assert.Equal(1, client.CloseCalls);
    Assert.False(model.HasSession);
    Assert.False(model.IsSettling);
  }

  [Fact]
  public async Task UnknownRecognitionTerminalKeepsGateAndCloseFailureKeepsRecoveryReference()
  {
    var client = new PdfClient(1) { TerminalGate = new(), FailTerminal = true };
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", CancellationToken.None);
    Task adding = model.StartOcrAsync([0], false, CancellationToken.None, true);
    model.Cancel();
    Assert.True(model.IsCancellingRecognition);
    Assert.Null(model.TerminalIssue);
    client.TerminalGate.SetResult();
    await adding;
    Assert.True(model.IsSettling);
    Assert.Equal(PdfIssueKind.OwnershipUnknown, model.TerminalIssue);
    Assert.Contains("job-1", model.Summary);
    Assert.Contains("终态未确认", model.Summary);
    Assert.Empty(client.Written);
    await model.SaveAsync("must-not-write.pdf", TestContext.Current.CancellationToken);
    await model.RotateAsync([0], 90, TestContext.Current.CancellationToken);
    Assert.Equal(0, client.SaveCalls);
    Assert.Equal(0, client.RotateCalls);
    client.FailClose = true;
    await Assert.ThrowsAsync<IOException>(() => model.CloseSessionAsync(CancellationToken.None));
    Assert.Equal("pdf", model.SessionId);
    Assert.True(model.IsSettling);
    client.FailClose = false;
    client.FailTerminal = false;
    bool remoteTerminal = false;
    var recovery = new List<string>();
    int initialCancels = client.JobCancelCommands;
    client.OnObservation = (_, update) =>
    {
      recovery.Add(remoteTerminal ? "terminal" : "running");
      return remoteTerminal ? update : update with { Snapshot = update.Snapshot with { State = JobState.Running }, Outcomes = [] };
    };
    await Assert.ThrowsAsync<InvalidOperationException>(() => model.CloseSessionAsync(CancellationToken.None));
    Assert.True(model.HasPendingResultCleanup);
    Assert.Equal(new[] { "running", "running" }, recovery);
    Assert.Equal(initialCancels + 1, client.JobCancelCommands);
    Assert.Empty(client.ForgetAttempts);

    remoteTerminal = true;
    await model.CloseSessionAsync(CancellationToken.None);
    Assert.False(model.HasSession);
    Assert.False(model.IsSettling);
    Assert.False(model.HasPendingResultCleanup);
    Assert.Equal(new[] { "running", "running", "terminal" }, recovery);
    Assert.Equal(initialCancels + 1, client.JobCancelCommands);
    Assert.Equal("job-1", Assert.Single(client.Forgotten));
    Assert.Equal(0, client.OwnedJobs);
    Assert.Equal(2, client.CloseCalls);
  }

  [Theory]
  [InlineData(null)]
  [InlineData(12)]
  public async Task MissingOrNonInvertibleAngleAllowsExtractionButRejectsTextLayer(int? angle)
  {
    var client = new PdfClient(1) { Angle = angle };
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", CancellationToken.None);
    await model.StartOcrAsync([0], false, CancellationToken.None, true);
    Assert.Empty(client.Written);
    Assert.Equal(PdfPageState.Failed, model.Pages[0].State);
    Assert.Equal("中文 page-0", model.Pages[0].OcrText);
    await model.StartOcrAsync([0], false, CancellationToken.None);
    Assert.Equal(PdfPageState.Done, model.Pages[0].State);
  }

  [Fact]
  public async Task ConfirmedSaveFailureCanBeRetriedAndSettingsSaveClearsDirty()
  {
    var client = new PdfClient(1);
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", CancellationToken.None);
    await model.StartOcrAsync([0], false, CancellationToken.None, true);
    // 明确确认的失败（4xx 校验拒绝）：结果确定未写入，不进入未确认/待重开
    // 状态，可以安全重试同一路径。
    client.FailSave = new InferenceClientException(HttpV2ErrorCode.ValidationError, "synthetic settings rejected", false);
    PdfSaveResult failed = await model.SaveAsync("copy.pdf", CancellationToken.None);
    Assert.Equal(PdfSaveDisposition.Failed, failed.Disposition);
    Assert.True(model.IsModified);
    Assert.False(model.IsSettling);
    client.FailSave = null;
    model.SetProcessingSettings(new(FontSizeRatio: .6, CompressOnSave: false));
    PdfSaveResult saved = await model.SaveAsync("copy.pdf", CancellationToken.None);
    Assert.Equal(PdfSaveDisposition.Saved, saved.Disposition);
    Assert.False(model.IsModified);
    Assert.Equal(.6, client.SaveSettings!["font_size_ratio"].GetDouble());
    Assert.False(client.SaveSettings["compress_on_save"].GetBoolean());
  }

  [Fact]
  public async Task UnconfirmedSaveKeepsDirtyAndTargetAndBlocksBlindRetry()
  {
    var client = new PdfClient(1);
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", CancellationToken.None);
    await model.StartOcrAsync([0], false, CancellationToken.None, true);
    Assert.True(model.IsModified);
    // 提交后传输失败：结果未知，按未确认处理，不盲目重试同一路径。
    client.FailSave = new IOException("injected transport failure");
    PdfSaveResult unconfirmed = await model.SaveAsync("copy.pdf", CancellationToken.None);
    Assert.Equal(PdfSaveDisposition.Unconfirmed, unconfirmed.Disposition);
    Assert.True(model.IsModified);
    Assert.Equal("synthetic.pdf", model.FilePath);
    Assert.True(model.IsSettling);
    // 收尾确认前再次保存被拒绝，且不再发送第二次保存请求。
    int wireCalls = client.SaveCalls;
    PdfSaveResult rejected = await model.SaveAsync("copy.pdf", CancellationToken.None);
    Assert.Equal(PdfSaveDisposition.Rejected, rejected.Disposition);
    Assert.Equal(wireCalls, client.SaveCalls);
    Assert.True(model.IsModified);
    Assert.Equal("synthetic.pdf", model.FilePath);
  }

  [Fact]
  public void PixelBudgetAndPersistentOptionsAreReal()
  {
    var settings = new PdfProcessingSettings(RenderDpi: 600, MaxPixels: 4_000_000, FontSizeRatio: .6, CompressOnSave: false);
    int dpi = settings.DpiFor(612, 792);
    Assert.InRange(dpi, 72, 599);
    Assert.True(Math.Ceiling(612 * dpi / 72d) * Math.Ceiling(792 * dpi / 72d) <= settings.MaxPixels);
    Assert.Throws<ArgumentException>(() => settings.DpiFor(100000, 100000));
    string root = Path.Combine(Path.GetTempPath(), "vibeocr-pdf-options-" + Guid.NewGuid().ToString("N"));
    try
    {
      Directory.CreateDirectory(root);
      var layout = PortableLayout.Resolve(Path.Combine(root, "VibeOCR.Next.exe"), "production");
      layout.EnsurePortableState();
      settings.Save(layout);
      Assert.Equal(settings, PdfProcessingSettings.Load(layout));
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
  }

  private sealed class Source : IPdfFileSource
  {
    public Task<string?> PickFileAsync(CancellationToken ct) => Task.FromResult<string?>(null);
  }
  private sealed class PdfClient(int count) : InferenceClientStub
  {
    public HashSet<int> Layered { get; } = [];
    public HashSet<int> Added { get; } = [];
    public List<int> Written { get; } = [];
    public List<int> BatchSizes { get; } = [];
    public List<int> UploadSizes { get; } = [];
    public List<int> Dpis { get; } = [];
    public List<string> Forgotten { get; } = [];
    public List<string> ForgetAttempts { get; } = [];
    private readonly Dictionary<string, IReadOnlyList<JobItem>> _jobs = [];
    public int OwnedJobs => _jobs.Count;
    private bool _dirty;
    public int? Angle { get; init; } = 0;
    public TaskCompletionSource? OpenGate { get; init; }
    public bool FailTerminal { get; set; }
    public Exception? ForgetError { get; set; }
    public bool RemoveJobBeforeError { get; set; }
    public Func<int, byte[]>? PageImage { get; init; }
    public bool FailClose { get; set; }
    public TaskCompletionSource? WriteGate { get; init; }
    public TaskCompletionSource? CancelGate { get; init; }
    public TaskCompletionSource? TerminalGate { get; init; }
    public bool JobCancelRequested => JobCancelCommands > 0;
    public int JobCancelCommands { get; private set; }
    public int RotateCalls { get; private set; }
    public int CloseCalls { get; private set; }
    public int OpenCalls { get; private set; }
    public override Task ClosePdfSessionAsync(string session, CancellationToken ct) { CloseCalls++; if (FailClose) throw new IOException("injected close failure"); return Task.CompletedTask; }
    public Exception? FailSave { get; set; }
    public int SaveCalls { get; private set; }
    public IReadOnlyDictionary<string, JsonElement>? SaveSettings { get; private set; }
    private Wire.PdfPageInfoMirror Page(int index) => new() { PageIndex = index, HasTextLayer = Layered.Contains(index), HasOcrTextLayer = Added.Contains(index), Rect = new double[] { 0, 0, 612, 792 }.Select(value => JsonSerializer.SerializeToElement(value)).ToArray() };
    private Wire.PdfDocumentMirror Model() => new() { Pages = Enumerable.Range(0, count).Select(Page).ToArray(), IsModified = _dirty };
    public override async Task<PdfSessionOpenResult> OpenPdfSessionAsync(string path, string? password, CancellationToken ct)
    {
      Assert.False(ct.CanBeCanceled);
      OpenCalls++;
      if (OpenGate is not null) await OpenGate.Task;
      return new PdfSessionOpenResult("pdf", count, path, Model());
    }
    public override Task<Wire.PdfDocumentMirror> GetPdfModelAsync(string session, CancellationToken ct) => Task.FromResult(Model());
    public override Task LoadPdfAsync(string session, Action<JsonElement> progress, CancellationToken ct)
    {
      for (int i = 0; i < count; i++) progress(JsonSerializer.SerializeToElement(new { phase = "load", current = i + 1, total = count, page_payload = Page(i) }));
      return Task.CompletedTask;
    }
    public override Task<byte[]> RenderPdfPreviewAsync(string session, int page, int dpi, CancellationToken ct) { Dpis.Add(dpi); return Task.FromResult(PageImage?.Invoke(page) ?? TestPng); }
    public Func<CancellationToken, Task>? BeforeSubmitReply { get; init; }
    public override async Task<JobRef> SubmitAsync(SubmitRequest request, IReadOnlyDictionary<string, SubmitUpload> uploads, CancellationToken ct)
    {
      UploadSizes.Add(uploads.Count);
      string id = "job-" + UploadSizes.Count;
      var items = request.Items.Select((item, index) => new JobItem { ItemId = id + "-" + index, ClientItemKey = item.ClientItemKey, Ordinal = index, DisplayName = item.DisplayName, State = ItemState.Queued }).ToArray();
      _jobs[id] = items;
      if (BeforeSubmitReply is { } before) await before(ct);
      return new JobRef { JobId = id, Items = items };
    }
    public Func<string, Task>? BeforeObserve { get; set; }
    public Func<int, JobUpdate, JobUpdate>? OnObservation { get; set; }
    public override async Task<JobUpdate> ObserveAsync(string id, int sequence, CancellationToken ct)
    {
      if (BeforeObserve is { } before) await before(id);
      if (TerminalGate is not null)
      {
        if (!JobCancelRequested) await Task.Delay(Timeout.Infinite, ct);
        else { await TerminalGate.Task.WaitAsync(ct); if (FailTerminal) throw new IOException("terminal observation failed"); }
      }
      var items = _jobs[id];
      var update = new JobUpdate {
        Events = [], Snapshot = new JobSnapshot { JobId = id, Kind = JobKind.Recognition, Priority = JobPriority.Background, State = JobState.Completed, Items = items }, ThroughSequence = sequence + 1,
        Outcomes = items.Select(item => new ItemOutcome { ItemId = item.ItemId, Attempt = 1, State = ItemState.Succeeded, PayloadType = "ocr.v1", Payload = Payload(item.ClientItemKey ?? throw new InvalidOperationException("Missing client key.")) }).ToArray(),
      };
      return OnObservation?.Invoke(sequence, update) ?? update;
    }
    public override Task<JobCommandResult> CommandAsync(JobCommand command, CancellationToken ct)
    {
      if (command.Kind == JobCommandKind.Cancel) JobCancelCommands++;
      if (command.Kind == JobCommandKind.Forget)
      {
        Assert.True(CloseCalls > 0);
        ForgetAttempts.Add(command.JobId);
        if (ForgetError is not null)
        {
          if (RemoveJobBeforeError) _jobs.Remove(command.JobId);
          throw ForgetError;
        }
        if (!_jobs.Remove(command.JobId))
          throw new InferenceClientException(HttpV2ErrorCode.JobNotFound, "job was already released", retryable: false);
        Forgotten.Add(command.JobId);
      }
      return Task.FromResult(new JobCommandResult(command.CommandId, command.Kind,
        command.Kind == JobCommandKind.Cancel ? CancelMode.Cooperative : null, null));
    }
    private Dictionary<string, JsonElement> Payload(string key)
    {
      var payload = new Dictionary<string, JsonElement> { ["raw_text"] = JsonSerializer.SerializeToElement("中文 " + key), ["text_blocks"] = JsonSerializer.SerializeToElement(new[] { new { text = "中文", score = .9, bbox = new[] { 100, 100, 500, 160 } } }) };
      if (Angle.HasValue) payload["preproc_angle"] = JsonSerializer.SerializeToElement(Angle.Value);
      return payload;
    }
    public override async Task<Wire.PdfMutationResponse> AddPdfTextLayersAsync(string session, Wire.BatchAddTextLayerRequest request, CancellationToken ct)
    {
      Assert.False(request.Save);
      Assert.False(ct.CanBeCanceled);
      if (WriteGate is not null) await WriteGate.Task;
      BatchSizes.Add(request.Pages.Count);
      foreach (var page in request.Pages) { Written.Add(page.Page); Layered.Add(page.Page); Added.Add(page.Page); }
      _dirty = true;
      return new() { SchemaVersion = 2, InstanceId = "test", Diff = new Wire.ModelDiff { ReplacedPages = request.Pages.Select(page => Page(page.Page)).ToArray(), ModifiedFlag = true }, Extra = new Dictionary<string, JsonElement> { ["results"] = JsonSerializer.SerializeToElement(request.Pages.ToDictionary(page => page.Page.ToString(), _ => new[] { 1, 0 })) } };
    }
    public override Task CancelPdfAsync(string session, CancellationToken ct) => CancelGate?.Task ?? Task.CompletedTask;
    public override Task<PdfMutateResult> RotatePdfPagesAsync(string session, int[] pages, int angle, CancellationToken ct) { RotateCalls++; return Task.FromResult(new PdfMutateResult(count)); }
    public override Task<string> SavePdfWithSettingsAsync(string session, string path, IReadOnlyDictionary<string, JsonElement> settings, CancellationToken ct)
    {
      SaveCalls++; SaveSettings = settings;
      if (FailSave is { } failure) throw failure;
      _dirty = false; return Task.FromResult(path);
    }
  }
}
