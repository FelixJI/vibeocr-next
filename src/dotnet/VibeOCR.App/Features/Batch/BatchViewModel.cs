using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using VibeOCR.App.Features.Pdf;
using VibeOCR.App.Inference;
using VibeOCR.App.Features.Recognition;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;

namespace VibeOCR.App.Features.Batch;

public sealed class BatchViewModel(
    IInferenceClient inference,
    IBatchFileSource files) : INotifyPropertyChanged
{
    private readonly InferenceJobRunner _jobs = new(inference);
    private readonly object _counterLock = new();
    private BatchRun? _run;
    private long _generation;
    private bool _isRunning;
    private int _completedCount;
    private int _failedCount;
    private RecognitionModeOption? _recognitionMode;
    private MineruConfig? _mineruConfig;
    private string? _taskModeId;
    private PaddleModeOptions? _options;
    private bool _mineruFlashTierAvailable;
    private VlRegionPreference? _vlDocumentPreference;
    internal string? PdfRuntimeSettings { get; set; }

    private sealed record BatchRun(CancellationTokenSource Cancellation)
    {
        public bool AwaitingJob { get; set; }
    }

    /// <summary>队列中是否存在原生 Office 文档（决定是否需要 flash 组）。</summary>
    public bool HasNativeOfficeInputs => Items.Any(item => BatchCommands.IsNativeOfficeDocument(item.Path));

    /// <summary>当前绑定模式是否为 MinerU 文档解析。</summary>
    public bool IsMineruDocumentMode => _recognitionMode?.PipelineId == "MinerU";

    /// <summary>运行环境目录声明的 flash 档可用性（随模式绑定冻结）。</summary>
    public bool MineruFlashTierAvailable => _mineruFlashTierAvailable;

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<BatchItemViewModel> Items { get; } = [];
    public bool IsRunning { get => _isRunning; private set => Set(ref _isRunning, value); }
    public int CompletedCount { get => _completedCount; private set => Set(ref _completedCount, value); }
    public int FailedCount { get => _failedCount; private set => Set(ref _failedCount, value); }
    public int TotalCount => Items.Count;
    internal event Action<string>? ModelProgress;
    public string Progress => $"{CompletedCount + FailedCount}/{TotalCount}";

    /// <summary>
    /// 绑定批量识别模式及其类型化 MinerU 4 配置；mineru_document 批量任务
    /// 必须携带目录默认 tier 的 typed 配置，不发送遗留 engine 选项。
    /// taskModeId 是用户显式选择的模式 id：非空而 mode 为 null（目录缺失/
    /// 环境切换）时 StartAsync 必须拒绝，不静默回退通用文字 OCR。
    /// 选项原样冻结，提交时按绑定模式严格 ToWire：不支持或越界字段明确
    /// 拒绝整批提交，不静默丢弃（#110 AC2）。
    /// mineruFlashTierAvailable 来自 mineru_config_catalog：原生 Office
    /// 文档仅 flash 档可整篇解析，可用时成组提交，不可用时按文件拒绝。
    /// </summary>
    public void SetRecognitionMode(
        RecognitionModeOption? mode,
        MineruConfig? mineruConfig = null,
        PaddleModeOptions? options = null,
        string? taskModeId = null,
        bool mineruFlashTierAvailable = false, VlRegionPreference? vlDocumentPreference = null)
    {
        _options = mode is null ? null : options;
        _recognitionMode = mode;
        _mineruConfig = mode is null ? null : mineruConfig;
        _taskModeId = taskModeId;
        _mineruFlashTierAvailable = mode is null ? false : mineruFlashTierAvailable;
        _vlDocumentPreference = mode?.Id == RecognitionModeCatalog.VlDocumentModeId ? vlDocumentPreference ?? new() : null;
    }

    public void AddFiles(IEnumerable<string> paths)
    {
        var known = Items.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths.Select(Path.GetFullPath)) if (known.Add(path)) Items.Add(new BatchItemViewModel(path));
        NotifyQueue();
    }

    public void SetPageRange(Guid id, string? range)
    {
        if (IsRunning) throw new InvalidOperationException("识别期间不能修改页码范围。");
        BatchItemViewModel item = Items.Single(entry => entry.Id == id);
        string? selected = string.IsNullOrWhiteSpace(range) ? null : PageRangeSelection.Validate(range);
        if (BatchCommands.IsNativeOfficeDocument(item.Path) && selected is not (null or "all"))
            throw new ArgumentException("Office 文档由 MinerU 整篇解析；如需按页识别，请先转换为 PDF。");
        if (item.PageRange == selected) return;
        item.PageRange = selected;
        if (item.State == BatchItemState.OwnershipUnknown) return;
        item.Reset();
        CompletedCount = Items.Count(entry => entry.State == BatchItemState.Completed);
        FailedCount = Items.Count(entry => entry.State == BatchItemState.Failed);
        NotifyQueue();
    }

    public async Task PickFilesAsync(CancellationToken cancellationToken) => AddFiles(await files.PickFilesAsync(cancellationToken));
    public void Move(Guid id, int delta) { int from = Items.ToList().FindIndex(item => item.Id == id); int to = Math.Clamp(from + delta, 0, Items.Count - 1); if (from >= 0 && from != to) Items.Move(from, to); }
    public void Remove(Guid id)
    {
        BatchItemViewModel? item = Items.FirstOrDefault(entry => entry.Id == id);
        if (item is null || item.State == BatchItemState.Running) return;
        Items.Remove(item);
        CompletedCount = Items.Count(entry => entry.State == BatchItemState.Completed);
        FailedCount = Items.Count(entry => entry.State == BatchItemState.Failed);
        NotifyQueue();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_run is not null || IsRunning) throw new InvalidOperationException("A batch is already running.");
        if (_taskModeId is not null && _recognitionMode is null)
        {
            throw new RecognitionModeUnavailableException(
                $"批量任务识别模式 {_taskModeId} 在当前环境不可用，已拒绝按通用文字识别执行；请在设置中检查运行环境后重试。");
        }
        RecognitionModeOption? mode = _recognitionMode;
        string pipeline = mode?.PipelineId ?? "OCR";
        OcrEngine? engine = mode?.Engine;
        MineruConfig? mineru = _mineruConfig;
        bool flashAvailable = _mineruFlashTierAvailable;
        // 提交冻结点（读取文件 await 前）：按绑定的模式对原始 typed 选项
        // 严格 ToWire；不支持或越界字段明确拒绝整批提交并按既有条目失败
        // seam 呈现精确原因，不静默丢弃后仍提交（#110 AC2）。
        IReadOnlyDictionary<string, JsonElement>? options;
        try
        {
            options = _vlDocumentPreference?.ToWire(mode!) ?? _options?.ToWire(mode!);
        }
        catch (ArgumentException error)
        {
            FailedCount = 0;
            foreach (BatchItemViewModel item in Items.Where(
                item => item.State is BatchItemState.Pending or BatchItemState.Failed or BatchItemState.Cancelled))
            {
                item.Error = $"INVALID_MODE_OPTIONS: {error.Message}";
                item.State = BatchItemState.Failed;
                IncrementFailed();
            }
            return;
        }
        var pdfSelection = new BatchPdfSelection(pipeline, engine,
            JsonSerializer.Serialize(options?.OrderBy(option => option.Key, StringComparer.Ordinal)), PdfRuntimeSettings);
        BatchItemViewModel[] candidates = Items.Where(item => item.State is BatchItemState.Pending or BatchItemState.Failed or BatchItemState.Cancelled).ToArray();
        CompletedCount = Items.Count(item => item.State == BatchItemState.Completed);
        FailedCount = 0;
        // 提交冻结点按文件门禁：文档不进图片解码引擎，原生 Office 仅在
        // flash 档可用且无页范围限制时可提交，未知扩展名按文件失败；拖放
        // 路径没有挑选器过滤，单个坏输入不能炸掉整批。
        List<(BatchItemViewModel Item, string Range, bool Pdf, bool Office)> runnable = [];
        foreach (BatchItemViewModel item in candidates)
        {
            bool pdf = Path.GetExtension(item.Path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
            bool office = BatchCommands.IsNativeOfficeDocument(item.Path);
            string range = item.PageRange ?? (pipeline == "MinerU" && pdf ? mineru?.PageRange : null) ?? "all";
            string? rejection = BatchCommands.DescribeInputRejection(
                item.Path,
                pipeline,
                office && flashAvailable ? MineruTier.Flash : mineru?.Tier,
                range);
            if (rejection is null)
            {
                runnable.Add((item, range, pdf, office));
            }
            else
            {
                item.Reset();
                item.Error = rejection;
                item.State = BatchItemState.Failed;
                IncrementFailed();
            }
        }
        if (runnable.Count == 0) { NotifyProgress(); return; }
        BatchItemViewModel[] pending = runnable.Select(input => input.Item).ToArray();

        // 原生格式分组：原生 Office 仅 flash 档可整篇解析，PDF/图片全档可用。
        // 页码范围不同的文件分别提交，PDF/图片保持用户选定的档位。
        var groups = runnable.GroupBy(input => (
            Office: pipeline == "MinerU" && input.Office,
            Range: pipeline == "MinerU" && input.Pdf ? input.Range : "all")).ToArray();

        long generation = Interlocked.Increment(ref _generation);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var run = new BatchRun(cancellation);
        bool IsCurrentRun() => generation == Volatile.Read(ref _generation);
        CancellationToken token = cancellation.Token;
        _run = run;
        try
        {
            IsRunning = true;
            if (!IsCurrentRun()) return;
            foreach (BatchItemViewModel item in pending)
            {
                if (item.PdfPages?.Selection == pdfSelection)
                {
                    item.Error = null;
                    item.State = BatchItemState.Pending;
                }
                else item.Reset();
            }
            foreach (var group in groups)
            {
                if (!IsCurrentRun()) return;
                token.ThrowIfCancellationRequested();
                MineruConfig? config = group.Key.Office ? WithFlashTier(mineru) : mineru;
                if (config is not null) config = config with { PageRange = group.Key.Range };
                var inputs = new List<InferenceUploadInput>();
                var inputPages = new Dictionary<Guid, (string Key, int Page)[]>();
                foreach (var (item, range, _, _) in group)
                {
                    if (!IsCurrentRun()) return;
                    token.ThrowIfCancellationRequested();
                    item.State = BatchItemState.Running;
                    try
                    {
                        (InferenceUploadInput Input, int Page)[] prepared = await PrepareInputsAsync(
                            item, pdfSelection, range, token);
                        if (!IsCurrentRun()) return;
                        token.ThrowIfCancellationRequested();
                        if (prepared.Length == 0)
                        {
                            FailItem(item, item.Error ?? "没有可识别的 PDF 页面。");
                            continue;
                        }
                        inputs.AddRange(prepared.Select(entry => entry.Input));
                        inputPages[item.Id] = prepared.Select(entry => (entry.Input.ClientItemKey, entry.Page)).ToArray();
                    }
                    catch (Exception error) when (IsJobFailure(error) ||
                        error is ArgumentException or InvalidDataException or UnauthorizedAccessException)
                    {
                        if (!IsCurrentRun()) return;
                        token.ThrowIfCancellationRequested();
                        FailItem(item, error is IOException or ArgumentException or InvalidDataException or
                            UnauthorizedAccessException ? error.Message : JobFailureMessage(error));
                    }
                }
                if (inputs.Count == 0) continue;

                var outcomes = new Dictionary<string, ItemOutcome>(StringComparer.Ordinal);
                var byPageKey = inputPages.SelectMany(entry => entry.Value.Select(page => (Page: page, ItemId: entry.Key)))
                    .ToDictionary(entry => entry.Page.Key, entry => (entry.ItemId, entry.Page.Page), StringComparer.Ordinal);
                var byItemId = group.ToDictionary(input => input.Item.Id, input => input.Item);
                InferenceJobRun job;
                run.AwaitingJob = true;
                try
                {
                    job = await _jobs.RunRecognitionAsync(
                        pipeline, JobPriority.Background, inputs, options, token, engine,
                        mineru: pipeline == "MinerU" ? config : null,
                        progress: snapshot =>
                        {
                            if (IsCurrentRun() && !token.IsCancellationRequested &&
                                RecognitionOutcomeMapper.ModelProgress(snapshot) is { } message)
                                ModelProgress?.Invoke(message);
                        },
                        outcomeObserved: (key, outcome) =>
                        {
                            if (!IsCurrentRun()) return;
                            var (id, page) = byPageKey[key];
                            BatchItemViewModel item = byItemId[id];
                            outcomes[key] = outcome;
                            if (item.State != BatchItemState.Running) return;
                            if (item.PdfPages is { } pdf && outcome.State == ItemState.Succeeded &&
                                !pdf.Succeeded.ContainsKey(page))
                            {
                                try
                                {
                                    RecognizeResponse result = RecognitionOutcomeMapper.ToResponse(outcome, pipeline);
                                    ValidatePageBlocks(result.ContentBlocks);
                                    ValidatePageBlocks(result.RawBlocks);
                                    pdf.Succeeded.Add(page, result);
                                    pdf.ProjectionPending = true;
                                }
                                catch (Exception error) when (error is JsonException or InvalidOperationException)
                                {
                                    item.Error ??= $"第 {page + 1} 页：{nameof(HttpV2ErrorCode.ProtocolMismatch)}";
                                }
                                NotifyProgress();
                            }
                            if (inputPages[id].All(page => outcomes.ContainsKey(page.Key)))
                                ApplyFileOutcomes(item, inputPages[id], outcomes, pipeline);
                        });
                }
                finally
                {
                    run.AwaitingJob = false;
                }
                if (!IsCurrentRun()) return;
                if (job.Snapshot.State is JobState.Cancelled)
                {
                    // 先保留已提交组的真实结局；取消只补齐未提交的后续组。
                    CancelUnfinished(pending);
                    NotifyProgress();
                    return;
                }
            }
            NotifyProgress();
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested || error.InnerException is not TimeoutException)
        {
            if (IsCurrentRun()) CancelUnfinished(pending);
        }
        catch (RecognitionJobOwnershipException error)
        {
            if (!IsCurrentRun()) return;
            foreach (BatchItemViewModel item in pending.Where(item => item.State == BatchItemState.Running))
            {
                item.Error = error.Message;
                item.State = BatchItemState.OwnershipUnknown;
            }
            if (token.IsCancellationRequested) CancelUnfinished(pending);
        }
        catch (Exception error) when (IsJobFailure(error))
        {
            if (!IsCurrentRun()) return;
            if (token.IsCancellationRequested) CancelUnfinished(pending);
            else
                foreach (BatchItemViewModel item in pending.Where(item => item.State == BatchItemState.Running))
                    FailItem(item, JobFailureMessage(error));
        }
        finally
        {
            Interlocked.CompareExchange(ref _run, null, run);
            if (IsCurrentRun())
            {
                foreach (BatchItemViewModel item in pending) RefreshPdfResult(item);
                IsRunning = false;
            }
        }
    }

    private void ApplyFileOutcomes(
        BatchItemViewModel item, (string Key, int Page)[] pages,
        IReadOnlyDictionary<string, ItemOutcome> available, string pipeline)
    {
        ItemOutcome[] outcomes = pages.Select(page => available[page.Key]).ToArray();
        if (item.PdfPages is not null)
        {
            RefreshPdfResult(item);
            var failed = pages.FirstOrDefault(page => available[page.Key].State == ItemState.Failed);
            if (failed.Key is not null)
                item.Error ??= $"第 {failed.Page + 1} 页：{DescribeFailure(available[failed.Key])}";
            if (item.Error is { } error) FailItem(item, error);
            else if (outcomes.Any(outcome => outcome.State == ItemState.Cancelled)) item.State = BatchItemState.Cancelled;
            else { item.State = BatchItemState.Completed; IncrementCompleted(); }
            return;
        }
        ItemOutcome outcome = outcomes.FirstOrDefault(entry => entry.State != ItemState.Succeeded) ?? outcomes[0];
        if (outcome.State == ItemState.Cancelled)
        {
            item.State = BatchItemState.Cancelled;
            return;
        }
        if (outcome.State != ItemState.Succeeded)
        {
            FailItem(item, DescribeFailure(outcome));
            return;
        }
        try
        {
            item.Result = RecognitionOutcomeMapper.ToResponse(outcome, pipeline);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            FailItem(item, nameof(HttpV2ErrorCode.ProtocolMismatch));
            return;
        }
        item.State = BatchItemState.Completed;
        IncrementCompleted();
    }

    private static string DescribeFailure(ItemOutcome outcome) => RecognitionOutcomeMapper.ModelFailure(outcome) ??
        BatchCommands.DescribeFailure(outcome.ErrorCode, OutcomeReason(outcome));

    private void FailItem(BatchItemViewModel item, string message)
    {
        item.Error = message;
        item.State = BatchItemState.Failed;
        IncrementFailed();
    }

    private static bool IsJobFailure(Exception error) =>
        error is InferenceClientException or HttpRequestException or IOException or JsonException or
            TimeoutException or OperationCanceledException { InnerException: TimeoutException } or
            ObjectDisposedException or InferenceClientNotAttachedException;

    private static string JobFailureMessage(Exception error) => error switch
    {
        InferenceClientException clientError => RecognitionOutcomeMapper.SourceFailure(clientError) ??
            clientError.Code.ToString(),
        JsonException => nameof(HttpV2ErrorCode.AdapterProtocolViolation),
        TimeoutException or OperationCanceledException => "等待识别服务超时，请重试。",
        _ => "与识别服务的连接中断，请重试。",
    };

    private static void CancelUnfinished(IEnumerable<BatchItemViewModel> items)
    {
        foreach (BatchItemViewModel item in items)
            if (item.State is BatchItemState.Pending or BatchItemState.Running)
                item.State = BatchItemState.Cancelled;
    }

    private async Task<(InferenceUploadInput Input, int Page)[]> PrepareInputsAsync(
        BatchItemViewModel item, BatchPdfSelection selection, string range, CancellationToken token)
    {
        string key = item.Id.ToString("N");
        if (selection.Pipeline != "MinerU" && Path.GetExtension(item.Path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            var source = new FileInfo(item.Path);
            long? sourceBytes = source.Exists ? source.Length : null;
            DateTime? sourceWriteTime = source.Exists ? source.LastWriteTimeUtc : null;
            PdfSessionOpenResult session = await inference.OpenPdfSessionAsync(item.Path, null, token);
            try
            {
                token.ThrowIfCancellationRequested();
                int[] pages = PageRangeSelection.Resolve(range, session.PageCount);
                if (item.PdfPages?.Matches(selection, pages, sourceBytes, sourceWriteTime) is not true)
                {
                    item.Result = null;
                    item.PdfPages = new(selection, pages, sourceBytes, sourceWriteTime);
                }
                var inputs = new List<(InferenceUploadInput, int)>();
                foreach (int page in pages)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.PdfPages.Succeeded.ContainsKey(page)) continue;
                    try
                    {
                        byte[] image = await inference.RenderPdfPageAsync(session.SessionId, page, 2048, token);
                        inputs.Add((new InferenceUploadInput($"{key}-page-{page}",
                            $"{Path.GetFileNameWithoutExtension(item.Name)}-page-{page + 1}.png", "image/png", image), page));
                    }
                    catch (Exception error) when (IsJobFailure(error) || error is ArgumentException or InvalidDataException)
                    {
                        token.ThrowIfCancellationRequested();
                        item.Error ??= $"第 {page + 1} 页预览渲染失败：{JobFailureMessage(error)}";
                    }
                }
                return [.. inputs];
            }
            finally { await inference.ClosePdfSessionAsync(session.SessionId, CancellationToken.None); }
        }
        if (!BatchCommands.IsDocument(item.Path)) _ = PageRangeSelection.Resolve(range, 1);
        (byte[] data, string mediaType) = await files.ReadAsync(item.Path, token);
        return [(new InferenceUploadInput(key, item.Name, mediaType, data), -1)];
    }

    private static void ValidatePageBlocks(JsonElement[]? blocks)
    {
        if (blocks?.Any(block => block.ValueKind != JsonValueKind.Object) is true)
            throw new JsonException("Expected a recognition result block object.");
    }

    private static void RefreshPdfResult(BatchItemViewModel item)
    {
        if (item.PdfPages is not { ProjectionPending: true } pdf) return;
        item.Result = MergePageResults(pdf.Succeeded, pdf.Selection.Pipeline);
        pdf.ProjectionPending = false;
    }

    private static RecognizeResponse MergePageResults(
        IEnumerable<KeyValuePair<int, RecognizeResponse>> pages, string pipeline)
    {
        var raw = new List<string>();
        var markdown = new List<string>();
        var html = new List<string>();
        var content = new List<JsonElement>();
        var lines = new List<JsonElement>();
        foreach (var (page, result) in pages)
        {
            raw.Add(result.RawText ?? result.Text);
            markdown.Add(result.MarkdownText ?? result.Text);
            html.Add(result.HtmlText ?? System.Net.WebUtility.HtmlEncode(result.Text));
            int offset = content.Count;
            content.AddRange((result.ContentBlocks ?? []).Select(block => TagPage(block, page, offset)));
            lines.AddRange((result.RawBlocks ?? []).Select(block => TagPage(block, page, offset)));
        }
        string text = string.Join("\n\n", raw);
        return new RecognizeResponse
        {
            Text = text, RawText = text, Pipeline = pipeline,
            MarkdownText = string.Join("\n\n", markdown), HtmlText = string.Join("\n", html),
            RawBlocks = lines.ToArray(), ContentBlocks = content.ToArray(),
        };
    }

    private static JsonElement TagPage(JsonElement block, int page, int contentOffset)
    {
        var value = JsonNode.Parse(block.GetRawText())!.AsObject();
        value["page_idx"] = page;
        foreach (string name in new[] { "block_id", "content_id" })
            if (value[name] is JsonValue id && id.TryGetValue<string>(out string? text))
                value[name] = $"page-{page}-{text}";
        if (value["content_index"] is JsonValue index && index.TryGetValue<int>(out int contentIndex) && contentIndex >= 0)
            value["content_index"] = contentIndex + contentOffset;
        return JsonSerializer.SerializeToElement(value);
    }

    internal sealed record TableEdit(RecognizeResponse UpdatedResult, (int Page, RecognizeResponse Result)? PdfUpdate = null);

    internal async Task<TableEdit> PrepareTableEditAsync(BatchItemViewModel item, int blockIndex,
        IReadOnlyList<Wire.TableCellChange> edits, bool range, CancellationToken ct)
    {
        if (item.PdfPages is not { } pdf)
        {
            var result = item.Result ?? throw new InvalidOperationException("该图片没有识别结果。");
            return new(await RecognitionViewModel.PrepareTableEditAsync(
                inference, result, blockIndex, edits, range, ct));
        }
        var pages = pdf.Succeeded.ToArray();
        int offset = 0;
        foreach (var (page, result) in pages)
        {
            int count = result.ContentBlocks?.Length ?? 0;
            if (blockIndex < offset + count)
            {
                RecognizeResponse updated = await RecognitionViewModel.PrepareTableEditAsync(
                    inference, result, blockIndex - offset, edits, range, ct);
                ValidatePageBlocks(updated.ContentBlocks);
                ValidatePageBlocks(updated.RawBlocks);
                return new(MergePageResults(
                    pages.Select(entry => entry.Key == page ? new(page, updated) : entry), pdf.Selection.Pipeline), (page, updated));
            }
            offset += count;
        }
        throw new InvalidOperationException("该页表格已失效，请刷新后重试。");
    }

    /// <summary>outcome 失败详情里的 message 字段（服务端 reason）。</summary>
    private static string? OutcomeReason(ItemOutcome outcome) =>
        outcome.ErrorDetail?.TryGetValue("message", out System.Text.Json.JsonElement value) == true &&
        value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>flash 组配置：原生 Office 整篇解析，不带页范围。</summary>
    private static MineruConfig WithFlashTier(MineruConfig? config) =>
        config is null
            ? new MineruConfig(MineruTier.Flash)
            : new MineruConfig(MineruTier.Flash, config.OcrMode, MineruConfig.AllPages, config.Language);

    public void CancelAll()
    {
        BatchRun? run = _run;
        // Only a group awaiting a job receipt or terminal outcome still has remote ownership to settle.
        if (run?.AwaitingJob == true)
        {
            foreach (BatchItemViewModel item in Items.Where(item => item.State is BatchItemState.Pending))
                item.State = BatchItemState.Cancelled;
        }
        else CancelUnfinished(Items);
        run?.Cancellation.Cancel();
    }

    public void ResetTemporaryQueue()
    {
        Interlocked.Increment(ref _generation);
        BatchRun? run = Interlocked.Exchange(ref _run, null);
        run?.Cancellation.Cancel();
        Items.Clear();
        CompletedCount = 0;
        FailedCount = 0;
        IsRunning = false;
        NotifyQueue();
    }

    public Task<byte[]> FetchResultAssetAsync(
        string jobId, string itemId, string assetId, CancellationToken cancellationToken) =>
        inference.FetchResultAssetAsync(jobId, itemId, assetId, cancellationToken);

    public Task<ExportResult> ExportAsync(Guid id, string outputPath, string format, bool overwrite, CancellationToken ct)
    {
        RecognizeResponse result = Items.Single(entry => entry.Id == id).Result
            ?? throw new InvalidOperationException("The batch item has no result.");
        return ExportResultAsync(result, outputPath, format, overwrite, ct);
    }

    private Task<ExportResult> ExportResultAsync(
        RecognizeResponse result, string outputPath, string format, bool overwrite, CancellationToken ct) =>
        inference.ExportAsync(new ExportRequest(
            result.RawText ?? result.Text, result.MarkdownText ?? result.Text, result.HtmlText ?? result.Text,
            outputPath, format, overwrite, result.ContentBlocks,
            result.Pipeline == RecognitionModeCatalog.VlDocumentPipeline ? result.Pipeline : null), ct);

    public async Task<IReadOnlyList<ExportResult>> ExportAllAsync(string directory, string format, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exports = new List<ExportResult>();
        var items = Items.Select(item => (item.Path, item.Result)).Where(item => item.Result is not null).ToArray();
        foreach (var item in items)
        {
            string path = BatchCommands.UniqueOutputPath(directory, item.Path, format, reserved);
            exports.Add(await ExportResultAsync(item.Result!, path, format, false, ct));
        }
        return exports;
    }

    private void NotifyQueue() { PropertyChanged?.Invoke(this, new(nameof(TotalCount))); NotifyProgress(); }
    private void NotifyProgress() => PropertyChanged?.Invoke(this, new(nameof(Progress)));
    private void IncrementCompleted() { lock (_counterLock) _completedCount++; PropertyChanged?.Invoke(this, new(nameof(CompletedCount))); NotifyProgress(); }
    private void IncrementFailed() { lock (_counterLock) _failedCount++; PropertyChanged?.Invoke(this, new(nameof(FailedCount))); NotifyProgress(); }
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null) { if (EqualityComparer<T>.Default.Equals(field, value)) return; field = value; PropertyChanged?.Invoke(this, new(name)); if (name is nameof(CompletedCount) or nameof(FailedCount)) NotifyProgress(); }
}
