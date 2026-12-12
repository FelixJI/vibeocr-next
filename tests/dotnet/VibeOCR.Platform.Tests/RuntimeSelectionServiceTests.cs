using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using Xunit;

namespace VibeOCR.Platform.Tests;

public sealed class RuntimeSelectionServiceTests
{
    [Fact]
    public void ProtocolGoldenSourceKindsProjectWithoutAppAliases()
    {
        RuntimeSelectionService service = new(Health(
            [SourceCapability],
            sources: SourceCatalog(
                ("package_index", "pypi-official", "https://pypi.org/simple"),
                ("package_index", "pypi-tuna", "https://pypi.tuna.tsinghua.edu.cn/simple"),
                ("model_registry", "hf-official", "https://huggingface.co"),
                ("model_registry", "hf-mirror", "https://hf-mirror.com"))));

        Assert.Equal(
            ["package_index", "package_index", "model_registry", "model_registry"],
            service.Sources.Select(source => source.Kind));
    }

    [Fact]
    public void CatalogsProjectFromHealthCapabilityDescriptors()
    {
        RuntimeSelectionService service = new(Health(
            [EngineCapability, SourceCapability, VariantCapability],
            engines: EngineCatalog(
                (Wire.OcrEngineId.Windows, Wire.OcrEngineAvailability.Ready, true, null, null),
                (Wire.OcrEngineId.Paddleocr, Wire.OcrEngineAvailability.PreparationRequired, false, null, "paddle-engine")),
            sources: SourceCatalog(
                ("package_index", "tuna-pypi", "https://mirrors.tuna.example/pypi/simple"),
                ("package_index", "pypi", "https://pypi.org/simple"),
                ("internal-mirror", "mirror-1", "https://example.invalid/simple")),
            variants: VariantCatalog(
                ("document_parsing", "cpu", "doc-parser-cpu"),
                ("document_parsing", "nvidia_cuda", "doc-parser-cuda"))));

        Assert.True(service.SupportsEngineSelection);
        Assert.True(service.SupportsDownloadSources);
        Assert.True(service.SupportsComponentSelection);

        RuntimeEngineOption windows = service.EngineOptions.Single(
            option => option.Engine == OcrEngine.Windows);
        Assert.True(windows.IsUsable);
        Assert.True(windows.IncludedInBase);
        RuntimeEngineOption paddle = service.EngineOptions.Single(
            option => option.Engine == OcrEngine.PaddleOcr);
        Assert.True(paddle.IsUsable);
        Assert.Equal("paddle-engine", paddle.RequiredComponent);

        Assert.Equal(3, service.Sources.Count);
        // 未知 kind 原样保留,不折叠成已知枚举。
        Assert.Contains(service.Sources, source =>
            source.Kind == "internal-mirror" && source.Id == "mirror-1");
        Assert.Equal(2, service.Variants.Count);
    }

    [Fact]
    public void MissingCatalogCapabilityFailsClosedInsteadOfGuessing()
    {
        RuntimeSelectionService service = new(Health([SourceCapability]));

        Assert.False(service.SupportsEngineSelection);
        Assert.False(service.SupportsComponentSelection);
        Assert.Empty(service.EngineOptions);
        Assert.Empty(service.Variants);

        RuntimeSelectionException engineError = Assert.Throws<RuntimeSelectionException>(
            () => service.SelectEngine(OcrEngine.PaddleOcr));
        Assert.Equal(RuntimeSelectionErrorKind.CapabilityMissing, engineError.Kind);

        RuntimeSelectionException sourceError = Assert.Throws<RuntimeSelectionException>(
            () => service.NormalizeSourceSelection(["tuna-pypi"]));
        Assert.Equal(RuntimeSelectionErrorKind.CapabilityMissing, sourceError.Kind);
    }

    [Fact]
    public void DuplicateCatalogBusinessKeysFailClosed()
    {
        RuntimeSelectionException duplicateSource = Assert.Throws<RuntimeSelectionException>(
            () => new RuntimeSelectionService(Health(
                [SourceCapability],
                sources: SourceCatalog(
                    ("package_index", "tuna-pypi", "https://a.invalid"),
                    ("model_registry", "tuna-pypi", "https://b.invalid")))));
        Assert.Equal(RuntimeSelectionErrorKind.DuplicateCatalogEntry, duplicateSource.Kind);

        RuntimeSelectionException duplicateVariant = Assert.Throws<RuntimeSelectionException>(
            () => new RuntimeSelectionService(Health(
                [VariantCapability],
                variants: VariantCatalog(
                    ("document_parsing", "cpu", "doc-a"),
                    ("document_parsing", "cpu", "doc-b")))));
        Assert.Equal(RuntimeSelectionErrorKind.DuplicateCatalogEntry, duplicateVariant.Kind);

        RuntimeSelectionException duplicateEngine = Assert.Throws<RuntimeSelectionException>(
            () => new RuntimeSelectionService(Health(
                [EngineCapability],
                engines: EngineCatalog(
                    (Wire.OcrEngineId.Windows, Wire.OcrEngineAvailability.Ready, true, null, null),
                    (Wire.OcrEngineId.Windows, Wire.OcrEngineAvailability.Ready, true, null, null)))));
        Assert.Equal(RuntimeSelectionErrorKind.DuplicateCatalogEntry, duplicateEngine.Kind);

        RuntimeSelectionException blankSource = Assert.Throws<RuntimeSelectionException>(
            () => new RuntimeSelectionService(Health(
                [SourceCapability],
                sources: SourceCatalog(("package_index", " ", "https://a.invalid")))));
        Assert.Equal(RuntimeSelectionErrorKind.InvalidCatalogEntry, blankSource.Kind);

        var repeated = new Wire.Health
        {
            SchemaVersion = 2,
            InstanceId = "sup-1",
            ProtocolVersion = 2,
            Ready = true,
            Draining = false,
            Capabilities = [EngineCapability],
            CapabilityDescriptors =
            [
                Descriptor(EngineCapability, engines: EngineCatalog(
                    (Wire.OcrEngineId.Windows, Wire.OcrEngineAvailability.Ready, true, null, null))),
                Descriptor(EngineCapability, engines: EngineCatalog(
                    (Wire.OcrEngineId.Windows, Wire.OcrEngineAvailability.Ready, true, null, null))),
            ],
        };
        RuntimeSelectionException repeatedCatalog = Assert.Throws<RuntimeSelectionException>(
            () => new RuntimeSelectionService(repeated));
        Assert.Equal(RuntimeSelectionErrorKind.InvalidCatalogEntry, repeatedCatalog.Kind);
    }

    [Fact]
    public void SelectEngineValidatesMembershipAndAvailability()
    {
        RuntimeSelectionService service = new(Health(
            [EngineCapability],
            engines: EngineCatalog(
                (Wire.OcrEngineId.Windows, Wire.OcrEngineAvailability.Unavailable, false, "language_pack_missing", null),
                (Wire.OcrEngineId.Paddleocr, Wire.OcrEngineAvailability.PreparationRequired, false, null, "paddle-engine"))));

        RuntimeEngineOption ready = service.SelectEngine(OcrEngine.PaddleOcr);
        Assert.Equal(OcrEngine.PaddleOcr, ready.Engine);
        Assert.True(ready.IsUsable);

        RuntimeEngineOption preparation = service.SelectEngine(OcrEngine.PaddleOcr);
        Assert.True(preparation.IsUsable);
        Assert.Equal("paddle-engine", preparation.RequiredComponent);

        RuntimeSelectionException unavailable = Assert.Throws<RuntimeSelectionException>(
            () => service.SelectEngine(OcrEngine.Windows));
        Assert.Equal(RuntimeSelectionErrorKind.EngineUnavailable, unavailable.Kind);
        Assert.Contains("language_pack_missing", unavailable.Message);
    }

    [Fact]
    public void RecognitionModesProjectTypedExecutionAndLifecycleContracts()
    {
        RuntimeSelectionService service = new(Health(
            [RecognitionModesCapability],
            recognitionModes: RecognitionCatalog()));

        Assert.True(service.SupportsRecognitionModes);
        Assert.Empty(service.EngineOptions);
        // 目录仅含未退役模式（5 个：Rapid 模式已随 RapidOCR/RapidTable 退役）。
        Assert.Equal(5, service.RecognitionModes.Count);
        // 退役 id 诊断为明确错误（可改选），不隐式回退。
        RuntimeSelectionException retired = Assert.Throws<RuntimeSelectionException>(
            () => service.SelectRecognitionMode("paddle_formula"));
        Assert.Equal(RuntimeSelectionErrorKind.RecognitionModeRetired, retired.Kind);
        Assert.Contains("已退役", retired.Message);
        RuntimeSelectionException retiredRapid = Assert.Throws<RuntimeSelectionException>(
            () => service.SelectRecognitionMode("rapid_text"));
        Assert.Equal(RuntimeSelectionErrorKind.RecognitionModeRetired, retiredRapid.Kind);

        RecognitionModeOption paddleText = service.SelectRecognitionMode("paddle_text");
        Assert.Equal("OCR", paddleText.PipelineId);
        Assert.Equal(OcrEngine.PaddleOcr, paddleText.Engine);
        // paddle_text provisioning 已迁移 base_runtime（#paddle-offline-default）：
        // 真实 Runtime pipeline_contracts.py 声明即此，目录合同必须如实投影。
        Assert.Equal("base_runtime", paddleText.Provisioning);
        Assert.Equal("process_keep_alive", paddleText.LifecycleKind);
        Assert.True(paddleText.SupportsPreload);

        RecognitionModeOption paddle = service.SelectRecognitionMode("paddle_structure");
        Assert.Equal("PP-StructureV3", paddle.PipelineId);
        Assert.Null(paddle.Engine);
        Assert.Equal("process_keep_alive", paddle.LifecycleKind);
        Assert.True(paddle.SupportsPreload);
        Assert.False(paddle.SupportsPinning);

        RecognitionModeOption mineru = service.SelectRecognitionMode("mineru_document");
        Assert.Equal("MinerU", mineru.PipelineId);
        Assert.Equal("process_keep_alive", mineru.LifecycleKind);
        Assert.False(mineru.SupportsPreload);
        Assert.False(mineru.SupportsTtl);
        Assert.False(mineru.SupportsPinning);
        Assert.True(mineru.SupportsRelease);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MineruPreloadCapabilityFollowsRuntimeAcrossMinorVersions(bool supportsPreload)
    {
        Wire.RecognitionModeCatalog catalog = RecognitionCatalog();
        catalog = catalog with
        {
            Modes = catalog.Modes.Select(mode => mode.Id == Wire.RecognitionModeId.MineruDocument
                ? mode with { Lifecycle = mode.Lifecycle with { SupportsPreload = supportsPreload } }
                : mode).ToArray(),
        };
        RuntimeSelectionService service = new(Health(
            [RecognitionModesCapability], recognitionModes: catalog));

        RecognitionModeOption mineru = service.SelectRecognitionMode("mineru_document");
        Assert.Equal(supportsPreload, mineru.SupportsPreload);
        Assert.Equal("MinerU", mineru.PipelineId);
        Assert.Equal("process_keep_alive", mineru.LifecycleKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VlRegionRequiresCapabilityAndNegotiatesVulkan(bool supportsVulkan)
    {
        Wire.RecognitionModeCatalog catalog = RecognitionCatalog();
        Wire.RecognitionModeDescriptor descriptor = Mode(
            Wire.RecognitionModeId.PaddleRegionVl, Wire.RecognitionModeFamily.Specialized,
            Wire.ExecutionPipelineId.PaddleOCRVLRegion, null,
            Wire.RecognitionModeProvisioning.AdvancedComponent,
            Wire.RecognitionModeLifecycleKind.ProcessKeepAlive, true, false, false, true) with
        {
            SupportedOptions = ["vl_task", "local_models_only", "vl_device"],
            VlVulkanAvailable = supportsVulkan,
        };
        catalog = catalog with { Modes = [.. catalog.Modes, descriptor] };
        string modeId = RecognitionModeCatalog.VlRegionModeId;
        RuntimeSelectionService legacy = new(Health([RecognitionModesCapability], recognitionModes: catalog));
        Assert.DoesNotContain(legacy.RecognitionModes, mode => mode.Id == modeId);
        string[] capabilities = [RecognitionModesCapability, RecognitionModeCatalog.VlRegionCapability];

        RuntimeSelectionService service = new(Health(capabilities, recognitionModes: catalog));
        RecognitionModeOption selected = service.SelectRecognitionMode(modeId);
        Assert.Equal("PaddleOCR-VL-Region", selected.PipelineId);
        Assert.True(selected.SupportsPreload && selected.SupportsRelease);
        Assert.Equal("process_keep_alive", selected.LifecycleKind);
        Assert.Null(new VlRegionPreference().ValidationError(selected));
        Assert.Equal(supportsVulkan, new VlRegionPreference("formula", "vulkan").ValidationError(selected) is null);
        Assert.Contains("paddle_document_vl", RecognitionModeCatalog.RetiredModeIds);

        Wire.RecognitionModeDescriptor preparation = descriptor with
        {
            Availability = Wire.RecognitionModeAvailability.PreparationRequired,
        };
        var unavailable = catalog with { Modes = [.. catalog.Modes.SkipLast(1), preparation] };
        RuntimeSelectionService notReady = new(Health(capabilities, recognitionModes: unavailable));
        Assert.Throws<RuntimeSelectionException>(() => notReady.SelectRecognitionMode(modeId));
    }

    [Fact]
    public void VlDocumentModeIsNegotiatedAndSendsOnlyTheSharedDevice()
    {
        Wire.RecognitionModeCatalog core = RecognitionCatalog();
        Wire.RecognitionModeDescriptor document = Mode(
            Wire.RecognitionModeId.PaddleVlDocument, Wire.RecognitionModeFamily.Document,
            Wire.ExecutionPipelineId.PaddleOCRVLDocument, null,
            Wire.RecognitionModeProvisioning.AdvancedComponent,
            Wire.RecognitionModeLifecycleKind.ProcessKeepAlive, true, false, false, true) with
        {
            SupportedOptions = ["vl_device", "vl_source", "layout_device", "local_models_only"],
            VlVulkanAvailable = true,
        };
        Wire.RecognitionModeCatalog catalog = core with { Modes = [.. core.Modes, document] };
        string[] capabilities = [RecognitionModesCapability, RecognitionModeCatalog.VlDocumentCapability];
        RuntimeSelectionService legacy = new(Health([RecognitionModesCapability], recognitionModes: catalog));
        Assert.DoesNotContain(legacy.RecognitionModes, mode => mode.Id == RecognitionModeCatalog.VlDocumentModeId);
        Assert.Throws<InvalidDataException>(() => new RuntimeSelectionService(Health(capabilities, recognitionModes: core)));
        Assert.Throws<InvalidDataException>(() => new RuntimeSelectionService(Health(capabilities, recognitionModes:
            core with { Modes = [.. core.Modes, document with { SupportedOptions = ["vl_task", "vl_device", "local_models_only"] }] })));
        RuntimeSelectionService current = new(Health(capabilities, recognitionModes: catalog));
        RecognitionModeOption selected = current.SelectRecognitionMode(RecognitionModeCatalog.VlDocumentModeId);
        Assert.Equal("document", selected.Family);
        Assert.Equal(RecognitionModeCatalog.VlDocumentPipeline, selected.PipelineId);
        Assert.Null(selected.Engine);
        Assert.True(selected.VlVulkanAvailable);
        var preference = new VlRegionPreference("obsolete-region-task", "vulkan");
        Assert.Null(preference.ValidationError(selected));
        var options = preference.ToWire(selected);
        Assert.Equal("vulkan", options["vl_device"].GetString());
        Assert.Equal("default", options["vl_source"].GetString());
        Assert.Equal("auto", options["layout_device"].GetString());
        Assert.False(options.ContainsKey("vl_task"));
        Assert.Throws<RuntimeSelectionException>(() => current.SelectRecognitionMode("paddle_document_vl"));
    }

    [Fact]
    public void VlRegionSettingsPreserveTheExistingSettingsAndFreezeCpuAsDefault()
    {
        SettingsSnapshot current = new()
        {
            Extra = new Dictionary<string, System.Text.Json.JsonElement>
            {
                ["keep"] = System.Text.Json.JsonSerializer.SerializeToElement(true),
            },
            PaddleIdleSeconds = 120,
        };
        Assert.Equal(new VlRegionPreference("text", "cpu"), VlRegionPreference.Read(current));
        VlRegionPreference next = new("table", "vulkan");
        SettingsSnapshot updated = next.Apply(current);
        Assert.Single(current.Extra);
        Assert.Equal(next, VlRegionPreference.Read(updated));
        Assert.Equal(120, updated.PaddleIdleSeconds);
        Assert.True(updated.Extra["keep"].GetBoolean());
    }

    [Fact]
    public void RecognitionModeCapabilityAndExecutionMappingFailClosed()
    {
        RuntimeSelectionException missingCatalog = Assert.Throws<RuntimeSelectionException>(
            () => new RuntimeSelectionService(Health([RecognitionModesCapability])));
        Assert.Equal(RuntimeSelectionErrorKind.InvalidCatalogEntry, missingCatalog.Kind);

        Wire.RecognitionModeCatalog invalid = RecognitionCatalog();
        invalid = invalid with
        {
            Modes =
            [
                invalid.Modes[0] with { PipelineId = Wire.ExecutionPipelineId.MinerU },
                .. invalid.Modes.Skip(1),
            ],
        };
        Assert.Throws<InvalidDataException>(() => new RuntimeSelectionService(Health(
            [RecognitionModesCapability],
            recognitionModes: invalid)));

        Wire.RecognitionModeCatalog unavailable = RecognitionCatalog();
        unavailable = unavailable with
        {
            Modes =
            [
                unavailable.Modes[0] with
                {
                    Availability = Wire.RecognitionModeAvailability.Unavailable,
                    ReasonCode = "language_pack_missing",
                },
                .. unavailable.Modes.Skip(1),
            ],
        };
        RuntimeSelectionService service = new(Health(
            [RecognitionModesCapability],
            recognitionModes: unavailable));
        Assert.Equal(
            "unavailable",
            service.FindRecognitionMode("windows_text").Availability);
        RuntimeSelectionException rejected = Assert.Throws<RuntimeSelectionException>(
            () => service.SelectRecognitionMode("windows_text"));
        Assert.Equal(RuntimeSelectionErrorKind.EngineUnavailable, rejected.Kind);
    }

    [Fact]
    public void PaddleTextProvisioningContractAcceptsBaseRuntimeAndKeepsPaddleModesAdvanced()
    {
        RuntimeSelectionService service = new(Health(
            [RecognitionModesCapability],
            recognitionModes: RecognitionCatalog()));

        // 回归（paddle-offline-default）：真实 Runtime pipeline_contracts.py 已把
        // paddle_text 声明为 base_runtime；共享目录必须如实接受，不得再用旧
        // advanced_component 伪装（否则单测通过而真实 UI 启动失败）。
        RecognitionModeOption paddleText = service.SelectRecognitionMode("paddle_text");
        Assert.Equal("base_runtime", paddleText.Provisioning);
        // 迁移仅针对 paddle_text：表格/文档 Paddle 模式保持 advanced_component。
        Assert.Equal("advanced_component", service.SelectRecognitionMode("paddle_table").Provisioning);
        Assert.Equal("advanced_component", service.SelectRecognitionMode("paddle_structure").Provisioning);
    }

    [Fact]
    public void PaddleTextProvisioningContractRejectsLegacyAdvancedComponent()
    {
        Wire.RecognitionModeCatalog legacy = RecognitionCatalog();
        legacy = legacy with
        {
            Modes =
            [
                legacy.Modes[0],
                legacy.Modes[1] with
                {
                    Provisioning = Wire.RecognitionModeProvisioning.AdvancedComponent,
                },
                .. legacy.Modes.Skip(2),
            ],
        };

        InvalidDataException rejected = Assert.Throws<InvalidDataException>(() => new RuntimeSelectionService(
            Health([RecognitionModesCapability], recognitionModes: legacy)));
        Assert.Contains("paddle_text", rejected.Message, StringComparison.Ordinal);
        Assert.Contains("violates its execution or lifecycle contract", rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SourceSelectionAllowsAtMostOneIdPerKind()
    {
        RuntimeSelectionService service = new(Health(
            [SourceCapability],
            sources: SourceCatalog(
                ("package_index", "tuna-pypi", "https://a.invalid"),
                ("package_index", "pypi", "https://b.invalid"),
                ("model_registry", "huggingface", "https://c.invalid"))));

        Assert.Empty(service.NormalizeSourceSelection(null));
        Assert.Equal(
            ["tuna-pypi", "huggingface"],
            service.NormalizeSourceSelection(["tuna-pypi", "huggingface"]));

        RuntimeSelectionException sameKind = Assert.Throws<RuntimeSelectionException>(
            () => service.NormalizeSourceSelection(["tuna-pypi", "pypi"]));
        Assert.Equal(RuntimeSelectionErrorKind.DuplicateSourceKind, sameKind.Kind);

        RuntimeSelectionException duplicateId = Assert.Throws<RuntimeSelectionException>(
            () => service.NormalizeSourceSelection(["tuna-pypi", "tuna-pypi"]));
        Assert.Equal(RuntimeSelectionErrorKind.DuplicateSourceKind, duplicateId.Kind);

        RuntimeSelectionException unknown = Assert.Throws<RuntimeSelectionException>(
            () => service.NormalizeSourceSelection(["aliyun-pypi"]));
        Assert.Equal(RuntimeSelectionErrorKind.UnknownSource, unknown.Kind);
    }

    [Fact]
    public void MineruConfigFollowsTheRuntimeDeclaredCatalog()
    {
        RuntimeSelectionService service = new(Health(
            [RecognitionModesCapability],
            recognitionModes: RecognitionCatalog()));

        // 未声明 ocr.mineru-config.v1 时完全省略 mineru 块（遗留形态）。
        Assert.False(service.SupportsMineruConfig);
        Assert.Null(service.MineruConfigFor("mineru_document"));

        service = MineruService(MineruCatalog());

        Assert.True(service.SupportsMineruConfig);
        // 类型化配置使用目录默认 tier 和 SDK 的 auto/all/ch 默认值。
        MineruConfig? config = service.MineruConfigFor("mineru_document");
        Assert.NotNull(config);
        Assert.Equal(MineruTier.Basic, config.Tier);
        Assert.Equal(MineruOcrMode.Auto, config.OcrMode);
        Assert.Equal("all", config.PageRange);
        Assert.Equal("ch", config.Language);
        Assert.Null(service.MineruConfigFor("paddle_text"));
        Assert.Null(service.MineruConfigFor(null));
    }

    [Fact]
    public void MineruConfigRejectsMissingUnknownDuplicateOrUnavailableDefaultTier()
    {
        Wire.MineruConfigCatalog catalog = MineruCatalog();
        Assert.Equal(RuntimeSelectionErrorKind.InvalidCatalogEntry,
            Assert.Throws<RuntimeSelectionException>(() => MineruService(catalog with
            {
                Tiers = [],
            }).MineruConfigFor("mineru_document")).Kind);
        Assert.Equal(RuntimeSelectionErrorKind.InvalidCatalogEntry,
            Assert.Throws<RuntimeSelectionException>(() => MineruService(catalog with
            {
                DefaultTier = (Wire.MineruTierId)99,
            }).MineruConfigFor("mineru_document")).Kind);
        Assert.Equal(RuntimeSelectionErrorKind.InvalidCatalogEntry,
            Assert.Throws<RuntimeSelectionException>(() => MineruService(catalog with
            {
                Tiers = [.. catalog.Tiers, .. catalog.Tiers],
            }).MineruConfigFor("mineru_document")).Kind);
        Assert.Equal(RuntimeSelectionErrorKind.EngineUnavailable,
            Assert.Throws<RuntimeSelectionException>(() => MineruService(catalog with
            {
                Tiers = [catalog.Tiers[0] with
                {
                    Availability = Wire.MineruTierAvailability.Unavailable,
                }],
            }).MineruConfigFor("mineru_document")).Kind);
    }

    [Fact]
    public void MineruConfigUsesDeclaredLanguageAndRejectsEmptyLanguageCatalog()
    {
        Wire.MineruConfigCatalog catalog = MineruCatalog();
        Assert.Equal("korean", MineruService(catalog with
        {
            Languages = ["korean"],
        }).MineruConfigFor("mineru_document")?.Language);
        Assert.Equal(RuntimeSelectionErrorKind.InvalidCatalogEntry,
            Assert.Throws<RuntimeSelectionException>(() => MineruService(catalog with
            {
                Languages = [],
            }).MineruConfigFor("mineru_document")).Kind);
    }

    [Fact]
    public void MineruConfigAppliesStoredPreferenceAndProjectsTierCatalog()
    {
        Wire.MineruConfigCatalog catalog = MineruCatalog() with
        {
            Tiers =
            [
                new Wire.MineruTierDescriptor
                {
                    Id = Wire.MineruTierId.Basic,
                    Availability = Wire.MineruTierAvailability.PreparationRequired,
                    ReasonCode = null,
                },
                new Wire.MineruTierDescriptor
                {
                    Id = Wire.MineruTierId.Flash,
                    Availability = Wire.MineruTierAvailability.Ready,
                    ReasonCode = null,
                },
            ],
            Languages = ["ch", "korean"],
        };
        RuntimeSelectionService service = MineruService(catalog);

        // 目录投影：设置页动态 tier/language 可用性来源于此。
        Assert.Equal([("basic", "preparation_required"), ("flash", "ready")],
            service.MineruTiers.Select(tier => (tier.Id, tier.Availability)));
        Assert.Equal(["ch", "korean"], service.MineruLanguages);
        Assert.Equal("basic", service.MineruDefaultTier);

        MineruConfig? config = service.MineruConfigFor("mineru_document",
            new MineruRecognitionPreference(
                MineruTier.Flash, MineruOcrMode.Txt, "2-4,r1", "korean"));
        Assert.NotNull(config);
        Assert.Equal(MineruTier.Flash, config.Tier);
        Assert.Equal(MineruOcrMode.Txt, config.OcrMode);
        Assert.Equal("2-4,r1", config.PageRange);
        Assert.Equal("korean", config.Language);
        // 非 mineru 模式仍返回 null；未携带偏好时保持目录默认行为。
        Assert.Null(service.MineruConfigFor("paddle_text",
            new MineruRecognitionPreference(
                MineruTier.Flash, MineruOcrMode.Txt, "all", "ch")));
        MineruConfig? defaulted = service.MineruConfigFor("mineru_document");
        Assert.Equal(MineruTier.Basic, defaulted?.Tier);
    }

    [Fact]
    public void MineruConfigRejectsPreferenceOutsideTheCatalogFailClosed()
    {
        Wire.MineruConfigCatalog catalog = MineruCatalog() with
        {
            Tiers =
            [
                new Wire.MineruTierDescriptor
                {
                    Id = Wire.MineruTierId.Basic,
                    Availability = Wire.MineruTierAvailability.Ready,
                    ReasonCode = null,
                },
                new Wire.MineruTierDescriptor
                {
                    Id = Wire.MineruTierId.Flash,
                    Availability = Wire.MineruTierAvailability.Unavailable,
                    ReasonCode = "tier_unavailable",
                },
            ],
        };
        RuntimeSelectionService service = MineruService(catalog);

        Assert.Equal(RuntimeSelectionErrorKind.UnknownEngine,
            Assert.Throws<RuntimeSelectionException>(() => service.MineruConfigFor(
                "mineru_document",
                new MineruRecognitionPreference(
                    MineruTier.Advanced, MineruOcrMode.Auto, "all", "ch"))).Kind);
        Assert.Equal(RuntimeSelectionErrorKind.EngineUnavailable,
            Assert.Throws<RuntimeSelectionException>(() => service.MineruConfigFor(
                "mineru_document",
                new MineruRecognitionPreference(
                    MineruTier.Flash, MineruOcrMode.Auto, "all", "ch"))).Kind);
        Assert.Equal(RuntimeSelectionErrorKind.UnknownEngine,
            Assert.Throws<RuntimeSelectionException>(() => service.MineruConfigFor(
                "mineru_document",
                new MineruRecognitionPreference(
                    MineruTier.Basic, MineruOcrMode.Auto, "all", "korean"))).Kind);
    }

    private static Wire.MineruConfigCatalog MineruCatalog() => new()
    {
        DefaultTier = Wire.MineruTierId.Basic,
        Tiers =
        [
            new Wire.MineruTierDescriptor
            {
                Id = Wire.MineruTierId.Basic,
                Availability = Wire.MineruTierAvailability.PreparationRequired,
                ReasonCode = "mineru_execution_preparation_required",
            },
        ],
        Languages = ["ch"],
    };

    private static RuntimeSelectionService MineruService(Wire.MineruConfigCatalog catalog)
    {
        Wire.Health health = Health(
            [RecognitionModesCapability, RuntimeSelectionService.MineruConfigCapability],
            recognitionModes: RecognitionCatalog());
        return new RuntimeSelectionService(health with
        {
            CapabilityDescriptors =
            [
                .. (health.CapabilityDescriptors ?? []).Where(
                    descriptor => descriptor.Name == RecognitionModesCapability),
                Descriptor(RuntimeSelectionService.MineruConfigCapability) with
                {
                    MineruConfigCatalog = catalog,
                },
            ],
        });
    }

    private const string EngineCapability = RuntimeSelectionService.EngineSelectionCapability;
    private const string RecognitionModesCapability = RuntimeSelectionService.RecognitionModesCapability;
    private const string SourceCapability = RuntimeSelectionService.DownloadSourceCapability;
    private const string VariantCapability = RuntimeSelectionService.ComponentSelectionCapability;

    private static Wire.Health Health(
        string[] capabilities,
        Wire.OcrEngineCatalog? engines = null,
        Wire.RecognitionModeCatalog? recognitionModes = null,
        Wire.DownloadSourceCatalog? sources = null,
        Wire.ComponentVariantCatalog? variants = null) => new()
    {
        SchemaVersion = 2,
        InstanceId = "sup-1",
        ProtocolVersion = 2,
        Ready = true,
        Draining = false,
        Capabilities = capabilities,
        CapabilityDescriptors =
        [
            .. capabilities.Select(capability => Descriptor(
                capability,
                engines: capability == EngineCapability ? engines : null,
                recognitionModes: capability == RecognitionModesCapability ? recognitionModes : null,
                sources: capability == SourceCapability ? sources : null,
                variants: capability == VariantCapability ? variants : null)),
        ],
    };

    private static Wire.CapabilityDescriptor Descriptor(
        string name,
        Wire.OcrEngineCatalog? engines = null,
        Wire.RecognitionModeCatalog? recognitionModes = null,
        Wire.DownloadSourceCatalog? sources = null,
        Wire.ComponentVariantCatalog? variants = null) => new()
    {
        Name = name,
        Lifecycle = "active",
        IntroducedIn = "2.7.0",
        DeprecatedIn = null,
        SunsetAt = null,
        Replacement = null,
        OcrEngineCatalog = engines,
        RecognitionModeCatalog = recognitionModes,
        DownloadSourceCatalog = sources,
        ComponentVariantCatalog = variants,
    };

    private static Wire.OcrEngineCatalog EngineCatalog(
        params (Wire.OcrEngineId Id, Wire.OcrEngineAvailability Availability, bool IncludedInBase, string? ReasonCode, string? RequiredComponent)[] engines) => new()
    {
        Engines = [.. engines.Select(engine => new Wire.OcrEngineDescriptor
        {
            Id = engine.Id,
            Availability = engine.Availability,
            IncludedInBase = engine.IncludedInBase,
            ReasonCode = engine.ReasonCode,
            RequiredComponent = engine.RequiredComponent,
        })],
    };

    private static Wire.RecognitionModeCatalog RecognitionCatalog() => new()
    {
        Modes =
        [
            Mode(Wire.RecognitionModeId.WindowsText, Wire.RecognitionModeFamily.Text,
                Wire.ExecutionPipelineId.OCR, Wire.OcrEngineId.Windows,
                Wire.RecognitionModeProvisioning.OperatingSystem,
                Wire.RecognitionModeLifecycleKind.Unmanaged, false, false, false, false),
            Mode(Wire.RecognitionModeId.PaddleText, Wire.RecognitionModeFamily.Text,
                Wire.ExecutionPipelineId.OCR, Wire.OcrEngineId.Paddleocr,
                Wire.RecognitionModeProvisioning.BaseRuntime,
                Wire.RecognitionModeLifecycleKind.ProcessKeepAlive, true, false, false, true),
            Mode(Wire.RecognitionModeId.PaddleStructure, Wire.RecognitionModeFamily.Document,
                Wire.ExecutionPipelineId.PPStructureV3, null,
                Wire.RecognitionModeProvisioning.AdvancedComponent,
                Wire.RecognitionModeLifecycleKind.ProcessKeepAlive, true, false, false, true),
            // #270：paddle_document_vl / paddle_formula 已退役，不再进入
            // 目录 fixture（真实目录同样不再声明它们）；rapid_text / rapid_table
            // 同样已退役，不再出现在目录。
            Mode(Wire.RecognitionModeId.MineruDocument, Wire.RecognitionModeFamily.Document,
                Wire.ExecutionPipelineId.MinerU, null,
                Wire.RecognitionModeProvisioning.AdvancedComponent,
                Wire.RecognitionModeLifecycleKind.ProcessKeepAlive, false, false, false, true),
            Mode(Wire.RecognitionModeId.PaddleTable, Wire.RecognitionModeFamily.Specialized,
                Wire.ExecutionPipelineId.TABLERECOGNITION, null,
                Wire.RecognitionModeProvisioning.AdvancedComponent,
                Wire.RecognitionModeLifecycleKind.ProcessKeepAlive, true, false, false, true),
        ],
    };

    private static Wire.RecognitionModeDescriptor Mode(
        Wire.RecognitionModeId id,
        Wire.RecognitionModeFamily family,
        Wire.ExecutionPipelineId pipeline,
        Wire.OcrEngineId? engine,
        Wire.RecognitionModeProvisioning provisioning,
        Wire.RecognitionModeLifecycleKind lifecycleKind,
        bool supportsPreload,
        bool supportsTtl,
        bool supportsPinning,
        bool supportsRelease) => new()
    {
        Id = id,
        Family = family,
        PipelineId = pipeline,
        Engine = engine,
        Provisioning = provisioning,
        Availability = Wire.RecognitionModeAvailability.Ready,
        ReasonCode = null,
        RequiredComponent = provisioning == Wire.RecognitionModeProvisioning.AdvancedComponent
            ? "advanced-component"
            : null,
        SupportedOptions = [],
        Lifecycle = new Wire.RecognitionModeLifecycle
        {
            Kind = lifecycleKind,
            SupportsPreload = supportsPreload,
            SupportsTtl = supportsTtl,
            SupportsPinning = supportsPinning,
            SupportsRelease = supportsRelease,
        },
    };

    private static Wire.DownloadSourceCatalog SourceCatalog(
        params (string Kind, string Id, string Endpoint)[] sources) => new()
    {
        Sources = [.. sources.Select(source => new Wire.DownloadSourceDescriptor
        {
            Kind = source.Kind,
            Id = source.Id,
            Endpoint = source.Endpoint,
        })],
    };

    private static Wire.ComponentVariantCatalog VariantCatalog(
        params (string FeatureId, string Accelerator, string ComponentId)[] variants) => new()
    {
        Variants = [.. variants.Select(variant => new Wire.ComponentVariantDescriptor
        {
            FeatureId = variant.FeatureId,
            Accelerator = variant.Accelerator,
            ComponentId = variant.ComponentId,
        })],
    };
}
