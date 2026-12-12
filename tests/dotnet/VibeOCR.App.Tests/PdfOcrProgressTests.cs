using System.Text.Json;
using VibeOCR.App.Features.Pdf;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using Xunit;

namespace VibeOCR.App.Tests;

/// <summary>
/// PDF OCR 进度口径回归：ProgressTotal 固定为本次请求页数，ProgressCurrent 只计已到达
/// 终态的页（已识别/已写回/跳过/失败），Phase 标示当前活动阶段。渲染完成与识别条目
/// 运行中成功都不折算成“已完成页”；跨批、跨阶段单调递增，终值恰等于总数；取消停留
/// 在真实完结数。
/// </summary>
public sealed class PdfOcrProgressTests
{
  private static CancellationToken Ct => TestContext.Current.CancellationToken;

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task SourceRejectedBeforeSubmissionAllowsRetryWithoutReopening(bool orientation)
  {
    var client = new ProgressClient(1) { RejectSource = true };
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", Ct);
    model.SetRecognitionMode(new RecognitionModeOption("paddle_text", "paddleocr", "OCR", OcrEngine.PaddleOcr,
      "local", "ready", null, null, (string[])["use_doc_orientation_classify", "use_doc_unwarping", "local_models_only"],
      "local", false, false, false, false));
    if (orientation) await model.CorrectOrientationAsync([0], Ct);
    else await model.StartOcrAsync([0], false, Ct);
    Assert.Contains("ModelScope", model.SummaryWithRecognitionOwnership);
    Assert.False(model.IsSettling);

    client.RejectSource = false;
    await model.StartOcrAsync([0], false, Ct);
    Assert.Equal(PdfPageState.Done, model.Pages[0].State);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task OcrProgressCountsOnlySettledPagesAndKeepsRequestTotal(bool addTextLayer)
  {
    var client = new ProgressClient(10);
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", Ct);
    using var frames = new FrameRecorder(model);

    await model.StartOcrAsync(Enumerable.Range(0, 10).ToArray(), false, Ct, addTextLayer);

    // 每批 4 页：识别条目运行中已成功的 2 项不推进当前值，只有批终态后的真实完结页才计数；
    // 写入请求在途时标签切到“写入文字层”但当前值不动。
    string[] expected = addTextLayer
      ? ["render 0/10", "ocr 0/10", "write 0/10", "write 4/10", "render 4/10", "ocr 4/10", "write 4/10", "write 8/10", "render 8/10", "ocr 8/10", "write 8/10", "write 10/10"]
      : ["render 0/10", "ocr 0/10", "ocr 4/10", "render 4/10", "ocr 4/10", "ocr 8/10", "render 8/10", "ocr 8/10", "ocr 10/10"];
    Assert.Equal(expected, frames.Frames);
    Assert.Equal(10, model.ProgressCurrent);
    Assert.Equal(10, model.ProgressTotal);
    Assert.All(model.Pages, page => Assert.Equal(PdfPageState.Done, page.State));
    Assert.Equal(addTextLayer ? 3 : 0, client.WriteCalls);
  }

  [Fact]
  public async Task SinglePageShowsZeroUntilThePageIsWrittenThenSettlesToOne()
  {
    var client = new ProgressClient(1);
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", Ct);
    client.Model = model;
    using var frames = new FrameRecorder(model);

    await model.StartOcrAsync([0], false, Ct, addTextLayer: true);

    // 写入请求发出时页面尚未完结：不得提前宣称 1/1，也不得因为只有一页而跳过 0/1。
    Assert.Equal((0, 1, "write"), Assert.Single(client.ProgressAtWrite));
    Assert.Equal(["render 0/1", "ocr 0/1", "write 0/1", "write 1/1"], frames.Frames);
    Assert.Equal(1, model.ProgressCurrent);
    Assert.Equal(1, model.ProgressTotal);
  }

  [Fact]
  public async Task FailedRecognitionPageSettlesOnceWithoutInventingAWrite()
  {
    var client = new ProgressClient(2) { FailKeys = ["page-0"] };
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", Ct);
    using var frames = new FrameRecorder(model);

    bool downloading = false;
    model.PropertyChanged += (_, _) => downloading |= model.Summary.Contains("正在下载模型 PP-OCRv6_small_det");
    await model.StartOcrAsync([0, 1], false, Ct, addTextLayer: true);
    Assert.True(downloading);
    Assert.Contains("模型未准备好", model.Summary);

    // 失败页在识别终态结清（仍在“识别”标签下），成功页在写入落定后结清；两页各计一次。
    Assert.Equal(["render 0/2", "ocr 0/2", "ocr 1/2", "write 1/2", "write 2/2"], frames.Frames);
    Assert.Equal(2, model.ProgressCurrent);
    Assert.Equal(2, model.ProgressTotal);
    Assert.Equal(PdfPageState.Failed, model.Pages[0].State);
    Assert.Equal(PdfPageState.Done, model.Pages[1].State);
    Assert.Equal([1], Assert.Single(client.WrittenBatches));
  }

  [Fact]
  public async Task PagesThatAlreadyHaveALayerAreExcludedFromTheRequestTotal()
  {
    var client = new ProgressClient(3);
    client.Layered.Add(1);
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", Ct);
    using var frames = new FrameRecorder(model);

    await model.StartOcrAsync([0, 1, 2], false, Ct, addTextLayer: true);

    // 跳过页不进入进度帧：总数是实际要处理的页数，而不是勾选数。
    Assert.All(frames.Frames, frame => Assert.EndsWith("/2", frame));
    Assert.Equal("write 2/2", frames.Frames[^1]);
    Assert.Equal(2, model.ProgressCurrent);
    Assert.Equal(2, model.ProgressTotal);
    Assert.Equal([0, 2], client.Written.Order().ToArray());
  }

  [Fact]
  public async Task CancellationKeepsProgressAtTheRealSettledCount()
  {
    var client = new ProgressClient(8) { WriteGate = new(), CancelGate = new() };
    var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("synthetic.pdf", Ct);
    using var frames = new FrameRecorder(model);
    Task adding = model.StartOcrAsync(Enumerable.Range(0, 8).ToArray(), false, CancellationToken.None, true);
    try
    {
      await WaitUntilAsync(() => client.WriteAttempts == 1);
      Assert.Equal((0, 8), (model.ProgressCurrent, model.ProgressTotal));
      model.Cancel();
    }
    finally { client.WriteGate.TrySetResult(); }
    await Task.Yield();
    Assert.True(model.IsSettling);
    client.CancelGate.TrySetResult();
    await adding;

    // 第一批 4 页已写回，其余未处理：停留 4/8，既不归零也不补齐到 8。
    Assert.Equal(4, model.ProgressCurrent);
    Assert.Equal(8, model.ProgressTotal);
    Assert.Equal(4, model.Pages.Count(page => page.State == PdfPageState.Done));
    Assert.Equal(PdfIssueKind.Cancelled, model.TerminalIssue);
  }

  private static async Task WaitUntilAsync(Func<bool> condition)
  {
    DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
    while (!condition())
    {
      Assert.True(DateTime.UtcNow < deadline, "Expected condition was not met within the timeout.");
      await Task.Delay(10, Ct);
    }
  }

  /// <summary>记录运行期间发布的 (阶段, 当前, 总数) 帧；打开收尾后的 idle 帧不属于本次运行。</summary>
  private sealed class FrameRecorder : IDisposable
  {
    private readonly PdfViewModel model;
    private readonly List<string> frames = [];
    private (string Phase, int Current, int Total)? last;

    public FrameRecorder(PdfViewModel model)
    {
      this.model = model;
      model.PropertyChanged += Receive;
    }

    public List<string> Frames => frames;

    public void Dispose() => model.PropertyChanged -= Receive;

    private void Receive(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
      if (args.PropertyName is not null) return;
      var frame = (Phase: model.Phase, Current: model.ProgressCurrent, Total: model.ProgressTotal);
      if (frame.Phase == "idle" || frame == last) return;
      last = frame;
      frames.Add($"{frame.Phase} {frame.Current}/{frame.Total}");
    }
  }

  private sealed class Source : IPdfFileSource
  {
    public Task<string?> PickFileAsync(CancellationToken ct) => Task.FromResult<string?>(null);
  }

  /// <summary>两段式 job：先回报 2 项 Succeeded 的运行中快照，再回报终态（其余项）。</summary>
  private sealed class ProgressClient(int count) : InferenceClientStub
  {
    private readonly Dictionary<string, JobItem[]> jobs = [];
    private bool dirty;
    public HashSet<int> Layered { get; } = [];
    public HashSet<string> FailKeys { get; init; } = [];
    public List<int[]> WrittenBatches { get; } = [];
    public List<(int Current, int Total, string Phase)> ProgressAtWrite { get; } = [];
    public PdfViewModel? Model { get; set; }
    public TaskCompletionSource? WriteGate { get; init; }
    public TaskCompletionSource? CancelGate { get; init; }
    public bool RejectSource { get; set; }
    public int WriteCalls { get; private set; }
    public int WriteAttempts { get; private set; }
    public IEnumerable<int> Written => WrittenBatches.SelectMany(pages => pages);

    private Wire.PdfPageInfoMirror Page(int index) => new()
    {
      PageIndex = index,
      HasTextLayer = Layered.Contains(index),
      Rect = new double[] { 0, 0, 612, 792 }.Select(value => JsonSerializer.SerializeToElement(value)).ToArray(),
    };

    private Wire.PdfDocumentMirror Mirror() => new() { Pages = Enumerable.Range(0, count).Select(Page).ToArray(), IsModified = dirty };

    public override Task<PdfSessionOpenResult> OpenPdfSessionAsync(string path, string? password, CancellationToken ct) =>
      Task.FromResult(new PdfSessionOpenResult("pdf", count, path, Mirror()));

    public override Task<Wire.PdfDocumentMirror> GetPdfModelAsync(string session, CancellationToken ct) => Task.FromResult(Mirror());

    public override Task LoadPdfAsync(string session, Action<JsonElement> progress, CancellationToken ct)
    {
      for (int i = 0; i < count; i++)
        progress(JsonSerializer.SerializeToElement(new { phase = "load", current = i + 1, total = count, page_payload = Page(i) }));
      return Task.CompletedTask;
    }

    public override Task<byte[]> RenderPdfPreviewAsync(string session, int page, int dpi, CancellationToken ct) =>
      Task.FromResult(TestPng);

    public override Task<JobRef> SubmitAsync(SubmitRequest request, IReadOnlyDictionary<string, SubmitUpload> uploads, CancellationToken ct)
    {
      if (RejectSource)
        throw new InferenceClientException(HttpV2ErrorCode.ValidationError, "source", false,
          new Dictionary<string, JsonElement>
          {
            ["reason_code"] = JsonSerializer.SerializeToElement("paddle_model_source_unsupported"),
          });
      string id = "job-" + (jobs.Count + 1);
      var items = request.Items.Select((item, index) => new JobItem
      {
        ItemId = id + "-" + index, ClientItemKey = item.ClientItemKey, Ordinal = index,
        DisplayName = item.DisplayName, State = ItemState.Queued,
      }).ToArray();
      jobs[id] = items;
      return Task.FromResult(new JobRef { JobId = id, Items = items });
    }

    public override Task<JobUpdate> ObserveAsync(string id, int sequence, CancellationToken ct)
    {
      JobItem[] items = jobs[id];
      ItemOutcome Outcome(JobItem item)
      {
        bool failed = FailKeys.Contains(item.ClientItemKey ?? "");
        return new()
        {
          ItemId = item.ItemId, Attempt = 1,
          State = failed ? ItemState.Failed : ItemState.Succeeded,
          PayloadType = "ocr.v1",
          ErrorDetail = failed ? new Dictionary<string, JsonElement>
          {
            ["reason"] = JsonSerializer.SerializeToElement("model_preparation_failed"),
          } : [],
          Payload = failed ? null : Payload(item.ClientItemKey ?? ""),
        };
      }
      bool split = sequence == 0 && items.Length > 2;
      return Task.FromResult(new JobUpdate
      {
        Events = [],
        Snapshot = new JobSnapshot
        {
          JobId = id, Kind = JobKind.Recognition, Priority = JobPriority.Background,
          Stage = FailKeys.Count > 0 ? "model_downloading:PP-OCRv6_small_det" : null,
          State = split ? JobState.Running : JobState.Completed, Items = items,
        },
        ThroughSequence = sequence + 1, More = split,
        // 第一次观察（批内超过 2 项）：运行中快照，前两项已 Succeeded；随后终态回报其余项。
        Outcomes = (split ? items.Take(2) : items.Skip(sequence == 0 ? 0 : 2)).Select(Outcome).ToArray(),
      });
    }

    public override Task<JobCommandResult> CommandAsync(JobCommand command, CancellationToken ct) =>
      Task.FromResult(new JobCommandResult(command.CommandId, command.Kind,
        command.Kind == JobCommandKind.Cancel ? CancelMode.Cooperative : null, null));

    public override async Task<Wire.PdfMutationResponse> AddPdfTextLayersAsync(string session, Wire.BatchAddTextLayerRequest request, CancellationToken ct)
    {
      if (Model is { } model) ProgressAtWrite.Add((model.ProgressCurrent, model.ProgressTotal, model.Phase));
      WriteAttempts++;
      if (WriteGate is not null) await WriteGate.Task;
      WriteCalls++;
      int[] pages = request.Pages.Select(page => page.Page).ToArray();
      WrittenBatches.Add(pages);
      foreach (int page in pages) Layered.Add(page);
      dirty = true;
      return new()
      {
        SchemaVersion = 2, InstanceId = "test",
        Diff = new Wire.ModelDiff { ReplacedPages = pages.Select(Page).ToArray(), ModifiedFlag = true },
        Extra = new Dictionary<string, JsonElement>
        {
          ["results"] = JsonSerializer.SerializeToElement(pages.ToDictionary(page => page.ToString(), _ => new[] { 1, 0 })),
        },
      };
    }

    public override Task CancelPdfAsync(string session, CancellationToken ct) => CancelGate?.Task ?? Task.CompletedTask;

    private static Dictionary<string, JsonElement> Payload(string key) => new()
    {
      ["raw_text"] = JsonSerializer.SerializeToElement("中文 " + key),
      ["text_blocks"] = JsonSerializer.SerializeToElement(new[] { new { text = "中文", score = .9, bbox = new[] { 100, 100, 500, 160 } } }),
      ["preproc_angle"] = JsonSerializer.SerializeToElement(0),
    };
  }
}
