"""Pure OCR pipeline identifiers and presentation metadata.

This module is intentionally stdlib-only.  Frontends may import it without
loading pipeline implementations, model runtimes, Qt, or WorkerHost services.
"""

from __future__ import annotations

from dataclasses import dataclass
from enum import Enum, StrEnum
from typing import Any


class OCRPipeline(Enum):
    OCR = "OCR"
    VL_REGION = "PaddleOCR-VL-Region"
    VL_DOCUMENT = "PaddleOCR-VL-Document"
    PP_STRUCTURE_V3 = "PP-StructureV3"
    DOCUMENT_PARSING = "MinerU"
    PADDLEOCR_VL = "PaddleOCR-VL"
    TABLE_RECOGNITION = "TABLE_RECOGNITION"
    FORMULA_RECOGNITION = "FORMULA_RECOGNITION"
    RAPID_TABLE = "RAPID_TABLE"

    @property
    def display_name(self) -> str:
        return get_pipeline_display_name(self)

    @property
    def description(self) -> str:
        return get_pipeline_description(self)


class RecognitionMode(StrEnum):
    """Stable user-facing recognition choices.

    A recognition mode owns the product semantics while ``OCRPipeline`` remains
    the execution routing vocabulary used by Protocol v2 requests.
    """

    RAPID_TEXT = "rapid_text"
    WINDOWS_TEXT = "windows_text"
    PADDLE_TEXT = "paddle_text"
    PADDLE_STRUCTURE = "paddle_structure"
    PADDLE_DOCUMENT_VL = "paddle_document_vl"
    MINERU_DOCUMENT = "mineru_document"
    PADDLE_TABLE = "paddle_table"
    PADDLE_FORMULA = "paddle_formula"
    RAPID_TABLE = "rapid_table"
    PADDLE_REGION_VL = "paddle_region_vl"
    PADDLE_VL_DOCUMENT = "paddle_vl_document"


class RecognitionModeFamily(StrEnum):
    TEXT = "text"
    DOCUMENT = "document"
    SPECIALIZED = "specialized"


class RecognitionModeProvisioning(StrEnum):
    BASE_RUNTIME = "base_runtime"
    OPERATING_SYSTEM = "operating_system"
    ADVANCED_COMPONENT = "advanced_component"


class RecognitionModeLifecycleKind(StrEnum):
    UNMANAGED = "unmanaged"
    MODEL_RESIDENCY = "model_residency"
    PROCESS_KEEP_ALIVE = "process_keep_alive"


class PipelineOptionKind(StrEnum):
    """supported_options 中每个选项的合法值类型（wire v1 冻结）。

    ``bool`` 严格区分整型（JSON ``0``/``1`` 不是布尔）；``int`` 带闭区间
    范围；``enum`` 限定锁定版本发行包内实际存在的取值；``str_list`` 为
    非空字符串数组；``path_in_model_root`` 只接受位于宿主授权模型根
    （``PADDLE_PDX_CACHE_HOME``）之内的绝对路径，null 表示"跟随默认"。
    """

    BOOL = "bool"
    INT = "int"
    ENUM = "enum"
    STR_LIST = "str_list"
    PATH_IN_MODEL_ROOT = "path_in_model_root"


@dataclass(frozen=True, slots=True)
class PipelineOptionSpec:
    """一个 supported_option 的类型/范围合同（Parser 严格校验的数据源）。"""

    name: str
    kind: PipelineOptionKind
    minimum: int | None = None
    maximum: int | None = None
    choices: tuple[str, ...] = ()
    nullable: bool = False


@dataclass(frozen=True, slots=True)
class RecognitionModeLifecycle:
    kind: RecognitionModeLifecycleKind
    supports_preload: bool
    supports_ttl: bool
    supports_pinning: bool
    supports_release: bool


@dataclass(frozen=True, slots=True)
class RecognitionModeDefinition:
    mode: RecognitionMode
    family: RecognitionModeFamily
    pipeline: OCRPipeline
    engine: str | None
    provisioning: RecognitionModeProvisioning
    lifecycle: RecognitionModeLifecycle
    display_name: str
    short_name: str
    description: str
    supported_options: tuple[str, ...]


_UNMANAGED_LIFECYCLE = RecognitionModeLifecycle(
    kind=RecognitionModeLifecycleKind.UNMANAGED,
    supports_preload=False,
    supports_ttl=False,
    supports_pinning=False,
    supports_release=False,
)
VL_MODES = {
    OCRPipeline.VL_REGION.value: RecognitionMode.PADDLE_REGION_VL.value,
    OCRPipeline.VL_DOCUMENT.value: RecognitionMode.PADDLE_VL_DOCUMENT.value,
}


# #270：paddle_document_vl / paddle_formula 已退役；RapidOCR/RapidTable
# 全面转向 Paddle 后 rapid_text / rapid_table 同样退役。历史枚举值保留
# 以便识别旧请求/旧记录并给出可诊断拒绝（及旧持久化设置的安全迁移）；
# 目录、执行与生命周期操作均不再暴露这些模式。
_RETIRED_LIFECYCLE = _UNMANAGED_LIFECYCLE
RETIRED_RECOGNITION_MODES: frozenset[RecognitionMode] = frozenset(
    {
        RecognitionMode.PADDLE_DOCUMENT_VL,
        RecognitionMode.PADDLE_FORMULA,
        RecognitionMode.RAPID_TEXT,
        RecognitionMode.RAPID_TABLE,
    }
)


def is_recognition_mode_retired(mode: RecognitionMode) -> bool:
    """该模式是否已在产品范围中退役（仅保留历史读取语义）。"""

    return mode in RETIRED_RECOGNITION_MODES


_PADDLE_WORKER_LIFECYCLE = RecognitionModeLifecycle(
    kind=RecognitionModeLifecycleKind.PROCESS_KEEP_ALIVE,
    supports_preload=True,
    supports_ttl=False,
    supports_pinning=False,
    supports_release=True,
)
# mineru_document reuses the preload endpoint for explicit first-time
# preparation; preload never turns the child process into model residency,
# so pinning stays unsupported.
_MINERU_PROCESS_KEEP_ALIVE_LIFECYCLE = RecognitionModeLifecycle(
    kind=RecognitionModeLifecycleKind.PROCESS_KEEP_ALIVE,
    supports_preload=True,
    supports_ttl=False,
    supports_pinning=False,
    supports_release=True,
)


_PIPELINE_METADATA: dict[OCRPipeline, dict[str, Any]] = {
    OCRPipeline.OCR: {
        "display_name": "通用 OCR",
        "short_name": "文字",
        "preloadable": False,
        "heavy": False,
        "cache_kind": "routed",
        "description": "文字识别执行管道；具体语义由识别模式和引擎共同确定",
        "supported_options": [
            "device",
            "model_preset",
            "local_models_only",
            "use_doc_orientation_classify",
            "use_doc_unwarping",
            "use_textline_orientation",
        ],
    },
    OCRPipeline.VL_DOCUMENT: {
        "display_name": "VL 文档解析（PaddleOCR-VL-1.8）",
        "short_name": "VL 文档",
        "preloadable": True,
        "heavy": True,
        "cache_kind": "paddle",
        "description": "按版面区域识别文字、表格和公式，保留图像与阅读顺序。",
        "supported_options": [
            "vl_device",
            "vl_source",
            "layout_device",
            "local_models_only",
        ],
    },
    OCRPipeline.VL_REGION: {
        "display_name": "VL 区域识别（PaddleOCR-VL-1.8）",
        "short_name": "VL 区域",
        "preloadable": True,
        "heavy": True,
        "cache_kind": "paddle",
        "description": "将单张图片或选区作为一个文本、表格或公式区域识别。",
        "supported_options": [
            "vl_task",
            "vl_device",
            "vl_source",
            "layout_device",
            "local_models_only",
        ],
    },
    OCRPipeline.PP_STRUCTURE_V3: {
        "display_name": "文档结构识别（PP-StructureV3）",
        "short_name": "结构",
        "preloadable": True,
        "heavy": True,
        "cache_kind": "paddle",
        "description": "文档结构分析，保留正文、表格和普通图文区域；不提供公式、图表和印章专用识别",
        "supported_options": [
            "device",
            "model_preset",
            "local_models_only",
            "use_doc_orientation_classify",
            "use_doc_unwarping",
            "use_textline_orientation",
            "use_table_recognition",
        ],
    },
    OCRPipeline.DOCUMENT_PARSING: {
        "display_name": "深度文档解析（MinerU）",
        "short_name": "文档M",
        "preloadable": True,
        "heavy": True,
        "cache_kind": "mineru",
        "description": "使用 MinerU 解析文档，支持 PDF/图片，提取文本、表格、公式等",
        "supported_options": [
            "parse_method",
            "backend",
            "effort",
            "enable_formula",
            "enable_table",
            "lang_list",
            "start_page_id",
            "end_page_id",
        ],
    },
    OCRPipeline.PADDLEOCR_VL: {
        "display_name": "视觉文档解析（PaddleOCR-VL）",
        "short_name": "文档P",
        # #270：随 paddle_document_vl 模式退役；选项保留仅供历史请求的
        # 严格解析（新请求在模式门禁层拒绝），不再可预热。
        "preloadable": False,
        "heavy": True,
        "cache_kind": "paddle",
        "description": "已退役的视觉文档解析管道；不再提供新推理。",
        "supported_options": [
            "use_doc_orientation_classify",
            "use_doc_unwarping",
            "vl_use_layout_detection",
            "vl_use_chart_recognition",
            "vl_use_seal_recognition",
            "use_ocr_for_image_block",
        ],
    },
    OCRPipeline.TABLE_RECOGNITION: {
        "display_name": "表格结构识别（PaddleOCR）",
        "short_name": "表格",
        "preloadable": True,
        "heavy": False,
        "cache_kind": "paddle",
        "description": "独立表格结构识别，支持有线和无线表格",
        "supported_options": [
            "device",
            "model_preset",
            "local_models_only",
            "use_doc_orientation_classify",
            "use_doc_unwarping",
            "use_table_orientation_classify",
            "use_ocr_results_with_table_cells",
        ],
    },
    OCRPipeline.RAPID_TABLE: {
        "display_name": "表格结构识别（RapidTable）",
        "short_name": "表格R",
        # RapidTable 已随 RapidOCR 退役：不再可预热，仅供历史请求解析后
        # 在模式门禁层拒绝。
        "preloadable": False,
        "heavy": False,
        "cache_kind": "rapid",
        "description": "已退役的轻量表格结构识别管道；不再提供新推理，请改用 paddle_table。",
        "supported_options": ["device"],
    },
    OCRPipeline.FORMULA_RECOGNITION: {
        "display_name": "数学公式识别（PaddleOCR）",
        "short_name": "公式",
        # #270：随 paddle_formula 模式退役；选项保留仅供历史请求的严格
        # 解析（含唯一的 path_in_model_root 验证锚点），不再可预热。
        "preloadable": False,
        "heavy": False,
        "cache_kind": "paddle",
        "description": "已退役的独立公式识别管道；不再提供新推理。",
        "supported_options": [
            "use_doc_orientation_classify",
            "use_doc_unwarping",
            "formula_recognition_batch_size",
            "formula_recognition_model_name",
            "formula_recognition_model_dir",
        ],
    },
}


_BOOL = PipelineOptionKind.BOOL
_INT = PipelineOptionKind.INT
_ENUM = PipelineOptionKind.ENUM
_STR_LIST = PipelineOptionKind.STR_LIST
_MODEL_DIR = PipelineOptionKind.PATH_IN_MODEL_ROOT

# PaddleX 3.7.2 发行包 configs/modules/formula_recognition 内真实存在的
# 公式识别模型名（只读核对，不跟随上游新版本扩充；新增须走合同评审）。
FORMULA_RECOGNITION_MODEL_NAMES: tuple[str, ...] = (
    "LaTeX_OCR_rec",
    "PP-FormulaNet-L",
    "PP-FormulaNet-S",
    "PP-FormulaNet_plus-L",
    "PP-FormulaNet_plus-M",
    "PP-FormulaNet_plus-S",
    "UniMERNet",
)

# 公式批量大小上限：构造参数（FormulaRecognitionPipeline 构造器），
# 下限 1；上限防止内存放大，锁定版本默认 5。
FORMULA_RECOGNITION_BATCH_SIZE_RANGE = (1, 64)

_MINERU_PARSE_METHODS = ("auto", "txt", "ocr")
_MINERU_BACKENDS = ("hybrid-engine", "vlm-engine", "pipeline")
_MINERU_EFFORTS = ("medium", "high")

# Paddle 系设备选项（auto/cpu）：auto 仅在 DirectML 就绪时选 GPU，否则
# CPU；directml 仅 Paddle ONNX 统一闭包支持。CUDA 执行分支已整体退役：
# 新请求携带 device=cuda 在 parser 枚举校验处明确拒绝，历史持久化偏好
# 只在客户端设置读取边界安全迁移（回退默认），不进入执行解析。
DEVICE_VALUES = ("auto", "cpu")
#: 已退役 RAPID_TABLE 管道的历史 device 词表（随 RapidOCR 退役冻结）：
#: 仅供历史请求的严格解析，使其抵达模式门禁时得到结构化的
#: RECOGNITION_MODE_RETIRED 拒绝，而不是裸枚举解析错误。
RETIRED_RAPID_TABLE_DEVICE_VALUES = ("auto", "cpu", "cuda")


def _bool_spec(name: str) -> PipelineOptionSpec:
    return PipelineOptionSpec(name=name, kind=_BOOL)


_PIPELINE_OPTION_SPECS: dict[OCRPipeline, dict[str, PipelineOptionSpec]] = {
    OCRPipeline.OCR: {
        name: _bool_spec(name)
        for name in (
            "local_models_only",
            "use_doc_orientation_classify",
            "use_doc_unwarping",
            "use_textline_orientation",
        )
    }
    | {
        # 仅 engine 缺省（默认 paddleocr）或显式 paddleocr 合法（parser
        # 执行组合门禁；windows 引擎携带 device 时 fail closed）。
        "device": PipelineOptionSpec(
            "device", _ENUM, choices=(*DEVICE_VALUES, "directml")
        ),
        "model_preset": PipelineOptionSpec(
            "model_preset", _ENUM, choices=("tiny", "small", "medium")
        ),
    },
    OCRPipeline.PP_STRUCTURE_V3: {
        name: _bool_spec(name)
        for name in (
            "local_models_only",
            "use_doc_orientation_classify",
            "use_doc_unwarping",
            "use_textline_orientation",
            "use_table_recognition",
        )
    }
    | {
        "device": PipelineOptionSpec(
            "device", _ENUM, choices=(*DEVICE_VALUES, "directml")
        ),
        "model_preset": PipelineOptionSpec(
            "model_preset", _ENUM, choices=("tiny", "small", "medium")
        ),
    },
    OCRPipeline.DOCUMENT_PARSING: {
        "parse_method": PipelineOptionSpec(
            "parse_method", _ENUM, choices=_MINERU_PARSE_METHODS
        ),
        "backend": PipelineOptionSpec("backend", _ENUM, choices=_MINERU_BACKENDS),
        "effort": PipelineOptionSpec("effort", _ENUM, choices=_MINERU_EFFORTS),
        "enable_formula": _bool_spec("enable_formula"),
        "enable_table": _bool_spec("enable_table"),
        "lang_list": PipelineOptionSpec("lang_list", _STR_LIST),
        "start_page_id": PipelineOptionSpec(
            "start_page_id", _INT, minimum=0, maximum=100000
        ),
        "end_page_id": PipelineOptionSpec(
            "end_page_id", _INT, minimum=0, maximum=100000, nullable=True
        ),
    },
    OCRPipeline.VL_DOCUMENT: {
        "vl_source": PipelineOptionSpec(
            "vl_source",
            _ENUM,
            choices=(
                "default",
                "paddleocr-bos",
                "paddleocr-modelscope",
                "paddleocr-huggingface",
            ),
        ),
        "layout_device": PipelineOptionSpec(
            "layout_device", _ENUM, choices=("auto", "cpu", "directml")
        ),
        "vl_device": PipelineOptionSpec("vl_device", _ENUM, choices=("cpu", "vulkan")),
        "local_models_only": _bool_spec("local_models_only"),
    },
    OCRPipeline.VL_REGION: {
        "vl_task": PipelineOptionSpec(
            "vl_task", _ENUM, choices=("text", "table", "formula")
        ),
        "vl_device": PipelineOptionSpec("vl_device", _ENUM, choices=("cpu", "vulkan")),
        "local_models_only": _bool_spec("local_models_only"),
    },
    OCRPipeline.PADDLEOCR_VL: {
        name: _bool_spec(name)
        for name in (
            "use_doc_orientation_classify",
            "use_doc_unwarping",
            "vl_use_layout_detection",
            "vl_use_chart_recognition",
            "vl_use_seal_recognition",
            "use_ocr_for_image_block",
        )
    },
    OCRPipeline.TABLE_RECOGNITION: {
        name: _bool_spec(name)
        for name in (
            "local_models_only",
            "use_doc_orientation_classify",
            "use_doc_unwarping",
            "use_table_orientation_classify",
            "use_ocr_results_with_table_cells",
        )
    }
    | {
        "device": PipelineOptionSpec(
            "device", _ENUM, choices=(*DEVICE_VALUES, "directml")
        ),
        "model_preset": PipelineOptionSpec(
            "model_preset", _ENUM, choices=("tiny", "small", "medium")
        ),
    },
    OCRPipeline.RAPID_TABLE: {
        "device": PipelineOptionSpec(
            "device", _ENUM, choices=RETIRED_RAPID_TABLE_DEVICE_VALUES
        )
    },
    OCRPipeline.FORMULA_RECOGNITION: {
        "use_doc_orientation_classify": _bool_spec("use_doc_orientation_classify"),
        "use_doc_unwarping": _bool_spec("use_doc_unwarping"),
        "formula_recognition_batch_size": PipelineOptionSpec(
            "formula_recognition_batch_size",
            _INT,
            minimum=FORMULA_RECOGNITION_BATCH_SIZE_RANGE[0],
            maximum=FORMULA_RECOGNITION_BATCH_SIZE_RANGE[1],
        ),
        "formula_recognition_model_name": PipelineOptionSpec(
            "formula_recognition_model_name",
            _ENUM,
            choices=FORMULA_RECOGNITION_MODEL_NAMES,
            nullable=True,
        ),
        "formula_recognition_model_dir": PipelineOptionSpec(
            "formula_recognition_model_dir", _MODEL_DIR, nullable=True
        ),
    },
}


_RECOGNITION_MODE_DEFINITIONS: dict[RecognitionMode, RecognitionModeDefinition] = {
    RecognitionMode.WINDOWS_TEXT: RecognitionModeDefinition(
        mode=RecognitionMode.WINDOWS_TEXT,
        family=RecognitionModeFamily.TEXT,
        pipeline=OCRPipeline.OCR,
        engine="windows",
        provisioning=RecognitionModeProvisioning.OPERATING_SYSTEM,
        lifecycle=_UNMANAGED_LIFECYCLE,
        display_name="Windows OCR（系统内置）",
        short_name="系统文字",
        description="使用 Windows 系统 OCR；可用性由操作系统能力决定。",
        supported_options=(),
    ),
    RecognitionMode.PADDLE_TEXT: RecognitionModeDefinition(
        mode=RecognitionMode.PADDLE_TEXT,
        family=RecognitionModeFamily.TEXT,
        pipeline=OCRPipeline.OCR,
        engine="paddleocr",
        provisioning=RecognitionModeProvisioning.BASE_RUNTIME,
        lifecycle=_PADDLE_WORKER_LIFECYCLE,
        display_name="通用 OCR（PaddleOCR）",
        short_name="通用文字",
        description=(
            "随基础运行时离线提供的通用文字识别（默认 small 模型）；"
            "更大模型按需准备，GPU 走 DirectML。"
        ),
        supported_options=(
            "model_preset",
            "device",
            "local_models_only",
            "use_doc_orientation_classify",
            "use_doc_unwarping",
            "use_textline_orientation",
        ),
    ),
    RecognitionMode.PADDLE_REGION_VL: RecognitionModeDefinition(
        mode=RecognitionMode.PADDLE_REGION_VL,
        family=RecognitionModeFamily.SPECIALIZED,
        pipeline=OCRPipeline.VL_REGION,
        engine=None,
        provisioning=RecognitionModeProvisioning.ADVANCED_COMPONENT,
        lifecycle=_PADDLE_WORKER_LIFECYCLE,
        display_name="VL 区域识别（PaddleOCR-VL-1.8）",
        short_name="VL 区域",
        description="识别单张图片或截图选区中的文字、表格或公式。",
        supported_options=tuple(
            _PIPELINE_METADATA[OCRPipeline.VL_REGION]["supported_options"]
        ),
    ),
    RecognitionMode.PADDLE_VL_DOCUMENT: RecognitionModeDefinition(
        mode=RecognitionMode.PADDLE_VL_DOCUMENT,
        family=RecognitionModeFamily.DOCUMENT,
        pipeline=OCRPipeline.VL_DOCUMENT,
        engine=None,
        provisioning=RecognitionModeProvisioning.ADVANCED_COMPONENT,
        lifecycle=_PADDLE_WORKER_LIFECYCLE,
        display_name="VL 文档解析（PaddleOCR-VL-1.8）",
        short_name="VL 文档",
        description="按版面区域识别文字、表格和公式，保留图像与阅读顺序。",
        supported_options=tuple(
            _PIPELINE_METADATA[OCRPipeline.VL_DOCUMENT]["supported_options"]
        ),
    ),
    RecognitionMode.PADDLE_STRUCTURE: RecognitionModeDefinition(
        mode=RecognitionMode.PADDLE_STRUCTURE,
        family=RecognitionModeFamily.DOCUMENT,
        pipeline=OCRPipeline.PP_STRUCTURE_V3,
        engine=None,
        provisioning=RecognitionModeProvisioning.ADVANCED_COMPONENT,
        lifecycle=_PADDLE_WORKER_LIFECYCLE,
        display_name="文档结构识别（PP-StructureV3）",
        short_name="文档结构",
        description="识别版面、表格、公式、印章和图表等文档结构。",
        supported_options=tuple(
            _PIPELINE_METADATA[OCRPipeline.PP_STRUCTURE_V3]["supported_options"]
        ),
    ),
    RecognitionMode.PADDLE_DOCUMENT_VL: RecognitionModeDefinition(
        mode=RecognitionMode.PADDLE_DOCUMENT_VL,
        family=RecognitionModeFamily.DOCUMENT,
        pipeline=OCRPipeline.PADDLEOCR_VL,
        engine=None,
        provisioning=RecognitionModeProvisioning.ADVANCED_COMPONENT,
        lifecycle=_RETIRED_LIFECYCLE,
        display_name="视觉文档解析（PaddleOCR-VL，已退役）",
        short_name="视觉文档",
        description="该模式已退役：不再提供新推理，请改用其他文档识别模式。",
        supported_options=(),
    ),
    RecognitionMode.MINERU_DOCUMENT: RecognitionModeDefinition(
        mode=RecognitionMode.MINERU_DOCUMENT,
        family=RecognitionModeFamily.DOCUMENT,
        pipeline=OCRPipeline.DOCUMENT_PARSING,
        engine=None,
        provisioning=RecognitionModeProvisioning.ADVANCED_COMPONENT,
        lifecycle=_MINERU_PROCESS_KEEP_ALIVE_LIFECYCLE,
        display_name="深度文档解析（MinerU）",
        short_name="深度文档",
        description="使用独立 MinerU 进程深度解析 PDF 或图片，需要高级组件。",
        supported_options=tuple(
            _PIPELINE_METADATA[OCRPipeline.DOCUMENT_PARSING]["supported_options"]
        ),
    ),
    RecognitionMode.PADDLE_TABLE: RecognitionModeDefinition(
        mode=RecognitionMode.PADDLE_TABLE,
        family=RecognitionModeFamily.SPECIALIZED,
        pipeline=OCRPipeline.TABLE_RECOGNITION,
        engine=None,
        provisioning=RecognitionModeProvisioning.ADVANCED_COMPONENT,
        lifecycle=_PADDLE_WORKER_LIFECYCLE,
        display_name="表格结构识别（PaddleOCR）",
        short_name="表格结构",
        description="识别有线或无线表格的结构，需要高级组件。",
        supported_options=tuple(
            _PIPELINE_METADATA[OCRPipeline.TABLE_RECOGNITION]["supported_options"]
        ),
    ),
    RecognitionMode.PADDLE_FORMULA: RecognitionModeDefinition(
        mode=RecognitionMode.PADDLE_FORMULA,
        family=RecognitionModeFamily.SPECIALIZED,
        pipeline=OCRPipeline.FORMULA_RECOGNITION,
        engine=None,
        provisioning=RecognitionModeProvisioning.ADVANCED_COMPONENT,
        lifecycle=_RETIRED_LIFECYCLE,
        display_name="数学公式识别（PaddleOCR，已退役）",
        short_name="数学公式",
        description="该模式已退役：不再提供新推理；历史结果仍可查看与导出。",
        supported_options=(),
    ),
    RecognitionMode.RAPID_TEXT: RecognitionModeDefinition(
        mode=RecognitionMode.RAPID_TEXT,
        family=RecognitionModeFamily.TEXT,
        pipeline=OCRPipeline.OCR,
        engine="rapidocr",
        provisioning=RecognitionModeProvisioning.BASE_RUNTIME,
        lifecycle=_RETIRED_LIFECYCLE,
        display_name="快速 OCR（RapidOCR，已退役）",
        short_name="快速文字",
        description="该模式已随 RapidOCR 退役：不再提供新推理，请改用 paddle_text。",
        supported_options=(),
    ),
    RecognitionMode.RAPID_TABLE: RecognitionModeDefinition(
        mode=RecognitionMode.RAPID_TABLE,
        family=RecognitionModeFamily.SPECIALIZED,
        pipeline=OCRPipeline.RAPID_TABLE,
        engine=None,
        provisioning=RecognitionModeProvisioning.BASE_RUNTIME,
        lifecycle=_RETIRED_LIFECYCLE,
        display_name="表格结构识别（RapidTable，已退役）",
        short_name="表格结构R",
        description="该模式已随 RapidTable 退役：不再提供新推理，请改用 paddle_table。",
        supported_options=(),
    ),
}


def _metadata(pipeline: OCRPipeline) -> dict[str, Any]:
    return _PIPELINE_METADATA.get(pipeline, {})


def get_pipeline_display_name(pipeline: OCRPipeline) -> str:
    return str(_metadata(pipeline).get("display_name", pipeline.value))


def get_pipeline_short_name(pipeline: OCRPipeline) -> str:
    return str(_metadata(pipeline).get("short_name", pipeline.value))


def get_pipeline_description(pipeline: OCRPipeline) -> str:
    return str(_metadata(pipeline).get("description", ""))


def get_pipeline_supported_options(pipeline: OCRPipeline) -> list[str]:
    return list(_metadata(pipeline).get("supported_options", []))


def get_pipeline_option_specs(pipeline: OCRPipeline) -> dict[str, PipelineOptionSpec]:
    """返回该管道每个 supported_option 的冻结类型/范围合同副本。"""

    return dict(_PIPELINE_OPTION_SPECS.get(pipeline, {}))


def get_all_pipelines() -> list[OCRPipeline]:
    return list(OCRPipeline)


def get_all_recognition_modes() -> list[RecognitionMode]:
    return list(RecognitionMode)


def get_recognition_mode_definition(
    mode: RecognitionMode,
) -> RecognitionModeDefinition:
    return _RECOGNITION_MODE_DEFINITIONS[mode]


def get_preloadable_pipelines() -> list[OCRPipeline]:
    return [p for p in OCRPipeline if _metadata(p).get("preloadable", False)]


def get_heavy_pipelines() -> list[OCRPipeline]:
    return [p for p in OCRPipeline if _metadata(p).get("heavy", False)]


def get_paddle_pipelines() -> list[OCRPipeline]:
    """走 Paddle ORT session 回收路径的管道。"""
    return [p for p in OCRPipeline if _metadata(p).get("cache_kind") == "paddle"]


def get_mineru_pipelines() -> list[OCRPipeline]:
    """走 mineru 回收路径的管道（仅移除 httpx 代理，不调 empty_cache）。"""
    return [p for p in OCRPipeline if _metadata(p).get("cache_kind") == "mineru"]


def is_option_supported(pipeline: OCRPipeline, option_name: str) -> bool:
    return option_name in get_pipeline_supported_options(pipeline)


__all__ = [
    "DEVICE_VALUES",
    "RETIRED_RAPID_TABLE_DEVICE_VALUES",
    "FORMULA_RECOGNITION_BATCH_SIZE_RANGE",
    "FORMULA_RECOGNITION_MODEL_NAMES",
    "OCRPipeline",
    "PipelineOptionKind",
    "PipelineOptionSpec",
    "RETIRED_RECOGNITION_MODES",
    "RecognitionMode",
    "RecognitionModeDefinition",
    "RecognitionModeFamily",
    "RecognitionModeLifecycle",
    "RecognitionModeLifecycleKind",
    "RecognitionModeProvisioning",
    "get_all_pipelines",
    "get_all_recognition_modes",
    "get_heavy_pipelines",
    "get_mineru_pipelines",
    "get_paddle_pipelines",
    "get_pipeline_description",
    "get_pipeline_display_name",
    "get_pipeline_option_specs",
    "get_pipeline_short_name",
    "get_pipeline_supported_options",
    "get_preloadable_pipelines",
    "get_recognition_mode_definition",
    "is_option_supported",
    "is_recognition_mode_retired",
]
