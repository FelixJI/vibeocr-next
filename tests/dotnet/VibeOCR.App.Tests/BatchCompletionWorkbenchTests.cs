using VibeOCR.App.Features.Configuration;
using VibeOCR.App.Features.QrCode;
using System.Text.Json;
using Windows.Graphics.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using VibeOCR.App.Features.Batch;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Features.Settings;
using VibeOCR.App.Features.Shell;
using VibeOCR.App.Web;
using VibeOCR.App.ViewModels;
using VibeOCR.App.Workbench;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class BatchCompletionWorkbenchTests
{
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task PartialPdfPagesKeepTheirAssetsEditsAndExportsAcrossRetry(bool cancelAfterFirst)
  {
    Wire.Health health = ModeHealth();
    var client = new PartialPdfClient(cancelAfterFirst)
    {
      Health = health with
      {
        Capabilities = (string[])[.. health.Capabilities, VibeOCR.Runtime.Contracts.Generated.RuntimeProtocol.OCR_TABLE_CELL_EDIT_V1],
      },
    };
    await using var harness = await CompletionHarness.CreateAsync(client);
    using var terminals = new BatchTerminalCounter(harness.Handler);
    CancellationToken ct = TestContext.Current.CancellationToken;
    var progress = new TaskCompletionSource<BatchWorkbenchItem>(TaskCreationOptions.RunContinuationsAsynchronously);
    var published = new TaskCompletionSource<BatchWorkbenchItem>(TaskCreationOptions.RunContinuationsAsynchronously);
    harness.Handler.StateChanged += state =>
    {
      if (state is not BatchWorkbenchState batch || batch.Items?.SingleOrDefault() is not { } row) return;
      if (batch.IsRunning && row.CompletedPageCount == 1) progress.TrySetResult(row);
      if (!batch.IsRunning && row.StructuredResult is not null) published.TrySetResult(row);
    };
    async Task<WorkbenchCommandReceipt> SendAsync(WorkbenchCommand command) =>
      await harness.Application.ExecuteAsync(new WorkbenchCommandEnvelope(Guid.NewGuid(), command), ct);

    string input = Path.Combine(harness.Root, "selected.pdf");
    Assert.True((await SendAsync(new AddDroppedBatchFilesCommand((string[])[input]))).Ok);
    Guid itemId = Assert.Single(harness.Batch.Items).Id;
    Assert.True((await SendAsync(new SetBatchItemPageRangeCommand(itemId, "1-3"))).Ok);
    Assert.True((await harness.StartAsync(ct)).Ok);
    Assert.Equal(3, (await progress.Task.WaitAsync(TimeSpan.FromSeconds(5), ct)).SelectedPageCount);
    if (cancelAfterFirst) Assert.True((await SendAsync(new CancelBatchCommand())).Ok);
    BatchWorkbenchState partialState = await terminals.NextTerminal(ct);
    Assert.True(partialState.HasExportableResults);
    Assert.Equal(0, partialState.CompletedCount);
    Assert.Equal(cancelAfterFirst ? 0 : 1, partialState.FailedCount);
    BatchWorkbenchItem partial = await published.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Equal(cancelAfterFirst ? "batch.item.cancelled" : "batch.item.failed", partial.StatusCode);
    Assert.Equal(cancelAfterFirst ? 1 : 2, partial.CompletedPageCount);
    WorkbenchResourceReference resource = partial.StructuredResult!;
    WorkbenchResourceReference image = await harness.PreviewReferenceAsync(resource, ct);
    Assert.Empty(client.AssetReads);
    Assert.Equal(InferenceClientStub.TestPng, await harness.ReadResourceAsync(image, ct));
    Assert.Equal(("partial-pdf-1", "it-0", "page-0"), Assert.Single(client.AssetReads));
    Assert.True(partial.CanEditTableCells);
    Assert.True((await SendAsync(new EditBatchTableCommand(
      new UpdateRecognitionTableCellCommand(resource.Url, 1, 0, 0, "旧值", "校对后")))).Ok);
    Assert.False((await SendAsync(new EditBatchTableCommand(
      new UpdateRecognitionTableCellCommand(resource.Url, 1, 0, 0, "旧值", "过期写入")))).Ok);

    WorkbenchCommandOutcome export = await harness.Handler.ExecuteAsync(new ExportBatchCommand("markdown"), ct);
    Assert.Null(export.Error);
    Assert.Equal(1, Assert.IsType<BatchWorkbenchState>(Assert.Single(export.States)).ExportedCount);
    Assert.Contains("校对后", client.ExportRequest!.MarkdownText);
    Assert.Equal(cancelAfterFirst ? new[] { 0 } : new[] { 0, 2 },
      client.ExportRequest.ContentBlocks!.Where(block => block.GetProperty("type").GetString() == "image")
        .Select(block => block.GetProperty("page_idx").GetInt32()));
    Assert.True((await harness.StartAsync(ct)).Ok);
    BatchWorkbenchState retried = await terminals.NextTerminal(ct);
    Assert.Equal(1, retried.CompletedCount);
    Assert.Equal(0, retried.FailedCount);
    Assert.Equal(3, Assert.Single(retried.Items!).CompletedPageCount);
    Assert.Equal(cancelAfterFirst ? new[] { 0, 1, 2, 1, 2 } : new[] { 0, 1, 2, 1 }, client.RenderedPages);
    await harness.Batch.ExportAsync(itemId, Path.Combine(harness.Root, "complete.md"), "markdown", false, ct);
    Assert.Contains("校对后", client.ExportRequest!.MarkdownText);
    var figures = client.ExportRequest.ContentBlocks!.Where(block => block.GetProperty("type").GetString() == "image").ToArray();
    Assert.Equal(new[] { 0, 1, 2 }, figures.Select(block => block.GetProperty("page_idx").GetInt32()));
    Assert.Equal("partial-pdf-1", figures[0].GetProperty("image").GetProperty("job_id").GetString());
    Assert.Equal("partial-pdf-2", figures[1].GetProperty("image").GetProperty("job_id").GetString());
  }

  [Fact]
  public async Task BatchPageRangeValidationKeepsPublishedResultsUntilTheSelectionChanges()
  {
    var client = new PartialPdfClient(cancelAfterFirst: false);
    await using var harness = await CompletionHarness.CreateAsync(client);
    CancellationToken ct = TestContext.Current.CancellationToken;
    var published = new TaskCompletionSource<BatchWorkbenchItem>(TaskCreationOptions.RunContinuationsAsynchronously);
    harness.Handler.StateChanged += state =>
    {
      if (state is BatchWorkbenchState { IsRunning: false } batch &&
          batch.Items?.SingleOrDefault() is { StructuredResult: not null } row) published.TrySetResult(row);
    };
    async Task<WorkbenchCommandOutcome> SendAsync(WorkbenchCommand command) =>
      await harness.Handler.ExecuteAsync(command, ct);
    string input = Path.Combine(harness.Root, "selection.pdf");
    Assert.Null((await SendAsync(new AddDroppedBatchFilesCommand((string[])[input]))).Error);
    Guid id = Assert.Single(harness.Batch.Items).Id;
    Assert.Null((await SendAsync(new SetBatchItemPageRangeCommand(id, "1-r1"))).Error);
    Assert.True((await harness.StartAsync(ct)).Ok);
    BatchWorkbenchItem before = await published.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.True(before.SupportsPageRange);

    WorkbenchCommandOutcome invalid = await SendAsync(new SetBatchItemPageRangeCommand(id, "1,,3"));
    Assert.Equal("batch_page_range_invalid", invalid.Error?.Code);
    Assert.Equal("1-r1", Assert.Single(harness.Batch.Items).PageRange);
    WorkbenchCommandOutcome same = await SendAsync(new SetBatchItemPageRangeCommand(id, " 1-R1 "));
    var unchanged = Assert.IsType<BatchWorkbenchState>(Assert.Single(same.States));
    Assert.Equal(before.StructuredResult, Assert.Single(unchanged.Items!).StructuredResult);
    Assert.NotEmpty(await harness.ReadResourceAsync(before.StructuredResult!, ct));

    WorkbenchCommandOutcome changed = await SendAsync(new SetBatchItemPageRangeCommand(id, "2"));
    var updated = Assert.IsType<BatchWorkbenchState>(Assert.Single(changed.States));
    Assert.False(updated.HasExportableResults);
    Assert.Equal(0, updated.FailedCount);
    Assert.Null(Assert.Single(updated.Items!).StructuredResult);
    await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => harness.ReadResourceAsync(before.StructuredResult!, ct));
  }

  [Fact]
  public async Task PdfRetryAfterSourceShrinksCannotExportOldPagesOutsideTheNewRange()
  {
    var client = new PartialPdfClient(cancelAfterFirst: false);
    var model = new BatchViewModel(client, new HarnessBatchFiles(null));
    model.AddFiles((string[])[Path.Combine(Path.GetTempPath(), "shrinking.pdf")]);
    BatchItemViewModel item = Assert.Single(model.Items);
    model.SetPageRange(item.Id, "1-3");
    CancellationToken ct = TestContext.Current.CancellationToken;
    await model.StartAsync(ct);
    Assert.Equal(BatchItemState.Failed, item.State);
    Assert.NotNull(item.Result);
    client.PageCount = 2;
    await model.StartAsync(ct);
    Assert.Equal(BatchItemState.Failed, item.State);
    Assert.Null(item.Result);
    Assert.Null(item.PdfPages);
    Assert.Equal(1, client.Submissions);
  }

  [Fact]
  public async Task PdfRetryAfterChangingModeReplacesEveryPage()
  {
    var client = new PartialPdfClient(cancelAfterFirst: false);
    var model = new BatchViewModel(client, new HarnessBatchFiles(null));
    model.AddFiles((string[])[Path.Combine(Path.GetTempPath(), "synthetic-batch-retry.pdf")]);
    CancellationToken ct = TestContext.Current.CancellationToken;
    await model.StartAsync(ct);
    Assert.Equal(BatchItemState.Failed, Assert.Single(model.Items).State);
    var mode = new RecognitionModeOption("paddle_structure", "document", "PP-StructureV3", null,
      "advanced_component", "ready", null, null, Array.Empty<string>(), "process_keep_alive", true, true, true, true);
    model.SetRecognitionMode(mode);
    await model.StartAsync(ct);
    Assert.Equal(new[] { 0, 1, 2, 0, 1, 2 }, client.RenderedPages);
    Assert.Equal("PP-StructureV3", Assert.Single(model.Items).Result!.Pipeline);
    await model.ExportAsync(model.Items[0].Id, "merged.docx", "docx", false, ct);
    Assert.Equal("PP-StructureV3", client.ExportRequest!.PipelineType);
    Assert.All(model.Items[0].Result!.ContentBlocks!.Where(block => block.GetProperty("type").GetString() == "image"),
      block => Assert.Equal("partial-pdf-2", block.GetProperty("image").GetProperty("job_id").GetString()));
  }

  [Fact]
  public async Task PaddleTableDeviceOptionSubmitsOnBatchWire()
  {
    // 批量入口与单次/截图共享同一选项冻结链：显式 paddle_table 任务携带
    // options.device=directml，不静默改 CPU。
    var client = new BatchRunClient();
    await using var harness = await CompletionHarness.CreateAsync(client);
    CancellationToken cancellationToken = TestContext.Current.CancellationToken;

    Assert.Null((await harness.Handler.ExecuteAsync(new RefreshRuntimeCommand(),
      cancellationToken)).Error);
    BatchWorkbenchState? deviceState = null;
    harness.Handler.StateChanged += state =>
    {
      if (state is BatchWorkbenchState batchState) deviceState = batchState;
    };
    Assert.Null((await harness.Handler.ExecuteAsync(
      new SetRecognitionOptionsCommand("paddle_table", new PaddleModeOptions { Device = "directml" }),
      cancellationToken)).Error);
    Assert.Equal("directml", deviceState!.Engines!.Single(mode => mode.Engine == "paddle_table")
      .Options!["device"].GetString());
    Assert.Null((await harness.Handler.ExecuteAsync(
      new SetBatchTaskEngineCommand("paddle_table"), cancellationToken)).Error);
    harness.Batch.AddFiles((string[])[TempPng(harness.Root, "table")]);
    Assert.True((await harness.StartAsync(cancellationToken)).Ok);
    await client.WaitSubmittedAsync(cancellationToken);
    Assert.Equal("TABLE_RECOGNITION", client.LastRequest!.Pipeline.PipelineId);
    Assert.Null(client.LastRequest.Pipeline.Engine);
    Assert.Equal("directml", client.LastRequest.Pipeline.Options["device"].GetString());
  }

  [Fact]
  public async Task StartingBatchKeepsRowsAndRejectsQueueChangesUntilItSettles()
  {
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var client = new BatchRunClient { ObserveGate = gate };
    await using var harness = await CompletionHarness.CreateAsync(client);
    using var counter = new BatchTerminalCounter(harness.Handler);
    CancellationToken ct = TestContext.Current.CancellationToken;
    Assert.True((await harness.AddDroppedFileAsync("invoice", ct)).Ok);
    Guid id = Assert.Single(harness.Batch.Items).Id;
    BatchWorkbenchState? first = null;
    BatchWorkbenchState? latest = null;
    harness.Handler.StateChanged += state =>
    {
      if (state is not BatchWorkbenchState { IsRunning: true } running) return;
      first ??= running;
      latest = running;
    };
    try
    {
      Assert.True((await harness.StartAsync(ct)).Ok);
      await client.WaitSubmittedAsync(ct);
      Assert.NotNull(first);
      BatchWorkbenchItem initial = Assert.Single(first.Items!);
      Assert.Equal(id, initial.Id);
      Assert.Equal("image", initial.InputKind);
      Assert.False(initial.SupportsPageRange);
      Assert.Equal("batch.item.running", Assert.Single(latest!.Items!).StatusCode);
      Assert.False((await harness.AddDroppedFileAsync("late", ct)).Ok);
      Assert.NotNull((await harness.Handler.ExecuteAsync(new RemoveBatchItemCommand(id), ct)).Error);
      Assert.NotNull((await harness.Handler.ExecuteAsync(new SetBatchItemPageRangeCommand(id, "1"), ct)).Error);
      Assert.NotNull((await harness.Handler.ExecuteAsync(new SetBatchTaskModelPresetCommand("small"), ct)).Error);
      Assert.Single(harness.Batch.Items);
    }
    finally { gate.TrySetResult(); }

    Assert.Equal(1, (await counter.NextTerminal(ct)).CompletedCount);
    Assert.True((await harness.AddDroppedFileAsync("late", ct)).Ok);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task BatchExportReportsOnlyConfirmedFilesAndProtectsTheQueueDuringThePicker(bool interrupt)
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var picker = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    int saved = 0;
    var client = new BatchRunClient
    {
      Save = request =>
      {
        if (interrupt && saved == 1) throw new IOException(@"输出失败 C:\private\receipt.txt");
        saved++;
        return new ExportResult(request.OutputPath, 30, Incomplete: saved == 1);
      },
    };
    await using var harness = await CompletionHarness.CreateAsync(client, pickExportFolder: () => picker.Task);
    Assert.True((await harness.AddDroppedFileAsync("first", ct)).Ok);
    Assert.True((await harness.AddDroppedFileAsync("second", ct)).Ok);
    foreach (BatchItemViewModel item in harness.Batch.Items)
      item.Result = new RecognizeResponse { Text = "结果" };
    var command = new ExportBatchCommand("text");
    var pending = harness.Handler.ExecuteAsync(command, ct).AsTask();
    Assert.False(pending.IsCompleted);
    Assert.NotNull((await harness.Handler.ExecuteAsync(new ClearBatchCommand(), ct)).Error);
    Assert.NotNull((await harness.Handler.ExecuteAsync(new StartBatchCommand(), ct)).Error);
    Assert.NotNull((await harness.Handler.ExecuteAsync(command, ct)).Error);
    picker.SetResult(harness.Root);
    WorkbenchCommandOutcome outcome = await pending.WaitAsync(TimeSpan.FromSeconds(5), ct);
    var state = harness.Handler.Batch.CurrentBatchState();
    Assert.Equal(interrupt, outcome.Error is not null);
    Assert.Equal(interrupt ? 1 : 2, saved);
    Assert.Equal(saved, state.ExportedCount);
    Assert.True(state.ExportIncomplete);
    if (interrupt)
    {
      Assert.Contains("中断", state.Problem);
      Assert.DoesNotContain("private", state.Problem);
    }
    Assert.Null((await harness.Handler.ExecuteAsync(new ClearBatchCommand(), ct)).Error);
    Assert.Equal(0, harness.Handler.Batch.CurrentBatchState().ExportedCount);
    Assert.False(harness.Handler.Batch.CurrentBatchState().ExportIncomplete);
  }

  [Fact]
  public async Task CancellingTheFolderPickerDoesNotReportAnExportOrBlockTheQueue()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), pickExportFolder: () => Task.FromResult<string?>(null));
    Assert.True((await harness.AddDroppedFileAsync("one", ct)).Ok);
    Assert.Single(harness.Batch.Items).Result = new RecognizeResponse { Text = "内容" };
    WorkbenchCommandOutcome outcome = await harness.Handler.ExecuteAsync(new ExportBatchCommand("markdown"), ct);
    Assert.Null(outcome.Error);
    Assert.Equal(0, Assert.IsType<BatchWorkbenchState>(Assert.Single(outcome.States)).ExportedCount);
    Assert.Null((await harness.Handler.ExecuteAsync(new ClearBatchCommand(), ct)).Error);
  }

  [Fact]
  public async Task BatchStatusLinksPointOutsideTheCurrentWindowAndWrapByFileId()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient());
    var batch = harness.Batch;
    batch.AddFiles(Enumerable.Range(1, 121).Select(n => Path.Combine(
      harness.Root, $"batch-{n}", n == 97 ? "report.pdf" : "scan.png")));
    batch.Items[9].State = BatchItemState.Failed;
    batch.Items[40].State = BatchItemState.OwnershipUnknown;
    batch.Items[96].State = BatchItemState.Failed;
    batch.Items[112].State = BatchItemState.Cancelled;
    batch.Items[119].State = BatchItemState.Failed;
    batch.Remove(batch.Items[^1].Id); // 通过队列操作同步状态计数。

    async Task<JsonElement> Open(int index)
    {
      var outcome = await harness.Handler.ExecuteAsync(new SetBatchWindowCommand(index), ct);
      Assert.Null(outcome.Error);
      var state = Assert.IsType<BatchWorkbenchState>(Assert.Single(outcome.States));
      string json = WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
        new WorkbenchStateEnvelope(1, "batch", WorkbenchStateChange.Replace, state));
      using JsonDocument parsed = JsonDocument.Parse(json);
      return parsed.RootElement.GetProperty("payload").GetProperty("state").Clone();
    }

    int Target(JsonElement state, string key, int index)
    {
      JsonElement target = state.GetProperty(key);
      Assert.Equal(batch.Items[index].Id, target.GetProperty("id").GetGuid());
      Assert.Equal(index, target.GetProperty("index").GetInt32());
      return index;
    }

    JsonElement first = await Open(0);
    Target(first, "nextCancelled", 112);
    Target(first, "nextUnconfirmed", 40);
    JsonElement third = await Open(Target(first, "nextFailed", 96));
    Assert.Equal(80, third.GetProperty("windowStart").GetInt32());
    Assert.Equal(39, third.GetProperty("items").GetArrayLength());
    Assert.Equal(JsonValueKind.Null, third.GetProperty("nextCancelled").ValueKind);
    Target(third, "nextUnconfirmed", 40);
    JsonElement last = await Open(Target(third, "nextFailed", 119));
    Assert.Single(last.GetProperty("items").EnumerateArray());
    Target(last, "nextFailed", 9);

    batch.Remove(batch.Items[9].Id);
    Target(await Open(0), "nextFailed", 95);
  }

  [Fact]
  public async Task MixedQueueKeepsVisibleImagesWhenPdfsAreDroppedAndCanPageBack()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient());
    async Task<BatchWorkbenchState> Send(WorkbenchCommand command)
    {
      var outcome = await harness.Handler.ExecuteAsync(command, ct);
      Assert.Null(outcome.Error);
      return Assert.IsType<BatchWorkbenchState>(Assert.Single(outcome.States));
    }
    string[] Paths(int count, string extension) => Enumerable.Range(1, count)
      .Select(index => Path.Combine(harness.Root, $"{new string('文', 95)}-{index:00}.{extension}")).ToArray();
    var first = await Send(new AddDroppedBatchFilesCommand(Paths(21, "png")));
    Guid editing = first.Items![20].Id;
    foreach (BatchItemViewModel item in harness.Batch.Items)
    {
      item.Result = new RecognizeResponse { Text = new string('字', 80) };
      item.State = BatchItemState.Completed;
    }
    var mixed = await Send(new AddDroppedBatchFilesCommand(Paths(31, "pdf")));
    Assert.Contains(mixed.Items!, item => item.Id == editing);
    Assert.EndsWith("-21.png", mixed.Items!.Single(item => item.Id == editing).Name);
    foreach (var pdf in harness.Batch.Items.Skip(21))
    {
      harness.Batch.SetPageRange(pdf.Id, string.Join(",", Enumerable.Repeat("1", 256)));
      pdf.State = BatchItemState.Failed;
      pdf.Error = new string('错', 120);
      pdf.Result = new RecognizeResponse { Text = new string('页', 80) };
    }
    var seen = new List<Guid>();
    int previous = 0;
    while (seen.Count < harness.Batch.TotalCount)
    {
      BatchWorkbenchState state = await Send(new SetBatchWindowCommand(seen.Count));
      Assert.Equal(seen.Count, state.WindowStart);
      Assert.NotEmpty(state.Items!);
      string json = WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
        new WorkbenchStateEnvelope(1, "batch", WorkbenchStateChange.Replace, state));
      using JsonDocument parsed = JsonDocument.Parse(json);
      JsonElement payload = parsed.RootElement.GetProperty("payload").GetProperty("state");
      Assert.Equal(previous, payload.GetProperty("previousWindowStart").GetInt32());
      previous = state.WindowStart;
      seen.AddRange(state.Items!.Select(item => item.Id));
    }
    Assert.Equal(harness.Batch.Items.Select(item => item.Id), seen);
  }

  [Theory]
  [InlineData("image.png", BatchItemState.Pending)]
  [InlineData("blocked.pdf", BatchItemState.OwnershipUnknown)]
  public async Task NonEditableBatchRangeIsRejectedWithoutAnAcknowledgedChange(string name, BatchItemState status)
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient());
    string path = Path.Combine(harness.Root, name);
    Assert.Null((await harness.Handler.ExecuteAsync(new AddDroppedBatchFilesCommand((string[])[path]), ct)).Error);
    BatchItemViewModel item = Assert.Single(harness.Batch.Items);
    item.State = status;
    var outcome = await harness.Handler.ExecuteAsync(
      new SetBatchItemPageRangeCommand(item.Id, string.Join(",", Enumerable.Repeat("1", 256))), ct);
    Assert.NotNull(outcome.Error);
    Assert.Null(item.PageRange);
    Assert.Equal(status, item.State);
  }

  [Fact]
  public async Task LargePdfQueueKeepsRangesAndPreviewRowsWithinBridgeLimit()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient());
    string name = new('文', 70);
    string[] paths = Enumerable.Range(1, 40).Select(index =>
      Path.Combine(harness.Root, $"{name}-{index:00}.pdf")).ToArray();
    Assert.Null((await harness.Handler.ExecuteAsync(new AddDroppedBatchFilesCommand(paths), ct)).Error);
    string range = string.Join(",", Enumerable.Range(1, 150));
    foreach (BatchItemViewModel item in harness.Batch.Items)
    {
      harness.Batch.SetPageRange(item.Id, range);
      item.Result = new RecognizeResponse { Text = new string('字', 120) };
      item.State = BatchItemState.Failed;
      item.Error = "第 149 页识别失败，请检查文件后重试。";
    }
    var seen = new List<Guid>();
    while (seen.Count < paths.Length)
    {
      var outcome = await harness.Handler.ExecuteAsync(new SetBatchWindowCommand(seen.Count), ct);
      var state = Assert.IsType<BatchWorkbenchState>(Assert.Single(outcome.States));
      Assert.Equal(seen.Count, state.WindowStart);
      Assert.NotEmpty(state.Items!);
      string json = WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
        new WorkbenchStateEnvelope(1, "batch", WorkbenchStateChange.Replace, state));
      using JsonDocument envelope = JsonDocument.Parse(json);
      JsonElement payload = envelope.RootElement.GetProperty("payload").GetProperty("state");
      JsonElement rows = payload.GetProperty("items");
      Assert.Equal(Math.Min(paths.Length - seen.Count, payload.GetProperty("windowSize").GetInt32()), rows.GetArrayLength());
      foreach (JsonElement row in rows.EnumerateArray())
      {
        Assert.Equal(range, row.GetProperty("pageRange").GetString());
        Assert.Contains("149", row.GetProperty("problem").GetString());
        seen.Add(row.GetProperty("id").GetGuid());
      }
    }
    Assert.Equal(harness.Batch.Items.Select(item => item.Id), seen);
  }

  [Fact]
  public async Task PreviewStorageFailurePreservesTheQueueAndCanRecoverWithoutNewRecognition()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var client = new BatchRunClient();
    await using var harness = await CompletionHarness.CreateAsync(client);
    Assert.True((await harness.AddDroppedFileAsync("long", ct)).Ok);
    Assert.True((await harness.AddDroppedFileAsync("short", ct)).Ok);
    string text = new('页', 300);
    harness.Batch.Items[0].Result = new RecognizeResponse { Text = text };
    harness.Batch.Items[1].Result = new RecognizeResponse { Text = "其他文件正常" };
    string obstruction = Path.Combine(harness.Root, "resources", "session");
    await File.WriteAllTextAsync(obstruction, "occupied", ct);
    async Task<BatchWorkbenchState> Refresh()
    {
      var outcome = await harness.Handler.ExecuteAsync(new SetBatchWindowCommand(0), ct);
      Assert.Null(outcome.Error);
      return Assert.IsType<BatchWorkbenchState>(Assert.Single(outcome.States));
    }

    BatchWorkbenchState failed = await Refresh();
    Assert.True(failed.HasExportableResults);
    Assert.Equal("其他文件正常", failed.Items![1].ResultSummary);
    using JsonDocument failedState = JsonDocument.Parse(WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
      new WorkbenchStateEnvelope(1, "batch", WorkbenchStateChange.Replace, failed)));
    JsonElement rows = failedState.RootElement.GetProperty("payload").GetProperty("state").GetProperty("items");
    Assert.True(rows[0].GetProperty("previewUnavailable").GetBoolean());
    File.Delete(obstruction);
    BatchWorkbenchState recovered = await Refresh();
    WorkbenchResourceReference restored = recovered.Items![0].TextResult!;
    Assert.Equal(text, System.Text.Encoding.UTF8.GetString(await harness.ReadResourceAsync(restored, ct)));
    File.Delete(Assert.Single(Directory.EnumerateFiles(obstruction, "*.txt")));
    await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => harness.ReadResourceAsync(restored, ct));
    var replacement = (await Refresh()).Items![0].TextResult!;
    Assert.Equal(text, System.Text.Encoding.UTF8.GetString(await harness.ReadResourceAsync(replacement, ct)));
    Assert.Equal(0, client.Submissions);
  }

  [Fact]
  public void InvalidPathDoesNotLeaveHiddenItemsInTheBatchQueue()
  {
    var model = new BatchViewModel(new BatchRunClient(), new HarnessBatchFiles(null));
    model.AddFiles((string[])["kept.png"]);
    Assert.Throws<ArgumentException>(() => model.AddFiles((string[])["new.png", "invalid\0.png"]));
    Assert.Equal("kept.png", Assert.Single(model.Items).Name);
  }

  [Fact]
  public async Task LongPlainBatchResultIsAvailableInFullOnlyUntilTheItemIsRemoved()
  {
    string text = string.Concat(Enumerable.Repeat("收据明细 · 账单项目\r\n", 120)) + "最后一行";
    var client = new BatchRunClient { ResultText = text };
    var clock = new PreviewClock();
    await using var harness = await CompletionHarness.CreateAsync(client, leaseTime: clock);
    var published = new TaskCompletionSource<BatchWorkbenchItem>(TaskCreationOptions.RunContinuationsAsynchronously);
    harness.Handler.StateChanged += state =>
    {
      if (state is BatchWorkbenchState { IsRunning: false } batch &&
          batch.Items?.SingleOrDefault() is { TextResult: not null } row) published.TrySetResult(row);
    };
    CancellationToken ct = TestContext.Current.CancellationToken;
    int baseline = harness.ActiveResourceCount;
    Assert.True((await harness.AddDroppedFileAsync("receipt", ct)).Ok);
    Assert.True((await harness.StartAsync(ct)).Ok);
    BatchWorkbenchItem item = await published.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Null(item.StructuredResult);
    Assert.DoesNotContain("最后一行", item.ResultSummary ?? "");
    WorkbenchResourceReference resource = item.TextResult!;
    Assert.StartsWith("text/plain", resource.MediaType);
    Assert.Equal(text, System.Text.Encoding.UTF8.GetString(await harness.ReadResourceAsync(resource, ct)));
    clock.Now += TimeSpan.FromHours(2);
    await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => harness.ReadResourceAsync(resource, ct));
    WorkbenchCommandOutcome refresh = await harness.Handler.ExecuteAsync(new SetBatchWindowCommand(0), ct);
    var fresh = Assert.IsType<BatchWorkbenchState>(Assert.Single(refresh.States));
    WorkbenchResourceReference renewed = Assert.Single(fresh.Items!).TextResult!;
    Assert.Equal(text, System.Text.Encoding.UTF8.GetString(await harness.ReadResourceAsync(renewed, ct)));
    Assert.Equal(1, client.Submissions);
    WorkbenchCommandOutcome removed = await harness.Handler.ExecuteAsync(new RemoveBatchItemCommand(item.Id), ct);
    Assert.Null(removed.Error);
    Assert.Equal(baseline, harness.ActiveResourceCount);
    await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => harness.ReadResourceAsync(renewed, ct));
  }

  [Fact]
  public async Task SuccessfulBatchRunsPublishExactlyOneTerminalEachWithoutMailboxResync()
  {
    var client = new BatchRunClient();
    await using var harness = await CompletionHarness.CreateAsync(client);
    using var counter = new BatchTerminalCounter(harness.Handler);
    CancellationToken cancellationToken = TestContext.Current.CancellationToken;

    WorkbenchCommandReceipt firstAdded = await harness.AddDroppedFileAsync("first", cancellationToken);
    Assert.True(firstAdded.Ok);
    WorkbenchCommandReceipt firstStarted = await harness.StartAsync(cancellationToken);
    Assert.True(firstStarted.Ok);
    BatchWorkbenchState firstTerminal = await counter.FirstTerminal.WaitAsync(
      TimeSpan.FromSeconds(5), cancellationToken);

    // 成功终态保留：队列 1 项全部完成，且同一操作只有一次 terminal 发布。
    Assert.False(firstTerminal.IsRunning);
    Assert.Equal(1, firstTerminal.ItemCount);
    Assert.Equal(1, firstTerminal.CompletedCount);
    Assert.Equal(0, firstTerminal.FailedCount);
    Assert.Equal("batch.item.completed", Assert.Single(firstTerminal.Items!).StatusCode);
    Assert.Equal(1, client.Submissions);
    Assert.Equal(1, counter.Count);
    // 订阅端：第一次运行只产出一条 batch 终态，未触发 mailbox Resync。
    IReadOnlyList<WorkbenchStateEnvelope> firstDrained = await harness.DrainAsync(1, cancellationToken);
    Assert.Single(TerminalBatchStates(firstDrained));
    Assert.DoesNotContain(firstDrained, envelope =>
      envelope.Change is WorkbenchStateChange.Reset or WorkbenchStateChange.Ready);

    WorkbenchCommandReceipt secondAdded = await harness.AddDroppedFileAsync("second", cancellationToken);
    Assert.True(secondAdded.Ok);
    WorkbenchCommandReceipt secondStarted = await harness.StartAsync(cancellationToken);
    Assert.True(secondStarted.Ok);
    BatchWorkbenchState secondTerminal = await counter.NextTerminal(cancellationToken);
    Assert.False(secondTerminal.IsRunning);
    Assert.Equal(2, secondTerminal.ItemCount);
    Assert.Equal(2, secondTerminal.CompletedCount);
    Assert.Equal(2, client.Submissions);
    Assert.Equal(2, counter.Count);

    // 第二次运行同样只产出一条终态；mailbox 持续消费下没有重投影。
    IReadOnlyList<WorkbenchStateEnvelope> drained = await harness.DrainAsync(2, cancellationToken);
    Assert.Equal(2, TerminalBatchStates(drained).Count);
    Assert.DoesNotContain(drained, envelope =>
      envelope.Change is WorkbenchStateChange.Reset or WorkbenchStateChange.Ready);
  }

  [Fact]
  public async Task FailedBatchOutcomePublishesExactlyOneTerminalWithoutMailboxResync()
  {
    var client = new BatchRunClient { OutcomeState = ItemState.Failed };
    await using var harness = await CompletionHarness.CreateAsync(client);
    using var counter = new BatchTerminalCounter(harness.Handler);
    CancellationToken cancellationToken = TestContext.Current.CancellationToken;

    Assert.True((await harness.AddDroppedFileAsync("failed", cancellationToken)).Ok);
    Assert.True((await harness.StartAsync(cancellationToken)).Ok);
    BatchWorkbenchState terminal = await counter.FirstTerminal.WaitAsync(
      TimeSpan.FromSeconds(5), cancellationToken);

    // 失败终态保留：单文件失败计数进入终态，不重复发布。
    Assert.False(terminal.IsRunning);
    Assert.Equal(1, terminal.ItemCount);
    Assert.Equal(0, terminal.CompletedCount);
    Assert.Equal(1, terminal.FailedCount);
    Assert.Equal("batch.item.failed", Assert.Single(terminal.Items!).StatusCode);
    Assert.Contains("识别引擎", terminal.Items![0].Problem);
    Assert.Equal(1, client.Submissions);
    Assert.Equal(1, counter.Count);

    IReadOnlyList<WorkbenchStateEnvelope> drained = await harness.DrainAsync(1, cancellationToken);
    Assert.Single(TerminalBatchStates(drained));
    Assert.DoesNotContain(drained, envelope =>
      envelope.Change is WorkbenchStateChange.Reset or WorkbenchStateChange.Ready);
  }

  [Fact]
  public async Task UnexpectedObservationFailureDoesNotOfferToResubmitAnUnconfirmedJob()
  {
    var client = new BatchRunClient { ObserveGate = new() };
    client.ObserveGate.SetException(new FormatException("unrecognized job response"));
    await using var harness = await CompletionHarness.CreateAsync(client);
    using var terminals = new BatchTerminalCounter(harness.Handler);
    CancellationToken ct = TestContext.Current.CancellationToken;
    Assert.True((await harness.AddDroppedFileAsync("uncertain", ct)).Ok);
    Assert.True((await harness.StartAsync(ct)).Ok);
    BatchWorkbenchState state = await terminals.FirstTerminal.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.False(state.IsRunning);
    Assert.Equal(1, state.UnconfirmedCount);
    Assert.Contains("无法确认", Assert.Single(state.Items!).Problem);
    Assert.True((await harness.StartAsync(ct)).Ok);
    await terminals.NextTerminal(ct);
    Assert.Equal(1, client.Submissions);
  }

  [Fact]
  public async Task LateCancelCannotCancelFilesAddedAfterTheJobEnded()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient());
    using var counter = new BatchTerminalCounter(harness.Handler);
    CancellationToken ct = TestContext.Current.CancellationToken;
    Assert.True((await harness.AddDroppedFileAsync("first", ct)).Ok);
    Assert.True((await harness.StartAsync(ct)).Ok);
    await counter.FirstTerminal.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.True((await harness.AddDroppedFileAsync("next", ct)).Ok);
    var outcome = await harness.Handler.ExecuteAsync(new CancelBatchCommand(), ct);
    Assert.Null(outcome.Error);
    var state = Assert.IsType<BatchWorkbenchState>(Assert.Single(outcome.States));
    Assert.Equal("batch.item.pending", state.Items![1].StatusCode);
  }

  [Theory]
  [InlineData(true, true)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  public async Task UserCancelledBatchPublishesExactlyOneTerminalWithoutMailboxResync(
    bool commandAcknowledged, bool terminalObserved)
  {
    var requested = new TaskCompletionSource<JobCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
    var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var client = new BatchRunClient
    {
      ObserveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
      CancelJob = async command =>
      {
        requested.SetResult(command);
        await reply.Task;
        if (!commandAcknowledged) throw new IOException("Synthetic cancel receipt lost");
        return new JobCommandResult(command.CommandId, command.Kind, CancelMode.Cooperative, null);
      },
      ObserveCancellation = async token =>
      {
        observing.TrySetResult();
        await stopped.Task.WaitAsync(token);
        if (!terminalObserved) throw new IOException("Synthetic terminal observation lost");
      },
    };
    await using var harness = await CompletionHarness.CreateAsync(client);
    using var counter = new BatchTerminalCounter(harness.Handler);
    CancellationToken cancellationToken = TestContext.Current.CancellationToken;

    Assert.True((await harness.AddDroppedFileAsync("cancelled", cancellationToken)).Ok);
    Assert.True((await harness.StartAsync(cancellationToken)).Ok);
    await client.WaitSubmittedAsync(cancellationToken);
    try
    {
      WorkbenchCommandReceipt cancelled = await harness.Application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new CancelBatchCommand()),
        cancellationToken);
      Assert.True(cancelled.Ok);
      JobCommand command = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
      Assert.Equal(JobCommandKind.Cancel, command.Kind);
      Assert.Equal("job-batch-terminal", command.JobId);
      var waiting = Assert.IsType<BatchWorkbenchState>(
        Assert.Single((await harness.Application.BootstrapAsync(cancellationToken)).States, state => state.Scope == "batch").State);
      Assert.True(waiting.IsRunning);
      Assert.True(waiting.IsCancelling);
      Assert.Equal(BatchItemState.Running, Assert.Single(harness.Batch.Items).State);
      Assert.Equal(0, counter.Count);
      reply.TrySetResult();
      await observing.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
      Assert.Equal(BatchItemState.Running, Assert.Single(harness.Batch.Items).State);
      Assert.Equal(0, counter.Count);
    }
    finally { reply.TrySetResult(); stopped.TrySetResult(); }
    BatchWorkbenchState terminal = await counter.FirstTerminal.WaitAsync(
      TimeSpan.FromSeconds(5), cancellationToken);

    Assert.False(terminal.IsRunning);
    Assert.Equal(1, terminal.ItemCount);
    BatchWorkbenchItem item = Assert.Single(terminal.Items!);
    Assert.Equal(terminalObserved ? "batch.item.cancelled" : "batch.item.ownershipunknown", item.StatusCode);
    Assert.False(terminal.IsCancelling);
    Assert.Equal(terminalObserved ? 1 : 0, terminal.CancelledCount);
    Assert.Equal(terminalObserved ? 0 : 1, terminal.UnconfirmedCount);
    Assert.Null(item.ResultSummary);
    if (!terminalObserved) Assert.Contains(client.LastRequest!.RequestId, item.Problem);
    Assert.Equal(0, terminal.CompletedCount);
    Assert.Equal(0, terminal.FailedCount);
    Assert.Equal(1, client.Submissions);
    Assert.Equal(1, counter.Count);

    IReadOnlyList<WorkbenchStateEnvelope> drained = await harness.DrainAsync(1, cancellationToken);
    Assert.Single(TerminalBatchStates(drained));
    Assert.DoesNotContain(drained, envelope =>
      envelope.Change is WorkbenchStateChange.Reset or WorkbenchStateChange.Ready);
  }

  [Fact]
  public async Task CancelledBatchPublishesTheCompletedItemsStructuredResult()
  {
    await CheckPartialCancellationAsync(queueAction: null);
  }

  [Theory]
  [InlineData("beforeTerminal")]
  [InlineData("duringPublication")]
  [InlineData("restart")]
  [InlineData("close")]
  public async Task QueueActionsRemainAvailableWithoutOldStructuredResults(string queueAction)
  {
    await CheckPartialCancellationAsync(queueAction);
  }

  private static async Task CheckPartialCancellationAsync(string? queueAction)
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var settle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fetch = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    var asset = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var enriched = new TaskCompletionSource<BatchWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    var client = new BatchRunClient
    {
      ObserveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
      CancelJob = command => Task.FromResult(new JobCommandResult(command.CommandId,
        command.Kind, CancelMode.Cooperative, null)),
      ObserveCancellation = async token =>
      {
        settle.TrySetResult();
        await stopped.Task.WaitAsync(token);
      },
      PreserveFirstStructuredItemOnCancel = true,
      FetchAsset = (jobId, itemId, assetId, token) =>
      {
        Assert.Equal(("job-batch-terminal", "it-0", "test-image"), (jobId, itemId, assetId));
        fetch.TrySetResult(token);
        return asset.Task;
      },
    };
    await using var harness = await CompletionHarness.CreateAsync(client);
    using var counter = new BatchTerminalCounter(harness.Handler);
    void OnStateChanged(WorkbenchState state)
    {
      if (state is BatchWorkbenchState batch && batch.Items?.Any(item => item.StructuredResult is not null) == true)
        enriched.TrySetResult(batch);
    }
    harness.Handler.StateChanged += OnStateChanged;
    int initialResources = harness.ActiveResourceCount;
    try
    {
      Assert.True((await harness.AddDroppedFileAsync("completed", ct)).Ok);
      Assert.True((await harness.AddDroppedFileAsync("cancelled", ct)).Ok);
      Assert.True((await harness.StartAsync(ct)).Ok);
      await client.WaitSubmittedAsync(ct);
      Assert.True((await harness.Application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new CancelBatchCommand()), ct)).Ok);
      await settle.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.False(fetch.Task.IsCompleted);
      Assert.Equal(0, counter.Count);

      async Task ClearAsync() => Assert.True((await harness.Application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new ClearBatchCommand()), ct)).Ok);

      if (queueAction == "beforeTerminal") await ClearAsync();
      stopped.TrySetResult();
      BatchWorkbenchState terminal = await counter.FirstTerminal.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.False(terminal.IsRunning);
      Assert.Equal(1, counter.Count);
      if (queueAction == "beforeTerminal")
      {
        Assert.Empty(terminal.Items!);
        Assert.False(fetch.Task.IsCompleted);
        Assert.Equal(initialResources, harness.ActiveResourceCount);
        return;
      }

      BatchWorkbenchState completedWithResource = await enriched.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.False(fetch.Task.IsCompleted);
      Assert.False(completedWithResource.IsTerminal);
      Assert.False(completedWithResource.IsRunning);
      WorkbenchResourceReference image = await harness.PreviewReferenceAsync(
        completedWithResource.Items![0].StructuredResult!, ct);
      Task<byte[]> pendingImage = harness.ReadResourceAsync(image, ct);
      CancellationToken publication = await fetch.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.False(publication.IsCancellationRequested);
      Assert.Equal(1, terminal.CompletedCount);
      Assert.Equal(new[] { "batch.item.completed", "batch.item.cancelled" },
        terminal.Items!.Select(item => item.StatusCode));

      if (queueAction == "duringPublication")
      {
        await ClearAsync();
        Assert.True(publication.IsCancellationRequested);
        BatchWorkbenchState cleared = Assert.IsType<BatchWorkbenchState>(
          Assert.Single((await harness.Application.BootstrapAsync(ct)).States, state => state.Scope == "batch").State);
        Assert.False(cleared.IsRunning);
        Assert.Empty(cleared.Items!);
        asset.TrySetResult(InferenceClientStub.TestPng);
        await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => pendingImage);
        await harness.Handler.DisposeAsync();
        Assert.Equal(initialResources, harness.ActiveResourceCount);
        Assert.Equal(1, counter.Count);
        return;
      }
      if (queueAction == "close")
      {
        Task closing = harness.Handler.DisposeAsync().AsTask();
        Assert.True(publication.IsCancellationRequested);
        Assert.False(closing.IsCompleted);
        asset.TrySetResult(InferenceClientStub.TestPng);
        await closing.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => pendingImage);
        Assert.Equal(initialResources, harness.ActiveResourceCount);
        return;
      }
      if (queueAction == "restart")
      {
        client.ObserveGate!.TrySetResult();
        Assert.True((await harness.StartAsync(ct)).Ok);
        BatchWorkbenchState secondTerminal = await counter.NextTerminal(ct);
        Assert.False(secondTerminal.IsRunning);
        Assert.Equal(2, secondTerminal.CompletedCount);
        Assert.Equal("cancelled.png", Assert.Single(client.LastRequest!.Items).DisplayName);
        Assert.False(publication.IsCancellationRequested);
        Assert.Equal(completedWithResource.Items[0].StructuredResult, secondTerminal.Items![0].StructuredResult);
      }

      asset.TrySetResult(InferenceClientStub.TestPng);
      Assert.Equal(InferenceClientStub.TestPng, await pendingImage.WaitAsync(TimeSpan.FromSeconds(5), ct));
      Assert.Equal(initialResources + 2, harness.ActiveResourceCount);
      await ClearAsync();
      Assert.Equal(initialResources, harness.ActiveResourceCount);
    }
    finally
    {
      stopped.TrySetResult();
      asset.TrySetResult(InferenceClientStub.TestPng);
      harness.Handler.StateChanged -= OnStateChanged;
    }
  }

  [Fact]
  public async Task TurningBatchWindowRevokesOldPreviewAndPublishesNewRowsDuringAssetFetch()
  {
    CancellationToken ct = TestContext.Current.CancellationToken;
    var firstFetch = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var firstWindow = new TaskCompletionSource<BatchWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    var client = new BatchRunClient
    {
      StructuredOrdinals = new HashSet<int> { 0, 40 },
      FetchAsset = async (_, itemId, _, token) =>
      {
        if (itemId == "it-0")
        {
          firstFetch.TrySetResult(token);
          await releaseFirst.Task;
        }
        else Assert.Equal("it-40", itemId);
        return InferenceClientStub.TestPng;
      },
    };
    await using var harness = await CompletionHarness.CreateAsync(client);
    using var counter = new BatchTerminalCounter(harness.Handler);
    void OnStateChanged(WorkbenchState state)
    {
      if (state is BatchWorkbenchState batch &&
        batch.Items?.Any(item => item.Name == "page-01.png" && item.StructuredResult is not null) == true)
        firstWindow.TrySetResult(batch);
    }
    harness.Handler.StateChanged += OnStateChanged;
    try
    {
      string[] paths = Enumerable.Range(1, 41).Select(index => TempPng(harness.Root, $"page-{index:00}")).ToArray();
      Assert.True((await harness.Application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new AddDroppedBatchFilesCommand(paths)), ct)).Ok);
      Assert.True((await harness.StartAsync(ct)).Ok);
      BatchWorkbenchState terminal = await counter.FirstTerminal.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.Equal(40, terminal.Items!.Count);
      Assert.DoesNotContain(terminal.Items, item => item.Name == "page-41.png");
      BatchWorkbenchState initial = await firstWindow.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      WorkbenchResourceReference oldImage = await harness.PreviewReferenceAsync(initial.Items![0].StructuredResult!, ct);
      Task<byte[]> oldRead = harness.ReadResourceAsync(oldImage, ct);
      CancellationToken oldFetch = await firstFetch.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

      Assert.True((await harness.Application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new SetBatchWindowCommand(40)), ct)).Ok);
      BatchWorkbenchState current = Assert.IsType<BatchWorkbenchState>(
        Assert.Single((await harness.Application.BootstrapAsync(ct)).States, state => state.Scope == "batch").State);
      Assert.Equal(40, current.WindowStart);
      Assert.Equal(41, current.CompletedCount);
      BatchWorkbenchItem next = Assert.Single(current.Items!);
      Assert.Equal("page-41.png", next.Name);
      Assert.True(oldFetch.IsCancellationRequested);
      WorkbenchResourceReference newImage = await harness.PreviewReferenceAsync(next.StructuredResult!, ct);
      Assert.Equal(InferenceClientStub.TestPng, await harness.ReadResourceAsync(newImage, ct));
      Assert.False(oldRead.IsCompleted);

      releaseFirst.TrySetResult();
      await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => oldRead);
      Assert.False(current.IsRunning);
      Assert.False(current.IsTerminal);
      Assert.Equal(1, counter.Count);
    }
    finally
    {
      releaseFirst.TrySetResult();
      harness.Handler.StateChanged -= OnStateChanged;
    }
  }

  [Theory]
  [InlineData("denied")]
  [InlineData("invalid")]
  [InlineData("path")]
  [InlineData("unsupported")]
  [InlineData("unexpected")]
  public async Task BatchInputReadFailurePublishesExactlyOneTerminalWithoutMailboxResync(string reason)
  {
    var client = new BatchRunClient();
    await using var harness = await CompletionHarness.CreateAsync(
      client, readFailure: reason switch
      {
        "denied" => new UnauthorizedAccessException(@"拒绝访问 C:\private\broken.png"),
        "unexpected" => new FormatException(@"内部异常 C:\private\broken.png"),
        "unsupported" => new NotSupportedException(@"不支持 C:\private\broken.png"),
        "path" => new ArgumentException(@"路径无效 C:\private\broken.png"),
        _ => new InvalidOperationException(@"无法读取 C:\private\broken.png"),
      });
    using var counter = new BatchTerminalCounter(harness.Handler);
    CancellationToken cancellationToken = TestContext.Current.CancellationToken;

    Assert.True((await harness.AddDroppedFileAsync("broken", cancellationToken)).Ok);
    Assert.True((await harness.StartAsync(cancellationToken)).Ok);
    BatchWorkbenchState terminal = await counter.FirstTerminal.WaitAsync(
      TimeSpan.FromSeconds(5), cancellationToken);

    // 后台提交异常不吞终态：仍发布唯一 terminal（不重复、不 resync）。
    Assert.False(terminal.IsRunning);
    Assert.Equal(1, terminal.ItemCount);
    Assert.Equal(1, terminal.FailedCount);
    BatchWorkbenchItem failed = Assert.Single(terminal.Items!);
    Assert.Equal("batch.item.failed", failed.StatusCode);
    Assert.Null(failed.ResultSummary);
    Assert.Contains(reason == "denied" ? "权限" : "读取", failed.Problem);
    Assert.DoesNotContain("private", failed.Problem);
    Assert.Equal(0, client.Submissions);
    Assert.Equal(1, counter.Count);

    IReadOnlyList<WorkbenchStateEnvelope> drained = await harness.DrainAsync(1, cancellationToken);
    Assert.Single(TerminalBatchStates(drained));
    Assert.DoesNotContain(drained, envelope =>
      envelope.Change is WorkbenchStateChange.Reset or WorkbenchStateChange.Ready);
  }

  [Fact]
  public async Task ImageConversionQueueIsIndependentAndRejectsDocumentsAtomically()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    string image = Path.Combine(harness.Root, "convert.png");
    await WriteConversionPngAsync(image, 4, 3, token);
    harness.Batch.AddFiles((string[])[Path.Combine(harness.Root, "recognize.png")]);
    WorkbenchCommandOutcome added = await harness.Handler.ExecuteAsync(new AddDroppedImageConversionFilesCommand((string[])[image]), token);
    Assert.Null(added.Error);
    Assert.Equal("imageConversion", Assert.Single(added.States).Scope);
    Assert.Single(harness.Batch.Items);
    Assert.Single(harness.Handler.ImageConversion.Items);
    WorkbenchCommandOutcome rejected = await harness.Handler.ExecuteAsync(new AddDroppedImageConversionFilesCommand((string[])[Path.Combine(harness.Root, "other.png"), Path.Combine(harness.Root, "document.pdf")]), token);
    Assert.NotNull(rejected.Error);
    Assert.Single(harness.Handler.ImageConversion.Items);
    await harness.Handler.ExecuteAsync(new ClearBatchCommand(), token);
    Assert.Single(harness.Handler.ImageConversion.Items);
    Guid batch = await harness.BeginConversionAsync(1, token);
    Assert.Null((await harness.Handler.ExecuteAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Error);
    await harness.Handler.ExecuteAsync(new ClearImageConversionCommand(), token);
    Assert.Empty(harness.Handler.ImageConversion.Items);
    Assert.Empty(harness.Batch.Items);
  }

  [Fact]
  public async Task ConversionQueueReturnsToAFullWindowWhenItsLastPageIsRemoved()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient());
    CancellationToken ct = TestContext.Current.CancellationToken;
    string[] paths = Enumerable.Range(0, 51).Select(i => Path.Combine(harness.Root, $"p-{i}.png")).ToArray();
    async Task<ImageConversionWorkbenchState> Send(WorkbenchCommand command) =>
      Assert.IsType<ImageConversionWorkbenchState>(Assert.Single((await harness.Handler.ExecuteAsync(command, ct)).States));

    var added = await Send(new AddDroppedImageConversionFilesCommand(paths));
    var last = await Send(new SetImageConversionWindowCommand(50));
    Assert.Equal(added.QueueRevision, last.QueueRevision);
    Assert.Equal(50, last.WindowStart);
    var removed = await Send(new RemoveImageConversionItemCommand(Assert.Single(last.Items).Id));
    Assert.NotEqual(last.QueueRevision, removed.QueueRevision);
    Assert.Equal(0, removed.WindowStart);
    Assert.Equal(50, removed.Items.Count);
    Assert.Equal("p-0.png", removed.Items[0].Name);
    Assert.Equal("p-49.png", removed.Items[^1].Name);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task ImageConversionPdfHonorsRuntimeCapabilityAndDoesNotReissueCommands(bool supported)
  {
    var client = new ImagePdfWriterProbe
    {
      Health = ModeHealth() with { Capabilities = supported ? new[] { "pdf.image-merge.v1" } : Array.Empty<string>() },
    };
    await using var harness = await CompletionHarness.CreateAsync(client, outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    string path = Path.Combine(harness.Root, "input.png");
    Assert.True((await harness.ConversionCommandAsync(new AddDroppedImageConversionFilesCommand((string[])[path]), token)).Ok);
    var queue = await harness.ConversionStateAsync(token);
    var command = new CreateImagePdfCommand(queue.PdfExport!.Generation, queue.QueueRevision, queue.ItemCount);
    Assert.True((await harness.ConversionCommandAsync(command, token)).Ok);
    var result = await harness.ConversionStateAsync(token);
    Assert.Equal(supported ? "saved" : "failed", result.PdfExport!.Phase);
    if (!supported) Assert.Contains("不支持", result.PdfExport.Message);
    Assert.Null(result.BatchId);
    Assert.False((await harness.ConversionCommandAsync(command, token)).Ok);
    Assert.Equal(supported ? 1 : 0, client.Requests);
    Assert.Equal(supported, File.Exists(Path.Combine(harness.Root, "合并图片.pdf")));
    Assert.Empty(Directory.GetFiles(harness.Root, "*.tmp"));
  }

  private sealed class ImagePdfWriterProbe : BatchRunClient
  {
    internal int Requests { get; private set; }
    public override async Task WriteImagePdfAsync(IReadOnlyList<string> paths, Stream output, CancellationToken ct)
    {
      Requests++;
      Assert.Equal("input.png", Path.GetFileName(Assert.Single(paths)));
      await output.WriteAsync("%PDF-1.7\n%%EOF\n"u8.ToArray(), ct);
    }
  }

  [Fact]
  public async Task ImageConversionPdfUsesAllReorderedFilesAndNeverOverwritesExistingOutput()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    var owner = harness.Handler.ImageConversion;
    string[] files = Enumerable.Range(1, 51).Select(index => Path.Combine(harness.Root, $"{index}.png")).ToArray();
    await owner.ExecuteAsync(new AddDroppedImageConversionFilesCommand(files), token);
    await owner.ExecuteAsync(new MoveImageConversionItemCommand(owner.Items[49].Id, 1), token);
    var queue = owner.CurrentState();
    string original = Path.Combine(harness.Root, "合并图片.pdf");
    string target = Path.Combine(harness.Root, "合并图片_1.pdf");
    byte[] pageData = [1, 2, 3];
    int calls = 0;
    async Task Write(IReadOnlyList<string> paths, Stream output, CancellationToken ct)
    {
      calls++;
      Assert.Equal(files.Take(49).Append(files[50]).Append(files[49]), paths);
      await output.WriteAsync(pageData, ct);
    }
    Task Create() => owner.CreatePdfAsync(0, queue.QueueRevision, 51, () => Task.FromResult<string?>(harness.Root), Write, token);
    owner.BeforeExportCommit = _ =>
    {
      owner.BeforeExportCommit = null;
      File.WriteAllText(original, "existing");
      return Task.CompletedTask;
    };
    await Create();
    Assert.Equal("saved", owner.PdfExport.Phase);
    Assert.Contains("51", owner.PdfExport.Message);
    Assert.Contains("合并图片_1.pdf", owner.PdfExport.Message);
    Assert.Equal("existing", File.ReadAllText(original));
    Assert.Equal(pageData, File.ReadAllBytes(target));
    await Assert.ThrowsAsync<WorkbenchImageConversionOwner.RetiredException>(Create);
    Assert.Equal(1, calls);
    Assert.Empty(Directory.GetFiles(harness.Root, "*.tmp"));
  }

  [Fact]
  public async Task ImageConversionPdfRejectsReorderedQueueWhileFolderDialogIsOpen()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    var owner = harness.Handler.ImageConversion;
    string[] paths = [Path.Combine(harness.Root, "a.png"), Path.Combine(harness.Root, "b.png")];
    await owner.ExecuteAsync(new AddDroppedImageConversionFilesCommand(paths), token);
    var queue = owner.CurrentState();
    var picker = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    int calls = 0;
    Task Create(long generation) => owner.CreatePdfAsync(generation, queue.QueueRevision, 2, () => picker.Task,
      (_, _, _) => { calls++; return Task.CompletedTask; }, token);
    Task pending = Create(0);
    await Assert.ThrowsAsync<WorkbenchImageConversionOwner.RetiredException>(() => Create(1));
    await owner.ExecuteAsync(new MoveImageConversionItemCommand(owner.Items[0].Id, 1), token);
    picker.SetResult(harness.Root);
    await pending;
    Assert.Equal("cancelled", owner.PdfExport.Phase);
    await Assert.ThrowsAsync<WorkbenchImageConversionOwner.RetiredException>(() => Create(1));
    Assert.Equal(0, calls);
    Assert.Equal(paths.Reverse(), owner.Items.Select(item => item.Path));
    Assert.Empty(Directory.GetFiles(harness.Root, "*.pdf"));
    Assert.Empty(Directory.GetFiles(harness.Root, "*.tmp"));
  }

  [Theory]
  [InlineData("cancel")]
  [InlineData("leave")]
  [InlineData("clear")]
  public async Task ImageConversionPdfRetiresBeforeCommitWithoutLeavingPartialFiles(string cause)
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    var owner = harness.Handler.ImageConversion;
    await owner.ExecuteAsync(new AddDroppedImageConversionFilesCommand((string[])[Path.Combine(harness.Root, "a.png")]), token);
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    owner.BeforeExportCommit = _ => { ready.SetResult(); return resume.Task; };
    Task pending = owner.CreatePdfAsync(0, owner.CurrentState().QueueRevision, 1, () => Task.FromResult<string?>(harness.Root),
      async (_, output, ct) => await output.WriteAsync(new byte[] { 1, 2, 3 }, ct), token);
    try
    {
      await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
      Assert.Single(Directory.GetFiles(harness.Root, "*.tmp"));
      owner.CancelPdfExport(0);
      Assert.Equal("running", owner.PdfExport.Phase);
      if (cause == "leave")
        await harness.ConversionCommandAsync(new NavigateWorkbenchCommand(WorkbenchRoute.Settings), token);
      else if (cause == "clear")
        await owner.ExecuteAsync(new ClearImageConversionCommand(), token);
      else
        owner.CancelPdfExport(1);
    }
    finally { resume.SetResult(); }
    await pending;
    Assert.Equal("cancelled", owner.PdfExport.Phase);
    Assert.Empty(Directory.GetFiles(harness.Root, "*.pdf"));
    Assert.Empty(Directory.GetFiles(harness.Root, "*.tmp"));
  }

  [Theory]
  [InlineData("image_pdf_frames", 2, "第 2 张图片包含多帧")]
  [InlineData("image_pdf_size", 2, "合并到第 2 张时超过 128 MiB")]
  [InlineData("image_pdf_size", null, "生成的 PDF 超过 128 MiB")]
  [InlineData("image_pdf_busy", null, "上一份 PDF 仍在处理中")]
  public async Task ImageConversionPdfFailureKeepsSafeDetailsAndAllowsExplicitRetry(
    string reason, int? position, string expected)
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    var owner = harness.Handler.ImageConversion;
    string[] paths = [Path.Combine(harness.Root, "first.png"), Path.Combine(harness.Root, "private.gif")];
    await owner.ExecuteAsync(new AddDroppedImageConversionFilesCommand(paths), token);
    var queue = owner.CurrentState();
    int attempts = 0;
    await owner.CreatePdfAsync(0, queue.QueueRevision, 2, () => Task.FromResult<string?>(harness.Root),
      async (_, output, ct) =>
      {
        attempts++;
        await output.WriteAsync(new byte[] { 1 }, ct);
        var detail = new Dictionary<string, JsonElement> { ["reason_code"] = JsonSerializer.SerializeToElement(reason) };
        if (position.HasValue) detail["position"] = JsonSerializer.SerializeToElement(position.Value);
        bool busy = reason == "image_pdf_busy";
        throw new InferenceClientException(busy ? HttpV2ErrorCode.RuntimeBusy : HttpV2ErrorCode.ValidationError,
          paths[1], busy, detail);
      }, token);
    Assert.Equal(1, attempts);
    Assert.Equal("failed", owner.PdfExport.Phase);
    Assert.Contains(expected, owner.PdfExport.Message);
    Assert.DoesNotContain("private", owner.PdfExport.Message);
    await owner.CreatePdfAsync(1, queue.QueueRevision, 2, () => Task.FromResult<string?>(null),
      (_, _, _) => throw new InvalidOperationException(), token);
    Assert.Equal("cancelled", owner.PdfExport.Phase);
    Assert.Equal(paths, owner.Items.Select(item => item.Path));
    Assert.Empty(Directory.GetFiles(harness.Root, "*.pdf"));
    Assert.Empty(Directory.GetFiles(harness.Root, "*.tmp"));
  }

  [Fact]
  public async Task NativeImageConversionRetriesRepairedFileInItsOriginalSlot()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    string PathInRoot(string name) => Path.Combine(harness.Root, name);
    Task<WorkbenchCommandReceipt> Send(WorkbenchCommand command) => harness.ConversionCommandAsync(command, token);
    string[] files = [PathInRoot("a.png"), PathInRoot("b.png"), PathInRoot("c.png")];
    byte[] a = await WriteConversionPngAsync(files[0], 4, 3, token);
    byte[] b = await WriteConversionPngAsync(files[1], 6, 2, token);
    byte[] c = await WriteConversionPngAsync(files[2], 8, 5, token);
    byte[] corrupt = [1, 2, 3, 4];
    File.WriteAllBytes(files[1], corrupt);
    Assert.True((await Send(new SetEditorPreferencesCommand(
      EditorPreferences.Default with { Output = new(NameTemplate: "result-{index}") }))).Ok);
    Assert.True((await Send(new AddDroppedImageConversionFilesCommand(files))).Ok);
    var queue = await harness.ConversionStateAsync(token);
    Guid batch = Guid.NewGuid();
    Assert.True((await Send(new StartImageConversionCommand(batch, 3, harness.Binding, queue.QueueRevision))).Ok);
    Assert.True((await Send(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0))).Ok);
    Assert.Equal("image_conversion_decode_unavailable",
      (await Send(new ConvertImageItemCommand(batch, Guid.NewGuid(), 1))).Error?.Code);
    Assert.True((await Send(new ConvertImageItemCommand(batch, Guid.NewGuid(), 2))).Ok);
    Assert.True((await Send(new CancelImageConversionCommand(batch))).Ok);
    Assert.Equal(corrupt, File.ReadAllBytes(files[1]));
    Assert.False(File.Exists(PathInRoot("result-2.png")));
    byte[] firstOutput = File.ReadAllBytes(PathInRoot("result-1.png"));
    byte[] lastOutput = File.ReadAllBytes(PathInRoot("result-3.png"));

    File.WriteAllBytes(files[1], b);
    Guid retry = Guid.NewGuid();
    Assert.True((await Send(new StartImageConversionCommand(retry, 3, harness.Binding, queue.QueueRevision))).Ok);
    Assert.True((await Send(new ConvertImageItemCommand(retry, Guid.NewGuid(), 1))).Ok);
    Assert.True((await Send(new CancelImageConversionCommand(retry))).Ok);
    Assert.Equal(new[] { "result-1.png", "result-2.png", "result-3.png" },
      Directory.GetFiles(harness.Root, "result-*").Select(Path.GetFileName).Order());
    Assert.Equal((6u, 2u), (await ReadConversionImageAsync(PathInRoot("result-2.png"), token)).Size);
    Assert.Equal(firstOutput, File.ReadAllBytes(PathInRoot("result-1.png")));
    Assert.Equal(lastOutput, File.ReadAllBytes(PathInRoot("result-3.png")));
    Assert.Equal(a, File.ReadAllBytes(files[0]));
    Assert.Equal(b, File.ReadAllBytes(files[1]));
    Assert.Equal(c, File.ReadAllBytes(files[2]));
    Assert.Empty(Directory.GetFiles(harness.Root, ".vibeocr-*.tmp"));
  }

  [Fact]
  public async Task NativeImageConversionRejectsReorderedRetryWithoutRetiringCurrentBatch()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    Task<WorkbenchCommandReceipt> Send(WorkbenchCommand command) => harness.ConversionCommandAsync(command, token);
    string[] files = [Path.Combine(harness.Root, "a.png"), Path.Combine(harness.Root, "b.png")];
    Assert.True((await Send(new AddDroppedImageConversionFilesCommand(files))).Ok);
    var original = await harness.ConversionStateAsync(token);
    Assert.True((await Send(new MoveImageConversionItemCommand(original.Items[0].Id, 1))).Ok);
    Guid current = await harness.BeginConversionAsync(2, token);
    Assert.False((await Send(new StartImageConversionCommand(Guid.NewGuid(), 2, harness.Binding, original.QueueRevision))).Ok);
    Assert.Equal(current, (await harness.ConversionStateAsync(token)).BatchId);
  }

  [Fact]
  public async Task NativeImageConversionKeepsFrozenQueueAndDoesNotOverwrite()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    string first = Path.Combine(harness.Root, "original.png");
    string second = Path.Combine(Directory.CreateDirectory(Path.Combine(harness.Root, "second")).FullName, "original.png");
    byte[] firstBytes = await WriteConversionPngAsync(first, 4, 3, token);
    byte[] secondBytes = await WriteConversionPngAsync(second, 6, 2, token);
    byte[] existing = [5, 4, 3, 2, 1];
    File.WriteAllBytes(Path.Combine(harness.Root, "original_1.png"), existing);
    Assert.True((await harness.ConversionCommandAsync(new AddDroppedImageConversionFilesCommand((string[])[first, second]), token)).Ok);
    Guid firstId = harness.Handler.ImageConversion.Items[0].Id;
    Guid batch = await harness.BeginConversionAsync(2, token);
    Assert.True((await harness.ConversionCommandAsync(new MoveImageConversionItemCommand(firstId, 1), token)).Ok);
    Guid request = Guid.NewGuid();
    Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, request, 0), token)).Ok);
    Assert.False((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Ok);
    Assert.False((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, request, 1), token)).Ok);
    Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 1), token)).Ok);

    Assert.Equal((4u, 3u), (await ReadConversionImageAsync(Path.Combine(harness.Root, "original_2.png"), token)).Size);
    Assert.Equal((6u, 2u), (await ReadConversionImageAsync(Path.Combine(harness.Root, "original_3.png"), token)).Size);
    Assert.Equal(firstBytes, File.ReadAllBytes(first));
    Assert.Equal(secondBytes, File.ReadAllBytes(second));
    Assert.Equal(existing, File.ReadAllBytes(Path.Combine(harness.Root, "original_1.png")));
    Assert.Empty(Directory.GetFiles(harness.Root, ".vibeocr-*.tmp"));
    Assert.Equal(0, harness.ActiveResourceCount);
  }

  [Fact]
  public async Task NativeImageConversionReentryKeepsNewCommitWhenRetiredResultArrivesLast()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    string source = Path.Combine(harness.Root, "a.png");
    byte[] original = await WriteConversionPngAsync(source, 4, 3, token);
    Assert.True((await harness.ConversionCommandAsync(new AddDroppedImageConversionFilesCommand((string[])[source]), token)).Ok);
    var staged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    harness.Handler.ImageConversion.BeforeExportCommit = async temporary =>
    {
      if (staged.TrySetResult(temporary)) await release.Task.WaitAsync(token);
    };
    Guid oldBatch = await harness.BeginConversionAsync(1, token);
    Task<WorkbenchCommandReceipt> pending = harness.ConversionCommandAsync(new ConvertImageItemCommand(oldBatch, Guid.NewGuid(), 0), token);
    try
    {
      string temporary = await staged.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
      Assert.True(File.Exists(temporary));
      Assert.True((await harness.ConversionCommandAsync(new NavigateWorkbenchCommand(WorkbenchRoute.Settings), token)).Ok);
      Assert.Null((await harness.ConversionStateAsync(token)).BatchId);
      Assert.False((await harness.ConversionCommandAsync(new StartImageConversionCommand(Guid.NewGuid(), 1, harness.Binding), token)).Ok);
      Assert.True((await harness.ConversionCommandAsync(new NavigateWorkbenchCommand(WorkbenchRoute.ImageConversion), token)).Ok);
      Guid newBatch = await harness.BeginConversionAsync(1, token);
      Assert.True((await harness.ConversionCommandAsync(new CancelImageConversionCommand(oldBatch), token)).Ok);
      Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(newBatch, Guid.NewGuid(), 0), token)).Ok);
      Assert.Equal(newBatch, (await harness.ConversionStateAsync(token)).BatchId);

      release.TrySetResult();
      Assert.Equal("image_conversion_retired", (await pending).Error?.Code);
      Assert.False(File.Exists(temporary));
      Assert.Equal(newBatch, (await harness.ConversionStateAsync(token)).BatchId);
      Assert.Equal((4u, 3u), (await ReadConversionImageAsync(Path.Combine(harness.Root, "a_1.png"), token)).Size);
      Assert.False(File.Exists(Path.Combine(harness.Root, "a_2.png")));
      Assert.Equal(original, File.ReadAllBytes(source));
    }
    finally
    {
      release.TrySetResult();
      await pending;
    }
  }

  [Theory]
  [InlineData("clear", 0)]
  [InlineData("remove", 0)]
  [InlineData("cancel", 1)]
  [InlineData("new-document", 1)]
  public async Task NativeImageConversionRetiresPendingCommit(string operation, int remainingItems)
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    string source = Path.Combine(harness.Root, "source.png");
    await WriteConversionPngAsync(source, 4, 3, token);
    Assert.True((await harness.ConversionCommandAsync(new AddDroppedImageConversionFilesCommand((string[])[source]), token)).Ok);
    Guid batch = await harness.BeginConversionAsync(1, token);
    Guid item = Assert.Single(harness.Handler.ImageConversion.Items).Id;
    harness.Handler.ImageConversion.BeforeExportCommit = async _ =>
    {
      if (operation == "new-document")
        harness.Application.RetireImageConversionDocument();
      else
      {
        WorkbenchCommand change = operation switch
        {
          "clear" => new ClearImageConversionCommand(),
          "remove" => new RemoveImageConversionItemCommand(item),
          _ => new CancelImageConversionCommand(batch),
        };
        Assert.True((await harness.ConversionCommandAsync(change, token)).Ok);
      }
    };
    WorkbenchCommandReceipt result = await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token);
    Assert.Equal("image_conversion_retired", result.Error?.Code);
    ImageConversionWorkbenchState state = await harness.ConversionStateAsync(token);
    Assert.Equal(remainingItems, state.ItemCount);
    Assert.Null(state.BatchId);
    Assert.False(File.Exists(Path.Combine(harness.Root, "source_1.png")));
    Assert.Empty(Directory.GetFiles(harness.Root, ".vibeocr-*.tmp"));
    Assert.Equal(0, harness.ActiveResourceCount);
  }

  [Theory]
  [InlineData("preset", "image_output_refused")]
  [InlineData("directory", "image_output_refused")]
  [InlineData("file", "desktop_command_failed")]
  public async Task NativeImageConversionRechecksBindingAndPreservesEarlierFiles(string change, string errorCode)
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    string first = Path.Combine(harness.Root, "first.png");
    string second = Path.Combine(harness.Root, "second.png");
    await WriteConversionPngAsync(first, 4, 3, token);
    await WriteConversionPngAsync(second, 6, 2, token);
    Assert.True((await harness.ConversionCommandAsync(new AddDroppedImageConversionFilesCommand((string[])[first, second]), token)).Ok);
    string otherDirectory = Directory.CreateDirectory(Path.Combine(harness.Root, "other")).FullName;
    Assert.False((await harness.ConversionCommandAsync(new StartImageConversionCommand(Guid.NewGuid(), 2,
      harness.Binding with { Directory = otherDirectory }), token)).Ok);
    Guid batch = await harness.BeginConversionAsync(2, token);
    Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Ok);
    string saved = Path.Combine(harness.Root, "first_1.png");
    byte[] existing = File.ReadAllBytes(saved);
    harness.Handler.ImageConversion.BeforeExportCommit = async temporary =>
    {
      if (change == "preset")
      {
        Assert.True((await harness.ConversionCommandAsync(new SetEditorPreferencesCommand(
          EditorPreferences.Default with { Output = harness.Binding.Preset with { Quality = 0.7 } }), token)).Ok);
      }
      else if (change == "directory")
        harness.Handler.Settings.SetImageOutputDirectory(otherDirectory);
      else
        File.Delete(temporary);
    };
    WorkbenchCommandReceipt refused = await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 1), token);
    Assert.Equal(errorCode, refused.Error?.Code);
    Assert.Equal(existing, File.ReadAllBytes(saved));
    Assert.False(File.Exists(Path.Combine(harness.Root, "second_1.png")));
    Assert.Empty(Directory.GetFiles(otherDirectory));
    Assert.Empty(Directory.GetFiles(harness.Root, ".vibeocr-*.tmp"));
  }

  [Fact]
  public async Task NativeImageConversionResizesAlphaAndAppliesJpegWhiteAndQuality()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    string source = Path.Combine(harness.Root, "alpha.png");
    await WriteConversionPngAsync(source, 16, 16, token);
    Assert.True((await harness.ConversionCommandAsync(new AddDroppedImageConversionFilesCommand((string[])[source]), token)).Ok);
    var preset = new ImageOutputPreset(NameTemplate: "{name}-resized", Width: 17, Height: 9);
    Assert.True((await harness.ConversionCommandAsync(new SetEditorPreferencesCommand(EditorPreferences.Default with { Output = preset }), token)).Ok);
    Guid batch = await harness.BeginConversionAsync(1, token);
    Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Ok);
    var resized = await ReadConversionImageAsync(Path.Combine(harness.Root, "alpha-resized.png"), token);
    Assert.Equal(BitmapDecoder.PngDecoderId, resized.Codec);
    Assert.Equal((17u, 9u), resized.Size);
    Assert.Equal(0, resized.Pixels[3]);
    Assert.Equal(0, resized.Pixels[8 * 4]); // 红色全透明像素不会污染缩放边缘。
    Assert.InRange(resized.Pixels[8 * 4 + 3], 110, 150);
    Assert.Equal(255, resized.Pixels[16 * 4 + 3]);

    var jpeg = preset with { Format = "image/jpeg", Width = 48, Height = 24, NameTemplate = "{name}-low", Quality = 0.15 };
    Assert.True((await harness.ConversionCommandAsync(new SetEditorPreferencesCommand(EditorPreferences.Default with { Output = jpeg }), token)).Ok);
    batch = await harness.BeginConversionAsync(1, token);
    Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Ok);
    jpeg = jpeg with { NameTemplate = "{name}-high", Quality = 1 };
    Assert.True((await harness.ConversionCommandAsync(new SetEditorPreferencesCommand(EditorPreferences.Default with { Output = jpeg }), token)).Ok);
    batch = await harness.BeginConversionAsync(1, token);
    Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Ok);
    string low = Path.Combine(harness.Root, "alpha-low.jpg"), high = Path.Combine(harness.Root, "alpha-high.jpg");
    var white = await ReadConversionImageAsync(high, token);
    Assert.Equal(BitmapDecoder.JpegDecoderId, white.Codec);
    Assert.Equal((48u, 24u), white.Size);
    Assert.All(white.Pixels[..3], channel => Assert.InRange(channel, 252, 255));
    Assert.All(white.Pixels[(47 * 4)..(47 * 4 + 3)], channel => Assert.InRange(channel, 0, 5));
    Assert.True(ReadJpegLumaQuantization(low) > ReadJpegLumaQuantization(high));
  }

  [Fact]
  public async Task NativeImageConversionAcceptsInputWiderThanOutputSideLimitWhenResized()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    string source = Path.Combine(harness.Root, "wide.png");
    await WriteConversionPngAsync(source, 16_385, 2, token);
    Assert.True((await harness.ConversionCommandAsync(new AddDroppedImageConversionFilesCommand((string[])[source]), token)).Ok);
    Guid batch = await harness.BeginConversionAsync(1, token);
    Assert.Equal("image_output_refused", (await harness.ConversionCommandAsync(
      new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Error?.Code);
    var preset = new ImageOutputPreset(NameTemplate: "{name}-small", Width: 512, Height: 2);
    Assert.True((await harness.ConversionCommandAsync(new SetEditorPreferencesCommand(EditorPreferences.Default with { Output = preset }), token)).Ok);
    batch = await harness.BeginConversionAsync(1, token);
    Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Ok);
    Assert.Equal((512u, 2u), (await ReadConversionImageAsync(Path.Combine(harness.Root, "wide-small.png"), token)).Size);
  }

  [Fact]
  public async Task NativeImageConversionRetainsLegacyColorHandlingForEmbeddedProfiles()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    // 合成 ICC 调换红蓝主色；应用该配置会将 (220, 10, 80) 转成 (80, 10, 220)。
    byte[] profiledPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAABc2lDQ1BJQ0MgUHJvZmlsZQAAeJx1kb9LQlEUxz9qUZjhUENEg4NFg0IURGMY5GINapDVos9fgT8e7ykhrUFLg9AQtfRr6D+oNWgtCIIiiGhu7NcS8jpXBSX0PO47H773fg/nngv2UE7Lmz3zkC+UjHAw4FmNrXn63nHhpB5xzdSXIotRusbPIzaVH/yqVvdzHWMgmTI1sPULz2q6URKWbghtlXTFe8LDWjaeFD4R9hnSoPCb0hMNvlWcafCXYiMaXgC7qunJtHGijbWskReeFPbmc2Wt2Y+6iStVWIlIHpU1hkmYIAE8JCizSY4SfskFmVln31Tdt0xRPJr8dSoY4siQFa9P1LJUTUlOi56SL0dFzf3/PM30zHSjuisAva+W9TkOfftQq1rW76ll1c7A8QLXhZa/KHOa+xa92tK8x+DegcublpY4gKtdGHnW40a8Ljlk2dNp+LiAwRgM3YNzvTGr5j7nTxDdlie6g8MjmJDz7o0/hqpn0QytJo8AAAASSURBVHicY7zDFcDAwMDEAAYADz4BOlvLUiEAAAAASUVORK5CYII=");
    string source = Path.Combine(harness.Root, "profiled.png");
    File.WriteAllBytes(source, profiledPng);
    Assert.True((await harness.ConversionCommandAsync(new AddDroppedImageConversionFilesCommand((string[])[source]), token)).Ok);
    Guid batch = await harness.BeginConversionAsync(1, token);
    Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Ok);
    var result = await ReadConversionImageAsync(Path.Combine(harness.Root, "profiled_1.png"), token);
    Assert.Equal(new byte[] { 220, 10, 80, 255 }, result.Pixels[..4]);
  }

  // Pillow-generated two-frame/page samples: first red, then blue; original containers must remain intact.
  [Theory]
  [InlineData("gif", "R0lGODlhAgABAIEAAP8AAAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh+QQACgAAACwAAAAAAgABAAAIBQABAAgIACH5BAEKAAEALAAAAAACAAEAgQAA/wAAAAAAAAAAAAgFAAEACAgAOw==")]
  [InlineData("tif", "SUkqAAgAAAALAAABBAABAAAAAgAAAAEBBAABAAAAAQAAAAIBAwAEAAAAkgAAAAMBAwABAAAAAQAAAAYBAwABAAAAAgAAABEBBAABAAAAmgAAABUBAwABAAAABAAAABYBBAABAAAAAQAAABcBBAABAAAACAAAABwBAwABAAAAAQAAAFIBAwABAAAAAgAAALgAAAAIAAgACAAIAP8AAP//AAD/AAAAAAAAAAAAAAAAAABJSSoACAAAAAsAAAEEAAEAAAACAAAAAQEEAAEAAAABAAAAAgEDAAQAAABCAQAAAwEDAAEAAAABAAAABgEDAAEAAAACAAAAEQEEAAEAAABKAQAAFQEDAAEAAAAEAAAAFgEEAAEAAAABAAAAFwEEAAEAAAAIAAAAHAEDAAEAAAABAAAAUgEDAAEAAAACAAAAAAAAAAgACAAIAAgAAAD//wAA//8AAAAAAAAAAAAAAAAAAA==")]
  [InlineData("tiff", "SUkqAAgAAAALAAABBAABAAAAAgAAAAEBBAABAAAAAQAAAAIBAwAEAAAAkgAAAAMBAwABAAAAAQAAAAYBAwABAAAAAgAAABEBBAABAAAAmgAAABUBAwABAAAABAAAABYBBAABAAAAAQAAABcBBAABAAAACAAAABwBAwABAAAAAQAAAFIBAwABAAAAAgAAALgAAAAIAAgACAAIAP8AAP//AAD/AAAAAAAAAAAAAAAAAABJSSoACAAAAAsAAAEEAAEAAAACAAAAAQEEAAEAAAABAAAAAgEDAAQAAABCAQAAAwEDAAEAAAABAAAABgEDAAEAAAACAAAAEQEEAAEAAABKAQAAFQEDAAEAAAAEAAAAFgEEAAEAAAABAAAAFwEEAAEAAAAIAAAAHAEDAAEAAAABAAAAUgEDAAEAAAACAAAAAAAAAAgACAAIAAgAAAD//wAA//8AAAAAAAAAAAAAAAAAAA==")]
  public async Task ImagePresetNormalizesGifAndTiffFirstFrameToStaticPng(string extension, string encoded)
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    byte[] original = Convert.FromBase64String(encoded);
    string path = Path.Combine(harness.Root, $"original.{extension}");
    File.WriteAllBytes(path, original);
    await harness.Handler.ExecuteAsync(new AddDroppedImageConversionFilesCommand((string[])[path]), token);
    Guid batch = await harness.BeginConversionAsync(1, token);
    Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Ok);
    var output = await ReadConversionImageAsync(Path.Combine(harness.Root, "original.png"), token);
    Assert.Equal(BitmapDecoder.PngDecoderId, output.Codec);
    Assert.Equal((2u, 1u), output.Size);
    Assert.Equal(1u, output.FrameCount);
    Assert.Equal(new byte[] { 255, 0, 0, 255 }, output.Pixels[..4]);
    Assert.Equal(original, File.ReadAllBytes(path));
  }

  [Fact]
  public async Task ImagePresetNormalizesExifOrientationOnce()
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    byte[] jpeg = await QrCodeSavePlatform.EncodeImageAsync(VibpProjectFileTests.BuildPng(2, 1), BitmapEncoder.JpegEncoderId, token);
    byte[] exif = Convert.FromHexString("FFE100224578696600004D4D002A00000008000101120003000000010006000000000000");
    byte[] original = [.. jpeg[..2], .. exif, .. jpeg[2..]];
    string path = Path.Combine(harness.Root, "oriented.jpg");
    File.WriteAllBytes(path, original);
    await harness.Handler.ExecuteAsync(new AddDroppedImageConversionFilesCommand((string[])[path]), token);
    Guid batch = await harness.BeginConversionAsync(1, token);
    Assert.True((await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token)).Ok);
    var output = await ReadConversionImageAsync(Path.Combine(harness.Root, "oriented.png"), token);
    Assert.Equal((1u, 2u), output.Size);
    Assert.Equal(output.Size, output.OrientedSize);
    Assert.Equal(original, File.ReadAllBytes(path));
  }

  [Theory]
  [InlineData("jp2", "AAAADGpQICANCocKAAAAFGZ0eXBqcDIgAAAAAGpwMiAAAAAtanAyaAAAABZpaGRyAAAAAQAAAAIAAwcHAAAAAAAPY29scgEAAAAAABAAAACVanAyY/9P/1EALwAAAAAAAgAAAAEAAAAAAAAAAAAAAAIAAAABAAAAAAAAAAAAAwcBAQcBAQcBAf9SAAwAAAABAAAEBAAB/1wABEBA/2QAJQABQ3JlYXRlZCBieSBPcGVuSlBFRyB2ZXJzaW9uIDIuNS40/5AACgAAAAAAHQAB/5PPtAgBr9+AEAk/34AQCT//2Q==")]
  [InlineData("gif", "AQIDBA==")]
  public async Task ImagePresetReportsUnavailableDecoderWithoutMisclassifyingImage(string extension, string encoded)
  {
    await using var harness = await CompletionHarness.CreateAsync(new BatchRunClient(), outputPreset: true);
    CancellationToken token = TestContext.Current.CancellationToken;
    byte[] original = Convert.FromBase64String(encoded);
    string path = Path.Combine(harness.Root, $"format.{extension}");
    File.WriteAllBytes(path, original);
    await harness.Handler.ExecuteAsync(new AddDroppedImageConversionFilesCommand((string[])[path]), token);
    Guid batch = await harness.BeginConversionAsync(1, token);
    WorkbenchCommandReceipt outcome = await harness.ConversionCommandAsync(new ConvertImageItemCommand(batch, Guid.NewGuid(), 0), token);
    string file = Path.Combine(harness.Root, "format.png");
    if (!outcome.Ok)
    {
      Assert.Equal("image_conversion_decode_unavailable", outcome.Error?.Code);
      Assert.False(File.Exists(file));
    }
    else
    {
      Assert.Equal("jp2", extension); // Valid JP2 may be decoded when a system codec is installed.
      Assert.Equal(BitmapDecoder.PngDecoderId, (await ReadConversionImageAsync(file, token)).Codec);
    }
    Assert.Equal(original, File.ReadAllBytes(path));
    Assert.Empty(Directory.GetFiles(harness.Root, ".vibeocr-*.tmp"));
  }

  private static async Task<byte[]> WriteConversionPngAsync(string path, int width, int height, CancellationToken token)
  {
    byte[] pixels = new byte[width * height * 4];
    for (int y = 0; y < height; y++)
      for (int x = 0; x < width; x++)
      {
        int index = (y * width + x) * 4;
        if (x < width / 2) pixels[index + 2] = 255;
        else pixels[index + 3] = 255;
      }
    await using (FileStream output = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
    using (var stream = output.AsRandomAccessStream())
    {
      BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(token);
      encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, pixels);
      await encoder.FlushAsync().AsTask(token);
    }
    return File.ReadAllBytes(path);
  }

  private static async Task<(Guid Codec, (uint, uint) Size, (uint, uint) OrientedSize, uint FrameCount, byte[] Pixels)>
    ReadConversionImageAsync(string path, CancellationToken token)
  {
    using FileStream file = File.OpenRead(path);
    using var source = file.AsRandomAccessStream();
    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(source).AsTask(token);
    PixelDataProvider decoded = await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight,
      new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(token);
    return (decoder.DecoderInformation.CodecId, (decoder.PixelWidth, decoder.PixelHeight),
      (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight), decoder.FrameCount, decoded.DetachPixelData());
  }

  private static byte ReadJpegLumaQuantization(string path)
  {
    byte[] jpeg = File.ReadAllBytes(path);
    int table = jpeg.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xff, 0xdb]);
    Assert.InRange(table, 0, jpeg.Length - 6);
    return jpeg[table + 5];
  }

  private static IReadOnlyList<BatchWorkbenchState> TerminalBatchStates(
    IEnumerable<WorkbenchStateEnvelope> envelopes) =>
    envelopes.Select(envelope => envelope.State)
      .OfType<BatchWorkbenchState>()
      .Where(state => state.IsTerminal)
      .ToArray();

  private static string TempPng(string root, string name)
  {
    string path = Path.Combine(root, $"{name}.png");
    File.WriteAllBytes(path, [1, 2, 3, 4]);
    return path;
  }
  private sealed class CompletionHarness : IAsyncDisposable
  {
    private readonly WorkbenchResourceBroker broker;
    private readonly WorkbenchAnnotationStore annotations;
    private readonly string root;
    private readonly IAsyncEnumerator<WorkbenchStateEnvelope> subscription;
    private readonly CancellationTokenSource subscriptionEnd;
    private readonly List<WorkbenchStateEnvelope> drained = [];
    private ValueTask<bool>? firstMove;

    private CompletionHarness(
      DesktopWorkbenchCommandHandler handler,
      WorkbenchApplication application,
      BatchViewModel batch,
      WorkbenchResourceBroker broker,
      WorkbenchAnnotationStore annotations,
      string root,
      CancellationTokenSource subscriptionEnd,
      IAsyncEnumerator<WorkbenchStateEnvelope> subscription)
    {
      Handler = handler;
      Application = application;
      Batch = batch;
      this.broker = broker;
      this.annotations = annotations;
      this.root = root;
      this.subscriptionEnd = subscriptionEnd;
      this.subscription = subscription;
    }

    public DesktopWorkbenchCommandHandler Handler { get; }

    public WorkbenchApplication Application { get; }

    public BatchViewModel Batch { get; }

    public int ActiveResourceCount => broker.ActiveResourceCount;
    public string Root => root;
    public async Task<byte[]> ReadResourceAsync(WorkbenchResourceReference reference, CancellationToken token)
    {
      await using WorkbenchResourceResponse response = await broker.OpenAsync(new Uri(reference.Url), token);
      using var output = new MemoryStream();
      await response.Content.CopyToAsync(output, token);
      return output.ToArray();
    }


    public async Task<WorkbenchResourceReference> PreviewReferenceAsync(WorkbenchResourceReference structured, CancellationToken token)
    {
      using JsonDocument json = JsonDocument.Parse(await ReadResourceAsync(structured, token));
      JsonElement resource = json.RootElement[0].GetProperty("image").GetProperty("resource");
      return new WorkbenchResourceReference(resource.GetProperty("url").GetString()!, "image/png", 0);
    }

    public static async Task<CompletionHarness> CreateAsync(
      BatchRunClient client,
      Exception? readFailure = null, bool outputPreset = false, Func<Task<string?>>? pickExportFolder = null,
      TimeProvider? leaseTime = null)
    {
      string root = Path.Combine(
        Path.GetTempPath(), $"vibeocr-batch-terminal-{Guid.NewGuid():N}");
      string resourceRoot = Path.Combine(root, "resources");
      Directory.CreateDirectory(resourceRoot);
      var broker = new WorkbenchResourceBroker(resourceRoot, leaseTime);
      var annotations = new WorkbenchAnnotationStore(resourceRoot);
      var batch = new BatchViewModel(client, new HarnessBatchFiles(readFailure));
      PortableLayout? layout = null;
      if (outputPreset)
      {
        layout = PortableLayout.Resolve(Path.Combine(root, "VibeOCR.Next.exe"), "production");
        layout.EnsurePortableState();
        EditorPreferencesStore.Save(layout, new(EditorPreferences.Default with { Output = new(NameTemplate: "{name}") }, root));
      }
      var handler = new DesktopWorkbenchCommandHandler(
        () => new RecognitionViewModel(client, new FixedInputService()),
        () => batch,
        static () => throw new InvalidOperationException(),
        () => new VibeOCR.App.Features.Pdf.PdfViewModel(client, new VibeOCR.App.Features.Pdf.PdfFileSource(static () => 0)),
        () => new SettingsViewModel(client),
        () => new ShellViewModel(new StubHotkeyRegistrar(), new StubStartupRegistrar()),
        static () => throw new InvalidOperationException(),
        new DiagnosticsViewModel("test", new PrerequisiteReport([])),
        broker,
        resourceRoot,
        static () => 0,
        annotations, optionsLayout: layout, pickExportFolder: pickExportFolder ?? (() => Task.FromResult<string?>(root)));
      var application = new WorkbenchApplication(
        (string[])["batch.add", "batch.run"], outputPreset ? WorkbenchRoute.ImageConversion : WorkbenchRoute.Recognition, handler);
      try
      {
        WorkbenchBootstrap bootstrap = await application.BootstrapAsync(
          TestContext.Current.CancellationToken);
        var end = new CancellationTokenSource();
        var harness = new CompletionHarness(
          handler, application, batch, broker, annotations, root, end,
          application.SubscribeAsync(bootstrap.Revision, end.Token)
            .GetAsyncEnumerator(end.Token));
        // async iterator 在首个 MoveNext 时才注册 mailbox。
        if (!outputPreset)
        {
          harness.firstMove = harness.subscription.MoveNextAsync();
          Assert.False(harness.firstMove.Value.IsCompleted,
            "The subscription must be parked on the mailbox signal after registration.");
        }
        return harness;
      }
      catch
      {
        await application.DisposeAsync();
        broker.Dispose();
        annotations.Dispose();
        Directory.Delete(root, recursive: true);
        throw;
      }
    }

    public ImageOutputBinding Binding => new(Handler.Settings.EditorSettings.Preferences.Output, Handler.Settings.EditorSettings.Directory!);

    public async Task<Guid> BeginConversionAsync(int count, CancellationToken token)
    {
      Guid batch = Guid.NewGuid();
      Assert.True((await ConversionCommandAsync(new StartImageConversionCommand(batch, count, Binding), token)).Ok);
      return batch;
    }

    public Task<WorkbenchCommandReceipt> ConversionCommandAsync(WorkbenchCommand command, CancellationToken token) =>
      Application.ExecuteAsync(new WorkbenchCommandEnvelope(Guid.NewGuid(), command), token).AsTask()
        .WaitAsync(TimeSpan.FromSeconds(20), token);

    public async Task<ImageConversionWorkbenchState> ConversionStateAsync(CancellationToken token) =>
      Assert.IsType<ImageConversionWorkbenchState>(Assert.Single((await Application.BootstrapAsync(token).AsTask()
        .WaitAsync(TimeSpan.FromSeconds(20), token)).States,
        state => state.Scope == "imageConversion").State);

    public ValueTask<WorkbenchCommandReceipt> AddDroppedFileAsync(
      string name, CancellationToken cancellationToken) =>
      Application.ExecuteAsync(
        new WorkbenchCommandEnvelope(
          Guid.NewGuid(), new AddDroppedBatchFilesCommand((string[])[TempPng(root, name)])),
        cancellationToken);

    public ValueTask<WorkbenchCommandReceipt> StartAsync(CancellationToken cancellationToken) =>
      Application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new StartBatchCommand()),
        cancellationToken);

    // 消费已启动的首个 MoveNext，避免并发推进迭代器。
    public async Task<IReadOnlyList<WorkbenchStateEnvelope>> DrainAsync(
      int expectedTerminals, CancellationToken cancellationToken)
    {
      if (firstMove is not null)
      {
        ValueTask<bool> pending = firstMove.Value;
        firstMove = null;
        bool firstMoved = await pending.AsTask()
          .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        Assert.True(firstMoved,
          "The workbench subscription ended before the batch terminal arrived.");
        lock (drained) drained.Add(subscription.Current);
      }
      while (true)
      {
        lock (drained)
        {
          if (TerminalBatchStates(drained).Count >= expectedTerminals) break;
        }
        bool moved = await subscription.MoveNextAsync().AsTask()
          .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        Assert.True(moved, "The workbench subscription ended before the batch terminal arrived.");
        lock (drained) drained.Add(subscription.Current);
      }
      lock (drained) return (WorkbenchStateEnvelope[])[.. drained];
    }

    public async ValueTask DisposeAsync()
    {
      subscriptionEnd.Cancel();
      // 未调用 DrainAsync 的用例仍有首个 MoveNext 在等待，必须先结束再释放迭代器。
      if (firstMove is { } pending)
      {
        try { await pending; }
        catch (OperationCanceledException error) when (error.CancellationToken == subscriptionEnd.Token)
        {
          // 当前订阅已按预期取消。
        }
      }
      await subscription.DisposeAsync();
      await Application.DisposeAsync();
      await Handler.DisposeAsync();
      broker.Dispose();
      annotations.Dispose();
      Directory.Delete(root, recursive: true);
      subscriptionEnd.Dispose();
    }
  }

  private sealed class BatchTerminalCounter : IDisposable
  {
    private readonly DesktopWorkbenchCommandHandler handler;
    private readonly object gate = new();
    private readonly Queue<BatchWorkbenchState> terminals = new();
    private TaskCompletionSource<BatchWorkbenchState>? pending;

    public BatchTerminalCounter(DesktopWorkbenchCommandHandler handler)
    {
      this.handler = handler;
      handler.StateChanged += OnStateChanged;
    }

    public Task<BatchWorkbenchState> FirstTerminal
    {
      get
      {
        lock (gate) return NextTerminalLocked().Task;
      }
    }

    public int Count { get; private set; }

    public Task<BatchWorkbenchState> NextTerminal(CancellationToken cancellationToken)
    {
      lock (gate) return NextTerminalLocked().Task.WaitAsync(
        TimeSpan.FromSeconds(5), cancellationToken);
    }

    private TaskCompletionSource<BatchWorkbenchState> NextTerminalLocked()
    {
      if (terminals.Count > 0)
      {
        BatchWorkbenchState state = terminals.Dequeue();
        return TaskCompletionSourceFactory.FromResult(state);
      }
      pending ??= new TaskCompletionSource<BatchWorkbenchState>(
        TaskCreationOptions.RunContinuationsAsynchronously);
      return pending;
    }

    private void OnStateChanged(WorkbenchState state)
    {
      if (state is not BatchWorkbenchState { IsTerminal: true } terminal) return;
      lock (gate)
      {
        Count++;
        if (pending is not null)
        {
          pending.TrySetResult(terminal);
          pending = null;
        }
        else
        {
          terminals.Enqueue(terminal);
        }
      }
    }

    public void Dispose() => handler.StateChanged -= OnStateChanged;
  }

  private static class TaskCompletionSourceFactory
  {
    public static TaskCompletionSource<BatchWorkbenchState> FromResult(
      BatchWorkbenchState state)
    {
      var source = new TaskCompletionSource<BatchWorkbenchState>(
        TaskCreationOptions.RunContinuationsAsynchronously);
      source.TrySetResult(state);
      return source;
    }
  }

  private sealed class PreviewClock : TimeProvider
  {
    internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
  }

  private sealed class HarnessBatchFiles(Exception? readFailure) : IBatchFileSource
  {
    public Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<string>>([]);

    public Task<(byte[] Data, string MediaType)> ReadAsync(
      string path, CancellationToken cancellationToken)
    {
      if (readFailure is not null) throw readFailure;
      return Task.FromResult((File.ReadAllBytes(path), "image/png"));
    }
  }

  private class BatchRunClient : InferenceClientStub
  {
    private IReadOnlyList<JobItem> items = [];

    public Wire.Health Health { get; init; } = ModeHealth();

    public SettingsSnapshot Settings { get; init; } = new()
    {
      Extra = new Dictionary<string, JsonElement>
      {
        ["default_recognition_mode"] = JsonSerializer.SerializeToElement("windows_text"),
      },
    };

    public ItemState OutcomeState { get; init; } = ItemState.Succeeded;
    public string ResultText { get; init; } = "批量识别结果";
    public Func<ExportRequest, ExportResult>? Save { get; init; }
    public override Task<ExportResult> ExportAsync(ExportRequest request, CancellationToken ct) =>
      Task.FromResult(Save?.Invoke(request) ?? throw new InvalidOperationException("Unexpected export."));

    public TaskCompletionSource? ObserveGate { get; init; }

    public Func<JobCommand, Task<JobCommandResult>>? CancelJob { get; init; }
    public Func<CancellationToken, Task>? ObserveCancellation { get; init; }
    public bool PreserveFirstStructuredItemOnCancel { get; init; }
    public IReadOnlySet<int>? StructuredOrdinals { get; init; }
    public Func<string, string, string, CancellationToken, Task<byte[]>>? FetchAsset { get; init; }
    private bool cancellationRequested;

    public int Submissions { get; private set; }

    public SubmitRequest? LastRequest { get; private set; }

    public override Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken)
    {
      Submissions++;
      Volatile.Write(ref cancellationRequested, false);
      LastRequest = request;
      items = request.Items.Select((item, index) => new JobItem
      {
        ItemId = $"it-{index}",
        ClientItemKey = item.ClientItemKey,
        Ordinal = item.Ordinal,
        DisplayName = item.DisplayName,
        State = ItemState.Queued,
      }).ToArray();
      return Task.FromResult(new JobRef { JobId = "job-batch-terminal", Items = items });
    }

    public override async Task<JobUpdate> ObserveAsync(
      string jobId, int afterSequence, CancellationToken cancellationToken)
    {
      bool cancelled = Volatile.Read(ref cancellationRequested);
      if (cancelled && ObserveCancellation is { } settle)
        await settle(cancellationToken);
      else if (ObserveGate is { } gate)
        await gate.Task.WaitAsync(cancellationToken);
      return new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Background,
          State = cancelled ? JobState.Cancelled : JobState.Completed,
          Items = items,
        },
        Events = [],
        Outcomes = items.Select(item =>
        {
          bool preserved = cancelled && item.Ordinal == 0 && PreserveFirstStructuredItemOnCancel;
          bool structured = preserved || StructuredOrdinals?.Contains(item.Ordinal) == true;
          ItemState state = cancelled && !preserved ? ItemState.Cancelled : OutcomeState;
          return new ItemOutcome
          {
            ItemId = item.ItemId,
            Attempt = 1,
            State = state,
            PayloadType = state == ItemState.Succeeded ? "ocr.v1" : null,
            Payload = state == ItemState.Succeeded ? new Dictionary<string, JsonElement>
            {
              ["raw_text"] = JsonSerializer.SerializeToElement(ResultText),
              ["content_list"] = JsonSerializer.SerializeToElement(structured
                ? new[] { new { type = "image", image = new { job_id = jobId, item_id = item.ItemId, asset_id = "test-image" } } }
                : []),
            }
            : null,
            ErrorCode = state == ItemState.Failed ? "engine_failed" : null,
          };
        }).ToArray(),
        ThroughSequence = afterSequence + 1,
      };
    }

    public override Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken) =>
      Task.FromResult(Health);

    public override Task<byte[]> FetchResultAssetAsync(
      string jobId, string itemId, string assetId, CancellationToken cancellationToken) =>
      FetchAsset?.Invoke(jobId, itemId, assetId, cancellationToken) ??
      base.FetchResultAssetAsync(jobId, itemId, assetId, cancellationToken);

    public override Task<JobCommandResult> CommandAsync(JobCommand command, CancellationToken cancellationToken)
    {
      if (command.Kind != JobCommandKind.Cancel || CancelJob is null)
        return base.CommandAsync(command, cancellationToken);
      Volatile.Write(ref cancellationRequested, true);
      return CancelJob(command).WaitAsync(cancellationToken);
    }

    public override Task<SettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken) =>
      Task.FromResult(Settings);

    public override Task<SettingsSnapshot> UpdateSettingsAsync(
      SettingsSnapshot settings, CancellationToken cancellationToken) =>
      Task.FromResult(settings);

    public override Task<ResidencyStatus> GetResidencyAsync(
      CancellationToken cancellationToken) => Task.FromResult(new ResidencyStatus());

    public async Task WaitSubmittedAsync(CancellationToken cancellationToken)
    {
      long deadline = Environment.TickCount64 + 5000;
      while (Submissions == 0)
      {
        Assert.True(Environment.TickCount64 < deadline, "The batch job was never submitted.");
        await Task.Delay(10, cancellationToken);
      }
    }
  }

  private sealed class PartialPdfClient(bool cancelAfterFirst) : BatchRunClient
  {
    private JobRef? job;
    private volatile bool cancelled;
    public List<int> RenderedPages { get; } = [];
    public int PageCount { get; set; } = 3;
    public List<(string Job, string Item, string Asset)> AssetReads { get; } = [];
    public ExportRequest? ExportRequest { get; private set; }

    public override Task<PdfSessionOpenResult> OpenPdfSessionAsync(string path, string? password, CancellationToken ct) =>
      Task.FromResult(new PdfSessionOpenResult("test-pdf", PageCount, path));

    public override Task<byte[]> RenderPdfPageAsync(string sessionId, int page, int size, CancellationToken ct)
    {
      RenderedPages.Add(page);
      return Task.FromResult(TestPng);
    }

    public override Task ClosePdfSessionAsync(string sessionId, CancellationToken ct) => Task.CompletedTask;

    public override async Task<JobRef> SubmitAsync(
      SubmitRequest request, IReadOnlyDictionary<string, SubmitUpload> uploads, CancellationToken ct)
    {
      cancelled = false;
      job = (await base.SubmitAsync(request, uploads, ct)) with { JobId = $"partial-pdf-{Submissions}" };
      return job;
    }

    public override async Task<JobUpdate> ObserveAsync(string jobId, int afterSequence, CancellationToken ct)
    {
      IReadOnlyList<JobItem> items = job!.Items;
      bool firstUpdate = Submissions == 1 && !cancelled && afterSequence == 0;
      if (Submissions == 1 && cancelAfterFirst && !cancelled && !firstUpdate)
        await Task.Delay(Timeout.Infinite, ct);
      IReadOnlyList<JobItem> observed = firstUpdate ? items.Take(1).ToArray() :
        Submissions == 1 && !cancelled ? items.Skip(1).Reverse().ToArray() : items.Reverse().ToArray();
      return new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId, Kind = JobKind.Recognition, Priority = JobPriority.Background,
          State = firstUpdate ? JobState.Running : cancelled ? JobState.Cancelled :
            Submissions == 1 ? JobState.CompletedWithErrors : JobState.Completed,
          Items = items,
        },
        Events = [],
        Outcomes = observed.Select(item =>
        {
          int page = int.Parse(item.ClientItemKey!.Split('-')[^1], System.Globalization.CultureInfo.InvariantCulture);
          ItemState state = cancelled && page != 0 ? ItemState.Cancelled :
            Submissions == 1 && page == 1 ? ItemState.Failed : ItemState.Succeeded;
          return new ItemOutcome
          {
            ItemId = item.ItemId, Attempt = 1, State = state,
            PayloadType = state == ItemState.Succeeded ? "ocr.v1" : null,
            ErrorCode = state == ItemState.Failed ? "engine_failed" : null,
            Payload = state == ItemState.Succeeded ? new Dictionary<string, JsonElement>
            {
              ["raw_text"] = JsonSerializer.SerializeToElement($"结果第 {page + 1} 页"),
              ["content_list"] = JsonSerializer.SerializeToElement(new[] {
                JsonSerializer.SerializeToElement(new { type = "image", block_id = "figure",
                  image = new { job_id = jobId, item_id = item.ItemId, asset_id = $"page-{page}" } }),
                Table("旧值"),
              }),
            } : null,
          };
        }).ToArray(),
        ThroughSequence = afterSequence + 1,
      };
    }

    public override Task<JobCommandResult> CommandAsync(JobCommand command, CancellationToken ct)
    {
      Assert.Equal(JobCommandKind.Cancel, command.Kind);
      Assert.Equal(job!.JobId, command.JobId);
      cancelled = true;
      return Task.FromResult(new JobCommandResult(command.CommandId, command.Kind, CancelMode.Cooperative, null));
    }

    public override Task<byte[]> FetchResultAssetAsync(string jobId, string itemId, string assetId, CancellationToken ct)
    {
      AssetReads.Add((jobId, itemId, assetId));
      return Task.FromResult(TestPng);
    }

    public override Task<Wire.TableCellEditResponse> EditTableCellAsync(Wire.TableCellEditRequest request, CancellationToken ct)
    {
      Assert.Equal(1, request.BlockIndex);
      Assert.Equal("旧值", request.ExpectedOldText);
      return Task.FromResult(new Wire.TableCellEditResponse
      {
        Block = Table(request.NewText).Deserialize<Dictionary<string, JsonElement>>()!, TextBlockIndex = null,
        RawText = request.NewText, MarkdownText = $"| {request.NewText} |", HtmlText = $"<table>{request.NewText}</table>",
      });
    }

    public override Task<ExportResult> ExportAsync(ExportRequest request, CancellationToken ct)
    {
      ExportRequest = request;
      return Task.FromResult(new ExportResult(request.OutputPath, 1));
    }

    private static JsonElement Table(string text) => JsonSerializer.SerializeToElement(new
    {
      type = "table", block_id = "table", text,
      table = new
      {
        schema_version = 1, row_count = 1, column_count = 1,
        cells = new[] { new { row = 0, column = 0, rowspan = 1, colspan = 1, text } },
      },
    });
  }

  private static Wire.Health ModeHealth() => new()
  {
    SchemaVersion = 2,
    InstanceId = "sup-batch-terminal",
    ProtocolVersion = 2,
    Ready = true,
    Draining = false,
    Capabilities =
    (string[])[
      RuntimeSelectionService.DefaultRecognitionModeCapability,
      RuntimeSelectionService.RecognitionModesCapability,
    ],
    CapabilityDescriptors =
    (VibeOCR.Runtime.Contracts.Generated.Wire.CapabilityDescriptor[])[
      new Wire.CapabilityDescriptor
      {
        Name = RuntimeSelectionService.RecognitionModesCapability,
        Lifecycle = "active",
        IntroducedIn = "2.8.0",
        DeprecatedIn = null,
        SunsetAt = null,
        Replacement = null,
        RecognitionModeCatalog = new Wire.RecognitionModeCatalog
        {
          Modes =
          (VibeOCR.Runtime.Contracts.Generated.Wire.RecognitionModeDescriptor[])[
            Mode(Wire.RecognitionModeId.WindowsText,
              Wire.RecognitionModeAvailability.Ready),
            Mode(Wire.RecognitionModeId.PaddleText,
              Wire.RecognitionModeAvailability.PreparationRequired),
            Mode(Wire.RecognitionModeId.PaddleStructure,
              Wire.RecognitionModeAvailability.PreparationRequired),
            Mode(Wire.RecognitionModeId.MineruDocument,
              Wire.RecognitionModeAvailability.PreparationRequired),
            Mode(Wire.RecognitionModeId.PaddleTable,
              Wire.RecognitionModeAvailability.PreparationRequired),
          ],
        },
      },
    ],
  };

  private static Wire.RecognitionModeDescriptor Mode(
    Wire.RecognitionModeId id,
    Wire.RecognitionModeAvailability availability)
  {
    var (family, pipeline, engine, provisioning, lifecycle) = id switch
    {
      Wire.RecognitionModeId.WindowsText => (Wire.RecognitionModeFamily.Text,
        Wire.ExecutionPipelineId.OCR, (Wire.OcrEngineId?)Wire.OcrEngineId.Windows,
        Wire.RecognitionModeProvisioning.OperatingSystem,
        Wire.RecognitionModeLifecycleKind.Unmanaged),
      Wire.RecognitionModeId.PaddleText => (Wire.RecognitionModeFamily.Text,
        Wire.ExecutionPipelineId.OCR, (Wire.OcrEngineId?)Wire.OcrEngineId.Paddleocr,
        Wire.RecognitionModeProvisioning.BaseRuntime,
        Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
      Wire.RecognitionModeId.PaddleStructure => (Wire.RecognitionModeFamily.Document,
        Wire.ExecutionPipelineId.PPStructureV3, (Wire.OcrEngineId?)null,
        Wire.RecognitionModeProvisioning.AdvancedComponent,
        Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
      Wire.RecognitionModeId.MineruDocument => (Wire.RecognitionModeFamily.Document,
        Wire.ExecutionPipelineId.MinerU, (Wire.OcrEngineId?)null,
        Wire.RecognitionModeProvisioning.AdvancedComponent,
        Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
      Wire.RecognitionModeId.PaddleTable => (Wire.RecognitionModeFamily.Specialized,
        Wire.ExecutionPipelineId.TABLERECOGNITION, (Wire.OcrEngineId?)null,
        Wire.RecognitionModeProvisioning.AdvancedComponent,
        Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
      _ => throw new ArgumentOutOfRangeException(nameof(id)),
    };
    bool notReady = availability != Wire.RecognitionModeAvailability.Ready;
    bool mineru = id == Wire.RecognitionModeId.MineruDocument;
    return new Wire.RecognitionModeDescriptor
    {
      Id = id,
      Family = family,
      PipelineId = pipeline,
      Engine = engine,
      Provisioning = provisioning,
      Availability = availability,
      ReasonCode = notReady ? "runtime_component_missing" : null,
      RequiredComponent = notReady ? (mineru ? "mineru-cpu" : "paddleocr-ort-cpu") : null,
      SupportedOptions = id == Wire.RecognitionModeId.PaddleTable ? (string[])["device"] : [],
      Lifecycle = new Wire.RecognitionModeLifecycle
      {
        Kind = lifecycle,
        SupportsPreload = mineru,
        SupportsTtl = mineru,
        SupportsPinning = false,
        SupportsRelease = mineru,
      },
    };
  }

  private sealed class FixedInputService : IInputService
  {
    public Task<RecognitionInput?> PickFileAsync(CancellationToken cancellationToken) =>
      Task.FromResult<RecognitionInput?>(
        new RecognitionInput([1, 2, 3, 4], "image/png", "file.png", "file"));

    public Task<RecognitionInput?> ReadClipboardAsync(CancellationToken cancellationToken) =>
      PickFileAsync(cancellationToken);

    public Task<RecognitionInput?> CaptureScreenAsync(CancellationToken cancellationToken) =>
      PickFileAsync(cancellationToken);

    public Task<RecognitionInput?> ReadDroppedFileAsync(
      string path, CancellationToken cancellationToken) => PickFileAsync(cancellationToken);
  }

  private sealed class StubHotkeyRegistrar : IHotkeyRegistrar
  {
    public bool Register(string hotkey, out string? conflict)
    {
      conflict = null;
      return true;
    }

    public void Unregister() { }
  }

  private sealed class StubStartupRegistrar : IStartupRegistrar
  {
    public bool IsEnabled => false;
    public bool SetEnabled(bool enabled) => true;
  }
}
