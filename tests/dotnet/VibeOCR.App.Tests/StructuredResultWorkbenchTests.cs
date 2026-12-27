using System.Runtime.InteropServices;
using System.Text.Json;
using VibeOCR.App.Features.Batch;
using VibeOCR.App.Features.Pdf;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Features.Settings;
using VibeOCR.App.Features.Shell;
using VibeOCR.App.ViewModels;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Inference;
using VibeOCR.Platform.Bootstrap;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using Xunit;

namespace VibeOCR.App.Tests;

/// <summary>
/// #110 桌面剩余范围：结构化结果（表格/公式/图片）在批量项与 PDF 页的
/// 预览资源发布，以及表格 HTML/TSV、公式 LaTeX 的原生剪贴板复制边界。
/// </summary>
public sealed class StructuredResultWorkbenchTests
{
  [Fact]
  public void PdfSmokeRejectsStaleOrPartiallyToggledPageSelections()
  {
    var stale = new PdfWorkbenchState(false, "pdf.ready", 2, 0, SelectedPages: []);
    var first = stale with { SelectedPages = (int[])[0] };
    var accidentallyToggled = stale with { SelectedPages = (int[])[1] };
    Assert.False(MainWindow.PaddleSmokePdfHasBothPages(stale));
    Assert.False(MainWindow.PaddleSmokePdfHasBothPages(first));
    Assert.False(MainWindow.PaddleSmokePdfHasBothPages(accidentallyToggled));
    var all = stale with { SelectedPages = (int[])[0, 1] };
    Assert.True(MainWindow.PaddleSmokePdfHasBothPages(all));
    Assert.False(MainWindow.PaddleSmokePdfHasBothPages(all with { IsBusy = true }));
  }

  [Fact]
  public void PdfSmokeProjectionChecksPageOwnershipAndEverySourceField()
  {
    using JsonDocument source = JsonDocument.Parse("""[{"type":"image","bbox":[1,2,3,4],"image":{"job_id":"job","item_id":"page0","asset_id":"asset"}}]""");
    using JsonDocument projected = JsonDocument.Parse("""[{"type":"image","bbox":[1,2,3,4],"image":{"job_id":"job","item_id":"page0","asset_id":"asset","resource":{"url":"opaque"}}}]""");
    MainWindow.ValidatePaddlePdfProjection(source.RootElement, projected.RootElement, "job", "page0");
    Assert.Throws<InvalidOperationException>(() => MainWindow.ValidatePaddlePdfProjection(source.RootElement, projected.RootElement, "job", "page1"));
    using JsonDocument changed = JsonDocument.Parse("""[{"type":"image","bbox":[1,2,3,5],"image":{"job_id":"job","item_id":"page0","asset_id":"asset"}}]""");
    Assert.Throws<InvalidOperationException>(() => MainWindow.ValidatePaddlePdfProjection(source.RootElement, changed.RootElement, "job", "page0"));
  }

  private static readonly byte[] AssetPng = [1, 2, 3, 4];
  /// <summary>真实可解码 1×1 PNG：识别输入 fixture（ResultImage 像素契约）。</summary>
  private static readonly byte[] RecognitionPng = Convert.FromBase64String(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

  [Fact]
  public async Task NativeClipboardAcceptsEmptyTextBeforeHonoringCancellation()
  {
    using var cancelled = new CancellationTokenSource();
    await cancelled.CancelAsync();
    // 真实 DataPackage 接受空文本；取消阻止系统剪贴板写入。
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
      new WindowsStructuredClipboardPlatform().WriteTextAsync(string.Empty, cancelled.Token));
  }
  [Theory]
  [InlineData("", 1)]
  [InlineData("   ", 1)]
  [InlineData("", 2)]
  public async Task NativeClipboardAcceptsBlankTableRanges(string cellText, int columns)
  {
    using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
      type = "table",
      table = new
      {
        schema_version = 1, row_count = 1, column_count = columns,
        cells = new[] { new { row = 0, column = 0, rowspan = 1, colspan = 1, text = cellText } },
      },
    }));
    Assert.True(StructuredResultClipboard.TryBuildTableRange(
      document.RootElement, 0, 0, 0, columns - 1, out string? tsv, out string? html));
    Assert.Equal(cellText + (columns == 2 ? "\t" : "") + "\n", tsv);
    Assert.Contains("<td", html);
    using var cancelled = new CancellationTokenSource();
    await cancelled.CancelAsync();
    // 经过真实 DataPackage 构建，取消只阻止系统剪贴板写入。
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
      new WindowsStructuredClipboardPlatform().WriteTableAsync(tsv!, html!, cancelled.Token));
  }

  [Fact]
  public void TableClipboardPayloadPreservesMergesAndGuardsFormulaText()
  {
    using JsonDocument document = JsonDocument.Parse("""
      {"type":"table","table":{"schema_version":1,"row_count":2,"column_count":2,
        "cells":[
          {"row":0,"column":0,"rowspan":2,"colspan":1,"text":"中文","is_header":true},
          {"row":0,"column":1,"rowspan":1,"colspan":1,"text":"=SUM(A1)"},
          {"row":1,"column":1,"rowspan":1,"colspan":1,"text":"a<b\"c"}]}}
      """);

    Assert.True(StructuredResultClipboard.TryBuildTable(
      document.RootElement,
      out string? tsv,
      out string? html));

    // TSV：合并单元格占位为空，公式样文本前置单引号。空单元格以制表符占位。
    Assert.Equal("中文\t'=SUM(A1)\n\t\"a<b\"\"c\"\n", tsv);
    // HTML：合并关系保留在 th 上，值本身转义。公式样文本同样前置单引号。
    Assert.Contains("<th rowspan=\"2\" colspan=\"1\">中文</th>", html);
    Assert.Contains("'=SUM(A1)", html);
    Assert.Contains("a&lt;b&quot;c", html);
  }

  [Fact]
  public void TableClipboardRejectsOutOfBoundsAndMalformedTables()
  {
    using JsonDocument outOfBounds = JsonDocument.Parse(
      """{"type":"table","table":{"schema_version":1,"row_count":1,"column_count":1,"cells":[{"row":0,"column":0,"rowspan":2,"colspan":1,"text":"x"}]}}""");
    using JsonDocument wrongSchema = JsonDocument.Parse(
      """{"type":"table","table":{"schema_version":2,"row_count":1,"column_count":1,"cells":[]}}""");
    using JsonDocument notATable = JsonDocument.Parse("""{"type":"text","text":"x"}""");

    Assert.False(StructuredResultClipboard.TryBuildTable(
      outOfBounds.RootElement, out string? tsv, out string? html));
    Assert.False(StructuredResultClipboard.TryBuildTable(
      wrongSchema.RootElement, out _, out _));
    Assert.False(StructuredResultClipboard.TryBuildTable(
      notATable.RootElement, out _, out _));
    Assert.Null(tsv);
    Assert.Null(html);
    foreach (string malformed in new[]
    {
      """{"type":42,"table":{}}""",
      """{"type":"table","table":{"schema_version":1,"row_count":1.5,"column_count":1,"cells":[]}}""",
      """{"type":"table","table":{"schema_version":1,"row_count":2147483648,"column_count":1,"cells":[]}}""",
      """{"type":"table","table":{"schema_version":1,"row_count":1,"column_count":1,"cells":[{"row":2147483647,"column":0,"rowspan":2,"colspan":1,"text":"x"}]}}""",
    })
    {
      using JsonDocument invalid = JsonDocument.Parse(malformed);
      Assert.False(StructuredResultClipboard.TryBuildTable(invalid.RootElement, out _, out _));
    }
  }

  [Fact]
  public void TableClipboardKeepsMultilineValuesInsideOneCell()
  {
    using JsonDocument document = JsonDocument.Parse("""
      {"type":"table","table":{"schema_version":1,"row_count":1,"column_count":2,
        "cells":[
          {"row":0,"column":1,"rowspan":1,"colspan":1,"text":"  =1+1"},
          {"row":0,"column":0,"rowspan":1,"colspan":1,"text":"第一行\n第二行\t\"引号\""}]}}
      """);
    Assert.True(StructuredResultClipboard.TryBuildTable(document.RootElement, out string? tsv, out string? html));
    Assert.Equal("\"第一行\n第二行\t\"\"引号\"\"\"\t'  =1+1\n", tsv);
    Assert.Contains("第一行<br style=\"mso-data-placement:same-cell\">第二行", html);
    Assert.True(html!.IndexOf("第一行", StringComparison.Ordinal) < html.IndexOf("=1+1", StringComparison.Ordinal));
  }
  [Fact]
  public void FormulaClipboardExtractsRawLatexOnly()
  {
    using JsonDocument formula = JsonDocument.Parse(
      """{"type":"formula","text":"\\frac{1}{2}"}""");
    using JsonDocument table = JsonDocument.Parse(
      """{"type":"table","table":{"schema_version":1,"row_count":1,"column_count":1,"cells":[{"row":0,"column":0,"rowspan":1,"colspan":1,"text":"t"}]}}""");

    Assert.True(StructuredResultClipboard.TryGetFormulaText(
      formula.RootElement, out string? latex));
    Assert.Equal("\\frac{1}{2}", latex);
    Assert.False(StructuredResultClipboard.TryGetFormulaText(
      table.RootElement, out _));
  }

  [Fact]
  public void TableRangeClipboardClipsMergedCellsToSelection()
  {
    using JsonDocument document = JsonDocument.Parse("""
      {"type":"table","table":{"schema_version":1,"row_count":3,"column_count":3,"cells":[
        {"row":0,"column":0,"rowspan":2,"colspan":2,"text":"合并","is_header":true},
        {"row":0,"column":2,"rowspan":1,"colspan":1,"text":"右上"},
        {"row":2,"column":0,"rowspan":1,"colspan":1,"text":"左下"},
        {"row":2,"column":2,"rowspan":1,"colspan":1,"text":"=1+1"}]}}
      """);

    // 只选合并单元格锚点（0,0）：rowspan/colspan 裁剪到 1×1，不外溢。
    Assert.True(StructuredResultClipboard.TryBuildTableRange(
      document.RootElement, 0, 0, 0, 0, out string? mergedTsv, out string? mergedHtml));
    Assert.Equal("合并\n", mergedTsv);
    Assert.Contains("<th rowspan=\"1\" colspan=\"1\">合并</th>", mergedHtml);

    // 未相交的单元格不进入负载，公式样文本仍前置单引号。
    Assert.True(StructuredResultClipboard.TryBuildTableRange(
      document.RootElement, 2, 2, 2, 2, out string? formulaTsv, out string? formulaHtml));
    Assert.Equal("'=1+1\n", formulaTsv);
    Assert.Contains("'=1+1", formulaHtml);

    // 整表（默认裁剪边界）与旧 TryBuildTable 语义等价。
    Assert.True(StructuredResultClipboard.TryBuildTable(
      document.RootElement, out string? wholeTsv, out string? wholeHtml));
    Assert.Contains("合并", wholeTsv);
    Assert.Contains("rowspan=\"2\"", wholeHtml);

    // 非法范围拒绝。
    Assert.False(StructuredResultClipboard.TryBuildTableRange(
      document.RootElement, 2, 1, 0, 1, out _, out _));
  }

  [Fact]
  public void TableClipboardBoundsMaterializedGridArea()
  {
    // 回归（PR225 review）：合法 1000×1000 稀疏表（仅 1 个单元格）会让
    // 旧实现分配两个 int[,]、一个 string[,] 并生成百万 td，宿主 UI 冻结；
    // 超限面积必须 fail fast 拒绝，而不是物化无界网格。
    using JsonDocument sparse = JsonDocument.Parse(
      """{"type":"table","table":{"schema_version":1,"row_count":1000,"column_count":1000,"cells":[{"row":0,"column":0,"rowspan":1,"colspan":1,"text":"唯一值"}]}}""");

    Assert.False(StructuredResultClipboard.TryBuildTable(
      sparse.RootElement, out string? tsv, out string? html));
    Assert.Null(tsv);
    Assert.Null(html);
    // 范围复制不得成为绕过面：覆盖整表的子范围同样拒绝。
    Assert.False(StructuredResultClipboard.TryBuildTableRange(
      sparse.RootElement, 0, 999, 0, 999, out _, out _));
    // 面积上限内的子范围仍可复制，稀疏位置保持空占位列对齐。
    Assert.True(StructuredResultClipboard.TryBuildTableRange(
      sparse.RootElement, 0, 0, 0, 9, out string? rangeTsv, out string? rangeHtml));
    Assert.Equal("唯一值\t\t\t\t\t\t\t\t\t\n", rangeTsv);
    Assert.Contains("<td rowspan=\"1\" colspan=\"1\">唯一值</td>", rangeHtml);

    // 边界：100×100=10000 格恰在上限内，整表复制保持可用。
    using JsonDocument bounded = JsonDocument.Parse(
      """{"type":"table","table":{"schema_version":1,"row_count":100,"column_count":100,"cells":[{"row":0,"column":0,"rowspan":1,"colspan":1,"text":"左上"}]}}""");
    Assert.True(StructuredResultClipboard.TryBuildTable(
      bounded.RootElement, out string? wholeTsv, out string? wholeHtml));
    Assert.Equal(100, wholeTsv!.Split('\n').Length - 1);
    Assert.Contains("左上", wholeHtml);
  }

  [Fact]
  public void LinesTextModesMatchClassicJoinSemantics()
  {
    using JsonDocument document = JsonDocument.Parse("""
      {"type":"lines","lines":[
        {"text":"第一段第一行","bbox":[10,10,200,30]},
        {"text":"第一段第二行","bbox":[10,34,200,54]},
        {"text":"第二段首行","bbox":[10,140,200,160]},
        {"text":"无框行"}]}
      """);

    Assert.True(StructuredResultClipboard.TryBuildLinesText(
      document.RootElement, StructuredResultClipboard.LineModeRaw, out string? raw));
    Assert.Equal("第一段第一行\n第一段第二行\n第二段首行\n无框行", raw);
    Assert.True(StructuredResultClipboard.TryBuildLinesText(
      document.RootElement, StructuredResultClipboard.LineModeMerged, out string? merged));
    Assert.Equal("第一段第一行第一段第二行第二段首行无框行", merged);
    // 智能分段：140-54=86 > 1.5×(54-34)=30 分段；无框行不产生边界。
    Assert.True(StructuredResultClipboard.TryBuildLinesText(
      document.RootElement, StructuredResultClipboard.LineModeSmart, out string? smart));
    Assert.Equal("第一段第一行第一段第二行\n\n第二段首行无框行", smart);

    using JsonDocument invalid = JsonDocument.Parse("""{"type":"lines","lines":[]}""");
    Assert.False(StructuredResultClipboard.TryBuildLinesText(
      invalid.RootElement, StructuredResultClipboard.LineModeRaw, out _));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task MatchingLinesCopyRechecksResourceAfterClipboardBusy(bool undo)
  {
    var ct = TestContext.Current.CancellationToken;
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int attempts = 0;
    DataPackage? written = null;
    var clipboard = new WindowsStructuredClipboardPlatform
    {
      WritePackage = package =>
      {
        if (++attempts == 1) throw new COMException("Clipboard busy");
        written = package;
      },
      WaitForRetryAsync = (_, token) =>
      {
        waiting.TrySetResult();
        return resume.Task.WaitAsync(token);
      },
    };
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient(), clipboard: clipboard);
    var handler = fixture.Handler;
    var edit = await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
      fixture.Completed.StructuredResult!.Url, 0, "第一段行一", "已校正 ９"), ct);
    string updated = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States)).StructuredResult!.Url;
    var pending = handler.ExecuteAsync(new CopyMatchingRecognitionLinesCommand(updated, (int[])[0]), ct);
    try
    {
      await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      if (undo)
        Assert.Null((await handler.ExecuteAsync(
          new UpdateRecognitionLineCommand(updated, 0, "已校正 ９", "第一段行一"), ct)).Error);
    }
    finally { resume.TrySetResult(); }
    var outcome = await pending;
    if (undo)
    {
      Assert.Null(written);
      Assert.Equal(1, attempts);
      Assert.NotNull(outcome.Error);
    }
    else
    {
      Assert.Null(outcome.Error);
      Assert.Equal(2, attempts);
      Assert.NotNull(written);
      Assert.Equal("已校正 ９", await written.GetView().GetTextAsync().AsTask(ct));
    }
  }

  [Fact]
  public async Task MatchingLinesCopyPreservesSourceTextAndRejectsStaleSelections()
  {
    const string match = "订单  [AB.０７]";
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient
    {
      Blocks = Enumerable.Range(0, 145).Select(i => JsonSerializer.SerializeToElement(new
      {
        text = i is 5 or 70 or 139 ? match : "备注",
        order = i,
      })).ToArray(),
    });
    string uri = fixture.Completed.StructuredResult!.Url;
    var clipboard = fixture.Clipboard;
    ValueTask<WorkbenchCommandOutcome> Copy(string url, params int[] lineIndexes)
    {
      Guid session = Guid.NewGuid();
      string json = JsonSerializer.Serialize(new
      {
        version = 2, kind = "request", id = Guid.NewGuid(), type = "app.command",
        payload = new
        {
          sessionId = session,
          command = new { scope = "recognition", action = "copyMatchingLines", arguments = new { resourceUri = url, lineIndexes } },
        },
      });
      return fixture.Handler.ExecuteAsync(WorkbenchBridgeCodec.ParseCommand(json, session).Command, ct);
    }

    Assert.Null((await Copy(uri, 5, 70, 139)).Error);
    Assert.Equal($"{match}\n{match}\n{match}", clipboard.Text);
    var edit = await fixture.Handler.ExecuteAsync(
      new UpdateRecognitionLineCommand(uri, 70, match, "校对  ０９"), ct);
    Assert.Null(edit.Error);
    string updated = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States)).StructuredResult!.Url;
    Assert.NotNull((await Copy(uri, 5, 70, 139)).Error);
    Assert.NotNull((await Copy(updated, 5, 145)).Error);
    Assert.Equal(1, clipboard.TextWrites);
    Assert.Equal($"{match}\n{match}\n{match}", clipboard.Text);
    Assert.Null((await Copy(updated, 5, 70)).Error);
    Assert.Equal($"{match}\n校对  ０９", clipboard.Text);
    Assert.Equal(2, clipboard.TextWrites);
  }

  [Fact]
  public async Task LinesResultSupportsModeCopyInlineEditAndStaleRejection()
  {
    string resourceRoot = Path.Combine(
      Path.GetTempPath(), $"vibeocr-lines-result-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      var client = new PlainLinesInferenceClient();
      var inputs = new FixedRecognitionInputs();
      var recognition = new RecognitionViewModel(client, inputs) { TaskEngine = "windows" };
      var clipboard = new RecordingLinesClipboard();
      var settings = new SettingsViewModel(client);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      var clock = new CallbackTimeProvider();
      using var broker = new WorkbenchResourceBroker(resourceRoot, clock);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = new DesktopWorkbenchCommandHandler(
        () => recognition,
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        () => settings,
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        new DiagnosticsViewModel("test", new PrerequisiteReport([])),
        broker,
        resourceRoot,
        static () => 0,
        annotationStore,
        structuredClipboard: clipboard,
        inferenceAttached: () => true);

      WorkbenchResourceReference structured;
      var published = new TaskCompletionSource<RecognitionWorkbenchState>(
        TaskCreationOptions.RunContinuationsAsynchronously);
      handler.StateChanged += state =>
      {
        if (state is RecognitionWorkbenchState recognitionState &&
          !recognitionState.IsBusy)
        {
          published.TrySetResult(recognitionState);
        }
      };
      await handler.ExecuteAsync(
        new SelectRecognitionImageCommand(),
        TestContext.Current.CancellationToken);
      RecognitionWorkbenchState completed = await published.Task.WaitAsync(
        TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      Assert.True(completed.StructuredResult is not null, $"{completed.StatusCode}: {recognition.Status}");
      structured = completed.StructuredResult!;
      Assert.NotNull(completed.ResultImage);
      await using (WorkbenchResourceResponse image = await broker.OpenAsync(new Uri(completed.ResultImage!.Url), TestContext.Current.CancellationToken))
      {
        using var bytes = new MemoryStream();
        await image.Content.CopyToAsync(bytes, TestContext.Current.CancellationToken);
        // ResultImage 统一重编码为无方向 PNG：按解码像素与输入一致断言。
        (byte[] pixels, uint width, uint height) = await DecodePngPixelsAsync(bytes.ToArray());
        (byte[] inputPixels, uint inputWidth, uint inputHeight) = await DecodePngPixelsAsync(RecognitionPng);
        Assert.Equal(inputWidth, width);
        Assert.Equal(inputHeight, height);
        Assert.Equal(inputPixels, pixels);
      }

      // 模式复制：宿主从权威资源预计算 modes 取文本（merged = 无分隔拼接）。
      WorkbenchCommandOutcome smartCopy = await handler.ExecuteAsync(
        new CopyRecognitionLinesCommand(structured.Url, "merged"),
        TestContext.Current.CancellationToken);
      Assert.Null(smartCopy.Error);
      Assert.Equal("第一段行一第二段行二", clipboard.Text);

      // 行内联编辑：成功后重发布新结构化资源，raw 复制反映编辑后权威文本。
      WorkbenchCommandOutcome edit = await handler.ExecuteAsync(
        new UpdateRecognitionLineCommand(structured.Url, 0, "第一段行一", "编辑后的行"),
        TestContext.Current.CancellationToken);
      Assert.Null(edit.Error);
      RecognitionWorkbenchState editedState = Assert.IsType<RecognitionWorkbenchState>(
        Assert.Single(edit.States));
      Assert.NotNull(editedState.StructuredResult);
      Assert.NotEqual(structured.Url, editedState.StructuredResult!.Url);
      WorkbenchCommandOutcome rawCopy = await handler.ExecuteAsync(
        new CopyRecognitionLinesCommand(editedState.StructuredResult.Url, "raw"),
        TestContext.Current.CancellationToken);
      Assert.Null(rawCopy.Error);
      Assert.Equal("编辑后的行\n第二段行二", clipboard.Text);

      string sessionDirectory = Path.Combine(resourceRoot, "session");
      string parkedDirectory = Path.Combine(resourceRoot, "parked-session");
      Directory.Move(sessionDirectory, parkedDirectory);
      File.WriteAllText(sessionDirectory, "force publication failure");
      try
      {
        WorkbenchCommandOutcome failedEdit = await handler.ExecuteAsync(
          new UpdateRecognitionLineCommand(editedState.StructuredResult.Url, 0, "编辑后的行", "不可提交"),
          TestContext.Current.CancellationToken);
        Assert.NotNull(failedEdit.Error);
        Assert.Equal("编辑后的行\n第二段行二", recognition.ResultText);
      }
      finally
      {
        File.Delete(sessionDirectory);
        Directory.Move(parkedDirectory, sessionDirectory);
      }

      // 过期拒绝：旧资源 URL 在编辑后即失效（fail closed）。
      WorkbenchCommandOutcome stale = await handler.ExecuteAsync(
        new CopyRecognitionLinesCommand(structured.Url, "raw"),
        TestContext.Current.CancellationToken);
      Assert.NotNull(stale.Error);
      // 文本漂移拒绝：期望旧行不一致时不改写权威数据。
      WorkbenchCommandOutcome drift = await handler.ExecuteAsync(
        new UpdateRecognitionLineCommand(
          editedState.StructuredResult.Url, 0, "不匹配的旧文本", "新文本"),
        TestContext.Current.CancellationToken);
      Assert.NotNull(drift.Error);
      int resourcesAfterCancel = -1;
      clock.Callback = () =>
      {
        handler.ExecuteAsync(new CancelRecognitionCommand(), TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        resourcesAfterCancel = broker.ActiveResourceCount;
      };
      WorkbenchCommandOutcome lateEdit = await handler.ExecuteAsync(
        new UpdateRecognitionLineCommand(editedState.StructuredResult.Url, 0, "编辑后的行", "迟到内容"),
        TestContext.Current.CancellationToken);
      Assert.NotNull(lateEdit.Error);
      Assert.Null(recognition.Result);
      Assert.Null(recognition.ResultInput);
      Assert.Equal(resourcesAfterCancel, broker.ActiveResourceCount);
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Fact]
  public async Task CapturedRecognitionBindsSubmittedImageWithoutReplacingEditorBaseline()
  {
    var inputs = new FixedRecognitionInputs();
    var viewModel = new RecognitionViewModel(new PlainLinesInferenceClient(), inputs);
    await viewModel.OpenImageForEditAsync(TestContext.Current.CancellationToken);
    RecognitionInput baseline = viewModel.CurrentInput!;
    var revised = new RecognitionInput([9, 8, 7], "image/png", "revised.png", "capture");
    await viewModel.RecognizeCapturedInputAsync(revised, TestContext.Current.CancellationToken);
    Assert.Same(baseline, viewModel.CurrentInput);
    Assert.Same(revised, viewModel.ResultInput);
    viewModel.InvalidateResult();
    Assert.Null(viewModel.ResultInput);
  }

  [Fact]
  public async Task PreparedLineEditPreservesSourceIndexesAndOnlyCommitsCurrentResult()
  {
    using JsonDocument raw = JsonDocument.Parse("""
      [null,{"text":42},{"text":"  "},{"text":"重复","bbox":["x",0,20,30]},
      {"text":"重复","score":"unknown"},{"text":"末行\n第二行"}]
      """);
    var viewModel = new RecognitionViewModel(new PlainLinesInferenceClient
    {
      Blocks = [.. raw.RootElement.EnumerateArray().Select(block => block.Clone())],
    }, new FixedRecognitionInputs());
    await viewModel.RecognizeFileAsync(TestContext.Current.CancellationToken);
    RecognizeResponse original = viewModel.Result!;
    Assert.True(viewModel.TryPrepareLineEdit(1, "重复", "校对", out RecognizeResponse? prepared, out _));
    Assert.Same(original, viewModel.Result);
    Assert.Equal(6, prepared!.RawBlocks!.Length);
    Assert.Equal("重复", prepared.RawBlocks[3].GetProperty("text").GetString());
    Assert.Equal("校对", prepared.RawBlocks[4].GetProperty("text").GetString());
    Assert.Equal("  \n重复\n校对\n末行\n第二行", prepared.MarkdownText);
    System.Text.Json.Nodes.JsonObject block = RecognitionLinesBlock.BuildBlock(prepared.RawBlocks!, prepared.Text)!;
    using JsonDocument projected = JsonDocument.Parse(block.ToJsonString());
    Assert.True(projected.RootElement.GetProperty("lines")[1].GetProperty("is_manually_edited").GetBoolean());
    Assert.False(projected.RootElement.GetProperty("lines")[0].TryGetProperty("bbox", out _));
    Assert.True(viewModel.TryCommitResultEdit(original, prepared));
    Assert.False(viewModel.TryCommitResultEdit(original, prepared));
  }

  [Theory]
  [InlineData(50, "甲乙")]
  [InlineData(51, "甲\n\n乙")]
  public void SmartParagraphBoundaryUsesStrictGapAndKeepsRawText(int secondTop, string expected)
  {
    JsonElement[] blocks = [
      JsonSerializer.SerializeToElement(new { text = "甲", bbox = new[] { 0, 0, 20, 20 } }),
      JsonSerializer.SerializeToElement(new { text = "乙", bbox = new[] { 0, secondTop, 20, secondTop + 20 } }),
    ];
    var projected = RecognitionLinesBlock.BuildBlock(blocks, "原始\n文本")!;
    Assert.Equal("原始\n文本", projected["modes"]!["raw"]!.GetValue<string>());
    Assert.Equal(expected, projected["modes"]!["smart"]!.GetValue<string>());
    Assert.Equal("甲", blocks[0].GetProperty("text").GetString());
  }

  [Fact]
  public async Task LinesProjectionSortsByEngineOrderAndDuplicateEditsHitRightSource()
  {
    // Classic _sort_indexed：任一 order!=-1 即按 (order,bbox) 升序，
    // 上游乱序时投影重排；编辑按行序命中源块，重复文本不错位。
    JsonElement[] blocks =
    [
      JsonSerializer.SerializeToElement(new { text = "重复", order = 2, score = 0.2, bbox = new[] { 0, 40, 100, 60 } }),
      JsonSerializer.SerializeToElement(new { text = "重复", order = 0, score = 0.9, bbox = new[] { 0, 0, 100, 20 } }),
      JsonSerializer.SerializeToElement(new { text = "重复", order = 1, score = 0.5, bbox = new[] { 0, 20, 100, 40 } }),
    ];
    var projected = RecognitionLinesBlock.BuildBlock(blocks, "原始\n三行")!;
    Assert.Equal(0.9, projected["lines"]![0]!["score"]!.GetValue<double>());
    Assert.Equal(0.5, projected["lines"]![1]!["score"]!.GetValue<double>());
    Assert.Equal(0.2, projected["lines"]![2]!["score"]!.GetValue<double>());
    // raw 原文保留上游 raw_text，不随行序重排。
    Assert.Equal("原始\n三行", projected["modes"]!["raw"]!.GetValue<string>());

    var viewModel = new RecognitionViewModel(new PlainLinesInferenceClient
    {
      Blocks = [.. blocks.Select(block => block.Clone())],
    }, new FixedRecognitionInputs());
    await viewModel.RecognizeFileAsync(TestContext.Current.CancellationToken);
    Assert.True(viewModel.TryPrepareLineEdit(0, "重复", "修订甲", out RecognizeResponse? first, out _));
    Assert.Equal("修订甲", first!.RawBlocks![1].GetProperty("text").GetString());
    Assert.True(first.RawBlocks[1].GetProperty("is_manually_edited").GetBoolean());
    Assert.Equal("重复", first.RawBlocks[0].GetProperty("text").GetString());
    Assert.Equal("重复", first.RawBlocks[2].GetProperty("text").GetString());
    Assert.True(viewModel.TryPrepareLineEdit(1, "重复", "修订乙", out RecognizeResponse? second, out _));
    Assert.Equal("修订乙", second!.RawBlocks![2].GetProperty("text").GetString());
    // raw 与 raw_blocks 保留上游数组顺序（不随行序重排）。
    Assert.Equal("重复\n修订甲\n重复", first.Text);
  }

  [Fact]
  public void LinesProjectionWithoutOrderSortsByBboxYThenXAndKeepsNoBboxLastStable()
  {
    // Classic：全无有效 order 时按 bbox (y1,x1) 升序（同 y 再按 x），
    // 无 bbox 排最后且保持源数组相对顺序。
    JsonElement[] blocks =
    [
      JsonSerializer.SerializeToElement(new { text = "底部", bbox = new[] { 0, 200, 100, 220 } }),
      JsonSerializer.SerializeToElement(new { text = "右上", bbox = new[] { 50, 10, 150, 30 } }),
      JsonSerializer.SerializeToElement(new { text = "左上", bbox = new[] { 0, 10, 100, 30 } }),
      JsonSerializer.SerializeToElement(new { text = "无框甲" }),
      JsonSerializer.SerializeToElement(new { text = "无框乙" }),
    ];
    var projected = RecognitionLinesBlock.BuildBlock(blocks, "原始")!;
    Assert.Equal(
      ["左上", "右上", "底部", "无框甲", "无框乙"],
      projected["lines"]!.AsArray().Select(line => line!["text"]!.GetValue<string>()).ToArray());
    Assert.Equal(50, projected["lines"]![1]!["bbox"]![0]!.GetValue<double>());
  }

  [Fact]
  public void LinesProjectionTreatsInvalidOrderOrBboxAsClassicDefaults()
  {
    // 无效 order（非整数）按 Classic 缺省 -1 参与 (order,bbox) 序（先于
    // 0）；退化 bbox（零宽）视为无 bbox 排最后，且不进投影行。
    JsonElement[] blocks =
    [
      JsonSerializer.SerializeToElement(new { text = "序零", order = 0, bbox = new[] { 0, 100, 100, 120 } }),
      JsonSerializer.SerializeToElement(new { text = "缺序低位", bbox = new[] { 0, 200, 100, 220 } }),
      JsonSerializer.SerializeToElement(new { text = "坏序高位", order = "x", bbox = new[] { 0, 50, 100, 70 } }),
      JsonSerializer.SerializeToElement(new { text = "退化框", order = 1, bbox = new[] { 0, 0, 0, 10 } }),
    ];
    var projected = RecognitionLinesBlock.BuildBlock(blocks, "原始")!;
    Assert.Equal(
      ["坏序高位", "缺序低位", "序零", "退化框"],
      projected["lines"]!.AsArray().Select(line => line!["text"]!.GetValue<string>()).ToArray());
    Assert.False(projected["lines"]![0]!.AsObject().ContainsKey("order"));
    Assert.False(projected["lines"]![3]!.AsObject().ContainsKey("bbox"));
  }

  [Fact]
  public void LinesProjectionKeepsStableOrderAndIgnoresEmptyOrDegenerateGeometry()
  {
    using JsonDocument blocks = JsonDocument.Parse("""
      [{"text":""},{"text":"先\n内行"},{"text":"后","bbox":[0,0,0,10]},
      {"text":"末","bbox":[0,0,20,20],"score":0.3}]
      """);
    var projected = RecognitionLinesBlock.BuildBlock([.. blocks.RootElement.EnumerateArray()], "原始")!;
    // Classic 契约：全无 order 时按 bbox (y1,x1) 升序；空文本剔除，退化
    // bbox 视为无框、排在有效 bbox 之后并保持源序稳定。
    Assert.Equal(
      ["末", "先\n内行", "后"],
      projected["lines"]!.AsArray().Select(line => line!["text"]!.GetValue<string>()).ToArray());
    Assert.True(projected["lines"]![0]!.AsObject().ContainsKey("bbox"));
    Assert.False(projected["lines"]![1]!.AsObject().ContainsKey("bbox"));
    Assert.Equal("末先\n内行后", projected["modes"]!["smart"]!.GetValue<string>());
    Assert.Equal(3, projected["lines"]!.AsArray().Count);
  }

  [Fact]
  public void TableSelectionIncludesExternalMergeIntersectionAndSparseEmptyCell()
  {
    using JsonDocument table = JsonDocument.Parse("""
      {"type":"table","table":{"schema_version":1,
      "row_count":2,"column_count":3,"cells":[{"row":0,"column":0,"rowspan":2,"colspan":2,
      "text":"合并","is_header":true}]}}
      """);
    Assert.True(StructuredResultClipboard.TryBuildTableRange(table.RootElement, 1, 1, 1, 2,
      out string? text, out string? html));
    Assert.Equal("合并\t\n", text);
    Assert.Equal("<table><tr><th rowspan=\"1\" colspan=\"1\">合并</th><td rowspan=\"1\" colspan=\"1\"></td></tr></table>", html);
  }

  [Fact]
  public async Task LineEditPreservesBlankBlockSkeletonAndEmbeddedNewlines()
  {
    using JsonDocument blocks = JsonDocument.Parse("""
      [{"text":""},{"text":"重复"},{"text":" \t "},{"text":"重复\n续行"},{"text":""}]
      """);
    var viewModel = new RecognitionViewModel(new PlainLinesInferenceClient
    {
      Blocks = [.. blocks.RootElement.EnumerateArray().Select(block => block.Clone())],
    }, new FixedRecognitionInputs());
    await viewModel.RecognizeFileAsync(TestContext.Current.CancellationToken);
    RecognizeResponse original = viewModel.Result!;
    Assert.True(viewModel.TryPrepareLineEdit(1, "重复\n续行", "修订\n续行", out RecognizeResponse? prepared, out _));
    Assert.Equal("\n重复\n \t \n修订\n续行\n", prepared!.RawText);
    Assert.Equal(prepared.RawText, prepared.MarkdownText);
    Assert.Equal("", prepared.RawBlocks![0].GetProperty("text").GetString());
    Assert.Equal(" \t ", prepared.RawBlocks[2].GetProperty("text").GetString());
    Assert.Equal("重复", prepared.RawBlocks[1].GetProperty("text").GetString());
    Assert.Same(original, viewModel.Result);
  }

  [Fact]
  public async Task HandlerCopiesSelectedCellsAndRejectsExpiredResultWithoutWritingAgain()
  {
    using JsonDocument content = JsonDocument.Parse("""
      [null,{"type":"table","table":{"schema_version":1,"row_count":2,"column_count":3,
      "cells":[{"row":0,"column":0,"rowspan":2,"colspan":2,"text":"合并","is_header":true}]}}]
      """);
    await using ResultHandlerFixture fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient
    {
      ContentBlocks = [.. content.RootElement.EnumerateArray().Select(block => block.Clone())],
    });
    string uri = fixture.Completed.StructuredResult!.Url;
    WorkbenchCommandOutcome copied = await fixture.Handler.ExecuteAsync(
      new CopyStructuredCellsCommand(uri, 1, 1, 1, 1, 2), TestContext.Current.CancellationToken);
    Assert.Null(copied.Error);
    Assert.Equal("合并\t\n", fixture.Clipboard.Tsv);
    Assert.Contains("<th rowspan=\"1\" colspan=\"1\">合并</th>", fixture.Clipboard.Html);
    Assert.Contains("<td rowspan=\"1\" colspan=\"1\"></td>", fixture.Clipboard.Html);
    string? before = fixture.Clipboard.Html;
    await fixture.Handler.ExecuteAsync(new CancelRecognitionCommand(), TestContext.Current.CancellationToken);
    WorkbenchCommandOutcome stale = await fixture.Handler.ExecuteAsync(
      new CopyStructuredCellsCommand(uri, 1, 1, 1, 1, 2), TestContext.Current.CancellationToken);
    Assert.NotNull(stale.Error);
    Assert.Equal(before, fixture.Clipboard.Html);
  }

  private static PlainLinesInferenceClient NumericTableClient(bool enabled, bool table)
  {
    using var content = JsonDocument.Parse("""
      {"type":"table","table":{"schema_version":1,"row_count":1,"column_count":1,
      "cells":[{"row":0,"column":0,"rowspan":1,"colspan":1,"text":"36"}]}}
      """);
    return new PlainLinesInferenceClient
    {
      NumericExport = enabled,
      ContentBlocks = table ? [content.RootElement.Clone()] : [],
    };
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task NumericExportChecksResourceExpiryBeforeAndAfterPickingPath(bool expireInPicker)
  {
    var client = NumericTableClient(enabled: true, table: true);
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    var ct = TestContext.Current.CancellationToken;
    string uri = fixture.Completed.StructuredResult!.Url;
    Assert.True(fixture.Completed.CanExportNumericTables);
    if (!expireInPicker) fixture.Clock.Elapsed = TimeSpan.FromHours(2);
    bool picked = false;
    fixture.PickingPath = () =>
    {
      picked = true;
      fixture.Clock.Elapsed = TimeSpan.FromHours(2);
    };
    var outcome = await fixture.Handler.ExecuteAsync(
      new ExportRecognitionResultCommand("xlsx_numeric", ResourceUri: uri), ct);
    await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => fixture.OpenAsync(uri, ct).AsTask());
    Assert.NotNull(outcome.Error);
    Assert.Equal(expireInPicker, picked);
    Assert.Null(client.ExportRequest);
  }

  [Theory]
  [InlineData(false, true)]
  [InlineData(true, false)]
  public async Task NumericExportRequiresBothATableAndRuntimeSupport(bool enabled, bool table)
  {
    var client = NumericTableClient(enabled, table);
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    Assert.False(fixture.Completed.CanExportNumericTables);
    var numeric = new ExportRecognitionResultCommand(
      "xlsx_numeric", ResourceUri: fixture.Completed.StructuredResult!.Url);
    Assert.NotNull((await fixture.Handler.ExecuteAsync(numeric, TestContext.Current.CancellationToken)).Error);
    Assert.Null(client.ExportRequest);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task TableEditCommitsOnlyCurrentAnchorsAndRebindsCopyAndExport(bool supported)
  {
    JsonElement prose = JsonSerializer.SerializeToElement(new { type = "text", text = "旧" });
    static JsonElement Table(string value) => JsonSerializer.SerializeToElement(new
    {
      type = "table", text = value, block_id = "T",
      table = new { schema_version = 1, row_count = 2, column_count = 1,
        cells = new[] { new { row = 0, column = 0, rowspan = 2, colspan = 1, is_header = true, text = value } } },
    });
    var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseImage = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var client = new PlainLinesInferenceClient
    {
      ReadFigure = token =>
      {
        reading.TrySetResult();
        return releaseImage.Task.WaitAsync(token);
      },
      NumericExport = true,
      ContentBlocks = [prose, Table("旧"), JsonSerializer.SerializeToElement(new {
        type = "image", image = new { job_id = "job-lines", item_id = "it-0", asset_id = "figure" },
      })],
      Blocks = [JsonSerializer.SerializeToElement(new { text = "旧", content_index = 1, score = 0.75 })],
      TableEditor = supported ? request =>
      {
        Assert.Equal(1, request.BlockIndex);
        Assert.Equal("旧", request.ExpectedOldText);
        Assert.Equal("新", request.NewText);
        return new Wire.TableCellEditResponse
        {
          Block = Table("新").Deserialize<Dictionary<string, JsonElement>>()!, TextBlockIndex = 0,
          RawText = "旧\n新", MarkdownText = "旧\n\n| 新 |", HtmlText = "<p>旧</p><table>新</table>",
        };
      } : null,
    };
    await using ResultHandlerFixture fixture = await ResultHandlerFixture.CreateAsync(client);
    var ct = TestContext.Current.CancellationToken;
    string uri = fixture.Completed.StructuredResult!.Url;
    Assert.Equal(supported, fixture.Completed.CanEditTableCells);
    Assert.False(fixture.Completed.CanEditTableRanges);
    string imageUri = await fixture.GetPublishedImageUriAsync(uri, 2, ct);
    Assert.Equal(0, client.FigureReads);
    using var firstDocument = CancellationTokenSource.CreateLinkedTokenSource(ct);
    Task<WorkbenchResourceResponse>? pending = null;
    if (supported)
    {
      pending = fixture.OpenAsync(imageUri, firstDocument.Token).AsTask();
      await reading.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }
    WorkbenchCommandOutcome covered = await fixture.Handler.ExecuteAsync(
      new UpdateRecognitionTableCellCommand(uri, 1, 1, 0, "旧", "新"), ct);
    WorkbenchCommandOutcome drift = await fixture.Handler.ExecuteAsync(
      new UpdateRecognitionTableCellCommand(uri, 1, 0, 0, "错", "新"), ct);
    Assert.NotNull(covered.Error);
    Assert.NotNull(drift.Error);
    var command = new UpdateRecognitionTableCellCommand(uri, 1, 0, 0, "旧", "新");
    WorkbenchCommandOutcome edited = await fixture.Handler.ExecuteAsync(command, ct);
    if (!supported)
    {
      Assert.NotNull(edited.Error);
      return;
    }
    Assert.Null(edited.Error);
    var state = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edited.States));
    Assert.NotEqual(uri, state.StructuredResult!.Url);
    Assert.Equal(imageUri, await fixture.GetPublishedImageUriAsync(state.StructuredResult.Url, 2, ct));
    Assert.False(pending!.IsCompleted);
    await firstDocument.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    releaseImage.SetResult(RecognitionPng);
    await using (WorkbenchResourceResponse image = await fixture.OpenAsync(imageUri, ct))
    {
      using var bytes = new MemoryStream();
      await image.Content.CopyToAsync(bytes, ct);
      Assert.Equal(RecognitionPng, bytes.ToArray());
    }
    Assert.Equal(1, client.FigureReads);
    Assert.NotNull((await fixture.Handler.ExecuteAsync(command, ct)).Error);
    Assert.Null((await fixture.Handler.ExecuteAsync(
      new CopyStructuredCellsCommand(state.StructuredResult.Url, 1, 0, 1, 0, 0), ct)).Error);
    Assert.Equal("新\n\n", fixture.Clipboard.Tsv);
    Assert.Contains("rowspan=\"2\"", fixture.Clipboard.Html);
    Assert.Null((await fixture.Handler.ExecuteAsync(new ExportRecognitionResultCommand("xlsx"), ct)).Error);
    ExportRequest original = Assert.IsType<ExportRequest>(client.ExportRequest);
    AssertCorrectedExport(original, "xlsx");
    Assert.True(state.CanExportNumericTables);
    var numeric = new ExportRecognitionResultCommand("xlsx_numeric", ResourceUri: uri);
    Assert.NotNull((await fixture.Handler.ExecuteAsync(numeric, ct)).Error);
    Assert.Same(original, client.ExportRequest);
    Assert.Null((await fixture.Handler.ExecuteAsync(numeric with { ResourceUri = state.StructuredResult.Url }, ct)).Error);
    AssertCorrectedExport(Assert.IsType<ExportRequest>(client.ExportRequest), "xlsx_numeric");
    Assert.Equal(0.75, fixture.ViewModel.Result!.RawBlocks![0].GetProperty("score").GetDouble());
    Assert.Equal("新", fixture.ViewModel.Result.RawBlocks[0].GetProperty("text").GetString());
    await fixture.Handler.ExecuteAsync(new CancelRecognitionCommand(), ct);
    await Assert.ThrowsAsync<WorkbenchResourceAccessException>(async () => await fixture.OpenAsync(imageUri, ct));

    static void AssertCorrectedExport(ExportRequest request, string format)
    {
      Assert.Equal(format, request.Format);
      Assert.Equal("旧\n新", request.RawText);
      Assert.Equal("旧\n\n| 新 |", request.MarkdownText);
      Assert.Equal("新", request.ContentBlocks![1].GetProperty("text").GetString());
      Assert.Equal("旧", request.ContentBlocks[0].GetProperty("text").GetString());
    }
  }

  [Fact]
  public async Task RangePasteChecksEveryAnchorBeforeOneCommitAndInvalidatesPreviousUri()
  {
    static JsonElement Table(string a, string b) => JsonSerializer.SerializeToElement(new
    {
      type = "table", text = a + "\t" + b,
      table = new { schema_version = 1, row_count = 1, column_count = 4,
        cells = new[] {
          new { row = 0, column = 0, rowspan = 1, colspan = 2, text = a },
          new { row = 0, column = 3, rowspan = 1, colspan = 1, text = b },
        } },
    });
    int calls = 0;
    var client = new PlainLinesInferenceClient
    {
      ContentBlocks = [Table("甲", "乙")], Blocks = [],
      TableRangeEditor = request =>
      {
        calls++;
        Assert.Equal(new[] { "甲", "乙" }, request.Edits.Select(edit => edit.ExpectedOldText));
        Assert.Equal(new[] { "改", "" }, request.Edits.Select(edit => edit.NewText));
        return new Wire.TableCellEditResponse
        {
          Block = Table("改", "").Deserialize<Dictionary<string, JsonElement>>()!, TextBlockIndex = null,
          RawText = "改\t", MarkdownText = "改", HtmlText = "<table></table>",
        };
      },
    };
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    var ct = TestContext.Current.CancellationToken;
    string uri = fixture.Completed.StructuredResult!.Url;
    Assert.True(fixture.Completed.CanEditTableRanges);
    Assert.False(fixture.Completed.CanEditTableCells);
    var a = new Wire.TableCellChange { Row = 0, Column = 0, ExpectedOldText = "甲", NewText = "改" };
    var b = new Wire.TableCellChange { Row = 0, Column = 3, ExpectedOldText = "乙", NewText = "" };
    foreach (var invalid in new[] { b with { ExpectedOldText = "错" }, a, b with { Column = 2 }, b with { Column = 1 } })
    {
      var rejected = await fixture.Handler.ExecuteAsync(new UpdateRecognitionTableCellsCommand(uri, 0, new[] { a, invalid }), ct);
      Assert.NotNull(rejected.Error);
      Assert.Equal("甲\t乙", fixture.ViewModel.Result!.ContentBlocks![0].GetProperty("text").GetString());
      Assert.Equal(0, calls);
    }
    var paste = new UpdateRecognitionTableCellsCommand(uri, 0, new[] { a, b });
    var outcome = await fixture.Handler.ExecuteAsync(paste, ct);
    Assert.Null(outcome.Error);
    var state = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(outcome.States));
    Assert.NotEqual(uri, state.StructuredResult!.Url);
    Assert.NotNull((await fixture.Handler.ExecuteAsync(paste, ct)).Error);
    Assert.Equal(1, calls);
    Assert.Null((await fixture.Handler.ExecuteAsync(new CopyStructuredCellsCommand(state.StructuredResult.Url, 0, 0, 0, 0, 3), ct)).Error);
    Assert.Equal("改\t\t\t\n", fixture.Clipboard.Tsv);
    Assert.Null((await fixture.Handler.ExecuteAsync(new ExportRecognitionResultCommand("xlsx"), ct)).Error);
    Assert.Equal("改\t", client.ExportRequest!.RawText);
  }

  [Theory]
  [InlineData("merged", "docx", "第一段行一第二段行二")]
  [InlineData("smart", "xlsx", "第一段行一第二段行二")]
  [InlineData("line", "markdown", "第一段行一\n第二段行二")]
  [InlineData("raw", "text", "第一段行一\n第二段行二")]
  public async Task HandlerExportsSelectedTextModeThroughInference(string mode, string format, string expected)
  {
    await using ResultHandlerFixture fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    WorkbenchCommandOutcome exported = await fixture.Handler.ExecuteAsync(
      new ExportRecognitionResultCommand(format, mode), TestContext.Current.CancellationToken);
    Assert.Null(exported.Error);
    ExportRequest request = Assert.IsType<ExportRequest>(fixture.Client.ExportRequest);
    Assert.Equal(expected, request.RawText);
    Assert.Equal(expected, request.MarkdownText);
    Assert.Empty(request.ContentBlocks!);
    Assert.Equal(format == "text" ? "txt" : format, request.Format);
    Assert.Equal("recognition.exported", Assert.IsType<RecognitionWorkbenchState>(Assert.Single(exported.States)).StatusCode);
  }

  [Fact]
  public async Task HandlerPickerCancellationKeepsResultAndReportsExportCancelled()
  {
    await using ResultHandlerFixture fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient(), cancelPicker: true);
    WorkbenchCommandOutcome cancelled = await fixture.Handler.ExecuteAsync(
      new ExportRecognitionResultCommand("docx", "merged"), TestContext.Current.CancellationToken);
    Assert.Null(cancelled.Error);
    RecognitionWorkbenchState state = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(cancelled.States));
    Assert.Equal("recognition.exportCancelled", state.StatusCode);
    Assert.Equal(fixture.Completed.Result, state.Result);
    Assert.Equal(fixture.Completed.StructuredResult, state.StructuredResult);
    Assert.Null(fixture.Client.ExportRequest);
    Assert.True(fixture.ViewModel.HasResult);
  }

  [Theory]
  [InlineData("picker", "recognition.cancelled")]
  [InlineData("clipboard", "recognition.failed")]
  [InlineData("drop", "recognition.failed")]
  [InlineData("unavailable", "recognition.failed")]
  [InlineData("cancelBeforeRead", "recognition.cancelled")]
  [InlineData("cancelLate", "recognition.cancelled")]
  [InlineData("cancelError", "recognition.cancelled")]
  public async Task AbandonedInputKeepsTheEditableResultWhileWaitingAndAfterwards(string source, string status)
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    var handler = fixture.Handler;
    var edit = await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
      fixture.Completed.StructuredResult!.Url, 0, "第一段行一", "金额 1120.30"), ct);
    var edited = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
    Assert.NotNull(edited.ResultEditOrigin);
    var read = new TaskCompletionSource<RecognitionInput?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.Read = () => read.Task;
    var complete = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var demand = CancellationTokenSource.CreateLinkedTokenSource(ct);
    RecognitionWorkbenchState? first = null;
    handler.StateChanged += state =>
    {
      if (state is not RecognitionWorkbenchState current) return;
      first ??= current;
      if (current.IsBusy && source == "cancelBeforeRead") demand.Cancel();
      if (!current.IsBusy) complete.TrySetResult(current);
    };
    WorkbenchCommand open = source switch
    {
      "clipboard" => new ReadRecognitionClipboardCommand(),
      "drop" => new RecognizeDroppedFileCommand("unreadable.png"),
      _ => new SelectRecognitionImageCommand(),
    };
    Assert.Null((await handler.ExecuteAsync(open, demand.Token)).Error);
    if (source is "cancelLate" or "cancelError")
    {
      Assert.Null((await handler.ExecuteAsync(new CancelRecognitionCommand(), ct)).Error);
      if (source == "cancelError") read.SetException(new InvalidDataException());
      else read.SetResult(new RecognitionInput(RecognitionPng, "image/png", "late.png", "file"));
    }
    else if (source is "picker" or "cancelBeforeRead") read.SetResult(null);
    else if (source == "unavailable") read.SetException(new InvalidOperationException("Picker unavailable."));
    else read.SetException(new InvalidDataException("No readable image."));
    var settled = await complete.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Equal(status, settled.StatusCode);
    Assert.NotNull(first);
    Assert.True(first.IsBusy);
    foreach (var state in new[] { settled, first })
    {
      Assert.Equal(edited.Input, state.Input);
      Assert.Equal(edited.ScreenshotSession?.SessionId, state.ScreenshotSession?.SessionId);
      Assert.Equal(edited.Result, state.Result);
      Assert.Equal(edited.ResultImage, state.ResultImage);
      Assert.Equal(edited.StructuredResult, state.StructuredResult);
      Assert.Equal(edited.ResultEditOrigin, state.ResultEditOrigin);
    }
    Assert.Equal("file.png", fixture.ViewModel.CurrentInput?.DisplayName);
    string uri = edited.StructuredResult!.Url;
    Assert.Null((await handler.ExecuteAsync(new CopyRecognitionLinesCommand(uri, "raw"), ct)).Error);
    Assert.Equal("金额 1120.30\n第二段行二", fixture.Clipboard.Text);
    Assert.Null((await handler.ExecuteAsync(
      new UpdateRecognitionLineCommand(uri, 1, "第二段行二", "已复核"), ct)).Error);
    Assert.Null((await handler.ExecuteAsync(new ExportRecognitionResultCommand("text", "raw"), ct)).Error);
    Assert.Equal("金额 1120.30\n已复核", fixture.Client.ExportRequest!.RawText);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task AcceptedReplacementReleasesThePreviousSessionEvenIfRecognitionIsCancelled(bool cancel)
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    string old = fixture.Completed.StructuredResult!.Url;
    fixture.Inputs.Read = () => Task.FromResult<RecognitionInput?>(
      new RecognitionInput(RecognitionPng, "image/png", "second.png", "file"));
    using var demand = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var complete = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    string? accepted = null;
    fixture.Handler.StateChanged += state =>
    {
      if (state is not RecognitionWorkbenchState current) return;
      if (!current.IsBusy) complete.TrySetResult(current);
      else if (current.ScreenshotSession is null && current.Result is null && current.StructuredResult is null)
      {
        accepted = fixture.ViewModel.CurrentInput?.DisplayName;
        if (cancel) demand.Cancel();
      }
    };
    Assert.Null((await fixture.Handler.ExecuteAsync(new SelectRecognitionImageCommand(), demand.Token)).Error);
    var settled = await complete.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Equal("second.png", accepted);
    Assert.Equal(cancel ? "recognition.cancelled" : "recognition.completed", settled.StatusCode);
    Assert.Equal(!cancel, settled.StructuredResult is not null);
    Assert.NotEqual(old, settled.StructuredResult?.Url);
    await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => fixture.OpenAsync(old, ct).AsTask());
    Assert.NotNull((await fixture.Handler.ExecuteAsync(new CopyRecognitionLinesCommand(old, "raw"), ct)).Error);
  }

  private static PlainLinesInferenceClient EditablePriceClient(Task? pendingEdit = null, bool figure = false)
  {
    static JsonElement Table(string value) => JsonSerializer.SerializeToElement(new
    {
      type = "table", text = value, block_id = "T",
      table = new { schema_version = 1, row_count = 1, column_count = 1,
        cells = new[] { new { row = 0, column = 0, rowspan = 1, colspan = 1, text = value } } },
    });
    return new PlainLinesInferenceClient
    {
      ContentBlocks = figure ? [Table("125O"), JsonSerializer.SerializeToElement(new
      {
        type = "image", image = new { job_id = "job-lines", item_id = "it-0", asset_id = "figure" },
      })] : [Table("125O")],
      Blocks = [], PendingEdit = pendingEdit, NumericExport = true,
      TableEditor = request => new Wire.TableCellEditResponse
      {
        Block = Table(request.NewText).Deserialize<Dictionary<string, JsonElement>>()!, TextBlockIndex = null,
        RawText = request.NewText, MarkdownText = request.NewText, HtmlText = request.NewText,
      },
    };
  }

  [Theory]
  [InlineData(true, false)]
  [InlineData(false, false)]
  [InlineData(true, true)]
  [InlineData(false, true)]
  public async Task WarningTracksTheFileWrittenWhileTheSameImageIsCorrected(bool incomplete, bool afterRecovery)
  {
    var ct = TestContext.Current.CancellationToken;
    var client = EditablePriceClient();
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    if (!incomplete)
    {
      client.IncompleteExport = true;
      var previous = await fixture.Handler.ExecuteAsync(new ExportRecognitionResultCommand(
        "xlsx_numeric", ResourceUri: fixture.Completed.StructuredResult!.Url), ct);
      Assert.Contains("图片缺失", Assert.IsType<RecognitionWorkbenchState>(Assert.Single(previous.States)).ExportWarning);
    }
    var written = new TaskCompletionSource<ExportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.ExportReceipt = written.Task;
    var read = new TaskCompletionSource<RecognitionInput?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.Read = () => read.Task;
    var current = fixture.Completed;
    if (afterRecovery)
    {
      fixture.Clock.Elapsed = TimeSpan.FromHours(2);
      var outcome = await fixture.Handler.ExecuteAsync(RenewResult(current.Result!.Url), ct);
      current = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(outcome.States));
    }
    await fixture.Handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
    string uri = current.StructuredResult!.Url;
    var export = fixture.Handler.ExecuteAsync(new ExportRecognitionResultCommand("xlsx_numeric", ResourceUri: uri), ct);
    try
    {
      Assert.NotNull(client.ExportRequest);
      Assert.False(export.IsCompleted);
      var edit = await fixture.Handler.ExecuteAsync(new UpdateRecognitionTableCellCommand(uri, 0, 0, 0, "125O", "1250"), ct);
      var updated = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
      written.SetResult(new ExportResult(client.ExportRequest.OutputPath, 1, Incomplete: incomplete));
      var receipt = Assert.IsType<RecognitionWorkbenchState>(Assert.Single((await export).States));
      Assert.True(receipt.IsBusy);
      if (incomplete) Assert.Contains("图片缺失", receipt.ExportWarning);
      else Assert.Null(receipt.ExportWarning);
      Assert.Equal(updated.StructuredResult, receipt.StructuredResult);
      Assert.NotEqual(uri, receipt.StructuredResult!.Url);
    }
    finally
    {
      written.TrySetCanceled(ct);
      read.TrySetResult(null);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task PendingImportKeepsTheResultOfTheEarlierCancellation(bool confirmed)
  {
    var ct = TestContext.Current.CancellationToken;
    var client = new PlainLinesInferenceClient();
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var verifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var read = new TaskCompletionSource<ImportedSystemContent?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var handler = fixture.Handler;
    var states = new List<RecognitionWorkbenchState>();
    client.BeforeObserve = async token =>
    {
      if (started.TrySetResult()) await Task.Delay(Timeout.InfiniteTimeSpan, token);
      verifying.TrySetResult();
      await finish.Task.WaitAsync(token);
      if (!confirmed) throw new IOException("Synthetic terminal observation lost");
      client.ConfirmedCancel = true;
    };
    handler.StateChanged += state =>
    {
      if (state is not RecognitionWorkbenchState current) return;
      states.Add(current);
      if (finish.Task.IsCompleted) settled.TrySetResult();
    };
    try
    {
      Assert.Null((await handler.ExecuteAsync(await fixture.CanvasCommandAsync(ct), ct)).Error);
      await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.Null((await handler.ExecuteAsync(new CancelRecognitionCommand(), ct)).Error);
      await verifying.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      fixture.Inputs.ObjectDrop = read.Task;
      var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
      var drop = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
      Assert.Contains("正在导入", states[^1].StatusMessage);
      finish.SetResult();
      await settled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.True(states[^1].IsBusy);
      read.SetException(new InvalidDataException("Invalid test image"));
      await drop;
      var result = states[^1];
      Assert.False(result.IsBusy);
      Assert.Equal("invalid", result.ImportError);
      Assert.Equal(confirmed ? "recognition.cancelled" : "recognition.ownershipUnknown", result.StatusCode);
      if (!confirmed) Assert.Contains("job-lines", result.StatusMessage);
    }
    finally
    {
      finish.TrySetResult();
      read.TrySetResult(null);
    }
  }

  [Fact]
  public async Task AStaleDropCannotBlockAnotherDropOrCancelTheCurrentEdit()
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    var old = new TaskCompletionSource<ImportedSystemContent?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var next = new TaskCompletionSource<ImportedSystemContent?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var done = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    var states = new List<RecognitionWorkbenchState>();
    var handler = fixture.Handler;
    handler.StateChanged += state =>
    {
      if (state is not RecognitionWorkbenchState current) return;
      states.Add(current);
      if (!current.IsBusy) done.TrySetResult(current);
    };
    var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
    fixture.Inputs.ObjectDrop = old.Task;
    var first = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
    try
    {
      fixture.Inputs.Read = () => Task.FromResult<RecognitionInput?>(null);
      await handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
      var cancelled = await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      var edit = await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
        cancelled.StructuredResult!.Url, 0, "第一段行一", "金额 1120.30"), ct);
      var edited = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
      fixture.Inputs.ObjectDrop = next.Task;
      var second = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
      var progress = states[^1];
      await handler.ExecuteAsync(new CancelRecognitionCommand(), ct);
      next.SetResult(null);
      var reply = await second;
      old.SetResult(null);
      await first;
      Assert.True(progress.IsBusy);
      Assert.Null((await handler.ExecuteAsync(
        new CopyRecognitionLinesCommand(edited.StructuredResult!.Url, "raw"), ct)).Error);
      Assert.Equal("金额 1120.30\n第二段行二", fixture.Clipboard.Text);
      Assert.Null(reply.Error);
      Assert.Equal("cancelled", states[^1].ImportError);
      Assert.False(states[^1].IsBusy);
    }
    finally
    {
      old.TrySetResult(null);
      next.TrySetResult(null);
    }
  }

  [Fact]
  public async Task AnEarlierBaselineDropCannotClaimTheSessionCreatedByTheRecognitionInFlight()
  {
    var ct = TestContext.Current.CancellationToken;
    var client = new PlainLinesInferenceClient();
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var read = new TaskCompletionSource<ImportedSystemContent?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var result = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.Read = () => Task.FromResult<RecognitionInput?>(
      new RecognitionInput(RecognitionPng, "image/png", "second.png", "file"));
    client.BeforeObserve = async token =>
    {
      started.TrySetResult();
      await finish.Task.WaitAsync(token);
    };
    var handler = fixture.Handler;
    await using var app = new WorkbenchApplication([], WorkbenchRoute.Recognition, handler);
    handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { ScreenshotSession: not null, Result: { } text } current &&
          text != fixture.Completed.Result) result.TrySetResult(current);
    };
    try
    {
      Assert.Null((await handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct)).Error);
      await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      fixture.Inputs.ObjectDrop = read.Task;
      var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
      var drop = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
      finish.SetResult();
      var completed = await result.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      var edit = await app.ExecuteAsync(new WorkbenchCommandEnvelope(Guid.NewGuid(), new UpdateRecognitionLineCommand(
        completed.StructuredResult!.Url, 0, "第一段行一", "校对后")), ct);
      Assert.Null(edit.Error);
      read.SetResult(new ImportedSystemContent(
        (SystemImportImageItem[])[new SystemImportImageItem(RecognitionPng, "image/png", 1, 1)], null, ImportedSystemContent.BitmapSource));
      await drop;
      var current = Assert.IsType<RecognitionWorkbenchState>((await app.BootstrapAsync(ct)).States
        .Single(state => state.Scope == "recognition").State);
      Assert.False(current.IsBusy);
      Assert.Equal("second.png", fixture.ViewModel.CurrentInput!.DisplayName);
      Assert.Null((await handler.ExecuteAsync(new CopyRecognitionLinesCommand(current.StructuredResult!.Url, "raw"), ct)).Error);
      Assert.Equal("校对后\n第二段行二", fixture.Clipboard.Text);
    }
    finally
    {
      finish.TrySetResult();
      read.TrySetResult(null);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task CancelDuringAnObjectDropTargetsTheVisibleOperation(bool finishRecognitionFirst)
  {
    var ct = TestContext.Current.CancellationToken;
    var client = new PlainLinesInferenceClient();
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var read = new TaskCompletionSource<ImportedSystemContent?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var result = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    var states = new List<RecognitionWorkbenchState>();
    client.BeforeObserve = async token =>
    {
      started.TrySetResult();
      await finish.Task.WaitAsync(token);
    };
    var handler = fixture.Handler;
    handler.StateChanged += state =>
    {
      if (state is not RecognitionWorkbenchState current) return;
      states.Add(current);
      if (current.Result is not null && current.Result != fixture.Completed.Result) result.TrySetResult(current);
    };
    try
    {
      Assert.Null((await handler.ExecuteAsync(await fixture.CanvasCommandAsync(ct), ct)).Error);
      await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      fixture.Inputs.ObjectDrop = read.Task;
      var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
      var drop = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
      Assert.Contains("正在导入", states[^1].StatusMessage);
      if (finishRecognitionFirst)
      {
        finish.SetResult();
        Assert.True((await result.Task.WaitAsync(TimeSpan.FromSeconds(5), ct)).IsBusy);
      }
      Assert.Null((await handler.ExecuteAsync(new CancelRecognitionCommand(), ct)).Error);
      read.SetResult(new ImportedSystemContent(
        (SystemImportImageItem[])[new SystemImportImageItem(RecognitionPng, "image/png", 1, 1)], null, ImportedSystemContent.BitmapSource));
      Assert.Null((await drop).Error);
      Assert.Equal("cancelled", states[^1].ImportError);
      Assert.Null(states[^1].Import);
      Assert.Equal(!finishRecognitionFirst, states[^1].IsBusy);
      finish.TrySetResult();
      await result.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.False(states[^1].IsBusy);
      Assert.NotNull(states[^1].StructuredResult);
    }
    finally
    {
      finish.TrySetResult();
      read.TrySetResult(null);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task StartingAnotherReadSupersedesAnOldCanvasSubmission(bool duringFreeze)
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    var handler = fixture.Handler;
    var edit = await handler.ExecuteAsync(new UpdateRecognitionLineCommand(
      fixture.Completed.StructuredResult!.Url, 0, "第一段行一", "金额 1120.30"), ct);
    var edited = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
    var command = await fixture.CanvasCommandAsync(ct);
    var read = new TaskCompletionSource<RecognitionInput?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var done = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.Read = () => read.Task;
    handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { IsBusy: false } settled) done.TrySetResult(settled);
    };
    void StartRead() => handler.ExecuteAsync(new ReadRecognitionClipboardCommand(), ct).GetAwaiter().GetResult();
    // 资源代理登记冻结图时重入，确认完成 await 后复验代际。
    if (duringFreeze) fixture.Clock.Callback = StartRead;
    else StartRead();
    var old = await handler.ExecuteAsync(command, ct);
    read.SetResult(null);
    var final = await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.NotNull(old.Error);
    Assert.Equal("recognition.cancelled", final.StatusCode);
    Assert.Equal(edited.StructuredResult, final.StructuredResult);
    Assert.Null((await handler.ExecuteAsync(
      new CopyRecognitionLinesCommand(edited.StructuredResult!.Url, "raw"), ct)).Error);
    Assert.Equal("金额 1120.30\n第二段行二", fixture.Clipboard.Text);
  }

  [Theory]
  [InlineData("delivered")]
  [InlineData("cancel")]
  [InlineData("cancelInvalid")]
  [InlineData("renew")]
  public async Task ImportAfterAbandoningAPickerKeepsTheResultAndShowsProgress(string action)
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    var updated = await fixture.Handler.ExecuteAsync(new UpdateRecognitionLineCommand(
      fixture.Completed.StructuredResult!.Url, 0, "第一段行一", "金额 1120.30"), ct);
    var edited = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(updated.States));
    if (action == "renew")
    {
      await using (await fixture.OpenAsync(edited.Result!.Url, ct)) { }
      File.Delete(Assert.Single(fixture.TextFiles));
      // 网页读取原文失败后，才会发出恢复命令。
      await Assert.ThrowsAsync<WorkbenchResourceAccessException>(async () =>
      {
        await using var missing = await fixture.OpenAsync(edited.Result.Url, ct);
      });
    }
    var done = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.Read = () => Task.FromResult<RecognitionInput?>(null);
    fixture.Handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { IsBusy: false } settled) done.TrySetResult(settled);
    };
    await fixture.Handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
    Assert.Equal("recognition.cancelled", (await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct)).StatusCode);
    var input = new TaskCompletionSource<ImportedSystemContent?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var states = new List<RecognitionWorkbenchState>();
    fixture.Inputs.ObjectDrop = input.Task;
    fixture.Handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState current) states.Add(current);
    };
    var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
    var drop = fixture.Handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
    var progress = states.FirstOrDefault();
    var session = fixture.Completed.ScreenshotSession!;
    var layer = await fixture.Handler.ExecuteAsync(
      new CancelScreenshotTextLayerCommand(Guid.Parse(session.SessionId), session.Revision), ct);
    var reply = action switch
    {
      "cancel" or "cancelInvalid" => await fixture.Handler.ExecuteAsync(new CancelRecognitionCommand(), ct),
      "renew" => await fixture.Handler.ExecuteAsync(new RenewRecognitionTextCommand(edited.Result!.Url), ct),
      _ => null,
    };
    if (action == "cancelInvalid") input.SetException(new InvalidDataException("Late invalid input"));
    else input.SetResult(new ImportedSystemContent(
      (SystemImportImageItem[])[new SystemImportImageItem(RecognitionPng, "image/png", 1, 1)], null, ImportedSystemContent.BitmapSource));
    Assert.Null((await drop).Error);
    Assert.NotNull(progress);
    Assert.True(progress.IsBusy);
    Assert.True(Assert.IsType<RecognitionWorkbenchState>(Assert.Single(layer.States)).IsBusy);
    Assert.False(states[^1].IsBusy);
    if (action is "cancel" or "cancelInvalid")
    {
      Assert.Null(states[^1].Import);
      Assert.Equal("cancelled", states[^1].ImportError);
    }
    else Assert.NotNull(states[^1].Import);
    if (action == "renew")
    {
      var renewed = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(reply!.States));
      Assert.True(renewed.IsBusy);
      Assert.NotEqual(edited.Result, renewed.Result);
      Assert.Equal(renewed.Result, states[^1].Result);
      await using var contents = await fixture.OpenAsync(renewed.Result!.Url, ct);
      using var reader = new StreamReader(contents.Content);
      Assert.Equal("金额 1120.30\n第二段行二", await reader.ReadToEndAsync(ct));
    }
    Assert.Equal(edited.StructuredResult, states[^1].StructuredResult);
    Assert.Null((await fixture.Handler.ExecuteAsync(
      new CopyRecognitionLinesCommand(edited.StructuredResult!.Url, "raw"), ct)).Error);
    Assert.Equal("金额 1120.30\n第二段行二", fixture.Clipboard.Text);
  }

  [Fact]
  public async Task IncompleteExportWarnsDuringAndAfterARejectedObjectDrop()
  {
    var ct = TestContext.Current.CancellationToken;
    var client = EditablePriceClient();
    var written = new TaskCompletionSource<ExportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.ExportReceipt = written.Task;
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    var handler = fixture.Handler;
    var exported = handler.ExecuteAsync(new ExportRecognitionResultCommand("xlsx_numeric",
      ResourceUri: fixture.Completed.StructuredResult!.Url), ct);
    Assert.NotNull(client.ExportRequest);
    var read = new TaskCompletionSource<ImportedSystemContent?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.ObjectDrop = read.Task;
    RecognitionWorkbenchState? settled = null;
    handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { ImportError: not null } current) settled = current;
    };
    var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
    var drop = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
    written.SetResult(new ExportResult(client.ExportRequest.OutputPath, 1, Incomplete: true));
    var reply = await exported;
    read.SetResult(null);
    await drop;
    var saved = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(reply.States));
    Assert.True(saved.IsBusy);
    Assert.Contains("图片缺失", saved.ExportWarning);
    Assert.NotNull(settled);
    Assert.False(settled.IsBusy);
    Assert.Contains("图片缺失", settled.ExportWarning);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task DropFailureSurvivesAnEarlierTableCorrection(bool cancel)
  {
    var ct = TestContext.Current.CancellationToken;
    var read = new TaskCompletionSource<ImportedSystemContent?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var correction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var fixture = await ResultHandlerFixture.CreateAsync(EditablePriceClient(correction.Task));
    var handler = fixture.Handler;
    fixture.Inputs.Read = () => Task.FromResult<RecognitionInput?>(null);
    handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { IsBusy: false, StatusCode: "recognition.cancelled" })
        cancelled.TrySetResult();
    };
    await using var app = new WorkbenchApplication([], WorkbenchRoute.Recognition, handler);
    await handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
    await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    var editing = app.ExecuteAsync(new WorkbenchCommandEnvelope(Guid.NewGuid(), new UpdateRecognitionTableCellCommand(
      fixture.Completed.StructuredResult!.Url, 0, 0, 0, "125O", "1250")), ct);
    Assert.False(editing.IsCompleted);
    fixture.Inputs.ObjectDrop = read.Task;
    var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
    var drop = handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
    if (cancel) await handler.ExecuteAsync(new CancelRecognitionCommand(), ct);
    read.SetException(new InvalidDataException("invalid image"));
    await drop;
    correction.SetResult();
    Assert.Null((await editing).Error);
    var edited = Assert.IsType<RecognitionWorkbenchState>((await app.BootstrapAsync(ct)).States
      .Single(state => state.Scope == "recognition").State);
    Assert.False(edited.IsBusy);
    Assert.Equal(cancel ? "cancelled" : "invalid", edited.ImportError);
    Assert.Null((await handler.ExecuteAsync(new CopyStructuredCellsCommand(
      edited.StructuredResult!.Url, 0, 0, 0, 0, 0), ct)).Error);
    Assert.Equal("1250\n", fixture.Clipboard.Tsv);
  }

  [Fact]
  public async Task SlowCorrectionKeepsTheReadFailureAfterFinishing()
  {
    var ct = TestContext.Current.CancellationToken;
    var read = new TaskCompletionSource<RecognitionInput?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var correction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var failure = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    var client = EditablePriceClient(correction.Task);
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    fixture.Inputs.Read = () => read.Task;
    fixture.Handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { IsBusy: false } settled) failure.TrySetResult(settled);
    };
    await fixture.Handler.ExecuteAsync(new ReadRecognitionClipboardCommand(), ct);
    var editing = fixture.Handler.ExecuteAsync(new UpdateRecognitionTableCellCommand(
      fixture.Completed.StructuredResult!.Url, 0, 0, 0, "125O", "1250"), ct);
    Assert.False(editing.IsCompleted);
    read.SetException(new InvalidDataException("invalid image"));
    var failed = await failure.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Equal("recognition.failed", failed.StatusCode);
    correction.SetResult();
    var change = await editing;
    Assert.Null(change.Error);
    var edited = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(change.States));
    Assert.Equal(failed.StatusCode, edited.StatusCode);
    Assert.Equal(failed.StatusMessage, edited.StatusMessage);
    Assert.Null((await fixture.Handler.ExecuteAsync(
      new CopyStructuredCellsCommand(edited.StructuredResult!.Url, 0, 0, 0, 0, 0), ct)).Error);
    Assert.Equal("1250\n", fixture.Clipboard.Tsv);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task IncompleteExportWarnsAlongsideAnUnsuccessfulRead(bool readFirst)
  {
    var ct = TestContext.Current.CancellationToken;
    var client = NumericTableClient(true, true);
    client.IncompleteExport = true;
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    var read = new TaskCompletionSource<RecognitionInput?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var path = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var done = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.Read = () => read.Task;
    fixture.PendingExportPath = path.Task;
    fixture.Handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { IsBusy: false } settled) done.TrySetResult(settled);
    };
    await fixture.Handler.ExecuteAsync(new ReadRecognitionClipboardCommand(), ct);
    var exporting = fixture.Handler.ExecuteAsync(new ExportRecognitionResultCommand(
      "xlsx_numeric", ResourceUri: fixture.Completed.StructuredResult!.Url), ct);
    if (readFirst)
    {
      read.SetException(new InvalidDataException());
      await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }
    path.SetResult("test.xlsx");
    var reply = await exporting;
    if (!readFirst) read.SetException(new InvalidDataException());
    Assert.Null(reply.Error);
    var printed = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(reply.States));
    Assert.Equal(!readFirst, printed.IsBusy);
    Assert.Contains("图片缺失", printed.ExportWarning);
    var final = readFirst ? printed : await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.False(final.IsBusy);
    Assert.Equal("recognition.failed", final.StatusCode);
    Assert.Contains("仍显示原图", final.StatusMessage);
    Assert.Contains("图片缺失", final.ExportWarning);
    Assert.Equal(fixture.Completed.StructuredResult, final.StructuredResult);
  }

  [Fact]
  public async Task TextLayerRefreshKeepsTheAbandonedReadStatus()
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    var done = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.Read = () => Task.FromResult<RecognitionInput?>(null);
    fixture.Handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { IsBusy: false } settled) done.TrySetResult(settled);
    };
    await fixture.Handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
    var cancelled = await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Equal("recognition.cancelled", cancelled.StatusCode);
    var session = cancelled.ScreenshotSession!;
    var refresh = await fixture.Handler.ExecuteAsync(
      new CancelScreenshotTextLayerCommand(Guid.Parse(session.SessionId), session.Revision), ct);
    var current = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(refresh.States));
    Assert.Equal(cancelled.StatusCode, current.StatusCode);
    Assert.Equal(cancelled.StatusMessage, current.StatusMessage);
    Assert.Equal(cancelled.StructuredResult, current.StructuredResult);
  }

  [Fact]
  public async Task CancellingAnOldExportCannotOverwriteTheNewImageState()
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    var read = new TaskCompletionSource<RecognitionInput?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var path = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var completed = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.Read = () => read.Task;
    fixture.PendingExportPath = path.Task;
    fixture.Handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { IsBusy: false } settled) completed.TrySetResult(settled);
    };
    await fixture.Handler.ExecuteAsync(new ReadRecognitionClipboardCommand(), ct);
    var exporting = fixture.Handler.ExecuteAsync(new ExportRecognitionResultCommand("docx"), ct);
    Assert.False(exporting.IsCompleted);
    read.SetResult(new RecognitionInput(RecognitionPng, "image/png", "new.png", "file"));
    var next = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Equal("recognition.completed", next.StatusCode);
    Assert.NotEqual(fixture.Completed.Input, next.Input);
    path.SetResult(null);
    var reply = await exporting;
    Assert.Null(reply.Error);
    Assert.Empty(reply.States);
    Assert.Null(fixture.Client.ExportRequest);
  }

  [Fact]
  public async Task RejectedObjectDropDoesNotSettleAnUnrelatedClipboardRead()
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    var read = new TaskCompletionSource<RecognitionInput?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var done = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    RecognitionWorkbenchState? rejected = null;
    fixture.Inputs.Read = () => read.Task;
    fixture.Handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { ImportError: not null } error) rejected = error;
      if (state is RecognitionWorkbenchState { StatusCode: "recognition.cancelled" } end) done.TrySetResult(end);
    };
    await fixture.Handler.ExecuteAsync(new ReadRecognitionClipboardCommand(), ct);
    var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
    await fixture.Handler.ExecuteAsync(new ImportDroppedScreenshotContentCommand(package.GetView()), ct);
    read.SetResult(null);
    await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.NotNull(rejected);
    Assert.True(rejected.IsBusy);
    Assert.Equal("recognition.running", rejected.StatusCode);
    Assert.Equal(fixture.Completed.StructuredResult, rejected.StructuredResult);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task EditingWhileReadingAnotherImageDoesNotEndThePendingOperation(bool cancelling)
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    var read = new TaskCompletionSource<RecognitionInput?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var done = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.Read = () => read.Task;
    fixture.Handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { IsBusy: false } settled) done.TrySetResult(settled);
    };
    await fixture.Handler.ExecuteAsync(new ReadRecognitionClipboardCommand(), ct);
    if (cancelling) await fixture.Handler.ExecuteAsync(new CancelRecognitionCommand(), ct);
    var change = await fixture.Handler.ExecuteAsync(new UpdateRecognitionLineCommand(
      fixture.Completed.StructuredResult!.Url, 0, "第一段行一", "已核对"), ct);
    read.SetResult(null);
    var final = await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    var updated = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(change.States));
    Assert.True(updated.IsBusy);
    Assert.Equal(cancelling ? "recognition.cancelling" : "recognition.running", updated.StatusCode);
    Assert.Equal("recognition.cancelled", final.StatusCode);
    Assert.Equal(updated.StructuredResult, final.StructuredResult);
    Assert.Null((await fixture.Handler.ExecuteAsync(
      new CopyRecognitionLinesCommand(final.StructuredResult!.Url, "raw"), ct)).Error);
    Assert.Equal("已核对\n第二段行二", fixture.Clipboard.Text);
  }

  [Fact]
  public async Task RevisionWhilePickingReleasesTheOriginalText()
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    var read = new TaskCompletionSource<RecognitionInput?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Inputs.Read = () => read.Task;
    var initial = fixture.Completed;
    await fixture.Handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
    var revision = await fixture.Handler.ExecuteAsync(
      new NotifyScreenshotSessionRevisionCommand(Guid.Parse(initial.ScreenshotSession!.SessionId), 1), ct);
    read.SetResult(new RecognitionInput(RecognitionPng, "image/png", "late.png", "file"));
    Assert.Null(revision.Error);
    Assert.Null((await fixture.Handler.ExecuteAsync(new CloseScreenshotSessionCommand(), ct)).Error);
    await Assert.ThrowsAsync<WorkbenchResourceAccessException>(
      () => fixture.OpenAsync(initial.Result!.Url, ct).AsTask());
  }

  [Fact]
  public async Task CancelledPickerCannotMakeAnExpiredEditReferenceCurrentAgain()
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    string uri = fixture.Completed.StructuredResult!.Url;
    fixture.Inputs.Read = () =>
    {
      fixture.Clock.Elapsed = TimeSpan.FromHours(2);
      return Task.FromResult<RecognitionInput?>(null);
    };
    var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Handler.StateChanged += state =>
    {
      if (state is RecognitionWorkbenchState { IsBusy: false }) complete.TrySetResult();
    };
    await fixture.Handler.ExecuteAsync(new SelectRecognitionImageCommand(), ct);
    await complete.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    var rejected = await fixture.Handler.ExecuteAsync(
      new UpdateRecognitionLineCommand(uri, 0, "第一段行一", "来自旧引用"), ct);
    Assert.NotNull(rejected.Error);
    Assert.DoesNotContain("来自旧引用", fixture.ViewModel.ResultText);
  }

  [Fact]
  public async Task RawTextIsMaterializedOnlyOnDemandAndRecoversTheEditedValueAfterFileLoss()
  {
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    CancellationToken ct = TestContext.Current.CancellationToken;
    var original = fixture.Completed;
    Assert.Empty(fixture.TextFiles);
    var edit = await fixture.Handler.ExecuteAsync(
      new UpdateRecognitionLineCommand(original.StructuredResult!.Url, 0, "第一段行一", "校对后"), ct);
    Assert.Null(edit.Error);
    var edited = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
    Assert.Empty(fixture.TextFiles);

    async Task<string> Read(RecognitionWorkbenchState state)
    {
      await using WorkbenchResourceResponse contents = await fixture.OpenAsync(state.Result!.Url, ct);
      using var reader = new StreamReader(contents.Content);
      return await reader.ReadToEndAsync(ct);
    }

    const string expected = "校对后\n第二段行二";
    Assert.Equal(expected, await Read(edited));
    File.Delete(Assert.Single(fixture.TextFiles));
    await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => Read(edited));
    var restored = await fixture.Handler.ExecuteAsync(new RenewRecognitionTextCommand(edited.Result!.Url), ct);
    Assert.Null(restored.Error);
    var state = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(restored.States));
    Assert.Equal(edited.StructuredResult, state.StructuredResult);
    Assert.Equal(edited.ResultEditOrigin, state.ResultEditOrigin);
    Assert.Equal(expected, await Read(state));
    Assert.Single(fixture.TextFiles);
  }

  [Fact]
  public async Task RenewalKeepsCorrectionsOnASharedTableImageWithoutFetchingItAgain()
  {
    var ct = TestContext.Current.CancellationToken;
    var client = EditablePriceClient(figure: true);
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    var current = fixture.Completed;
    string image = await fixture.GetPublishedImageUriAsync(current.StructuredResult!.Url, 1, ct);
    await using (await fixture.OpenAsync(image, ct)) { }
    int leases = fixture.ResourceCount;
    fixture.Clock.Elapsed = TimeSpan.FromMinutes(45);
    async Task<RecognitionWorkbenchState> Correct(string from, string to)
    {
      var edit = await fixture.Handler.ExecuteAsync(
        new UpdateRecognitionTableCellCommand(current.StructuredResult!.Url, 0, 0, 0, from, to), ct);
      Assert.Null(edit.Error);
      return Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
    }
    current = await Correct("125O", "1250");
    var before = current;
    string previous = image;
    for (int round = 0; round < 24; round++)
    {
      // 第一次只有原图、插图过期。之后整批到期，穿插一次校正。
      fixture.Clock.Elapsed = TimeSpan.FromMinutes(75 + round * 90);
      var outcome = await fixture.Handler.ExecuteAsync(RenewResult(current.Result!.Url), ct);
      Assert.Null(outcome.Error);
      current = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(outcome.States));
      if (round == 0)
      {
        Assert.Equal(before.StructuredResult!.Url, current.StructuredResult!.Url);
        Assert.Equal(before.Result, current.Result);
        Assert.NotEqual(before.Input, current.Input);
      }
      if (round == 1) current = await Correct("1250", "1250.00");
      var map = current.StructuredResult!.ImageUrls!;
      Assert.Single(map);
      string fresh = map[image];
      await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => fixture.OpenAsync(previous, ct).AsTask());
      await using var opened = await fixture.OpenAsync(fresh, ct);
      Assert.True(opened.Content.ReadByte() >= 0);
      Assert.Equal(leases, fixture.ResourceCount);
      previous = fresh;
    }
    Assert.Equal(1, client.FigureReads);
    Assert.Null((await fixture.Handler.ExecuteAsync(
      new CopyStructuredCellsCommand(current.StructuredResult!.Url, 0, 0, 0, 0, 0), ct)).Error);
    Assert.Equal("1250.00\n", fixture.Clipboard.Tsv);
    await fixture.Handler.ExecuteAsync(new CloseScreenshotSessionCommand(), ct);
    Assert.Equal(0, fixture.ResourceCount);
    Assert.Empty(fixture.PublishedFiles);
  }

  [Fact]
  public async Task MissingFigureDoesNotPreventRecoveryOfTheOriginalText()
  {
    var ct = TestContext.Current.CancellationToken;
    var client = EditablePriceClient(figure: true);
    await using var fixture = await ResultHandlerFixture.CreateAsync(client);
    var original = fixture.Completed;
    await using (await fixture.OpenAsync(original.Result!.Url, ct)) { }
    File.Delete(Assert.Single(fixture.TextFiles));
    string image = await fixture.GetPublishedImageUriAsync(original.StructuredResult!.Url, 1, ct);
    var files = fixture.PublishedFiles.ToArray();
    await using (await fixture.OpenAsync(image, ct)) { }
    File.Delete(Assert.Single(fixture.PublishedFiles.Except(files)));
    fixture.Clock.Elapsed = TimeSpan.FromHours(2);
    var reply = await fixture.Handler.ExecuteAsync(RenewResult(original.Result.Url), ct);
    Assert.Null(reply.Error);
    var current = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(reply.States));
    Assert.Contains("部分", current.StatusMessage);
    Assert.Equal("", current.StructuredResult!.ImageUrls![image]);
    await using var restored = await fixture.OpenAsync(current.Result!.Url, ct);
    using var reader = new StreamReader(restored.Content);
    Assert.Equal(fixture.ViewModel.Result!.Text, await reader.ReadToEndAsync(ct));
    Assert.Equal(1, client.FigureReads);
  }

  [Theory]
  [InlineData(false, true)]
  [InlineData(true, true)]
  [InlineData(false, false)]
  [InlineData(true, false)]
  public async Task RevisionOrCloseDuringRenewalDiscardsAllCandidates(bool close, bool fullReview)
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    var original = fixture.Completed;
    var renew = fullReview ? RenewResult(original.Result!.Url) : new RenewRecognitionTextCommand(original.Result!.Url);
    fixture.Clock.Elapsed = TimeSpan.FromHours(2);
    WorkbenchCommand interrupt = close ? new CloseScreenshotSessionCommand()
      : new NotifyScreenshotSessionRevisionCommand(Guid.Parse(original.ScreenshotSession!.SessionId), 1);
    fixture.Clock.Callback = () => fixture.Handler.ExecuteAsync(interrupt, ct).GetAwaiter().GetResult();
    var reply = await fixture.Handler.ExecuteAsync(renew, ct);
    Assert.Null(fixture.Clock.Callback);
    Assert.NotNull(reply.Error);
    Assert.Empty(reply.States);
    Assert.Equal(close ? 0 : 1, fixture.ResourceCount);
    Assert.NotNull((await fixture.Handler.ExecuteAsync(renew, ct)).Error);
    Assert.Empty(fixture.TextFiles);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RevisionDuringRenewalReplyDoesNotExposeTheOldFrame(bool fullReview)
  {
    var ct = TestContext.Current.CancellationToken;
    await using var fixture = await ResultHandlerFixture.CreateAsync(EditablePriceClient());
    var original = fixture.Completed;
    var renew = fullReview ? RenewResult(original.Result!.Url) : new RenewRecognitionTextCommand(original.Result!.Url);
    // 同一批有效租约可反复恢复。在最后一次核验能力时修订，避免绑定具体查询次数。
    int reads = 0;
    void CountReads()
    {
      reads++;
      fixture.Clock.Callback = CountReads;
    }
    fixture.Clock.Callback = CountReads;
    var first = await fixture.Handler.ExecuteAsync(renew, ct);
    fixture.Clock.Callback = null;
    Assert.Null(first.Error);
    Assert.True(Assert.IsType<RecognitionWorkbenchState>(Assert.Single(first.States)).CanExportNumericTables);
    Assert.True(reads > 0);
    var revise = new NotifyScreenshotSessionRevisionCommand(Guid.Parse(original.ScreenshotSession!.SessionId), 1);
    void Interrupt()
    {
      if (--reads > 0) fixture.Clock.Callback = Interrupt;
      else fixture.Handler.ExecuteAsync(revise, ct).GetAwaiter().GetResult();
    }
    fixture.Clock.Callback = Interrupt;
    var reply = await fixture.Handler.ExecuteAsync(renew, ct);
    Assert.Equal(0, reads);
    Assert.NotNull(reply.Error);
    Assert.Empty(reply.States);
    Assert.Equal(1, fixture.ResourceCount);
    Assert.NotNull((await fixture.Handler.ExecuteAsync(renew, ct)).Error);
    Assert.Empty(fixture.TextFiles);
  }

  private static WorkbenchCommand RenewResult(string resourceUri)
  {
    Guid session = Guid.NewGuid();
    return WorkbenchBridgeCodec.ParseCommand(JsonSerializer.Serialize(new
    {
      version = 2,
      kind = "request",
      id = Guid.NewGuid(),
      type = "app.command",
      payload = new
      {
        sessionId = session,
        command = new { scope = "recognition", action = "renewResult", arguments = new { resourceUri } },
      },
    }), session).Command;
  }

  [Fact]
  public async Task RenewResultRestoresEditedLinesWithoutRevivingExpiredLinks()
  {
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    CancellationToken ct = TestContext.Current.CancellationToken;
    var edit = await fixture.Handler.ExecuteAsync(new UpdateRecognitionLineCommand(
      fixture.Completed.StructuredResult!.Url, 0, "第一段行一", "校对后"), ct);
    Assert.Null(edit.Error);
    var before = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(edit.States));
    var response = fixture.ViewModel.Result;
    var renew = RenewResult(before.Result!.Url);
    var active = await fixture.Handler.ExecuteAsync(renew, ct);
    Assert.Null(active.Error);
    var unchanged = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(active.States));
    Assert.Equal(before.Result, unchanged.Result);
    Assert.Equal(before.Input, unchanged.Input);
    Assert.Equal(before.StructuredResult, unchanged.StructuredResult);
    Assert.Equal(before.ResultImage, unchanged.ResultImage);
    fixture.Clock.Elapsed = TimeSpan.FromHours(2);
    var outcome = await fixture.Handler.ExecuteAsync(renew, ct);
    Assert.Null(outcome.Error);
    var fresh = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(outcome.States));
    Assert.Equal(before.ScreenshotSession!.SessionId, fresh.ScreenshotSession!.SessionId);
    Assert.Equal(before.ScreenshotSession.Revision, fresh.ScreenshotSession.Revision);
    Assert.Equal(before.ResultEditOrigin, fresh.ResultEditOrigin);
    Assert.Same(response, fixture.ViewModel.Result);
    foreach (var previous in new[] { before.Input!, before.Result!, before.StructuredResult!, before.ResultImage! })
      await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => fixture.OpenAsync(previous.Url, ct).AsTask());
    foreach (var current in new[] { fresh.Input!, fresh.Result!, fresh.StructuredResult!, fresh.ResultImage! })
    {
      await using var resource = await fixture.OpenAsync(current.Url, ct);
      Assert.True(resource.Content.ReadByte() >= 0);
    }
    Assert.NotNull((await fixture.Handler.ExecuteAsync(renew, ct)).Error);
    Assert.Null((await fixture.Handler.ExecuteAsync(new CopyRecognitionLinesCommand(fresh.StructuredResult!.Url, "raw"), ct)).Error);
    Assert.Equal("校对后\n第二段行二", fixture.Clipboard.Text);
    Assert.Single(fixture.TextFiles);
  }

  [Fact]
  public async Task ExpiredRawTextCanBeReadAgainWithoutReplacingTheStructuredResult()
  {
    await using var fixture = await ResultHandlerFixture.CreateAsync(new PlainLinesInferenceClient());
    CancellationToken ct = TestContext.Current.CancellationToken;
    Guid session = Guid.NewGuid();
    WorkbenchCommand Renew(string resourceUri) => WorkbenchBridgeCodec.ParseCommand(
      JsonSerializer.Serialize(new
      {
        version = 2,
        kind = "request",
        id = Guid.NewGuid(),
        type = "app.command",
        payload = new
        {
          sessionId = session,
          command = new { scope = "recognition", action = "renewText", arguments = new { resourceUri } },
        },
      }), session).Command;
    var original = fixture.Completed;
    var reference = original.Result!;
    Assert.NotNull(original.StructuredResult);
    var response = fixture.ViewModel.Result;
    Assert.Throws<WorkbenchBridgeProtocolException>(() => Renew("file:///elsewhere.txt"));
    fixture.Clock.Elapsed = TimeSpan.FromHours(2);
    await Assert.ThrowsAsync<WorkbenchResourceAccessException>(() => fixture.OpenAsync(reference.Url, ct).AsTask());
    Assert.NotNull((await fixture.Handler.ExecuteAsync(Renew(original.StructuredResult!.Url), ct)).Error);
    var outcome = await fixture.Handler.ExecuteAsync(Renew(reference.Url), ct);
    Assert.Null(outcome.Error);
    var fresh = Assert.IsType<RecognitionWorkbenchState>(Assert.Single(outcome.States));
    Assert.Equal(original.StructuredResult, fresh.StructuredResult);
    Assert.Equal(original.ResultEditOrigin, fresh.ResultEditOrigin);
    Assert.Same(response, fixture.ViewModel.Result);
    await using WorkbenchResourceResponse opened = await fixture.OpenAsync(fresh.Result!.Url, ct);
    using var reader = new StreamReader(opened.Content);
    Assert.Equal(response!.Text, await reader.ReadToEndAsync(ct));
    Assert.NotNull((await fixture.Handler.ExecuteAsync(Renew(reference.Url), ct)).Error);
  }

  private sealed class ResultHandlerFixture : IAsyncDisposable
  {
    private readonly string root = Path.Combine(Path.GetTempPath(), $"vibeocr-result-handler-{Guid.NewGuid():N}");
    private readonly WorkbenchResourceBroker broker;
    private readonly WorkbenchAnnotationStore annotations;
    internal CallbackTimeProvider Clock { get; } = new();
    internal Action? PickingPath { get; set; }
    internal Task<string?>? PendingExportPath { get; set; }
    internal int ResourceCount => broker.ActiveResourceCount;
    internal IEnumerable<string> PublishedFiles => Directory.EnumerateFiles(Path.Combine(root, "session"));
    internal IEnumerable<string> TextFiles => Directory.EnumerateFiles(Path.Combine(root, "session"), "*.txt");
    internal PlainLinesInferenceClient Client { get; }
    internal RecognitionViewModel ViewModel { get; }
    internal FixedRecognitionInputs Inputs { get; } = new();
    internal RecordingStructuredClipboard Clipboard { get; } = new();
    internal DesktopWorkbenchCommandHandler Handler { get; }
    internal RecognitionWorkbenchState Completed { get; private set; } = null!;

    private ResultHandlerFixture(PlainLinesInferenceClient client, bool cancelPicker, SettingsViewModel settings,
      IStructuredClipboardPlatform? clipboard)
    {
      Directory.CreateDirectory(root);
      Client = client;
      ViewModel = new RecognitionViewModel(client, Inputs) { TaskEngine = "windows" };
      broker = new WorkbenchResourceBroker(root, Clock);
      annotations = new WorkbenchAnnotationStore(root);
      Handler = new DesktopWorkbenchCommandHandler(
        () => ViewModel, static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(), static () => throw new InvalidOperationException(),
        () => settings, () => new ShellViewModel(new StubHotkeyRegistrar(), new StubStartupRegistrar()),
        static () => throw new InvalidOperationException(),
        new DiagnosticsViewModel("test", new PrerequisiteReport([])), broker, root, static () => 0, annotations,
        structuredClipboard: clipboard ?? Clipboard, systemImportReader: Inputs, inferenceAttached: () => true,
        resultActionPlatform: new FixtureResultActionPlatform(() =>
        {
          PickingPath?.Invoke();
          return PendingExportPath ?? Task.FromResult(cancelPicker ? null : Path.Combine(root, "export-output"));
        }));
    }

    internal async Task<RecognizeScreenshotImageCommand> CanvasCommandAsync(CancellationToken ct)
    {
      var session = Completed.ScreenshotSession!;
      var source = await annotations.UploadPngAsync(new MemoryStream(RecognitionPng), ct);
      return new RecognizeScreenshotImageCommand(
        source.ResourceUri.AbsoluteUri, Guid.Parse(session.SessionId), session.Revision, []);
    }

    internal ValueTask<WorkbenchResourceResponse> OpenAsync(string uri, CancellationToken ct) =>
      broker.OpenAsync(new Uri(uri), ct);

    internal async Task<string> GetPublishedImageUriAsync(string uri, int blockIndex, CancellationToken ct)
    {
      await using WorkbenchResourceResponse resource = await OpenAsync(uri, ct);
      using JsonDocument data = await JsonDocument.ParseAsync(resource.Content, cancellationToken: ct);
      return data.RootElement[blockIndex].GetProperty("image").GetProperty("resource").GetProperty("url").GetString()!;
    }

    internal static async Task<ResultHandlerFixture> CreateAsync(PlainLinesInferenceClient client,
      bool cancelPicker = false, IStructuredClipboardPlatform? clipboard = null)
    {
      var settings = new SettingsViewModel(client);
      await settings.LoadSelectionAsync(TestContext.Current.CancellationToken);
      var fixture = new ResultHandlerFixture(client, cancelPicker, settings, clipboard);
      try
      {
        var completed = new TaskCompletionSource<RecognitionWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Handler.StateChanged += state =>
        {
          if (state is RecognitionWorkbenchState { IsBusy: false } recognition) completed.TrySetResult(recognition);
        };
        await fixture.Handler.ExecuteAsync(new SelectRecognitionImageCommand(), TestContext.Current.CancellationToken);
        fixture.Completed = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.NotNull(fixture.Completed.Result);
        return fixture;
      }
      catch
      {
        await fixture.DisposeAsync();
        throw;
      }
    }

    public async ValueTask DisposeAsync()
    {
      await Handler.DisposeAsync();
      annotations.Dispose();
      broker.Dispose();
      Directory.Delete(root, recursive: true);
    }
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

  private sealed class FixtureResultActionPlatform(Func<Task<string?>> pickPath) : IResultActionPlatform
  {
    public Task WriteClipboardAsync(RecognitionResultContent result, ResultCopyFormat format, CancellationToken cancellationToken) =>
      throw new NotSupportedException();
    public Task<string?> PickExportPathAsync(ResultExportFormat format, CancellationToken cancellationToken) =>
      pickPath().WaitAsync(cancellationToken);
    public Task<bool> ConfirmOverwriteAsync(string target, CancellationToken cancellationToken) => Task.FromResult(true);
  }

  private sealed class CallbackTimeProvider : TimeProvider
  {
    internal Action? Callback;
    internal TimeSpan Elapsed { get; set; }
    public override DateTimeOffset GetUtcNow()
    {
      Action? callback = Callback;
      Callback = null;
      callback?.Invoke();
      return DateTimeOffset.UtcNow + Elapsed;
    }
  }

  /// <summary>解码 PNG 像素（存储网格）：ResultImage 断言用。</summary>
  private static async Task<(byte[] Pixels, uint Width, uint Height)> DecodePngPixelsAsync(
    byte[] png)
  {
    using var stream = new InMemoryRandomAccessStream();
    using (var writer = new DataWriter(stream))
    {
      writer.WriteBytes(png);
      await writer.StoreAsync();
      writer.DetachStream();
    }
    stream.Seek(0);
    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
    byte[] pixels = (await decoder.GetPixelDataAsync(
      BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
      ExifOrientationMode.IgnoreExifOrientation,
      ColorManagementMode.DoNotColorManage)).DetachPixelData();
    return (pixels, decoder.PixelWidth, decoder.PixelHeight);
  }

  private sealed class FixedRecognitionInputs : IInputService, ISystemImportReader
  {
    internal Task<ImportedSystemContent?>? ObjectDrop { get; set; }

    public Task<ImportedSystemContent?> ReadPackageForImportAsync(
      Windows.ApplicationModel.DataTransfer.DataPackageView view, CancellationToken ct) =>
      ObjectDrop ?? Task.FromResult<ImportedSystemContent?>(null);

    public Task<ImportedSystemContent?> ReadClipboardForImportAsync(CancellationToken ct) =>
      throw new NotSupportedException();

    internal Func<Task<RecognitionInput?>>? Read { get; set; }

    public Task<RecognitionInput?> PickFileAsync(CancellationToken cancellationToken) => Acquire();

    public Task<RecognitionInput?> ReadClipboardAsync(CancellationToken cancellationToken) => Acquire();

    public Task<RecognitionInput?> CaptureScreenAsync(CancellationToken cancellationToken) => Acquire();

    public Task<RecognitionInput?> ReadDroppedFileAsync(
      string path, CancellationToken cancellationToken) => Acquire();

    private Task<RecognitionInput?> Acquire() => Read?.Invoke() ?? Task.FromResult<RecognitionInput?>(
      new RecognitionInput(RecognitionPng, "image/png", "file.png", "file"));
  }

  /// <summary>返回带 text_blocks（含 score/bbox）的纯文本结果。</summary>
  private sealed class PlainLinesInferenceClient : InferenceClientStub
  {
    public JsonElement[]? Blocks { get; init; }
    public JsonElement[]? ContentBlocks { get; init; }
    public bool NumericExport { get; init; }
    public Func<Wire.TableCellEditRequest, Wire.TableCellEditResponse>? TableEditor { get; init; }
    public Func<Wire.TableRangeEditRequest, Wire.TableCellEditResponse>? TableRangeEditor { get; init; }

    public override Task<Wire.TableCellEditResponse> EditTableCellsAsync(Wire.TableRangeEditRequest request, CancellationToken cancellationToken) =>
      Task.FromResult(TableRangeEditor!(request));
    public int FigureReads { get; private set; }
    public Func<CancellationToken, Task<byte[]>>? ReadFigure { get; init; }

    public override Task<byte[]> FetchResultAssetAsync(string jobId, string itemId, string assetId, CancellationToken ct) =>
      assetId == "figure" && ++FigureReads == 1 ? ReadFigure?.Invoke(ct) ?? Task.FromResult(RecognitionPng)
        : throw new IOException("The source job is no longer available.");

    internal Task? PendingEdit { get; init; }

    public override async Task<Wire.TableCellEditResponse> EditTableCellAsync(Wire.TableCellEditRequest request, CancellationToken cancellationToken)
    {
      if (PendingEdit is { } pending) await pending.WaitAsync(cancellationToken);
      return TableEditor!(request);
    }
    public Task<ExportResult>? ExportReceipt { get; set; }
    public bool IncompleteExport { get; set; }
    public ExportRequest? ExportRequest { get; private set; }

    public override Task<ExportResult> ExportAsync(ExportRequest request, CancellationToken cancellationToken)
    {
      ExportRequest = request;
      return ExportReceipt ?? Task.FromResult(new ExportResult(request.OutputPath, 1, Incomplete: IncompleteExport));
    }

    public override Task<VibeOCR.Runtime.Contracts.Generated.Wire.Health> GetHealthAsync(
      CancellationToken cancellationToken) => Task.FromResult(new VibeOCR.Runtime.Contracts.Generated.Wire.Health
      {
        SchemaVersion = 2, InstanceId = "lines-test", ProtocolVersion = 2,
        Ready = true, Draining = false, Capabilities = (TableRangeEditor is not null ? new[] { "ocr.table-range-edit.v1" }
          : TableEditor is null ? Array.Empty<string>() : new[] { "ocr.table-cell-edit.v1" })
          .Concat(NumericExport ? ["export.xlsx-numeric.v1"] : Array.Empty<string>()).ToArray(),
      });

    public override Task<SettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken) =>
      Task.FromResult(new SettingsSnapshot());

    public override Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken) => Task.FromResult(new JobRef
      {
        JobId = "job-lines",
        Items =
        (JobItem[])[
          new JobItem
          {
            ItemId = "it-0",
            ClientItemKey = request.Items[0].ClientItemKey,
            Ordinal = 0,
            DisplayName = request.Items[0].DisplayName,
            State = ItemState.Queued,
          },
        ],
      });

    public override Task<JobCommandResult> CommandAsync(JobCommand command, CancellationToken cancellationToken) =>
      Task.FromResult(new JobCommandResult(command.CommandId, command.Kind, CancelMode.Cooperative, null));

    internal bool ConfirmedCancel { get; set; }
    internal Func<CancellationToken, Task>? BeforeObserve { get; set; }

    public override Task<JobUpdate> ObserveAsync(
      string jobId,
      int afterSequence,
      CancellationToken cancellationToken) => ObserveAfterAsync(new JobUpdate
      {
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Interactive,
          State = JobState.Completed,
        },
        Events = Array.Empty<StageEvent>(),
        Outcomes =
        (ItemOutcome[])[
          new ItemOutcome
          {
            ItemId = "it-0",
            State = ItemState.Succeeded,
            Attempt = 1,
            PayloadType = "ocr.v1",
            Payload = new Dictionary<string, JsonElement>
            {
              ["content_list"] = JsonSerializer.SerializeToElement(ContentBlocks ?? []),
              ["raw_text"] = JsonSerializer.SerializeToElement("第一段行一\n第二段行二"),
              ["markdown_text"] = JsonSerializer.SerializeToElement("第一段行一\n第二段行二"),
              ["text_blocks"] = Blocks is not null ? JsonSerializer.SerializeToElement(Blocks) : JsonSerializer.SerializeToElement(new object[]
              {
                new { text = "第一段行一", score = 0.9, bbox = new[] { 10, 10, 200, 30 } },
                new { text = "第二段行二", score = 0.5, bbox = new[] { 10, 34, 200, 54 } },
              }),
            },
          },
        ],
        ThroughSequence = afterSequence,
      }, cancellationToken);

    private async Task<JobUpdate> ObserveAfterAsync(JobUpdate completed, CancellationToken cancellationToken)
    {
      if (BeforeObserve is not { } wait) return completed;
      await wait(cancellationToken);
      if (!ConfirmedCancel) return completed;
      return completed with
      {
        Snapshot = completed.Snapshot with { State = JobState.Cancelled },
        Outcomes = (ItemOutcome[])[new ItemOutcome { ItemId = "it-0", State = ItemState.Cancelled, Attempt = 1 }],
      };
    }
  }

  private sealed class RecordingLinesClipboard : IStructuredClipboardPlatform
  {
    public string? Text { get; private set; }

    public Task WriteTableAsync(string tsv, string html, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("lines results never write tables.");

    public Task WriteTextAsync(string text, CancellationToken cancellationToken)
    {
      Text = text;
      return Task.CompletedTask;
    }
  }

  [Fact]
  public async Task BatchCompletedItemPublishesStructuredResultAndCopiesNatively()
  {
    string resourceRoot = Path.Combine(
      Path.GetTempPath(), $"vibeocr-structured-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      string png = CreateTempPng();
      var client = new StructuredOutcomeInferenceClient();
      var deferred = new VibeOCR.App.Inference.DeferredInferenceClient();
      deferred.Attach(client);
      var batch = new BatchViewModel(deferred, new DiskBatchFileSource());
      batch.AddFiles((string[])[png]);
      await batch.StartAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      var clipboard = new RecordingStructuredClipboard();
      await using var handler = new DesktopWorkbenchCommandHandler(
        static () => throw new InvalidOperationException(),
        () => batch,
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        new DiagnosticsViewModel("test", new PrerequisiteReport([])),
        broker,
        resourceRoot,
        static () => 0,
        annotationStore,
        structuredClipboard: clipboard);

      WorkbenchCommandOutcome outcome = await handler.ExecuteAsync(
        new SetBatchWindowCommand(0),
        TestContext.Current.CancellationToken);

      BatchWorkbenchState state = Assert.IsType<BatchWorkbenchState>(
        Assert.Single(outcome.States));
      WorkbenchResourceReference? structured = Assert.Single(state.Items!)
        .StructuredResult;
      Assert.NotNull(structured);
      Assert.Equal("application/json; charset=utf-8", structured.MediaType);
      // 查看结果与复制表格/公式均无需读取图片。
      Assert.Equal(0, client.AssetFetches);

      WorkbenchCommandOutcome tableCopy = await handler.ExecuteAsync(
        new CopyStructuredResultCommand(structured!.Url, 0, "table"),
        TestContext.Current.CancellationToken);
      Assert.Null(tableCopy.Error);
      Assert.NotNull(clipboard.Tsv);
      Assert.Contains("'=SUM(A1)", clipboard.Tsv);
      Assert.Contains("<th rowspan=\"2\" colspan=\"1\">中文</th>", clipboard.Html);

      WorkbenchCommandOutcome latexCopy = await handler.ExecuteAsync(
        new CopyStructuredResultCommand(structured!.Url, 1, "latex"),
        TestContext.Current.CancellationToken);
      Assert.Null(latexCopy.Error);
      Assert.Equal("\\frac{1}{2}", clipboard.Text);
      Assert.True(broker.Revoke(new WorkbenchResourceLease(new Uri(structured.Url), DateTimeOffset.MaxValue)));
      WorkbenchCommandOutcome revoked = await handler.ExecuteAsync(
        new CopyStructuredResultCommand(structured.Url, 0, "table"),
        TestContext.Current.CancellationToken);
      Assert.Equal("desktop_command_failed", revoked.Error?.Code);
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Fact]
  public async Task PdfOcrPagePublishesStructuredResultForTheVisibleWindow()
  {
    string resourceRoot = Path.Combine(
      Path.GetTempPath(), $"vibeocr-structured-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      var client = new StructuredOutcomeInferenceClient();
      var pdf = new PdfViewModel(client, new PickerFreePdfFileSource());
      await pdf.OpenPathAsync("doc.pdf", TestContext.Current.CancellationToken);
      await pdf.StartOcrAsync([0], overwrite: false, TestContext.Current.CancellationToken);
      Assert.Equal(PdfPageState.Done, pdf.Pages[0].State);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      var clipboard = new RecordingStructuredClipboard();
      await using var handler = new DesktopWorkbenchCommandHandler(
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        () => pdf,
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        new DiagnosticsViewModel("test", new PrerequisiteReport([])),
        broker,
        resourceRoot,
        static () => 0,
        annotationStore,
        structuredClipboard: clipboard);

      var ready = new TaskCompletionSource<PdfWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
      handler.StateChanged += state =>
      {
        if (state is PdfWorkbenchState pdfState && pdfState.Pages?.Single().StructuredResult is not null)
          ready.TrySetResult(pdfState);
      };
      WorkbenchCommandOutcome outcome = await handler.ExecuteAsync(
        new SetCurrentPdfPageCommand(0),
        TestContext.Current.CancellationToken);
      Assert.Null(outcome.Error);

      PdfWorkbenchState state = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      WorkbenchResourceReference? structured = Assert.Single(state.Pages!).StructuredResult;
      Assert.NotNull(structured);
      Assert.Equal(0, client.AssetFetches);

      WorkbenchCommandOutcome latexCopy = await handler.ExecuteAsync(
        new CopyStructuredResultCommand(structured!.Url, 1, "latex"),
        TestContext.Current.CancellationToken);
      Assert.Null(latexCopy.Error);
      Assert.Equal("\\frac{1}{2}", clipboard.Text);
      Assert.True(broker.Revoke(new WorkbenchResourceLease(new Uri(structured.Url), DateTimeOffset.MaxValue)));
      WorkbenchCommandOutcome revoked = await handler.ExecuteAsync(
        new CopyStructuredResultCommand(structured.Url, 0, "table"),
        TestContext.Current.CancellationToken);
      Assert.Equal("desktop_command_failed", revoked.Error?.Code);
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Fact]
  public async Task StructuredCopyFailsClosedForUnknownResourcesAndStaleBlocks()
  {
    string resourceRoot = Path.Combine(
      Path.GetTempPath(), $"vibeocr-structured-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = new DesktopWorkbenchCommandHandler(
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        static () => throw new InvalidOperationException(),
        new DiagnosticsViewModel("test", new PrerequisiteReport([])),
        broker,
        resourceRoot,
        static () => 0,
        annotationStore,
        structuredClipboard: new RecordingStructuredClipboard());

      WorkbenchCommandOutcome unknown = await handler.ExecuteAsync(
        new CopyStructuredResultCommand(
          "https://app.vibeocr/__resource/0123456789abcdef0123456789abcdef", 0, "table"),
        TestContext.Current.CancellationToken);
      Assert.Equal("desktop_command_failed", unknown.Error?.Code);
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Fact]
  public async Task TransientAssetFetchFailuresDegradePerImageWithoutFailingTheResult()
  {
    string resourceRoot = Path.Combine(
      Path.GetTempPath(), $"vibeocr-structured-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      string png = CreateTempPng();
      // 逐图降级：瞬断传输/类型化传输错误/非受控 PNG/网关脱离都只把该图
      // 标记为不可用；旧实现会让 HttpRequestException 等直接透出，把
      // 已成功的识别误报成整次失败。
      var client = new AssetFaultInferenceClient((assetId, _) => assetId switch
      {
        "asset-http" => Task.FromException<byte[]>(
          new HttpRequestException("connection reset")),
        "asset-runtime" => Task.FromException<byte[]>(
          new VibeOCR.Runtime.Client.RuntimeClientException(
            HttpV2ErrorCode.InternalError, "runtime asset call failed", retryable: true)),
        "asset-invalid" => Task.FromException<byte[]>(
          new InvalidDataException("Result asset is not a bounded PNG.")),
        "asset-detached" => Task.FromException<byte[]>(
          new VibeOCR.App.Inference.InferenceClientNotAttachedException("not attached")),
        "asset-timeout" => Task.FromException<byte[]>(new TaskCanceledException(
          "HTTP request timed out", new TimeoutException(), CancellationToken.None)),
        _ => Task.FromResult(AssetPng),
      })
      {
        Blocks =
        (object[])[
          Block("asset-http"),
          Block("asset-runtime"),
          Block("asset-invalid"),
          Block("asset-detached"),
          Block("asset-timeout"),
          new
          {
            type = "image",
            image = new
            {
              available = true,
              job_id = "job-1",
              item_id = "it-0",
              resource = LeakResource,
            },
          },
          Block("asset-ok"),
        ],
      };
      var deferred = new VibeOCR.App.Inference.DeferredInferenceClient();
      deferred.Attach(client);
      var batch = new BatchViewModel(deferred, new DiskBatchFileSource());
      batch.AddFiles((string[])[png]);
      await batch.StartAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = CreateBatchStructuredHandler(
        () => batch, resourceRoot, broker, annotationStore);

      WorkbenchCommandOutcome outcome = await handler.ExecuteAsync(
        new SetBatchWindowCommand(0),
        TestContext.Current.CancellationToken);
      Assert.Null(outcome.Error);
      WorkbenchResourceReference? structured = Assert.Single(
        Assert.IsType<BatchWorkbenchState>(Assert.Single(outcome.States)).Items!)
        .StructuredResult;
      Assert.NotNull(structured);
      Assert.Equal(0, client.AssetFetches);

      using JsonDocument document = await ReadStructuredJsonAsync(broker, structured!.Url);
      JsonElement root = document.RootElement;
      foreach (int index in new[] { 0, 1, 2, 3, 4 })
      {
        string failed = root[index].GetProperty("image").GetProperty("resource").GetProperty("url").GetString()!;
        await Assert.ThrowsAsync<WorkbenchResourceAccessException>(async () =>
          await broker.OpenAsync(new Uri(failed), TestContext.Current.CancellationToken));
      }
      // 缺 asset id：wire 原样携带的不可信 resource 不得透传。
      JsonElement unbound = root[5].GetProperty("image");
      Assert.False(unbound.TryGetProperty("resource", out _));
      // 取回成功：宿主权威 resource 覆盖 wire 副本。
      JsonElement replaced = root[6].GetProperty("image");
      Assert.True(replaced.GetProperty("available").GetBoolean());
      string url = replaced.GetProperty("resource").GetProperty("url").GetString()!;
      var uri = new Uri(url);
      Assert.Equal("https", uri.Scheme);
      Assert.Equal("app.vibeocr", uri.Host);
      Assert.StartsWith("/__resource/", uri.AbsolutePath);
      Assert.NotEqual(LeakUrl, url);
      await using WorkbenchResourceResponse loaded = await broker.OpenAsync(uri, TestContext.Current.CancellationToken);
      Assert.Equal(AssetPng.Length, loaded.ContentLength);
      Assert.Equal(6, client.AssetFetches);
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  [Fact]
  public async Task CancelledAssetFetchStillPropagates()
  {
    string resourceRoot = Path.Combine(
      Path.GetTempPath(), $"vibeocr-structured-{Guid.NewGuid():N}");
    Directory.CreateDirectory(resourceRoot);
    try
    {
      string png = CreateTempPng();
      var client = new AssetFaultInferenceClient((_, cancellationToken) =>
        Task.FromException<byte[]>(new OperationCanceledException(cancellationToken)))
      {
        Blocks = (object[])[Block("asset-cancel")],
      };
      var deferred = new VibeOCR.App.Inference.DeferredInferenceClient();
      deferred.Attach(client);
      var batch = new BatchViewModel(deferred, new DiskBatchFileSource());
      batch.AddFiles((string[])[png]);
      await batch.StartAsync(TestContext.Current.CancellationToken);
      using var broker = new WorkbenchResourceBroker(resourceRoot);
      using var annotationStore = new WorkbenchAnnotationStore(resourceRoot);
      await using var handler = CreateBatchStructuredHandler(
        () => batch, resourceRoot, broker, annotationStore);

      // 预览失败不改变任务完成状态，已撤销的文档请求仍传播取消。
      CancellationToken ct = TestContext.Current.CancellationToken;
      var window = Assert.IsType<BatchWorkbenchState>(Assert.Single(
        (await handler.ExecuteAsync(new SetBatchWindowCommand(0), ct)).States));
      using JsonDocument json = await ReadStructuredJsonAsync(broker, window.Items![0].StructuredResult!.Url);
      string url = json.RootElement[0].GetProperty("image").GetProperty("resource").GetProperty("url").GetString()!;
      await Assert.ThrowsAsync<WorkbenchResourceAccessException>(async () =>
        await broker.OpenAsync(new Uri(url), ct));
      using var document = CancellationTokenSource.CreateLinkedTokenSource(ct);
      await document.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        await broker.OpenAsync(new Uri(url), document.Token));
      Assert.False(window.IsRunning);
      Assert.Equal(1, window.CompletedCount);
    }
    finally
    {
      Directory.Delete(resourceRoot, recursive: true);
    }
  }

  private const string LeakUrl = "https://untrusted.example/leak.png";

  /// <summary>批量结构化发布路径的公共构造：仅 batch factory 因测试而异。</summary>
  private static DesktopWorkbenchCommandHandler CreateBatchStructuredHandler(
    Func<BatchViewModel> batchFactory,
    string resourceRoot,
    WorkbenchResourceBroker broker,
    WorkbenchAnnotationStore annotationStore) => new(
    static () => throw new InvalidOperationException(),
    batchFactory,
    static () => throw new InvalidOperationException(),
    static () => throw new InvalidOperationException(),
    static () => throw new InvalidOperationException(),
    static () => throw new InvalidOperationException(),
    static () => throw new InvalidOperationException(),
    new DiagnosticsViewModel("test", new PrerequisiteReport([])),
    broker,
    resourceRoot,
    static () => 0,
    annotationStore,
    structuredClipboard: new RecordingStructuredClipboard());

  private static object LeakResource => new
  {
    url = LeakUrl,
    mediaType = "image/png",
    byteLength = 4,
  };

  private static object Block(string assetId) => new
  {
    type = "image",
    image = new
    {
      available = true,
      job_id = "job-1",
      item_id = "it-0",
      asset_id = assetId,
      resource = LeakResource,
    },
  };

  private static async Task<JsonDocument> ReadStructuredJsonAsync(
    WorkbenchResourceBroker broker,
    string url)
  {
    await using WorkbenchResourceResponse resource = await broker.OpenAsync(
      new Uri(url), TestContext.Current.CancellationToken);
    return await JsonDocument.ParseAsync(
      resource.Content, cancellationToken: TestContext.Current.CancellationToken);
  }

  private static string CreateTempPng()
  {
    string path = Path.Combine(
      Path.GetTempPath(), $"vibeocr-structured-{Guid.NewGuid():N}.png");
    File.WriteAllBytes(path, [1, 2, 3]);
    return path;
  }

  private sealed class DiskBatchFileSource : IBatchFileSource
  {
    public Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<string>>([]);

    public Task<(byte[] Data, string MediaType)> ReadAsync(
      string path, CancellationToken cancellationToken) =>
      Task.FromResult((File.ReadAllBytes(path), "image/png"));
  }

  private sealed class PickerFreePdfFileSource : IPdfFileSource
  {
    public Task<string?> PickFileAsync(CancellationToken cancellationToken) =>
      Task.FromResult<string?>(null);
  }

  /// <summary>
  /// Fake supervisor returning one structured outcome (table + formula +
  /// authorized image asset) for every submitted item.
  /// </summary>
  private class StructuredOutcomeInferenceClient : InferenceClientStub
  {
    protected IReadOnlyList<JobItem> _items = [];

    public int AssetFetches { get; protected set; }

    public override Task<JobRef> SubmitAsync(
      SubmitRequest request,
      IReadOnlyDictionary<string, SubmitUpload> uploads,
      CancellationToken cancellationToken)
    {
      _items = request.Items.Select((item, index) => new JobItem
      {
        ItemId = $"it-{index}",
        ClientItemKey = item.ClientItemKey,
        Ordinal = item.Ordinal,
        DisplayName = item.DisplayName,
        State = ItemState.Queued,
      }).ToArray();
      return Task.FromResult(new JobRef
      {
        JobId = "job-1",
        Items = _items,
      });
    }

    public override Task<JobUpdate> ObserveAsync(
      string jobId,
      int afterSequence,
      CancellationToken cancellationToken) => Task.FromResult(new JobUpdate
      {
        Events = [],
        ThroughSequence = afterSequence + 1,
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Background,
          State = JobState.Completed,
          Items = _items,
          EventSequence = afterSequence + 1,
        },
        Outcomes = _items.Select(item => new ItemOutcome
        {
          ItemId = item.ItemId,
          State = ItemState.Succeeded,
          Attempt = 1,
          PayloadType = "ocr.v1",
          Payload = StructuredPayload(),
        }).ToArray(),
      });

    public override Task<byte[]> FetchResultAssetAsync(
      string jobId, string itemId, string assetId, CancellationToken cancellationToken)
    {
      AssetFetches++;
      return Task.FromResult(AssetPng);
    }

    public override Task<PdfSessionOpenResult> OpenPdfSessionAsync(
      string path, string? password, CancellationToken cancellationToken) =>
      Task.FromResult(new PdfSessionOpenResult("session-1", 1, path));

    public override Task<byte[]> RenderPdfPageAsync(
      string sessionId, int page, int size, CancellationToken cancellationToken) =>
      Task.FromResult(TestPng);

    private static Dictionary<string, JsonElement> StructuredPayload() => new()
    {
      ["raw_text"] = JsonSerializer.SerializeToElement("结构化结果"),
      ["content_list"] = JsonSerializer.SerializeToElement(new object[]
      {
        new
        {
          type = "table",
          table = new
          {
            schema_version = 1,
            row_count = 2,
            column_count = 2,
            cells = new object[]
            {
              new { row = 0, column = 0, rowspan = 2, colspan = 1, text = "中文", is_header = true },
              new { row = 0, column = 1, rowspan = 1, colspan = 1, text = "=SUM(A1)" },
              new { row = 1, column = 1, rowspan = 1, colspan = 1, text = "值" },
            },
          },
        },
        new { type = "formula", text = "\\frac{1}{2}" },
        new
        {
          type = "image",
          image = new { available = true, job_id = "job-1", item_id = "it-0", asset_id = "asset-1" },
        },
      }),
    };
  }

  /// <summary>
  /// Reuses <see cref="StructuredOutcomeInferenceClient"/>'s submit/items
  /// fixture; outcome blocks and result-asset fetch faults are configurable.
  /// </summary>
  private sealed class AssetFaultInferenceClient(
    Func<string, CancellationToken, Task<byte[]>> fetch)
    : StructuredOutcomeInferenceClient
  {
    public IReadOnlyList<object> Blocks { get; init; } = [];

    public override Task<JobUpdate> ObserveAsync(
      string jobId,
      int afterSequence,
      CancellationToken cancellationToken) => Task.FromResult(new JobUpdate
      {
        Events = [],
        ThroughSequence = afterSequence + 1,
        Snapshot = new JobSnapshot
        {
          JobId = jobId,
          Kind = JobKind.Recognition,
          Priority = JobPriority.Background,
          State = JobState.Completed,
          Items = _items,
          EventSequence = afterSequence + 1,
        },
        Outcomes = _items.Select(item => new ItemOutcome
        {
          ItemId = item.ItemId,
          State = ItemState.Succeeded,
          Attempt = 1,
          PayloadType = "ocr.v1",
          Payload = new Dictionary<string, JsonElement>
          {
            ["raw_text"] = JsonSerializer.SerializeToElement("结构化结果"),
            ["content_list"] = JsonSerializer.SerializeToElement(Blocks),
          },
        }).ToArray(),
      });

    public override Task<byte[]> FetchResultAssetAsync(
      string jobId, string itemId, string assetId, CancellationToken cancellationToken)
    {
      AssetFetches++;
      return fetch(assetId, cancellationToken);
    }
  }

  private sealed class RecordingStructuredClipboard : IStructuredClipboardPlatform
  {
    public int TextWrites { get; private set; }
    public string? Tsv { get; private set; }
    public string? Html { get; private set; }
    public string? Text { get; private set; }

    public Task WriteTableAsync(string tsv, string html, CancellationToken cancellationToken)
    {
      Tsv = tsv;
      Html = html;
      return Task.CompletedTask;
    }

    public Task WriteTextAsync(string text, CancellationToken cancellationToken)
    {
      TextWrites++;
      Text = text;
      return Task.CompletedTask;
    }
  }
}
