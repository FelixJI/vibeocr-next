using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using VibeOCR.App.Inference;
using VibeOCR.App.Services;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;

namespace VibeOCR.App.Features.Recognition;

/// <summary>
/// 冷启动延迟冻结的提交参数：由宿主在输入采集后按权威目录与已提交
/// 默认解析（忽略运行期间的新 UI 选择）；null 表示环境切换等应取消
/// 本次提交的窗口状态。
/// </summary>
public sealed record RecognitionSubmitSelection(
    string PipelineId,
    OcrEngine? Engine,
    MineruConfig? Mineru,
    IReadOnlyDictionary<string, System.Text.Json.JsonElement>? Options);

public sealed class RecognitionViewModel : INotifyPropertyChanged
{
    private readonly IInferenceClient _inference;
    private readonly InferenceJobRunner _jobs;
    private readonly IInputService _inputs;
    private CancellationTokenSource? _activeRun;
    private long _generation;
    private bool _isBusy;
    private string _resultText = string.Empty;
    private RecognizeResponse? _result;
    private RecognitionInput? _currentInput;
    private string _status = "请选择图片";
    private string? _taskEngine;
    private RecognitionModeOption? _taskRecognitionMode;
    private MineruConfig? _taskMineruConfig;
    private PaddleModeOptions? _taskOptions;
    private VlRegionPreference? _taskVlPreference;

    public RecognitionViewModel(
        IInferenceClient inference,
        IInputService inputs)
    {
        _inference = inference ?? throw new ArgumentNullException(nameof(inference));
        _jobs = new InferenceJobRunner(inference);
        _inputs = inputs ?? throw new ArgumentNullException(nameof(inputs));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsBusy { get => _isBusy; private set => SetField(ref _isBusy, value); }
    public string ResultText { get => _resultText; private set => SetField(ref _resultText, value); }
    public string Status { get => _status; private set => SetField(ref _status, value); }
    public RecognitionInput? CurrentInput { get => _currentInput; private set => SetField(ref _currentInput, value); }
    public bool HasResult => _result is not null;
    public RecognitionInput? ResultInput { get; private set; }
    public JobState? TerminalState { get; private set; }
    public string Pipeline { get; set; } = "OCR";
    public string? Language { get; set; }
    public RecognizeResponse? Result => _result;

    public Task<byte[]> FetchResultAssetAsync(
        string jobId, string itemId, string assetId, CancellationToken cancellationToken) =>
        _inference.FetchResultAssetAsync(jobId, itemId, assetId, cancellationToken);

    /// <summary>
    /// Task-level recognition-mode id, or a legacy wire engine id when the
    /// runtime does not expose Protocol 2.8 recognition modes.
    /// </summary>
    public string? TaskEngine
    {
        get => _taskEngine;
        set => SetField(ref _taskEngine, string.IsNullOrWhiteSpace(value) ? null : value);
    }

    /// <summary>
    /// 绑定任务级识别模式、其类型化 MinerU 4 配置与原始 typed 模式选项
    /// （仅目录声明 ocr.mineru-config.v1 时由宿主提供；null 完全省略
    /// mineru 块）。选项在提交冻结点按绑定模式严格 ToWire：不支持或
    /// 越界字段明确拒绝提交，不静默丢弃（#110 AC2）。
    /// 提交时若 TaskEngine 已显式选择模式而 mode 未能绑定（目录缺失/环境
    /// 切换），EffectiveEngine 会拒绝提交，不静默回退通用文字识别。
    /// </summary>
    public void SetRecognitionMode(
        RecognitionModeOption? taskMode,
        MineruConfig? mineruConfig = null,
        PaddleModeOptions? options = null,
        VlRegionPreference? vlPreference = null)
    {
        _taskOptions = taskMode is null ? null : options;
        _taskVlPreference = RecognitionModeCatalog.UsesVlDevice(taskMode?.Id) ? vlPreference ?? new() : null;
        _taskRecognitionMode = taskMode;
        _taskMineruConfig = taskMode is null ? null : mineruConfig;
    }

    /// <summary>The engine explicitly selected for this task, if any.</summary>
    public OcrEngine? EffectiveEngine
    {
        get
        {
            if (_taskRecognitionMode is not null) return _taskRecognitionMode.Engine;
            OcrEngine? task = OcrEngineWire.Parse(TaskEngine);
            if (task is not null)
            {
                return task;
            }
            if (TaskEngine is not null)
            {
                throw new RecognitionModeUnavailableException(
                    $"任务识别模式 {TaskEngine} 尚未绑定 Runtime catalog，已拒绝回退通用文字识别；请在设置中检查运行环境后重试。");
            }
            return null;
        }
    }

    public string EffectivePipeline => _taskRecognitionMode?.PipelineId ?? Pipeline;

    public ResultActions CreateResultActions(IResultActionPlatform platform)
    {
        var actions = new ResultActions(_inference, platform);
        if (_result is { } result)
            actions.SetResult(result);
        return actions;
    }

    public Task RecognizeFileAsync(
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<RecognitionSubmitSelection?>>? awaitSelectionBeforeFreeze = null,
        Action? inputAccepted = null) =>
        RecognizeViaSupervisorAsync(
            _inputs.PickFileAsync, cancellationToken, awaitSelectionBeforeFreeze, inputAccepted);

    public Task RecognizeClipboardAsync(
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<RecognitionSubmitSelection?>>? awaitSelectionBeforeFreeze = null,
        Action? inputAccepted = null) =>
        RecognizeViaSupervisorAsync(
            _inputs.ReadClipboardAsync, cancellationToken, awaitSelectionBeforeFreeze, inputAccepted);

    public Task RecognizeScreenshotAsync(
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<RecognitionSubmitSelection?>>? awaitSelectionBeforeFreeze = null) =>
        RecognizeViaSupervisorAsync(
            _inputs.CaptureScreenAsync, cancellationToken, awaitSelectionBeforeFreeze);

    public Task RecognizeDroppedFileAsync(
        string path,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<RecognitionSubmitSelection?>>? awaitSelectionBeforeFreeze = null,
        Action? inputAccepted = null) =>
        RecognizeViaSupervisorAsync(
            ct => _inputs.ReadDroppedFileAsync(path, ct),
            cancellationToken,
            awaitSelectionBeforeFreeze, inputAccepted);

    /// <summary>
    /// 纯截图会话：只采集输入并建立本地编辑基准，不提交任何 OCR 任务。
    /// Supervisor 未连接时同样可用。
    /// </summary>
    public Task OpenImageForEditAsync(CancellationToken cancellationToken) =>
        RunInputAsync(_inputs.PickFileAsync, cancellationToken,
            recognize: false, persistCurrentInput: true);

    public Task PasteImageForEditAsync(CancellationToken cancellationToken) =>
        RunInputAsync(_inputs.ReadClipboardAsync, cancellationToken,
            recognize: false, persistCurrentInput: true);

    public Task DropImageForEditAsync(string path, CancellationToken cancellationToken) =>
        RunInputAsync(ct => _inputs.ReadDroppedFileAsync(path, ct), cancellationToken,
            recognize: false, persistCurrentInput: true);

    /// <summary>宿主已完成快照读取及基准文件写入。同步接纳，避免在两者之间丢失旧结果。</summary>
    internal void AdoptImportedImage(RecognitionInput input)
    {
        ModelPreparationFailure = null;
        CaptureRefusalStatusCode = null;
        TerminalState = null;
        AdoptInput(input);
        SupersedeScreenshotRevision();
        Status = "截图已捕获，可编辑标注";
    }
    public void ReleaseInput()
    {
        CurrentInput?.DisposeCaptureScene();
        CurrentInput = null;
    }

    /// <summary>
    /// 普通截图会话：动作栏目录投影随选区链路下传；专用直接入口（显式
    /// 选字）传 null 保持立即确认。仍不提交任何 OCR 任务。
    /// </summary>
    public Task CaptureScreenshotSessionAsync(
        ScreenshotSelectionActions? selectionActions,
        CancellationToken cancellationToken) =>
        CaptureScreenshotSessionAsync(selectionActions, null, cancellationToken);

    /// <summary>
    /// #236 参数化截图会话：request 为 null 保持既有框选入口；直接目标
    /// （全屏/活动窗口/显示器/上次区域）与延时模式经 InputService 的对应
    /// 入口进入同一会话状态机，不在 Shell 层绕过。
    /// </summary>
    public Task CaptureScreenshotSessionAsync(
        ScreenshotSelectionActions? selectionActions,
        ScreenshotCaptureRequest? request,
        CancellationToken cancellationToken) =>
        CaptureScreenshotSessionAsync(selectionActions, request, cancellationToken, stageLocalOutput: null);

    internal Task CaptureScreenshotSessionAsync(
        ScreenshotSelectionActions? selectionActions,
        ScreenshotCaptureRequest? request,
        CancellationToken cancellationToken,
        Action<RecognitionInput>? stageLocalOutput) =>
        RunInputAsync(
            ct => request switch
            {
                { Kind: ScreenshotCaptureKind.Fullscreen or ScreenshotCaptureKind.ActiveWindow
                    or ScreenshotCaptureKind.Monitor or ScreenshotCaptureKind.FixedRegion
                    or ScreenshotCaptureKind.LastRegion } =>
                    _inputs.CaptureAreaAsync(request, ct),
                { Kind: ScreenshotCaptureKind.DelayedRegion } =>
                    _inputs.CaptureDelayedRegionAsync(selectionActions, ct),
                _ => _inputs.CaptureScreenWithActionsAsync(selectionActions, ct),
            },
            cancellationToken,
            recognize: false,
            persistCurrentInput: true,
            stageLocalOutput: stageLocalOutput);

    public Task CaptureScrollingScreenshotSessionAsync(CancellationToken cancellationToken) =>
        RunInputAsync(_inputs.CaptureScrollingScreenAsync, cancellationToken,
            recognize: false, persistCurrentInput: true);

    /// <summary>
    /// 显式识别截图会话当前导出的最终 PNG；不回退未编辑原图，
    /// 也不替换编辑器的基准输入（CurrentInput 保持会话基准图）。
    /// </summary>
    public Task RecognizeCapturedInputAsync(
        RecognitionInput input,
        CancellationToken cancellationToken,
        RecognitionSubmitSelection? selection = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        return RunInputAsync(
            _ => Task.FromResult<RecognitionInput?>(input),
            cancellationToken,
            recognize: true,
            persistCurrentInput: false,
            frozenSelection: selection);
    }

    /// <summary>
    /// 显式交接：宿主把外部已冻结的普通像素收编为当前输入（不提交任务），
    /// 供识别承载面展示与后续回显；不触碰编辑会话通道的输入。
    /// </summary>
    public void AdoptInput(RecognitionInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!ReferenceEquals(CurrentInput, input)) CurrentInput?.DisposeCaptureScene();
        CurrentInput = input;
    }

    /// <summary>清除旧识别结果及其关联（编辑修订/新会话/维护事件后调用）。</summary>
    public void InvalidateResult()
    {
        JobOwnershipIssue = null;
        _result = null;
        ResultInput = null;
        ResultText = string.Empty;
        if (CurrentInput is not null)
        {
            Status = "内容已更新，旧识别结果已失效";
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Result)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasResult)));
    }

    /// <summary>构造行编辑候选；发布成功并确认原结果仍有效后才提交。</summary>
    internal bool TryPrepareLineEdit(
        int lineIndex, string expectedOldText, string newText,
        out RecognizeResponse? updated, out string? error)
    {
        updated = null;
        error = "识别行内容已变化，请刷新后重试。";
        RecognizeResponse? current = _result;
        if (current?.ContentBlocks is { Length: > 0 } ||
            current?.RawBlocks is not { Length: > 0 } blocks ||
            lineIndex < 0 || lineIndex >= 10_000 || string.IsNullOrWhiteSpace(newText) ||
            newText.Length > 10_000)
            return false;
        // 与展示投影共用同一 Classic 行序映射：lineIndex 是排序后行序，
        // 重复文本也命中正确源块。
        int[] sourceIndexes = StructuredResultClipboard.OrderLineSourceIndexes(blocks);
        if (lineIndex >= sourceIndexes.Length) return false;
        int sourceIndex = sourceIndexes[lineIndex];
        if (!StructuredResultClipboard.TryReadBlockText(blocks[sourceIndex], out string? sourceText) ||
            !string.Equals(sourceText, expectedOldText, StringComparison.Ordinal)) return false;
        var node = System.Text.Json.Nodes.JsonNode.Parse(blocks[sourceIndex].GetRawText())!;
        node["text"] = newText;
        node["is_manually_edited"] = true;
        System.Text.Json.JsonElement[] editedBlocks = [.. blocks];
        editedBlocks[sourceIndex] = System.Text.Json.JsonSerializer.SerializeToElement(node);
        string rawText = string.Join("\n", editedBlocks
            .Select(block => StructuredResultClipboard.TryReadBlockText(block, out string? text) ? text : null)
            .Where(text => text is not null));
        updated = current with
        {
            Text = rawText, RawText = rawText, MarkdownText = rawText,
            HtmlText = "<pre>" + System.Net.WebUtility.HtmlEncode(rawText) + "</pre>",
            RawBlocks = editedBlocks,
        };
        error = null;
        return true;
    }

    internal Task<RecognizeResponse> PrepareTableEditAsync(
        RecognizeResponse expected, int blockIndex, IReadOnlyList<Wire.TableCellChange> edits,
        bool range, CancellationToken cancellationToken) =>
        PrepareTableEditAsync(_inference, expected, blockIndex, edits, range, cancellationToken);

    internal static async Task<RecognizeResponse> PrepareTableEditAsync(
        IInferenceClient inference, RecognizeResponse expected, int blockIndex, IReadOnlyList<Wire.TableCellChange> edits,
        bool range, CancellationToken cancellationToken)
    {
        if (expected.ContentBlocks is not { } blocks || (uint)blockIndex >= blocks.Length ||
            !StructuredResultClipboard.TryReadCells(blocks[blockIndex], out var cells, out int rows, out int columns) ||
            (long)rows * columns > StructuredResultClipboard.MaxGridArea || edits.Count is < 1 or > 1024)
            throw new InvalidOperationException("表格已失效，请刷新后重试。");
        var expectedAnchors = new Dictionary<(int, int), string>();
        foreach (var change in edits)
            if (!expectedAnchors.TryAdd((change.Row, change.Column), change.ExpectedOldText))
                throw new InvalidOperationException("表格编辑包含重复的单元格。");
        foreach (var cell in cells)
            if (expectedAnchors.Remove((cell.Row, cell.Column), out string? oldText) && oldText != cell.Text)
                throw new InvalidOperationException("表格内容已变化，请刷新后重试。");
        if (expectedAnchors.Count != 0)
            throw new InvalidOperationException("表格编辑包含不存在的单元格。");

        var first = edits[0];
        Wire.TableCellEditResponse edit = range
            ? await inference.EditTableCellsAsync(new Wire.TableRangeEditRequest
            {
                PipelineType = expected.Pipeline, ContentList = blocks, TextBlocks = expected.RawBlocks ?? [],
                BlockIndex = blockIndex, Edits = edits,
            }, cancellationToken)
            : await inference.EditTableCellAsync(new Wire.TableCellEditRequest
            {
                PipelineType = expected.Pipeline, ContentList = blocks, TextBlocks = expected.RawBlocks ?? [],
                BlockIndex = blockIndex, Row = first.Row, Column = first.Column,
                ExpectedOldText = first.ExpectedOldText, NewText = first.NewText,
            }, cancellationToken);
        JsonElement[] content = [.. blocks];
        content[blockIndex] = JsonSerializer.SerializeToElement(edit.Block);
        JsonElement[]? lines = expected.RawBlocks;
        if (edit.TextBlockIndex is int index)
        {
            if (lines is null || (uint)index >= lines.Length)
                throw new InvalidDataException("Runtime returned an invalid recognition block index.");
            lines = [.. lines];
            var line = JsonNode.Parse(lines[index].GetRawText())!.AsObject();
            line["text"] = edit.Block["text"].GetString();
            line["is_manually_edited"] = true;
            lines[index] = JsonSerializer.SerializeToElement(line);
        }
        return expected with
        {
            Text = edit.RawText, RawText = edit.RawText, MarkdownText = edit.MarkdownText,
            HtmlText = edit.HtmlText, ContentBlocks = content, RawBlocks = lines,
        };
    }

    internal bool TryCommitResultEdit(RecognizeResponse expected, RecognizeResponse updated)
    {
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _result, updated, expected), expected)) return false;
        ResultText = updated.Text;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Result)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasResult)));
        Status = "已更新识别文本";
        return true;
    }

    public void Cancel() => _activeRun?.Cancel();

    internal void SupersedeScreenshotRevision()
    {
        // 新修订立即可用；旧提交继续持有回执与取消责任，不能再回写 UI。
        Interlocked.Increment(ref _generation);
        Cancel();
        IsBusy = false;
        InvalidateResult();
    }

    /// <summary>
    /// #245 C3：本地截图校验拒绝的稳定状态码（recognition.captureRefused.
    /// &lt;reason&gt;）；仅在最近一次输入运行以该类失败结束时非空，供宿主
    /// 按既有稳定状态码文案路径投影，不扩散任意底层异常信息。
    /// </summary>
    public string? CaptureRefusalStatusCode { get; private set; }
    internal string? ModelPreparationFailure { get; private set; }
    internal event Action<string>? ModelProgress;
    internal string? JobOwnershipIssue { get; private set; }

    public Task RecognizeViaSupervisorAsync(
        Func<CancellationToken, Task<RecognitionInput?>> loadInput,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<RecognitionSubmitSelection?>>? awaitSelectionBeforeFreeze = null,
        Action? inputAccepted = null) =>
        RunInputAsync(
            loadInput,
            cancellationToken,
            recognize: true,
            persistCurrentInput: true,
            awaitSelectionBeforeFreeze,
            inputAccepted: inputAccepted);

    private async Task RunInputAsync(
        Func<CancellationToken, Task<RecognitionInput?>> loadInput,
        CancellationToken cancellationToken,
        bool recognize,
        bool persistCurrentInput,
        Func<CancellationToken, Task<RecognitionSubmitSelection?>>? awaitSelectionBeforeFreeze = null,
        RecognitionSubmitSelection? frozenSelection = null,
        Action<RecognitionInput>? stageLocalOutput = null,
        Action? inputAccepted = null)
    {
        ArgumentNullException.ThrowIfNull(loadInput);
        ModelPreparationFailure = null;
        // 冷启动尚未绑定模式（目录未加载且无显式选择）时延迟冻结：输入先
        // 采集，提交参数在权威目录/已提交默认加载后才冻结；已有绑定则保持
        // 输入 await 前冻结契约，后续设置变更不影响本次提交。
        bool deferFreeze = frozenSelection is null && recognize &&
            awaitSelectionBeforeFreeze is not null &&
            _taskRecognitionMode is null &&
            TaskEngine is null;
        string pipeline = frozenSelection?.PipelineId ?? (!deferFreeze && recognize ? EffectivePipeline : Pipeline);
        OcrEngine? engine = frozenSelection is not null ? frozenSelection.Engine : !deferFreeze && recognize ? EffectiveEngine : null;
        MineruConfig? mineru = frozenSelection is not null ? frozenSelection.Mineru : deferFreeze ? null : _taskMineruConfig;
        // 提交冻结点（输入 await 前）：按冻结的模式对原始 typed 选项严格
        // ToWire；不支持或越界字段在这里明确拒绝整个提交，不静默丢弃后
        // 仍提交（#110 AC2）。状态展示过滤走 ProjectWire，与此分开。
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? options = frozenSelection is not null
            ? frozenSelection.Options
            : recognize ? _taskVlPreference?.ToWire(_taskRecognitionMode!) : null;
        if (frozenSelection is null && recognize && !deferFreeze && _taskOptions is not null)
        {
            try
            {
                var merged = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
                if (_taskOptions is not null)
                    foreach (var pair in _taskOptions.ToWire(_taskRecognitionMode!)) merged.Add(pair.Key, pair.Value);
                options = merged;
            }
            catch (ArgumentException error)
            {
                TerminalState = JobState.Failed;
                Status = $"识别选项无效，已拒绝提交：{error.Message}";
                return;
            }
        }
        CaptureRefusalStatusCode = null;
        JobOwnershipIssue = null;
        long generation = Interlocked.Increment(ref _generation);
        using CancellationTokenSource run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? previous = Interlocked.Exchange(ref _activeRun, run);
        previous?.Cancel();
        if (generation == Volatile.Read(ref _generation))
        {
            IsBusy = true;
            TerminalState = null;
            Status = "正在读取输入";
        }

        try
        {
            RecognitionInput? input;
            try
            {
                input = await loadInput(run.Token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or
                UnauthorizedAccessException or COMException)
            {
                AppLog.Error("Image input read failed", error);
                if (generation == Volatile.Read(ref _generation))
                {
                    TerminalState = JobState.Failed;
                    Status = "图片读取失败，请重试";
                }
                return;
            }
            if (input is null)
            {
                if (generation == Volatile.Read(ref _generation))
                {
                    TerminalState = JobState.Cancelled;
                    Status = "已取消选择";
                }
                return;
            }

            if (generation != Volatile.Read(ref _generation))
            {
                input.DisposeCaptureScene();
                return;
            }
            // 选区本地输出尚可能被用户取消；把候选交给宿主，保留当前输入与结果。
            if (stageLocalOutput is not null && input.SelectionAction is
                ScreenshotSelectionAction.Copy or ScreenshotSelectionAction.Save or ScreenshotSelectionAction.Pin)
            {
                stageLocalOutput(input);
                return;
            }
            if (recognize) input.DisposeCaptureScene();

            // 取消期间仍可能有读取方返回图片；不可用迟到的输入替换当前会话。
            if (inputAccepted is not null) run.Token.ThrowIfCancellationRequested();
            if (generation == Volatile.Read(ref _generation))
            {
                if (persistCurrentInput)
                {
                    if (!ReferenceEquals(CurrentInput, input)) CurrentInput?.DisposeCaptureScene();
                    CurrentInput = input;
                }
                _result = null;
                ResultInput = null;
                ResultText = string.Empty;
                inputAccepted?.Invoke();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Result)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasResult)));
                Status = recognize ? "正在识别" : "截图已捕获，可编辑标注";
            }

            if (!recognize)
            {
                // 纯截图：到此为止，不产生任何推理/安装请求。
                if (generation == Volatile.Read(ref _generation))
                {
                    TerminalState = null;
                }
                return;
            }

            if (deferFreeze)
            {
                // 冷启动：输入已采集，提交参数按启动时意图（跟随默认）×权威
                // 目录解析；等待期间的新 UI 选择不注入，环境切换窗口取消。
                RecognitionSubmitSelection? selection;
                try
                {
                    selection = await awaitSelectionBeforeFreeze!(run.Token);
                }
                catch (ArgumentException error)
                {
                    TerminalState = JobState.Failed;
                    Status = $"识别选项无效，已拒绝提交：{error.Message}";
                    return;
                }
                if (selection is null)
                {
                    if (generation == Volatile.Read(ref _generation))
                    {
                        TerminalState = JobState.Cancelled;
                        Status = "识别设置已更改，已取消本次识别";
                    }
                    return;
                }
                if (generation != Volatile.Read(ref _generation))
                {
                    return;
                }
                pipeline = selection.PipelineId;
                engine = selection.Engine;
                mineru = selection.Mineru;
                options = selection.Options;
            }

            string? lastStage = null;
            void ReportProgress(JobSnapshot update)
            {
                if (update.Stage is not { } stage || stage == lastStage) return;
                lastStage = stage;
                string? message = RecognitionOutcomeMapper.ModelProgress(update);
                if (message is not null && generation == Volatile.Read(ref _generation) &&
                    IsBusy && !run.IsCancellationRequested)
                {
                    Status = message;
                    ModelProgress?.Invoke(message);
                }
            }

            const string clientItemKey = "recognition-input";
            // 单输入提交前归一化：仅 PDF 输入保留非 all 页码范围；图片/
            // 截图等图像输入固定 all（上游对非 PDF 输入拒绝页码范围）。
            // 批量/逐文件范围由批量链路自行处理，不经此路径。
            InferenceJobRun job = await _jobs.RunRecognitionAsync(
                pipeline,
                JobPriority.Interactive,
                (InferenceUploadInput[])[
                    new InferenceUploadInput(
                        clientItemKey,
                        input.DisplayName,
                        input.MediaType,
                        input.Data),
                ],
                options: options,
                cancellationToken: run.Token,
                engine: engine,
                mineru: NormalizeMineruPageRange(
                    pipeline == "MinerU" ? mineru : null,
                    input.MediaType,
                    input.DisplayName),
                progress: ReportProgress);
            JobSnapshot snapshot = job.Snapshot;

            if (generation != Volatile.Read(ref _generation)) return;

            if (snapshot.State is JobState.Cancelled)
            {
                TerminalState = JobState.Cancelled;
                Status = "已取消";
                return;
            }
            ItemOutcome outcome = job.OutcomesByClientItemKey[clientItemKey];
            if (snapshot.State is JobState.Failed || outcome.State is not ItemState.Succeeded)
            {
                TerminalState = outcome.State is ItemState.Cancelled
                    ? JobState.Cancelled : JobState.Failed;
                ModelPreparationFailure = RecognitionOutcomeMapper.ModelFailure(outcome);
                Status = TerminalState is JobState.Cancelled ? "已取消" :
                    ModelPreparationFailure ?? "识别失败";
                return;
            }

            _result = RecognitionOutcomeMapper.ToResponse(outcome, pipeline);
            ResultInput = input;
            ResultText = _result.Text;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Result)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasResult)));
            Status = "识别完成";
        }
        catch (OperationCanceledException)
        {
            if (generation == Volatile.Read(ref _generation))
            {
                TerminalState = JobState.Cancelled;
                Status = "已取消";
            }
        }
        catch (InferenceClientException error)
        {
            if (generation == Volatile.Read(ref _generation))
            {
                TerminalState = error.Code is HttpV2ErrorCode.Cancelled
                    ? JobState.Cancelled : JobState.Failed;
                ModelPreparationFailure = RecognitionOutcomeMapper.DeviceFailure(error) ?? RecognitionOutcomeMapper.SourceFailure(error);
                Status = ModelPreparationFailure ?? LocalizeV2(error);
            }
        }
        catch (RecognitionJobOwnershipException error)
        {
            if (generation == Volatile.Read(ref _generation))
            {
                TerminalState = null;
                JobOwnershipIssue = error.Message;
                Status = error.Message;
            }
        }
        catch (CaptureValidationException error)
        {
            // #245 C3：本地截图校验（未配置区域/目标消失/屏断开/越界/超限）
            // 与 Runtime 无关，不得落入 Supervisor 断开处理器；稳定状态码 +
            // 既有中文指引经宿主按状态码文案路径呈现。
            if (generation == Volatile.Read(ref _generation))
            {
                TerminalState = JobState.Failed;
                CaptureRefusalStatusCode = error.StatusCode;
                Status = error.Message;
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            if (generation == Volatile.Read(ref _generation))
            {
                TerminalState = JobState.Failed;
                Status = "Supervisor 已断开，请重试";
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _generation))
            {
                IsBusy = false;
            }
            Interlocked.CompareExchange(ref _activeRun, null, run);
        }
    }

    /// <summary>
    /// 单输入提交前的 MinerU 页码范围归一化：仅明确 PDF 输入保留非 all
    /// 范围；图片/截图等图像输入固定 all（上游对非 PDF 输入会拒绝页码
    /// 范围）。tier/ocr_mode/language 原样保留，全局偏好不被丢弃。
    /// </summary>
    internal static MineruConfig? NormalizeMineruPageRange(
        MineruConfig? config,
        string? mediaType,
        string? displayName)
    {
        if (config is null || config.PageRange == MineruConfig.AllPages)
        {
            return config;
        }
        bool isPdf =
            string.Equals(mediaType, "application/pdf", StringComparison.OrdinalIgnoreCase) ||
            (displayName?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ?? false);
        return isPdf ? config : config with { PageRange = MineruConfig.AllPages };
    }

    private static string LocalizeV2(HttpV2ErrorCode code) => code switch
    {
        HttpV2ErrorCode.ValidationError => "输入图片无效",
        HttpV2ErrorCode.QuotaExceeded => "输入过大",
        HttpV2ErrorCode.Unauthorized => "Supervisor 会话无效",
        HttpV2ErrorCode.ForbiddenLoopback => "Supervisor 拒绝非本地连接",
        HttpV2ErrorCode.JobNotFound => "任务已过期",
        HttpV2ErrorCode.BackendUnavailable or HttpV2ErrorCode.TransientBackend
            => "Supervisor 暂不可用，请重试",
        HttpV2ErrorCode.Cancelled => "已取消",
        HttpV2ErrorCode.OutOfMemory => "内存或显存不足",
        HttpV2ErrorCode.SupervisorDraining => "Supervisor 正在关闭，请稍后",
        HttpV2ErrorCode.ProtocolMismatch => "Supervisor 协议不兼容",
        HttpV2ErrorCode.OcrEngineUnknown => "未知引擎，请重新选择",
        HttpV2ErrorCode.OcrEngineUnavailable => "所选引擎不可用，请重新选择本次识别模式",
        HttpV2ErrorCode.OcrEnginePreparationRequired => "所选引擎需要先准备依赖",
        HttpV2ErrorCode.OcrEngineNotValidForPipeline => "该管线不支持所选引擎",
        HttpV2ErrorCode.OcrEngineLanguageUnavailable => "所选引擎缺少语言包",
        _ => "识别失败",
    };

    /// <summary>#321：随包 Runtime 闭包损坏是产品损坏，不引导重选模式或
    /// 在线准备；其余按稳定错误码本地化。</summary>
    internal static string LocalizeV2(InferenceClientException error) =>
        error.IsProductRuntimeDamaged
            ? "VibeOCR 随包运行组件损坏；请通过应用内更新或重新获取完整安装包修复。应用不会在线安装依赖。"
            : LocalizeV2(error.Code);

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
