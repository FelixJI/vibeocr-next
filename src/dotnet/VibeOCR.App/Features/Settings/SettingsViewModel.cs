using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using VibeOCR.App.ViewModels;
using VibeOCR.App.Inference;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.Services;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;

namespace VibeOCR.App.Features.Settings;

/// <summary>One user-selectable upstream source preference.</summary>
public sealed record SettingsSourceOption(
    string Kind,
    string Id,
    string DisplayName,
    bool Selected);

/// <summary>任务继承绑定时默认识别模式的解析状态。</summary>
internal enum RuntimeDefaultModeBinding
{
    /// <summary>Backend 未声明能力或快照未携带默认信息：按旧语义提交。</summary>
    NotApplicable,
    /// <summary>已回显有效模式 id：继承绑定它。</summary>
    Bound,
    /// <summary>持久值无法解析（非字符串/显式 null）：提交拒绝并提示修复。</summary>
    Invalid,
    /// <summary>能力已声明但快照未回显默认值：提交拒绝，不猜默认。</summary>
    Unread,
}

internal sealed record RecognitionSelectionSnapshot(
    RuntimeSelectionService Catalog,
    RuntimeDefaultModeBinding DefaultMode = RuntimeDefaultModeBinding.NotApplicable,
    string? DefaultRecognitionModeId = null,
    MineruRecognitionPreference? MineruPreference = null,
    string? MineruPreferenceError = null,
    VlRegionPreference? VlRegion = null)
{
    /// <summary>
    /// 消费方统一入口：把持久化的全局 MinerU 偏好解析为提交配置。偏好
    /// 语法无法解析时对 mineru_document fail closed（不静默回退目录默认），
    /// 错误消息可直接展示。
    /// </summary>
    public MineruConfig? MineruConfigFor(string? modeId)
    {
        if (MineruPreferenceError is not null &&
            string.Equals(modeId, "mineru_document", StringComparison.Ordinal))
        {
            throw new RuntimeSelectionException(
                RuntimeSelectionErrorKind.InvalidCatalogEntry,
                $"已保存的 MinerU 识别参数无法解析（{MineruPreferenceError}），请在本页重新保存修复。");
        }
        return Catalog.MineruConfigFor(modeId, MineruPreference);
    }
}

public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private static readonly HashSet<string> UserSelectableSourceKinds = new(StringComparer.Ordinal)
    {
        "package_index",
        "model_registry",
        "paddleocr_model_registry",
        "mineru_model_registry",
    };

    private readonly IInferenceClient _inference;
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    // 设置快照代际与 busy 的唯一串行化点：LoadSnapshot 起始段、
    // InvalidateSnapshot、finally 复位全部在同一把锁内原子完成。
    private readonly object _busyGuard = new();
    private long _generation;
    private long _selectionGeneration;
    private bool _isBusy;
    private string _status = "正在读取设置";
    private string? _backend;
    private bool _restartRequired;
    private RuntimeSelectionService? _selection;
    private RecognitionSelectionSnapshot? _recognitionSelection;
    private IReadOnlyList<SettingsSourceOption> _sources = [];
    private IReadOnlyList<string> _selectedSourceIds = [];
    private MineruConnectionState? _mineruConnection;
    private DefaultRecognitionModeState? _defaultRecognitionMode;
    private MineruRecognitionState? _mineruRecognition;
    private VlRegionPreference? _vlRegion;

    public SettingsViewModel(
        IInferenceClient inference,
        RuntimeStatusViewModel? runtimeStatus = null)
    {
        _inference = inference ?? throw new ArgumentNullException(nameof(inference));
        RuntimeStatus = runtimeStatus ?? new RuntimeStatusViewModel();
    }

    public Task<ResidencyStatus> ReadWorkerResidencyAsync(CancellationToken cancellationToken) =>
        _inference.GetResidencyAsync(cancellationToken);

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<string> PreloadPipelines { get; } = [];
    public ObservableCollection<ResidencyEntry> ResidencyEntries { get; } = [];
    public ObservableCollection<PipelineSpec> ResidencyPipelines { get; } = [];
    public RuntimeStatusViewModel RuntimeStatus { get; }
    public string? RecognitionDevice { get; private set; }

    public async Task<bool> SetRecognitionDeviceAsync(string device, CancellationToken cancellationToken)
    {
        await _settingsGate.WaitAsync(cancellationToken);
        try
        {
            SettingsSnapshot current = await _inference.GetSettingsAsync(cancellationToken);
            SettingsSnapshot updated = await _inference.UpdateSettingsAsync(current with { RecognitionDevice = device }, cancellationToken);
            RecognitionDevice = updated.RecognitionDevice;
            if (_selection is not null) PublishRecognitionSelection(_selection, DefaultRecognitionMode);
            Status = "已保存计算设备。";
            return true;
        }
        catch (InferenceClientException error) { Status = LocalizeV2(error); return false; }
        finally { _settingsGate.Release(); }
    }
    public string WorkerSettingsWarning { get; private set; } = "";
    /// <summary>
    /// 空闲释放策略；null 表示尚未从真实设置读取，UI 不得当作 600
    /// 占位编辑，保存入口也须拒绝未知值覆盖未编辑字段。
    /// </summary>
    public int? PaddleIdleSeconds { get; private set; }
    public int? MineruIdleSeconds { get; private set; }

    public async Task<bool> SetWorkerIdleAsync(int paddleSeconds, int mineruSeconds, CancellationToken cancellationToken)
    {
        if (paddleSeconds < 0 || mineruSeconds < 0) throw new ArgumentOutOfRangeException(nameof(paddleSeconds));
        if (PaddleIdleSeconds is null || MineruIdleSeconds is null)
        {
            // 未加载真实策略：不提交未知/占位值，不启动 Runtime。
            Status = "请先加载空闲策略后再编辑保存。";
            return false;
        }
        await _settingsGate.WaitAsync(cancellationToken);
        try
        {
            SettingsSnapshot current = await _inference.GetSettingsAsync(cancellationToken);
            SettingsSnapshot updated = await _inference.UpdateSettingsAsync(current with
            {
                PaddleIdleSeconds = paddleSeconds,
                MineruIdleSeconds = mineruSeconds,
            }, cancellationToken);
            PaddleIdleSeconds = updated.PaddleIdleSeconds;
            MineruIdleSeconds = updated.MineruIdleSeconds;
            Status = "已保存空闲后释放资源设置。0 秒表示持久运行。";
            return true;
        }
        catch (InferenceClientException error) { Status = LocalizeV2(error); return false; }
        finally { _settingsGate.Release(); }
    }

    public int DefaultTtlSeconds { get; private set; } = 300;
    public int? VramTotalMb { get; private set; }
    public int? VramUsedMb { get; private set; }
    public bool IsBusy { get => _isBusy; private set => SetField(ref _isBusy, value); }
    public string Status { get => _status; private set => SetField(ref _status, value); }

    /// <summary>
    /// 当前运行时 profile 声明的目标加速器（cpu/nvidia_cuda）；在首次真
    /// 实快照前为 null，不得把默认目标 cpu 冒充为实际运行设备。
    /// </summary>
    public string? Backend { get => _backend; private set => SetField(ref _backend, value); }
    public bool RestartRequired { get => _restartRequired; private set => SetField(ref _restartRequired, value); }

    public IReadOnlyList<SettingsSourceOption> Sources
    {
        get => _sources;
        private set => SetField(ref _sources, value);
    }

    public RuntimeSelectionService? Selection => _selection;

    /// <summary>
    /// 当前 MinerU 连接投影（extra.mineru_connection）；首次设置读取前为
    /// null，UI 按未加载呈现。API Key 明文不经过此投影。
    /// </summary>
    public MineruConnectionState? MineruConnection
    {
        get => _mineruConnection;
        private set => SetField(ref _mineruConnection, value);
    }

    /// <summary>
    /// 当前默认识别模式投影（extra.default_recognition_mode）；首次
    /// 读取前为 null，UI 按未加载呈现。Supported=false 时只读兼容说明，
    /// 不向旧 Backend 写未知键。Stored=true 仅表示 Backend 回显了该键，
    /// 不代表用户已显式保存。
    /// </summary>
    public DefaultRecognitionModeState? DefaultRecognitionMode
    {
        get => _defaultRecognitionMode;
        private set => SetField(ref _defaultRecognitionMode, value);
    }

    /// <summary>
    /// 全局 MinerU 识别偏好投影（extra.mineru_recognition）；首次读取前
    /// 为 null。Invalid=true 表示持久值语法无法解析：提交路径 fail closed，
    /// 不静默降级目录默认。
    /// </summary>
    public MineruRecognitionState? MineruRecognition
    {
        get => _mineruRecognition;
        private set => SetField(ref _mineruRecognition, value);
    }

    internal RecognitionSelectionSnapshot? RecognitionSelection =>
        Volatile.Read(ref _recognitionSelection);

    public async Task LoadSnapshotAsync(CancellationToken cancellationToken)
    {
        long generation = BeginBusy("正在读取模型驻留状态");
        try
        {
            try
            {
                RuntimeStatusSnapshot runtime = await _inference.GetRuntimeStatusAsync(cancellationToken);
                if (generation != Volatile.Read(ref _generation)) return;
                RuntimeStatus.ApplySnapshot(runtime);
                Backend = runtime.Profile.Accelerator == RuntimeAccelerator.Cpu ? "cpu" : "nvidia_cuda";
            }
            catch (NotSupportedException)
            {
                // Older test doubles retain installer-local status.
            }
            try
            {
                long read = BeginPaddleCacheRead();
                ResidencyStatus status = await _inference.GetResidencyAsync(cancellationToken);
                if (generation != Volatile.Read(ref _generation)) return;
                DefaultTtlSeconds = status.DefaultTtlSeconds;
                VramTotalMb = status.VramTotalMb;
                VramUsedMb = status.VramUsedMb;
                ApplyPaddleCache(read, status);
                ReplaceResidencyEntries(status);
                PropertyChanged?.Invoke(this, new(nameof(DefaultTtlSeconds)));
                PropertyChanged?.Invoke(this, new(nameof(VramTotalMb)));
                PropertyChanged?.Invoke(this, new(nameof(VramUsedMb)));
                Status = "Worker 状态已刷新。";
            }
            catch (NotSupportedException)
            {
                // 旧实例的迟到失败与迟到成功同样不得覆盖新状态。
                if (generation == Volatile.Read(ref _generation))
                    Status = "当前运行环境不提供模型驻留控制。";
            }
            catch (InferenceClientException error)
            {
                if (generation == Volatile.Read(ref _generation))
                    Status = LocalizeV2(error);
            }
            // 已失效的旧 runtime/residency 流程不得继续接管 selection：
            // 否则其 forceReload 会清掉后续新代的选择代并以新代身份投影。
            if (generation != Volatile.Read(ref _generation)) return;
            await LoadSelectionSerializedAsync(forceReload: true, cancellationToken, generation);
        }
        catch (VibeOCR.App.Inference.InferenceClientNotAttachedException)
        {
            if (generation == Volatile.Read(ref _generation))
                Status = "尚未连接运行环境；可配置来源或准备依赖。";
        }
        catch (OperationCanceledException) { if (generation == Volatile.Read(ref _generation)) Status = "已取消"; }
        catch (RuntimeSelectionException error) { if (generation == Volatile.Read(ref _generation)) Status = LocalizeSelection(error); }
        catch (InferenceClientException error) { if (generation == Volatile.Read(ref _generation)) Status = LocalizeV2(error); }
        catch (Exception error) when (generation == Volatile.Read(ref _generation))
        {
            AppLog.Warn($"Settings refresh failed: {error.GetType().Name}: {error.Message}");
            Status = "设置状态读取失败，请重试或打开诊断与修复。";
        }
        finally { EndBusy(generation); }
    }

    private void ReplaceResidencyEntries(ResidencyStatus status)
    {
        ResidencyEntries.Clear();
        foreach (var entry in status.Entries) ResidencyEntries.Add(entry);
        ResidencyPipelines.Clear();
        foreach (var pipeline in status.Pipelines) ResidencyPipelines.Add(pipeline);
    }

    private long BeginBusy(string status)
    {
        lock (_busyGuard)
        {
            long generation = ++_generation;
            IsBusy = true;
            // 同步通知可能重入失效；失效后不再写本次旧文案。
            if (generation == _generation) Status = status;
            return generation;
        }
    }

    private void EndBusy(long generation)
    {
        lock (_busyGuard)
        {
            if (generation == _generation) IsBusy = false;
        }
    }

    /// <summary>
    /// 读取（或复用已有）Runtime 目录快照。返回 false 仅表示本次读取被
    /// 代际失效丢弃（环境切换/实例更换的 ClearSelection/Invalidate，
    /// 未发布快照）；true 表示读取完成（含确认旧 Backend 无目录能力）。
    /// 既有只 await 的调用者可忽略结果。
    /// </summary>
    public Task<bool> LoadSelectionAsync(CancellationToken cancellationToken) =>
        LoadSelectionSerializedAsync(forceReload: false, cancellationToken);

    /// <inheritdoc cref="LoadSelectionAsync"/>
    public Task<bool> RefreshSelectionAsync(CancellationToken cancellationToken) =>
        LoadSelectionSerializedAsync(forceReload: true, cancellationToken);

    public void ClearSelection() => ResetSelection(clearCache: true);

    private void ResetSelection(bool clearCache)
    {
        Interlocked.Increment(ref _selectionGeneration);
        if (clearCache) InvalidatePaddleCache();
        _selection = null;
        Volatile.Write(ref _recognitionSelection, null);
    }

    /// <summary>
    /// 环境切换或服务实例更换时作废旧快照：在途读取不得再投影，旧的
    /// 目标加速器与旧实例的状态文案也不再冒充当前状态；Sources/
    /// MineruConnection 是用户配置而非实例状态，不清空以免丢失。
    /// status 覆盖默认文案：操作开始处结果未知，用中性的待重检文案。
    /// </summary>
    public void InvalidateSnapshot(string? status = null)
    {
        lock (_busyGuard)
        {
            _generation++;
            // 实例更换同样作废在途目录读取的选择代：旧实例 selection 的
            // 迟到成功/失败都不得越过新状态（与 ClearSelection 同一语义）。
            ClearSelection();
            IsBusy = false;
            Backend = null;
            Status = status ?? "服务实例已更换，状态待重新检查。";
        }
    }

    /// <summary>
    /// Persist the per-kind source selection in Backend settings (the
    /// long-term source of truth); null id clears that kind's selection.
    /// </summary>
    public async Task SetSourceAsync(string kind, string? sourceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        if (_selection is null)
        {
            Status = "运行时目录尚未加载，请先刷新运行时";
            return;
        }
        if (!UserSelectableSourceKinds.Contains(kind))
        {
            Status = "当前版本不支持设置此下载源类别";
            return;
        }
        try
        {
            await _settingsGate.WaitAsync(cancellationToken);
            try
            {
                IReadOnlyList<string> next = ComposeSourceSelection(kind, sourceId);
                SettingsSnapshot updated = await _selection.ApplySourcePreferenceAsync(
                    _inference,
                    next.Count == 0 ? null : next,
                    cancellationToken);
                _selectedSourceIds = updated.DownloadSourceIds ?? [];
                PublishRecognitionSelection(_selection, DefaultRecognitionMode);
                Sources = ProjectSources(_selection, _selectedSourceIds);
                InvalidatePaddleCache();
                if (CanPreparePaddleText && _selection.Health.Capabilities.Contains(
                    VibeOCR.Runtime.Contracts.Generated.RuntimeProtocol.RUNTIME_SETTINGS_V2, StringComparer.Ordinal))
                    await RefreshPaddleCacheAsync(cancellationToken);
                Status = "已保存下载源偏好";
            }
            finally { _settingsGate.Release(); }
        }
        catch (RuntimeSelectionException error)
        {
            Status = LocalizeSelection(error);
        }
        catch (InferenceClientException error)
        {
            Status = LocalizeV2(error);
        }
    }

    /// <summary>
    /// 通过 /v2/settings extra.mineru_connection 写入 MinerU 连接偏好。远程
    /// 写入需要 Backend 声明 ocr.mineru-remote-api.v1，旧 Backend 明确失败；
    /// apiKey 为 null 时保留 Backend 已存 Key（宿主合并），空字符串清除，
    /// 非空替换。保存本身不验证远程服务连通性，成功后回读刷新运行时目录。
    /// </summary>
    public async Task SetMineruConnectionAsync(
        string? mode,
        string? apiUrl,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        RuntimeSelectionService? selection = _selection;
        if (selection is null)
        {
            Status = MineruCatalogUnavailableStatus();
            return;
        }
        if (mode == "remote" && !selection.SupportsMineruRemoteApi)
        {
            Status =
                $"当前 Backend 未声明 {RuntimeSelectionService.MineruRemoteApiCapability}，无法保存远程 MinerU 配置";
            return;
        }
        try
        {
            await _settingsGate.WaitAsync(cancellationToken);
            try
            {
                SettingsSnapshot updated = await MineruConnectionSettings.ApplyAsync(
                    _inference, mode, apiUrl, apiKey, cancellationToken);
                MineruConnection = MineruConnectionSettings.Read(
                    updated, selection.SupportsMineruRemoteApi);
            }
            finally { _settingsGate.Release(); }
        }
        catch (ArgumentException error) { Status = error.Message; return; }
        catch (InferenceClientException error) { Status = LocalizeV2(error); return; }
        catch (RuntimeSelectionException error) { Status = LocalizeSelection(error); return; }
        // 写入成功后回读刷新目录：本地/远程切换可能改变 mineru 模式可用性。
        try
        {
            await LoadSelectionSerializedAsync(forceReload: true, cancellationToken);
            Status = MineruConnection?.IsRemote == true
                ? "已保存 MinerU 远程配置（保存不验证服务连通性）"
                : "已保存 MinerU 本地配置";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // 保存已生效；目录刷新失败不应把它流报成未保存。
            Status = "MinerU 配置已保存；刷新运行时目录失败，请重新检查状态。";
        }
    }

    /// <summary>
    /// 通过 /v2/settings extra.default_recognition_mode 写入默认识别模式。
    /// 写入需要 Backend 声明 ocr.default-recognition-mode.v1，且目标必须是
    /// 当前目录内 ready 的模式 id：未知/不可用（含需要准备组件）fail
    /// closed，不静默降级也不触发安装。保存不改变在跑/已排队任务参数；
    /// 失败保留原已提交默认。
    /// </summary>
    public async Task SetDefaultRecognitionModeAsync(
        string modeId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modeId);
        RuntimeSelectionService? selection = _selection;
        if (selection is null)
        {
            Status = "运行时目录尚未加载，请先刷新运行时";
            return;
        }
        if (!selection.SupportsDefaultRecognitionMode)
        {
            Status =
                $"当前 Backend 未声明 {RuntimeSelectionService.DefaultRecognitionModeCapability}，无法保存默认识别模式";
            return;
        }
        if (!selection.SupportsRecognitionModes)
        {
            Status = "当前 Backend 未提供识别模式目录，无法保存默认识别模式";
            return;
        }
        try
        {
            // 与 Backend PUT 同一严格度：仅 ready 模式可保存为默认，
            // preparation_required/unavailable/未知 id 一律拒绝。
            RecognitionModeOption mode = selection.FindRecognitionMode(modeId);
            if (mode.Id == RecognitionModeCatalog.VlRegionModeId)
            {
                Status = "VL 区域识别仅可为单张图片或选区单独选择。";
                return;
            }
            if (!string.Equals(mode.Availability, "ready", StringComparison.Ordinal))
            {
                Status = mode.Availability == "preparation_required"
                    ? $"模式 {SettingsViewModel.DisplayName(modeId)} 需要先准备对应组件，就绪后才能设为默认"
                    : $"模式 {SettingsViewModel.DisplayName(modeId)} 当前不可用，不能设为默认";
                return;
            }
            // 与提交同一入口：校验默认模式切换为 mineru_document 时当前
            // 全局偏好可解析（无效持久值 fail closed，提示先修复）。
            (RecognitionSelection ?? new RecognitionSelectionSnapshot(selection))
                .MineruConfigFor(mode.Id);
        }
        catch (RuntimeSelectionException error)
        {
            Status = LocalizeSelection(error);
            return;
        }
        try
        {
            await _settingsGate.WaitAsync(cancellationToken);
            try
            {
                SettingsSnapshot updated = await DefaultRecognitionModeSettings.ApplyAsync(
                    _inference, modeId, cancellationToken);
                DefaultRecognitionMode = DefaultRecognitionModeSettings.Read(
                    updated, selection.SupportsDefaultRecognitionMode);
                Status = $"已保存默认识别模式：{DisplayName(modeId)}";
            }
            finally { _settingsGate.Release(); }
        }
        catch (OperationCanceledException) { throw; }
        catch (InferenceClientException error)
        {
            // 保存失败：原已提交默认、持久值与投影均不变，仅提示可重试。
            Status = LocalizeV2(error);
            return;
        }
        catch (RuntimeSelectionException error)
        {
            Status = LocalizeSelection(error);
            return;
        }
        // 保存成功后重发布任务目录快照的默认状态，任务页继承选项立即反映。
        PublishRecognitionSelection(selection, DefaultRecognitionMode);
    }

    /// <summary>
    /// 通过 /v2/settings extra.mineru_recognition 写入全局 MinerU 识别
    /// 偏好（tier/ocr_mode/page_range/language）。写入需要 Backend 声明
    /// ocr.mineru-config.v1；tier/language 必须在当前目录内可用（未知或
    /// 不可用 fail closed，不静默降级）。保存成功后重发布任务目录快照，
    /// 在跑/已排队任务参数不变。
    /// </summary>
    public async Task SetMineruRecognitionAsync(
        string? tier,
        string? ocrMode,
        string? pageRange,
        string? language,
        CancellationToken cancellationToken)
    {
        RuntimeSelectionService? selection = _selection;
        if (selection is null)
        {
            Status = MineruCatalogUnavailableStatus();
            return;
        }
        if (!selection.SupportsMineruConfig)
        {
            Status = $"当前 Backend 未声明 {RuntimeSelectionService.MineruConfigCapability}，无法保存 MinerU 识别参数";
            return;
        }
        if (!MineruRecognitionSettings.TryParseTier(tier, out MineruTier tierValue))
        {
            Status = "未知 MinerU 识别档位，请重新选择";
            return;
        }
        if (!MineruRecognitionSettings.TryParseOcrMode(ocrMode, out MineruOcrMode ocrModeValue))
        {
            Status = "未知 MinerU OCR 模式，请重新选择";
            return;
        }
        string normalizedPageRange = pageRange?.Trim().ToLowerInvariant() ?? "";
        if (!MineruRecognitionSettings.IsValidPageRange(normalizedPageRange))
        {
            Status = "页码范围请填写 all 或 1,3-5；r1 表示最后一页";
            return;
        }
        if (string.IsNullOrWhiteSpace(language))
        {
            Status = "MinerU 语言不能为空";
            return;
        }
        // 语言只能来自目录声明值（ch/korean/...），不造不存在的 wire 值；
        // 仅本地模式生效，远程由服务端启动参数决定（UI 侧禁用编辑）。
        if (!selection.MineruLanguages.Contains(language, StringComparer.Ordinal))
        {
            Status = "当前运行时目录不提供该 MinerU 语言，请重新选择";
            return;
        }
        var preference = new MineruRecognitionPreference(
            tierValue, ocrModeValue, normalizedPageRange, language);
        try
        {
            // 与提交路径同一严格度：目录层校验（tier 可用性/语言在目录内）。
            selection.MineruConfigFor("mineru_document", preference);
        }
        catch (RuntimeSelectionException error)
        {
            Status = LocalizeSelection(error);
            return;
        }
        try
        {
            await _settingsGate.WaitAsync(cancellationToken);
            try
            {
                SettingsSnapshot updated = await MineruRecognitionSettings.ApplyAsync(
                    _inference, preference, cancellationToken);
                MineruRecognition = MineruRecognitionSettings.Read(
                    updated, selection.SupportsMineruConfig);
                Status = "已保存 MinerU 识别参数";
            }
            finally { _settingsGate.Release(); }
        }
        catch (OperationCanceledException) { throw; }
        catch (ArgumentException error) { Status = error.Message; return; }
        catch (InferenceClientException error) { Status = LocalizeV2(error); return; }
        // 保存成功：立即重发布偏好，消费方无需等待目录刷新。
        PublishRecognitionSelection(selection, DefaultRecognitionMode);
    }

    private sealed record ModelPreparation(Wire.RecognitionModeId Mode, CancellationTokenSource Cancellation);

    private ModelPreparation? _modelPreparation;
    public bool IsPreparingPaddleText => Volatile.Read(ref _modelPreparation)?.Mode == Wire.RecognitionModeId.PaddleText;
    internal bool IsPreparingVlRegion => Volatile.Read(ref _modelPreparation)?.Mode == Wire.RecognitionModeId.PaddleRegionVl;
    internal bool IsPreparingVlDocument => Volatile.Read(ref _modelPreparation)?.Mode == Wire.RecognitionModeId.PaddleVlDocument;

    public void CancelPaddleText() => CancelModelPreparation(Wire.RecognitionModeId.PaddleText);
    internal void CancelVlRegion() => CancelModelPreparation(Wire.RecognitionModeId.PaddleRegionVl);
    internal void CancelVlDocument() => CancelModelPreparation(Wire.RecognitionModeId.PaddleVlDocument);

    private void CancelModelPreparation(Wire.RecognitionModeId mode)
    {
        ModelPreparation? preparation = Volatile.Read(ref _modelPreparation);
        if (preparation?.Mode != mode) return;
        try { preparation.Cancellation.Cancel(); }
        catch (ObjectDisposedException) when (!ReferenceEquals(preparation, Volatile.Read(ref _modelPreparation))) { }
    }

    internal Task SetVlRegionAsync(VlRegionPreference preference, CancellationToken cancellationToken) =>
        SetVlPreferenceAsync(preference, null, cancellationToken);

    internal Task SetVlDeviceAsync(string device, CancellationToken cancellationToken) =>
        SetVlPreferenceAsync(null, device, cancellationToken);

    private async Task SetVlPreferenceAsync(
        VlRegionPreference? region, string? device, CancellationToken cancellationToken)
    {
        await _settingsGate.WaitAsync(cancellationToken);
        try
        {
            RecognitionSelectionSnapshot? snapshot = RecognitionSelection;
            string modeId = region is null ? RecognitionModeCatalog.VlDocumentModeId : RecognitionModeCatalog.VlRegionModeId;
            RecognitionModeOption? mode = snapshot?.Catalog.RecognitionModes.FirstOrDefault(item => item.Id == modeId);
            if (snapshot is null || mode is null)
            {
                Status = $"当前运行环境未提供 {DisplayName(modeId)}。";
                return;
            }
            if ((region ?? new VlRegionPreference(Device: device!)).ValidationError(mode) is { } error)
            {
                Status = error;
                return;
            }

            long generation = Volatile.Read(ref _selectionGeneration);
            SettingsSnapshot current = await _inference.GetSettingsAsync(cancellationToken);
            if (generation != Volatile.Read(ref _selectionGeneration)) return;
            SettingsSnapshot requested = region is not null ? region.Apply(current) : current with
            {
                Extra = new Dictionary<string, JsonElement>(current.Extra, StringComparer.Ordinal)
                {
                    [VlRegionPreference.DeviceKey] = JsonSerializer.SerializeToElement(device),
                },
            };
            SettingsSnapshot updated = await _inference.UpdateSettingsAsync(requested, cancellationToken);
            if (generation != Volatile.Read(ref _selectionGeneration)) return;
            _vlRegion = VlRegionPreference.Read(updated);
            PublishRecognitionSelection(snapshot.Catalog, DefaultRecognitionMode);
            Status = region is null ? "已保存 VL 计算设备。" : "已保存 VL 区域识别参数。";
        }
        catch (InferenceClientException error)
        {
            Status = LocalizeV2(error);
        }
        finally { _settingsGate.Release(); }
    }

    internal Task ChangeVlRegionResidencyAsync(bool prepare, CancellationToken cancellationToken) =>
        ChangeVlResidencyAsync(Wire.RecognitionModeId.PaddleRegionVl, prepare, cancellationToken);

    internal Task ChangeVlDocumentResidencyAsync(bool prepare, CancellationToken cancellationToken) =>
        ChangeVlResidencyAsync(Wire.RecognitionModeId.PaddleVlDocument, prepare, cancellationToken);

    private async Task ChangeVlResidencyAsync(
        Wire.RecognitionModeId target, bool prepare, CancellationToken cancellationToken)
    {
        string modeId = target == Wire.RecognitionModeId.PaddleVlDocument
            ? RecognitionModeCatalog.VlDocumentModeId : RecognitionModeCatalog.VlRegionModeId;
        RecognitionSelectionSnapshot? snapshot = RecognitionSelection;
        RecognitionModeOption? mode = snapshot?.Catalog.RecognitionModes.FirstOrDefault(item => item.Id == modeId);
        if (mode is not { Availability: "ready" } ||
            (prepare ? !mode.SupportsPreload : !mode.SupportsRelease))
        {
            Status = "当前运行环境未提供此项 VL 资源操作。";
            return;
        }
        if (prepare && snapshot?.VlRegion?.ValidationError(mode) is { } preferenceError)
        {
            Status = preferenceError;
            return;
        }
        if (IsBusy) return;
        if (prepare)
        {
            await PreparePaddleModelAsync(target, mode.PipelineId, cancellationToken);
            return;
        }

        long generation = BeginBusy("正在释放 VL 识别进程。");
        try
        {
            ResidencyStatus residency = await _inference.ReleaseRuntimeAsync(new Wire.RuntimeReleaseRequest
            {
                Pipeline = mode.PipelineId,
                RecognitionMode = target,
            }, cancellationToken);
            if (generation != Volatile.Read(ref _generation)) return;
            ReplaceResidencyEntries(residency);
            await RefreshPaddleCacheAsync(cancellationToken);
            if (generation == Volatile.Read(ref _generation))
                Status = "已释放 VL 识别进程。";
        }
        catch (InferenceClientException error)
        {
            if (generation == Volatile.Read(ref _generation))
                Status = RecognitionOutcomeMapper.SourceFailure(error) ?? LocalizeV2(error);
        }
        finally { EndBusy(generation); }
    }

    private IReadOnlyList<ResidencyEntry> _paddleCache = [];
    internal bool PaddleModelsMissing(PaddleModeOptions? options = null, string mode = "paddle_text")
    {
        bool Missing(string role) => _paddleCache.Any(
            e => e.ResourceId == $"{mode}_{role}" && e.ModelsPrepared == false);
        if (mode == RecognitionModeCatalog.VlRegionModeId) return Missing("vl");
        if (mode == RecognitionModeCatalog.VlDocumentModeId) return Missing("layout") || Missing("vl");
        bool tables = mode == "paddle_table" || (options?.UseTableRecognition ?? true);
        return Missing(options?.ModelPreset ?? "small")
            || Missing("layout")
            || tables && (Missing("tables") ||
                (options?.UseTableOrientationClassify ?? true) && Missing("table_orientation"))
            || (options?.UseDocOrientationClassify ?? true) && Missing("doc_orientation")
            || options?.UseDocUnwarping is true && Missing("doc_unwarping")
            || options?.UseTextlineOrientation is true && Missing("textline_orientation");
    }
    internal bool HasMissingPaddleModels => _paddleCache.Any(e => e.ModelsPrepared is false &&
        e.ResourceId?.StartsWith("paddle_", StringComparison.Ordinal) == true &&
        e.ResourceId != $"{RecognitionModeCatalog.VlRegionModeId}_vl" &&
        !e.ResourceId.StartsWith(RecognitionModeCatalog.VlDocumentModeId + "_", StringComparison.Ordinal));
    private long _cacheReadGeneration;
    private void InvalidatePaddleCache()
    {
        lock (_busyGuard)
        {
            _cacheReadGeneration++;
            _paddleCache = [];
        }
    }

    private long BeginPaddleCacheRead()
    {
        lock (_busyGuard) return ++_cacheReadGeneration;
    }

    private void ApplyPaddleCache(long read, ResidencyStatus status)
    {
        lock (_busyGuard)
        {
            if (read == _cacheReadGeneration) _paddleCache = status.Entries;
        }
    }

    internal async Task RefreshPaddleCacheAsync(CancellationToken token)
    {
        if (!CanReadPaddleCache) return;
        long generation = BeginPaddleCacheRead();
        try
        {
            var status = await _inference.GetResidencyAsync(token);
            ApplyPaddleCache(generation, status);
        }
        catch (Exception error) when (error is NotSupportedException or InferenceClientException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            AppLog.Warn($"Model availability unavailable: {error.GetType().Name}");
        }
    }

    private bool CanReadPaddleCache => CanPreparePaddleText ||
        Selection?.RecognitionModes.Any(mode => RecognitionModeCatalog.UsesVlDevice(mode.Id)) is true;

    public bool CanPreparePaddleText => Selection?.SupportsRecognitionModes is true &&
        Selection.RecognitionModes.Any(mode => mode.Id == "paddle_text" &&
            mode.Availability == "ready" && mode.SupportsPreload);

    public async Task PreparePaddleTextAsync(CancellationToken cancellationToken)
    {
        if (!CanPreparePaddleText)
        {
            Status = "请先刷新识别服务，确认支持 Paddle 文字模型准备。";
            return;
        }
        await PreparePaddleModelAsync(Wire.RecognitionModeId.PaddleText, "OCR", cancellationToken);
    }

    private async Task PreparePaddleModelAsync(
        Wire.RecognitionModeId mode, string pipeline, CancellationToken cancellationToken)
    {
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var operation = new ModelPreparation(mode, preparation);
        if (Interlocked.CompareExchange(ref _modelPreparation, operation, null) is not null) return;
        bool isVl = mode is Wire.RecognitionModeId.PaddleRegionVl or Wire.RecognitionModeId.PaddleVlDocument;
        string resourceId = isVl ? "paddle-vl" : "paddle";
        long generation = BeginBusy(isVl
            ? "正在准备 VL 识别模型。"
            : "正在准备 small 文字检测、识别和文档方向模型，首次使用需要下载。");
        try
        {
            Task<ResidencyStatus> loading = _inference.PreloadRuntimeAsync(
                new Wire.RuntimePreloadRequest
                {
                    Pipelines = (string[])[pipeline],
                    RecognitionModes = (Wire.RecognitionModeId[])[mode],
                }, preparation.Token);
            while (!loading.IsCompleted && !preparation.IsCancellationRequested &&
                generation == Volatile.Read(ref _generation))
            {
                if (await Task.WhenAny(loading, Task.Delay(500, preparation.Token)) == loading ||
                    preparation.IsCancellationRequested) break;
                try
                {
                    var snapshot = await _inference.GetResidencyAsync(preparation.Token);
                    if (loading.IsCompleted || generation != Volatile.Read(ref _generation)) break;
                    var worker = snapshot.Entries.FirstOrDefault(e => e.ResourceId == resourceId)?.Worker;
                    if (worker is not null &&
                        worker.TryGetValue("model_stage", out var stage) && stage.ValueKind == JsonValueKind.String &&
                        worker.TryGetValue("model_name", out var model) && model.ValueKind == JsonValueKind.String)
                    {
                        Status = stage.GetString() switch
                        {
                            "downloading" => $"正在下载模型 {model.GetString()}",
                            "preparing" => $"正在准备模型 {model.GetString()}",
                            "ready" => isVl ? "模型文件已就绪，正在启动 VL 识别。" : "模型文件已就绪，正在加载文字识别管道。",
                            _ => Status,
                        };
                    }
                }
                catch (OperationCanceledException) when (preparation.IsCancellationRequested) { break; }
                catch (Exception error) when (error is InferenceClientException or NotSupportedException or OperationCanceledException)
                {
                    AppLog.Warn($"Model progress unavailable: {error.GetType().Name}");
                    break;
                }
            }
            ResidencyStatus residency = await loading;
            preparation.Token.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _generation)) return;
            if (isVl) ReplaceResidencyEntries(residency);
            await RefreshPaddleCacheAsync(preparation.Token);
            preparation.Token.ThrowIfCancellationRequested();
            if (generation == Volatile.Read(ref _generation))
                Status = isVl ? "VL 识别模型已就绪。" : "Paddle 默认文字模型已准备好。";
        }
        catch (OperationCanceledException)
        {
            if (generation == Volatile.Read(ref _generation))
                Status = preparation.IsCancellationRequested
                    ? "已取消准备，已完成的模型文件会保留。"
                    : isVl ? "VL 模型准备超时，请检查网络后重试。" : "文字模型准备超时，请检查网络后重试。";
        }
        catch (InferenceClientException error)
        {
            if (generation == Volatile.Read(ref _generation))
                Status = RecognitionOutcomeMapper.DeviceFailure(error) ?? RecognitionOutcomeMapper.SourceFailure(error) ??
                    (isVl ? "VL 模型准备失败，请检查模型来源、网络和磁盘空间后重试。"
                        : "文字模型准备失败，请检查模型来源、网络和磁盘空间后重试。");
        }
        finally
        {
            Interlocked.Exchange(ref _modelPreparation, null);
            EndBusy(generation);
        }
    }

    /// <summary>
    /// 对已保存的远程 MinerU 配置执行真实准备：/v2/runtime/preload
    /// （pipelines=['MinerU']、recognition_modes=['mineru_document']），
    /// 请求由 Backend 转发到远程 MinerU 4 服务（前端不直连），完成后回读
    /// 刷新 health/tier 目录。不宣称服务可解析，tier 可用性以刷新后的
    /// 目录与实际识别任务为准。
    /// </summary>
    public async Task PrepareMineruRemoteAsync(CancellationToken cancellationToken)
    {
        RuntimeSelectionService? selection = _selection;
        if (selection is null)
        {
            Status = MineruCatalogUnavailableStatus();
            return;
        }
        if (MineruConnection?.IsRemote != true)
        {
            Status = "请先保存远程 MinerU 配置，再执行验证与准备。";
            return;
        }
        RecognitionModeOption mineruMode;
        try
        {
            mineruMode = selection.FindRecognitionMode("mineru_document");
        }
        catch (RuntimeSelectionException error)
        {
            Status = LocalizeSelection(error);
            return;
        }
        if (!mineruMode.SupportsPreload)
        {
            Status = "当前运行时声明 mineru_document 不支持预加载，请更新 Backend。";
            return;
        }
        long generation = BeginBusy("正在验证并准备远程 MinerU 服务…");
        try
        {
            if (generation != Volatile.Read(ref _generation)) return;
            await _inference.PreloadRuntimeAsync(
                new Wire.RuntimePreloadRequest
                {
                    Pipelines = (string[])["MinerU"],
                    RecognitionModes = (VibeOCR.Runtime.Contracts.Generated.Wire.RecognitionModeId[])[Wire.RecognitionModeId.MineruDocument],
                },
                cancellationToken);
            // 准备完成必须回读：tier/能力目录以刷新后的 Backend 目录为准。
            if (generation != Volatile.Read(ref _generation)) return;
            await LoadSelectionSerializedAsync(forceReload: true, cancellationToken, generation);
            if (generation == Volatile.Read(ref _generation))
                Status = "远程 MinerU 准备已执行并刷新目录；tier 可用性以识别任务实际结果为准。";
        }
        catch (OperationCanceledException) { if (generation == Volatile.Read(ref _generation)) Status = "已取消"; }
        catch (NotSupportedException)
        {
            if (generation == Volatile.Read(ref _generation))
                Status = "当前 Supervisor 不支持运行时预加载，请更新运行环境。";
        }
        catch (InferenceClientException error) { if (generation == Volatile.Read(ref _generation)) Status = LocalizeMineruPreparationFailure(error); }
        catch (RuntimeSelectionException error) { if (generation == Volatile.Read(ref _generation)) Status = LocalizeSelection(error); }
        finally { EndBusy(generation); }
    }

    /// <summary>
    /// 目录未加载时的 MinerU 配置指引。无已启动运行环境承载识别服务时刷新
    /// 永远无效，必须如实说明：远程 MinerU 不需要本地 MinerU/PaddleOCR 依赖，
    /// 但设置与目录服务运行在已安装的运行环境里。环境证据来自 Runtime
    /// 权威快照，宿主不自行推断依赖图，也不默认安装任何引擎。
    /// </summary>
    internal string MineruCatalogUnavailableStatus() => "运行时目录尚未加载，请先启动识别服务。";

    /// <summary>
    /// 远程准备失败的本地化：仅对 Runtime 白名单化的 ValidationError
    /// reason（mineru_api_endpoint_incompatible /
    /// mineru_api_authentication_failed，以及服务端门禁的
    /// mineru_server_version_unsupported / mineru_server_contract_unsupported /
    /// mineru_server_unreachable / mineru_server_not_ready）给出可操作建议；
    /// 其余按既有 v2 错误码本地化，不回显远程服务正文、URL 或 API Key。
    /// 版本范围的事实源在识别服务（mineru_server_contract），这里只承载文案。
    /// </summary>
    internal static string LocalizeMineruPreparationFailure(InferenceClientException error)
    {
        if (error.Code == HttpV2ErrorCode.ValidationError &&
            error.Detail.TryGetValue("reason", out JsonElement reason) &&
            reason.ValueKind == JsonValueKind.String)
        {
            switch (reason.GetString())
            {
                case "mineru_api_endpoint_incompatible":
                    return "远程 MinerU 服务接口不匹配：请填自部署 MinerU 4（4.1.3 及以上）解析服务的根地址（如 https://mineru4.example.com），不要带 /file_parse 等具体路径，也不要填 OpenAI/VLM 兼容地址；修正后保存再重试。";
                case "mineru_api_authentication_failed":
                    return "远程 MinerU 服务拒绝了认证：请检查已保存的 API Key 是否正确且对该服务有效；修正后保存再重试。";
                case "mineru_server_version_unsupported":
                    return "远程 MinerU 服务版本不受支持：自部署服务端须为 MinerU 4.1.3 及以上且低于 5（4.0.x 旧接口与 5.x 不受支持）；请升级或更换服务端后重试。";
                case "mineru_server_contract_unsupported":
                    return "远程 MinerU 服务未声明解析所需的能力（上传与默认输出格式）：请检查服务端 /v1/health 与启动配置后重试。";
                case "mineru_server_unreachable":
                    return "无法连接远程 MinerU 服务或服务未按预期响应健康检查（GET /v1/health）：请检查根地址、网络/代理与证书后重试。";
                case "mineru_server_not_ready":
                    return "远程 MinerU 服务未就绪（模型加载中或加载失败）：请稍后重试；持续出现时请检查服务端日志。";
            }
        }
        return LocalizeV2(error);
    }

    public void Cancel() => CancelPaddleText();

    // 仅隔离首帧 smoke 设置。回调进入时，真实 Settings 单飞门已经占用。
    internal Func<CancellationToken, Task>? SmokeBeforeSelectionRead { get; set; }

    private async Task<bool> LoadSelectionSerializedAsync(
        bool forceReload,
        CancellationToken cancellationToken,
        long? snapshotGeneration = null)
    {
        await _settingsGate.WaitAsync(cancellationToken);
        try
        {
            if (snapshotGeneration is { } generation &&
                generation != Volatile.Read(ref _generation))
            {
                // 旧快照流程在等门期间被失效（实例更换/新读取）：不得清掉
                // 新代的 selection 并以新代身份继续读取投影。
                return false;
            }
            if (!forceReload && RecognitionSelection is not null)
            {
                return true;
            }
            // LoadSnapshot has just read residency for this same generation.
            if (forceReload) ResetSelection(clearCache: snapshotGeneration is null);
            if (SmokeBeforeSelectionRead is { } beforeRead) await beforeRead(cancellationToken);
            bool loaded = await LoadSelectionCoreAsync(cancellationToken);
            if (loaded && snapshotGeneration is null && CanReadPaddleCache &&
                Selection?.Health.Capabilities.Contains(
                    VibeOCR.Runtime.Contracts.Generated.RuntimeProtocol.RUNTIME_SETTINGS_V2,
                    StringComparer.Ordinal) == true)
            {
                long beforeReadGeneration = Volatile.Read(ref _selectionGeneration);
                InvalidatePaddleCache();
                await RefreshPaddleCacheAsync(cancellationToken);
                return beforeReadGeneration == Volatile.Read(ref _selectionGeneration);
            }
            return loaded;
        }
        finally
        {
            _settingsGate.Release();
        }
    }

    private async Task<bool> LoadSelectionCoreAsync(CancellationToken cancellationToken)
    {
        long selectionGeneration = Volatile.Read(ref _selectionGeneration);
        try
        {
            Wire.Health health = await _inference.GetHealthAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            RuntimeSelectionService selection = new(health);
            SettingsSnapshot settings = await _inference.GetSettingsAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<string> selectedSourceIds = settings.DownloadSourceIds ?? [];
            if (selectionGeneration != Volatile.Read(ref _selectionGeneration)) return false;

            // Commit one complete catalog snapshot only after every remote read
            // succeeds. Concurrent bootstrap/execution callers then observe the
            // same selection instead of a partially projected catalog.
            WorkerSettingsWarning = settings.Extra.TryGetValue("worker_settings_error", out JsonElement workerError) && workerError.ValueKind == JsonValueKind.String ? workerError.GetString() ?? "" : "";
            RecognitionDevice = settings.RecognitionDevice;
            PaddleIdleSeconds = settings.PaddleIdleSeconds;
            MineruIdleSeconds = settings.MineruIdleSeconds;
            _selectedSourceIds = selectedSourceIds;
            MineruConnection = MineruConnectionSettings.Read(
                settings, selection.SupportsMineruRemoteApi);
            DefaultRecognitionMode = DefaultRecognitionModeSettings.Read(
                settings, selection.SupportsDefaultRecognitionMode);
            MineruRecognition = MineruRecognitionSettings.Read(
                settings, selection.SupportsMineruConfig);
            _vlRegion = selection.RecognitionModes.Any(mode => RecognitionModeCatalog.UsesVlDevice(mode.Id))
                ? VlRegionPreference.Read(settings) : null;
            Sources = ProjectSources(selection, selectedSourceIds);
            // Publish the catalog marker last. Readers that observe the new
            // selection can therefore also observe its matching projections;
            // command paths additionally await this same gate. 投影写入可能
            // 重入 OnSettingsChanged/InvalidateSnapshot 推进代际：发布前
            // 复核，失效则不发布旧 snapshot。
            if (selectionGeneration != Volatile.Read(ref _selectionGeneration))
                return false;
            _selection = selection;
            PublishRecognitionSelection(selection, DefaultRecognitionMode);
            return true;
        }
        catch (NotSupportedException)
        {
            // Pre-2.7 clients do not expose health; selection stays unloaded.
            // 迟到旧实例的 NotSupported 同样受代际约束，不得绕过失效。
            return selectionGeneration == Volatile.Read(ref _selectionGeneration);
        }
        catch (RuntimeSelectionException error)
        {
            if (selectionGeneration == Volatile.Read(ref _selectionGeneration))
                Status = LocalizeSelection(error);
            throw;
        }
        catch (InferenceClientException error)
        {
            // 迟到失败与迟到成功同一代际闸门：旧实例/旧目录读取的失败
            // 不得覆盖新实例状态。
            if (selectionGeneration == Volatile.Read(ref _selectionGeneration))
                Status = LocalizeV2(error);
            throw;
        }
    }

    private IReadOnlyList<string> ComposeSourceSelection(string kind, string? sourceId)
    {
        List<string> next = [.. _selectedSourceIds.Where(id =>
            !IsSelectionForKind(id, kind))];
        if (!string.IsNullOrWhiteSpace(sourceId))
        {
            next.Add(sourceId);
        }
        return next;
    }

    private bool IsSelectionForKind(string sourceId, string kind) =>
        _selection?.Sources.Any(source =>
            source.Id == sourceId &&
            string.Equals(source.Kind, kind, StringComparison.Ordinal)) == true;

    private void PublishRecognitionSelection(
        RuntimeSelectionService selection,
        DefaultRecognitionModeState? defaultMode = null)
    {
        // 统一从当前 MineruRecognition 投影解析：任何重发布路径（目录
        // 加载/保存默认模式/保存识别参数）都携带已存偏好或 Invalid
        // fail-closed 标记，不会把已保存配置清掉。
        (MineruRecognitionPreference? preference, string? error) =
            MineruRecognitionPreferenceFrom(MineruRecognition);
        Volatile.Write(
            ref _recognitionSelection,
            new RecognitionSelectionSnapshot(
                selection,
                BindingFor(defaultMode),
                defaultMode?.ModeId,
                preference,
                error,
                _vlRegion is null ? null : _vlRegion with
                {
                    Source = _selectedSourceIds.FirstOrDefault(
                        id => id.StartsWith("paddleocr-", StringComparison.Ordinal)) ?? "default",
                    LayoutDevice = RecognitionDevice ?? "auto",
                }));
    }

    private static (MineruRecognitionPreference? Preference, string? Error)
        MineruRecognitionPreferenceFrom(MineruRecognitionState? state)
    {
        if (state is not { Supported: true, Stored: true })
        {
            return (null, null);
        }
        if (state.Invalid || state.Tier is not { } tier || state.OcrMode is not { } ocrMode ||
            state.PageRange is not { } pageRange || state.Language is not { } language)
        {
            return (null, state.InvalidReason ?? "mineru_recognition_shape");
        }
        return (new MineruRecognitionPreference(tier, ocrMode, pageRange, language), null);
    }

    private static RuntimeDefaultModeBinding BindingFor(
        DefaultRecognitionModeState? defaultMode) => defaultMode switch
    {
        null or { Supported: false } => RuntimeDefaultModeBinding.NotApplicable,
        { ModeId: RecognitionModeCatalog.VlRegionModeId } => RuntimeDefaultModeBinding.Invalid,
        { ModeId: { } id } when !string.IsNullOrWhiteSpace(id) => RuntimeDefaultModeBinding.Bound,
        { Stored: true } => RuntimeDefaultModeBinding.Invalid,
        _ => RuntimeDefaultModeBinding.Unread,
    };

    private static IReadOnlyList<SettingsSourceOption> ProjectSources(
        RuntimeSelectionService selection,
        IReadOnlyList<string> selectedIds) =>
        (SettingsSourceOption[])[.. selection.Sources
            .Where(source => UserSelectableSourceKinds.Contains(source.Kind))
            .Select(source => new SettingsSourceOption(
                source.Kind,
                source.Id,
                SourceDisplayName(source),
                selectedIds.Contains(source.Id)))];

    internal static string DisplayName(OcrEngine engine) => engine switch
    {
        // RapidOcr 已退役：仅历史记录诊断展示；目录不再提供该引擎。
        OcrEngine.RapidOcr => "RapidOCR（已退役）",
        OcrEngine.Windows => "Windows OCR",
        OcrEngine.PaddleOcr => "PaddleOCR",
        _ => engine.ToString(),
    };

    internal static string DisplayName(string mode) => mode switch
    {
        // Rapid 模式已退役：仅历史配置/结果诊断展示，不再提供可执行分支。
        "rapid_text" => "快速 OCR（RapidOCR，已退役）",
        "windows_text" => "Windows OCR（系统内置）",
        "paddle_text" => "通用 OCR（PaddleOCR）",
        "paddle_structure" => "文档结构识别（PP-StructureV3）",
        // #270：已退役模式仅用于历史配置/结果的诊断展示。
        RecognitionModeCatalog.VlRegionModeId => "VL 区域识别",
        RecognitionModeCatalog.VlDocumentModeId => "VL 文档识别（PaddleOCR-VL）",
        "paddle_document_vl" => "视觉文档解析（PaddleOCR-VL，已退役）",
        "mineru_document" => "深度文档解析（MinerU）",
        "paddle_table" => "表格结构识别（PaddleOCR）",
        "paddle_formula" => "数学公式识别（PaddleOCR，已退役）",
        "rapid_table" => "表格结构识别（RapidTable，已退役）",
        _ => mode,
    };

    internal static string SourceDisplayName(Wire.DownloadSourceDescriptor source) => source.Id switch
    {
        "tuna-pypi" => "TUNA PyPI 镜像",
        "pypi" => "PyPI 官方源",
        "huggingface" or "paddleocr-huggingface" or "mineru-huggingface" => "Hugging Face",
        "modelscope" or "paddleocr-modelscope" or "mineru-modelscope" => "ModelScope",
        "paddleocr-bos" => "百度 BOS",
        _ => source.Id,
    };

    internal static string LocalizeSelection(RuntimeSelectionException error) =>
        error.ReasonCode == VibeOCR.Platform.Inference.InferenceClientException.ProductRuntimeDamagedReason
            ? "VibeOCR 随包运行组件损坏；请通过应用内更新或重新获取完整安装包修复。应用不会在线安装依赖。"
            : error.Kind switch
    {
        RuntimeSelectionErrorKind.CapabilityMissing => "当前 Backend 不支持该选择能力",
        RuntimeSelectionErrorKind.InvalidCatalogEntry or RuntimeSelectionErrorKind.DuplicateCatalogEntry
            => "运行时目录数据无效，请刷新或更新 Backend",
        RuntimeSelectionErrorKind.RecognitionModeRetired => "识别模式已退役，请重新选择可用模式",
        RuntimeSelectionErrorKind.UnknownEngine => "未知引擎，请重新选择",
        RuntimeSelectionErrorKind.EngineUnavailable => "该引擎当前不可用，请先安装所需依赖或选择其他引擎",
        RuntimeSelectionErrorKind.UnknownSource => "未知下载源，请重新选择",
        RuntimeSelectionErrorKind.DuplicateSourceKind => "每种下载源类别只能选择一个",
        RuntimeSelectionErrorKind.UnknownFeature => "当前加速器不支持该功能",
        _ => "选择失败",
    };
    private static string LocalizeV2(HttpV2ErrorCode code) => code switch
    {
        HttpV2ErrorCode.Unauthorized => "Supervisor 会话无效",
        HttpV2ErrorCode.ForbiddenLoopback => "Supervisor 拒绝非本地连接",
        HttpV2ErrorCode.BackendUnavailable or HttpV2ErrorCode.TransientBackend => "Supervisor 暂不可用，请重试",
        HttpV2ErrorCode.OutOfMemory => "内存或显存不足",
        HttpV2ErrorCode.SupervisorDraining => "Supervisor 正在关闭，请稍后",
        HttpV2ErrorCode.ProtocolMismatch => "Supervisor 协议不兼容",
        HttpV2ErrorCode.OcrEngineUnknown => "未知引擎，请重新选择",
        HttpV2ErrorCode.OcrEngineUnavailable => "所选引擎不可用，请在设置中重选",
        HttpV2ErrorCode.OcrEnginePreparationRequired => "所选引擎需要先准备依赖",
        HttpV2ErrorCode.OcrEngineNotValidForPipeline => "该管线不支持所选引擎",
        HttpV2ErrorCode.OcrEngineLanguageUnavailable => "所选引擎缺少语言包",
        HttpV2ErrorCode.DownloadSourceUnknown => "未知下载源，请重新选择",
        HttpV2ErrorCode.RuntimeComponentUnknown => "未知运行时组件",
        HttpV2ErrorCode.RuntimeCapabilityUnavailable => "当前 Backend 不支持该能力",
        _ => "操作失败",
    };

    /// <summary>#321：随包 Runtime 闭包损坏是产品损坏，不引导重选/在线
    /// 准备；其余按稳定错误码本地化。</summary>
    internal static string LocalizeV2(InferenceClientException error) =>
        error.IsProductRuntimeDamaged
            ? "VibeOCR 随包运行组件损坏；请通过应用内更新或重新获取完整安装包修复。应用不会在线安装依赖。"
            : LocalizeV2(error.Code);

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
