using VibeOCR.Contracts.HttpV2;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;

namespace VibeOCR.Platform.Bootstrap;

/// <summary>
/// UI-neutral projection of one typed Protocol recognition-mode descriptor.
/// Pipeline and engine remain the existing job wire fields; the mode id is the
/// user-facing semantic choice that binds them together.
/// </summary>
public sealed record RecognitionModeOption(
    string Id,
    string Family,
    string PipelineId,
    OcrEngine? Engine,
    string Provisioning,
    string Availability,
    string? ReasonCode,
    string? RequiredComponent,
    IReadOnlyList<string> SupportedOptions,
    string LifecycleKind,
    bool SupportsPreload,
    bool SupportsTtl,
    bool SupportsPinning,
    bool SupportsRelease,
    bool VlVulkanAvailable = false)
{
    public bool IsUsable => Availability == "ready" ||
        (Id != RecognitionModeCatalog.VlRegionModeId && Availability == "preparation_required");
}

/// <summary>
/// Validated Protocol 2.8 recognition-mode catalog. The generated SDK owns the
/// wire shape and enums; this adapter only enforces the cross-field invariants
/// that make each stable mode id unambiguous to the product.
/// </summary>
public sealed record RecognitionModeCatalog(IReadOnlyList<RecognitionModeOption> Modes)
{
    public const string Capability = "ocr.recognition-modes.v1";
    public const string VlRegionCapability = "ocr.vl-region.v1";
    public const string VlRegionModeId = "paddle_region_vl";
    public const string VlRegionPipeline = "PaddleOCR-VL-Region";
    public const string VlDocumentCapability = "ocr.vl-document.v1";
    public const string VlDocumentModeId = "paddle_vl_document";
    public const string VlDocumentPipeline = "PaddleOCR-VL-Document";

    public static bool UsesVlDevice(string? modeId) => modeId is VlRegionModeId or VlDocumentModeId;

    /// <summary>
    /// 已退役模式 id（wire 枚举值保留供历史读取）。目录不再声明
    /// 它们；调用方用它把旧默认/固定/快捷键选择诊断为“已退役，请重新选择”。
    /// rapid_text / rapid_table 随 RapidOCR/RapidTable 退役：旧保存的
    /// 选择由设置迁移映射到 paddle_text / paddle_table，不再提供可执行分支。
    /// </summary>
    public static readonly IReadOnlySet<string> RetiredModeIds = new HashSet<string>(
        StringComparer.Ordinal)
    {
        "paddle_document_vl",
        "paddle_formula",
        "rapid_text",
        "rapid_table",
    };

    public static bool IsRetiredModeId(string? modeId) =>
        modeId is not null && RetiredModeIds.Contains(modeId);

    private sealed record ExpectedMode(
        Wire.RecognitionModeFamily Family,
        Wire.ExecutionPipelineId Pipeline,
        Wire.OcrEngineId? Engine,
        Wire.RecognitionModeProvisioning Provisioning,
        Wire.RecognitionModeLifecycleKind LifecycleKind);

    private static readonly IReadOnlyDictionary<Wire.RecognitionModeId, ExpectedMode> Expected =
        new Dictionary<Wire.RecognitionModeId, ExpectedMode>
        {
            // RapidText 已退役：不再进入目录合同；wire 枚举值保留仅供识别旧
            // 持久化/请求并提示重新选择（RetiredModeIds 同步收编）。
            [Wire.RecognitionModeId.WindowsText] = Mode(
                Wire.RecognitionModeFamily.Text,
                Wire.ExecutionPipelineId.OCR,
                Wire.OcrEngineId.Windows,
                Wire.RecognitionModeProvisioning.OperatingSystem,
                Wire.RecognitionModeLifecycleKind.Unmanaged),
            [Wire.RecognitionModeId.PaddleText] = Mode(
                Wire.RecognitionModeFamily.Text,
                Wire.ExecutionPipelineId.OCR,
                Wire.OcrEngineId.Paddleocr,
                Wire.RecognitionModeProvisioning.BaseRuntime,
                Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
            [Wire.RecognitionModeId.PaddleStructure] = Paddle(
                Wire.RecognitionModeFamily.Document,
                Wire.ExecutionPipelineId.PPStructureV3),
            // #270：paddle_document_vl / paddle_formula 已退役：不再进入目录
            // 合同；wire 枚举值保留仅供识别旧持久化/请求并提示重新选择。
            [Wire.RecognitionModeId.MineruDocument] = Mode(
                Wire.RecognitionModeFamily.Document,
                Wire.ExecutionPipelineId.MinerU,
                null,
                Wire.RecognitionModeProvisioning.AdvancedComponent,
                Wire.RecognitionModeLifecycleKind.ProcessKeepAlive),
            [Wire.RecognitionModeId.PaddleRegionVl] = Paddle(
                Wire.RecognitionModeFamily.Specialized,
                Wire.ExecutionPipelineId.PaddleOCRVLRegion),
            [Wire.RecognitionModeId.PaddleVlDocument] = Paddle(
                Wire.RecognitionModeFamily.Document,
                Wire.ExecutionPipelineId.PaddleOCRVLDocument),
            [Wire.RecognitionModeId.PaddleTable] = Paddle(
                Wire.RecognitionModeFamily.Specialized,
                Wire.ExecutionPipelineId.TABLERECOGNITION),
            // RapidTable 已退役：表格语义统一由 paddle_table 承载；RAPID_TABLE
            // 管线映射保留仅供历史结果/记录的字符串投影。
        };

    public static RecognitionModeCatalog FromWire(
        Wire.RecognitionModeCatalog catalog, bool supportsVlRegion = false, bool supportsVlDocument = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var result = new List<RecognitionModeOption>(catalog.Modes.Count);
        var ids = new HashSet<Wire.RecognitionModeId>();
        bool IsAdvertised(Wire.RecognitionModeId id) => id switch
        {
            Wire.RecognitionModeId.PaddleRegionVl => supportsVlRegion,
            Wire.RecognitionModeId.PaddleVlDocument => supportsVlDocument,
            _ => true,
        };
        foreach (Wire.RecognitionModeDescriptor descriptor in catalog.Modes)
        {
            if (!ids.Add(descriptor.Id))
            {
                throw Invalid(
                    $"Recognition mode '{ModeId(descriptor.Id)}' is declared more than once.");
            }
            if (!Expected.TryGetValue(descriptor.Id, out ExpectedMode? expected) ||
                descriptor.Family != expected.Family ||
                descriptor.PipelineId != expected.Pipeline ||
                descriptor.Engine != expected.Engine ||
                descriptor.Provisioning != expected.Provisioning ||
                descriptor.Lifecycle.Kind != expected.LifecycleKind)
            {
                throw Invalid(
                    $"Recognition mode '{ModeId(descriptor.Id)}' violates its execution or lifecycle contract.");
            }
            if (descriptor.SupportedOptions.Any(string.IsNullOrWhiteSpace) ||
                descriptor.SupportedOptions.Distinct(StringComparer.Ordinal).Count() !=
                descriptor.SupportedOptions.Count)
            {
                throw Invalid(
                    $"Recognition mode '{ModeId(descriptor.Id)}' has invalid supported options.");
            }

            if (descriptor.Id == Wire.RecognitionModeId.PaddleRegionVl)
            {
                if (!IsAdvertised(descriptor.Id)) continue;
                if (!descriptor.SupportedOptions.Contains(VlRegionPreference.TaskKey, StringComparer.Ordinal) ||
                    !descriptor.SupportedOptions.Contains(VlRegionPreference.DeviceKey, StringComparer.Ordinal) ||
                    !descriptor.SupportedOptions.Contains("local_models_only", StringComparer.Ordinal))
                {
                    throw Invalid("VL region recognition is missing required supported options.");
                }
            }

            if (descriptor.Id == Wire.RecognitionModeId.PaddleVlDocument)
            {
                if (!IsAdvertised(descriptor.Id)) continue;
                if (!new HashSet<string>(descriptor.SupportedOptions, StringComparer.Ordinal)
                    .SetEquals([VlRegionPreference.DeviceKey, "vl_source", "layout_device", "local_models_only"]))
                {
                    throw Invalid("VL document recognition requires the documented source, device and offline options.");
                }
            }

            // Lifecycle support flags are negotiated Runtime capabilities, not fixed mode identity.
            result.Add(new RecognitionModeOption(
                ModeId(descriptor.Id),
                Family(descriptor.Family),
                Pipeline(descriptor.PipelineId),
                descriptor.Engine is null ? null : RequestEngine(descriptor.Engine.Value),
                Provisioning(descriptor.Provisioning),
                Availability(descriptor.Availability),
                descriptor.ReasonCode,
                descriptor.RequiredComponent,
                descriptor.SupportedOptions,
                LifecycleKind(descriptor.Lifecycle.Kind),
                descriptor.Lifecycle.SupportsPreload,
                descriptor.Lifecycle.SupportsTtl,
                descriptor.Lifecycle.SupportsPinning,
                descriptor.Lifecycle.SupportsRelease,
                (descriptor.Id is Wire.RecognitionModeId.PaddleRegionVl or Wire.RecognitionModeId.PaddleVlDocument) &&
                descriptor.VlVulkanAvailable is true));
        }
        if (Expected.Keys.Any(id => IsAdvertised(id) && !ids.Contains(id)))
        {
            throw Invalid("Recognition mode catalog must declare every stable mode exactly once.");
        }
        return new RecognitionModeCatalog(result);
    }

    private static ExpectedMode Paddle(
        Wire.RecognitionModeFamily family,
        Wire.ExecutionPipelineId pipeline,
        Wire.OcrEngineId? engine = null) =>
        Mode(
            family,
            pipeline,
            engine,
            Wire.RecognitionModeProvisioning.AdvancedComponent,
            Wire.RecognitionModeLifecycleKind.ProcessKeepAlive);

    private static ExpectedMode Mode(
        Wire.RecognitionModeFamily family,
        Wire.ExecutionPipelineId pipeline,
        Wire.OcrEngineId? engine,
        Wire.RecognitionModeProvisioning provisioning,
        Wire.RecognitionModeLifecycleKind lifecycleKind) =>
        new(
            family,
            pipeline,
            engine,
            provisioning,
            lifecycleKind);

    private static string ModeId(Wire.RecognitionModeId value) => value switch
    {
        // 退役值仅保留字符串投影：目录不再声明它们，历史记录反序列化不
        // 经由本目录适配层。
        Wire.RecognitionModeId.RapidText => "rapid_text",
        Wire.RecognitionModeId.WindowsText => "windows_text",
        Wire.RecognitionModeId.PaddleText => "paddle_text",
        Wire.RecognitionModeId.PaddleStructure => "paddle_structure",
        Wire.RecognitionModeId.PaddleRegionVl => VlRegionModeId,
        Wire.RecognitionModeId.PaddleVlDocument => VlDocumentModeId,
        Wire.RecognitionModeId.PaddleDocumentVl => "paddle_document_vl",
        Wire.RecognitionModeId.MineruDocument => "mineru_document",
        Wire.RecognitionModeId.PaddleTable => "paddle_table",
        Wire.RecognitionModeId.PaddleFormula => "paddle_formula",
        Wire.RecognitionModeId.RapidTable => "rapid_table",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown recognition mode."),
    };

    private static string Family(Wire.RecognitionModeFamily value) => value switch
    {
        Wire.RecognitionModeFamily.Text => "text",
        Wire.RecognitionModeFamily.Document => "document",
        Wire.RecognitionModeFamily.Specialized => "specialized",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown recognition family."),
    };

    private static string Pipeline(Wire.ExecutionPipelineId value) => value switch
    {
        Wire.ExecutionPipelineId.OCR => "OCR",
        Wire.ExecutionPipelineId.PPStructureV3 => "PP-StructureV3",
        Wire.ExecutionPipelineId.PaddleOCRVLRegion => VlRegionPipeline,
        Wire.ExecutionPipelineId.PaddleOCRVLDocument => VlDocumentPipeline,
        Wire.ExecutionPipelineId.PaddleOCRVL => "PaddleOCR-VL",
        Wire.ExecutionPipelineId.MinerU => "MinerU",
        Wire.ExecutionPipelineId.TABLERECOGNITION => "TABLE_RECOGNITION",
        Wire.ExecutionPipelineId.FORMULARECOGNITION => "FORMULA_RECOGNITION",
        // RAPID_TABLE 管线已退役：仅历史记录字符串投影。
        Wire.ExecutionPipelineId.RAPIDTABLE => "RAPID_TABLE",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown execution pipeline."),
    };

    private static OcrEngine RequestEngine(Wire.OcrEngineId value) => value switch
    {
        // Rapidocr 已退役：仅历史载荷映射；活跃引擎目录不再声明它。
        Wire.OcrEngineId.Rapidocr => OcrEngine.RapidOcr,
        Wire.OcrEngineId.Windows => OcrEngine.Windows,
        Wire.OcrEngineId.Paddleocr => OcrEngine.PaddleOcr,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown OCR engine."),
    };

    private static string Provisioning(Wire.RecognitionModeProvisioning value) => value switch
    {
        Wire.RecognitionModeProvisioning.BaseRuntime => "base_runtime",
        Wire.RecognitionModeProvisioning.OperatingSystem => "operating_system",
        Wire.RecognitionModeProvisioning.AdvancedComponent => "advanced_component",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown provisioning kind."),
    };

    private static string Availability(Wire.RecognitionModeAvailability value) => value switch
    {
        Wire.RecognitionModeAvailability.Ready => "ready",
        Wire.RecognitionModeAvailability.PreparationRequired => "preparation_required",
        Wire.RecognitionModeAvailability.Unavailable => "unavailable",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown availability."),
    };

    private static string LifecycleKind(Wire.RecognitionModeLifecycleKind value) => value switch
    {
        Wire.RecognitionModeLifecycleKind.Unmanaged => "unmanaged",
        Wire.RecognitionModeLifecycleKind.ModelResidency => "model_residency",
        Wire.RecognitionModeLifecycleKind.ProcessKeepAlive => "process_keep_alive",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown lifecycle kind."),
    };

    private static InvalidDataException Invalid(string message) => new(message);
}
