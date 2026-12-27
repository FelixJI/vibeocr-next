"""PDF 后端 IPC 共享 schema(pydantic v2)。

双端契约:子进程 FastAPI 服务端 + 主进程 httpx 客户端都 import 这一套。
所有 fitz 相关类型只存在于子进程,主进程只通过这里的 schema 通信。

设计要点:
- PdfPageInfoMirror / PdfDocumentMirror 是主进程持有的"显示快照",
  字段是 PdfPageInfo 的可序列化子集(thumbnail: QPixmap 不传,渲染走独立路由)。
- ModelDiff 是变更操作的回包增量,主进程 apply 到 mirror。
- ProgressEvent 是流式进度(SSE / chunked),phase 区分阶段。
"""

from __future__ import annotations

from enum import StrEnum
from typing import Annotated, Any, Self

from pydantic import BaseModel, Field, model_validator
from vibeocr.runtime.documents.page_copy import require_page_copy
from vibeocr.runtime.documents.text_layer_policy import require_line_geometry

# ---- pdf.demand.v1 读上下文 --------------------------------------------


class PdfReadScope(StrEnum):
    """scoped read 的取消域：当前视口或后台预取/检测。"""

    VIEWPORT = "viewport"
    BACKGROUND = "background"


class PdfReadCancelScope(StrEnum):
    """读取消的目标域；all_reads 原子推进两个水位。"""

    VIEWPORT = "viewport"
    BACKGROUND = "background"
    ALL_READS = "all_reads"


class PdfReadContext(BaseModel):
    """scoped read epoch：按 scope 单调递增，用于准入及结果发布校验。"""

    scope: PdfReadScope
    epoch: int = Field(ge=1, le=2**63 - 1, strict=True)


class PdfDemandLoadRequest(BaseModel):
    """demand load：body 形只做几何+文字存在性检测。

    pages 省略＝唯一自动后台全档流；显式 pages＝交互前置的定向读，
    保留请求 scope（客户端定向读用 background scope，避免滚动撤销业务）。
    prefetch=true 仅允许显式 1–4 页和 background scope，使用后台准入。
    """

    read: PdfReadContext
    pages: list[Annotated[int, Field(ge=0, strict=True)]] | None = None
    prefetch: bool = Field(default=False, strict=True)

    @model_validator(mode="after")
    def _validate_prefetch(self) -> Self:
        if self.prefetch and (
            self.read.scope != PdfReadScope.BACKGROUND
            or self.pages is None
            or not 1 <= len(self.pages) <= 4
        ):
            raise ValueError(
                "prefetch requires background scope and 1–4 explicit pages"
            )
        return self


class PdfReadCancelRequest(BaseModel):
    """scoped 读取消：单调推进 per-scope 水位，不碰 T1 写 cancel_event。"""

    scope: PdfReadCancelScope
    before_epoch: int = Field(ge=1, le=2**63 - 1, strict=True)


# ---- 基础镜像类型 ------------------------------------------------------


class TextLayerInfoMirror(BaseModel):
    """单个文字层信息(对应 models.pdf_document.TextLayerInfo)。"""

    index: int
    text_preview: str
    char_count: int
    bbox: tuple[float, float, float, float]
    color_id: int


class TextBlockMirror(BaseModel):
    """单个 OCR 文本块(对应 models.ocr_result.TextBlock 的可序列化投影)。

    ocr_text_blocks 在 PdfPageInfo 里是 list[TextBlock],跨进程序列化时
    只保留写入 PDF / 预览所需的字段。上游无置信度时 score=0.0 且
    score_unknown=true；权威 unknown 在 ocr.v1 结果的 text_blocks[].score=null。
    """

    text: str
    score: float
    score_unknown: bool = Field(
        default=False,
        description="true 表示上游未提供置信度（score 的 0.0 只是 wire 兼容占位）。",
    )
    bbox: tuple[float, float, float, float] | None = None
    polygon: tuple[float, ...] | None = (
        None  # 4 点检测多边形 [x,y,...]，归一化 [0,1000]
    )
    page_idx: int | None = None
    is_manually_edited: bool = False
    label: str = "text"
    order: int = -1


class PdfPageInfoMirror(BaseModel):
    """单页状态镜像(对应 models.pdf_document.PdfPageInfo 的可序列化子集)。

    thumbnail: QPixmap 不跨进程,缩略图走独立渲染路由取字节。
    """

    page_index: int
    rotation: int = 0
    has_text_layer: bool = False
    has_ocr_text_layer: bool = False
    text_layers: list[TextLayerInfoMirror] = Field(default_factory=list)
    is_scanned: bool = False
    rect: tuple[float, float, float, float] = (0.0, 0.0, 0.0, 0.0)
    ocr_text_blocks: list[TextBlockMirror] = Field(default_factory=list)
    ocr_preproc_angle: int = 0
    deskewed: bool = False
    # pdf.demand.v1：False 明确表示 is_scanned 不是扫描算出的结果。
    scan_checked: bool = False


class PdfDocumentMirror(BaseModel):
    """PDF 文档状态镜像(对应 models.pdf_document.PdfDocument 的可序列化投影)。"""

    file_path: str | None = None
    pages: list[PdfPageInfoMirror] = Field(default_factory=list)
    is_modified: bool = False
    has_structural_change: bool = False
    render_dpi: int = 300
    thumbnail_dpi: int = 96


# ---- Model 增量 --------------------------------------------------------


class ModelDiff(BaseModel):
    """变更操作的回包增量。

    主进程收到后 apply 到 mirror:
    - replaced_pages: 整页替换(变更后的完整 PageInfoMirror)
    - structural_change: 结构性变更(删页/插页/重排)→ 主进程直接用 full_model 替换
    - full_model: 结构性变更或全量刷新时携带完整 model
    - modified_flag / structural_flag: 更新 is_modified / has_structural_change
    """

    replaced_pages: list[PdfPageInfoMirror] = Field(default_factory=list)
    structural_change: bool = False
    full_model: PdfDocumentMirror | None = None
    modified_flag: bool | None = None
    structural_flag: bool | None = None
    # 缩略图失效页(主进程清缓存 + 重请)
    invalidated_thumbnails: list[int] = Field(default_factory=list)


# ---- 进度事件 ----------------------------------------------------------


class ProgressPhase(StrEnum):
    """长操作阶段标识,供主进程切换文案/确定 vs 不确定进度条。"""

    LOAD = "load"  # 打开后逐页文字层检测
    RENDER = "render"  # OCR 前置渲染 / 摆正批量渲染
    OCR = "ocr"  # OCR 识别
    WRITE = "write"  # 写文字层
    DETECT = "detect"  # 摆正方向检测
    CORRECT = "correct"  # 摆正逐页纠正
    DELETE = "delete"  # 删除文字层
    SAVE = "save"  # 保存落盘
    EXPORT = "export"  # 导出
    COMPRESS = "compress"  # OCR 末尾整文档压缩（不确定进度）


class ProgressEvent(BaseModel):
    """流式进度事件(SSE / chunked 一行一个 JSON)。"""

    phase: ProgressPhase
    current: int = 0
    total: int = 0  # total==0 表示不确定进度(主进程用滚动条)
    message: str | None = None  # 可选自定义文案
    # 某些阶段附带逐页结果(如 OCR page_done / 摆正 page_done)
    page_index: int | None = None
    page_payload: Any | None = None  # 阶段相关:OCR 块数 / 摆正是否纠正 / 删除残留等


# ---- 请求体 ------------------------------------------------------------


class ImagePdfRequest(BaseModel, extra="forbid"):
    paths: list[Annotated[str, Field(min_length=1, max_length=32767)]] = Field(
        min_length=1, max_length=512
    )


class ImagePdfError(ValueError):
    """把失败限定为原因码和可选的队列位置，进程间不传路径或下层异常。"""

    def __init__(self, reason_code: str, position: int | None = None) -> None:
        super().__init__(reason_code)
        self.reason_code = reason_code
        self.position = position


class OpenRequest(BaseModel):
    path: str


class SaveRequest(BaseModel):
    path: str | None = None  # None = 覆盖原文件
    pdf_settings: dict[str, Any] | None = None
    # OCR 分批写层已完成时无需删除并重写全部文字层；普通保存保持 True。
    rewrite_text_layers: bool = True
    copy_export: bool = False
    overwrite: bool = True
    rebind_target: bool = False
    copy_pages: list[Annotated[int, Field(strict=True)]] | None = None

    @model_validator(mode="after")
    def _validate_page_copy(self) -> Self:
        if "copy_pages" in self.model_fields_set:
            require_page_copy(
                self.copy_pages,
                path=self.path,
                copy_export=self.copy_export,
                overwrite=self.overwrite,
                rewrite_text_layers=self.rewrite_text_layers,
                rebind_target=self.rebind_target,
            )
        return self


class RotateRequest(BaseModel):
    pages: list[int]
    angle: int


class DeletePagesRequest(BaseModel):
    pages: list[int]


class InsertBlankRequest(BaseModel):
    after_index: int
    width: float = 612.0
    height: float = 792.0


class InsertFromRequest(BaseModel):
    source_path: str
    after_index: int


class ReorderRequest(BaseModel):
    new_order: list[int]


class MovePageRequest(BaseModel):
    from_index: int
    to_index: int


class PageListRequest(BaseModel):
    """通用页列表请求(摆正/删除文字层/渲染缩略图/预览/检测文字层)。"""

    pages: list[int]


class BatchAddTextLayerPage(BaseModel):
    """批量加文字层的单页条目。"""

    page: int
    ocr_result: dict[str, Any]

    @model_validator(mode="after")
    def check_source(self) -> Self:
        require_line_geometry(self.ocr_result)
        return self


class AddTextLayerRequest(BatchAddTextLayerPage):
    pdf_settings: dict[str, Any] | None = None
    overwrite: bool = False


class BatchAddTextLayerRequest(BaseModel):
    """批量写 OCR 文字层：一次接收一批页，后端聚合字符解析单一子集字体。

    避免逐页 add_text_layer 每页各解析一份子集字体（放大体积）。
    聚合逻辑复用 save_with_rewrite 已验证的"整文档一次子集"模式。

    save=True 时，写层成功后紧跟一次 incremental save 把本批落盘
    （崩溃只丢最后一批）。返回 extra.saved 标记是否成功落盘。
    """

    pages: list[BatchAddTextLayerPage]
    pdf_settings: dict[str, Any] | None = None
    overwrite: bool = False
    save: bool = False


class RewriteTextLayerRequest(BaseModel):
    @model_validator(mode="before")
    @classmethod
    def check_source(cls, value: object) -> object:
        require_line_geometry(value)
        return value

    page: int
    text_blocks: list[TextBlockMirror]
    preproc_angle: int = 0
    pdf_settings: dict[str, Any] | None = None


class UpdateBlockTextRequest(BaseModel):
    """双击编辑文字块：原子写入当前内存 doc 后才更新模型。

    expected_old_text 非空时与目标块当前文本严格比对，不一致按 409 拒绝，
    防止乱序提交覆盖后续编辑；None 表示跳过该校验（调用方已用权威修订串行）。
    pdf_settings 携带调用方当前写层策略（visible/字号等），避免编辑重写
    静默恢复默认。
    """

    page: int
    block_index: int
    new_text: str
    expected_old_text: str | None = None
    pdf_settings: dict[str, Any] | None = None


class PageInspectRequest(BaseModel):
    """当前页检查 payload 请求（仅单页，不整本拉取）。"""

    page: int
    read: PdfReadContext | None = None


class PageInspectOcrBlock(BaseModel):
    """可信 OCR 块的检查投影。

    bbox/polygon 是「显示空间」(page.rect，含 /Rotate 与 CropBox 归零) 再按
    显示宽高归一到 [0,1000] 的坐标：raw OCR bbox 在预处理后的归一化空间，
    已按 ocr_preproc_angle 逆旋转到当前显示空间。前端只按显示尺寸缩放，
    不持有旋转/CropBox 真值。
    """

    index: int
    text: str
    score: float
    score_unknown: bool
    is_manually_edited: bool
    label: str = "text"
    text_truncated: bool = False
    bbox: tuple[float, float, float, float] | None = None
    polygon: tuple[float, ...] | None = None


class PageInspectNativeLine(BaseModel):
    """普通 PDF 文字层的只读检查投影（get_text 行框，同口径归一化）。"""

    bbox: tuple[float, float, float, float]
    text_preview: str
    char_count: int


class PageInspectResponse(BaseModel):
    """当前页检查 payload：OCR 块与原生文字层的来源区分投影。

    页面存在可信 OCR 块（本会话经无层添加或显式整页覆盖写入）时，该页可
    编辑文字即该 OCR 层全部块，native_lines 为空——避免把 OCR 层自身重复
    显示成第二来源，也符合可编辑来源的 provenance 约束。
    """

    page: int
    rotation: int
    rect: tuple[float, float, float, float]
    preproc_angle: int = 0
    ocr_blocks: list[PageInspectOcrBlock] = Field(default_factory=list)
    native_lines: list[PageInspectNativeLine] = Field(default_factory=list)
    truncated: bool = False


class RenderThumbnailRequest(BaseModel):
    page: int
    size: int = 160  # 目标边长(px)
    # pdf.demand.v1：携带 read 时直接按目标 size 有界栅格化 + 可撤销准入。
    read: PdfReadContext | None = None


class RenderPreviewRequest(BaseModel):
    page: int
    dpi: int = 150
    # pdf.demand.v1：目标长边像素（缺省保持 dpi）；max_pixels 与 16M 硬上限取小。
    read: PdfReadContext | None = None
    max_edge: int | None = Field(default=None, ge=1, strict=True)
    max_pixels: int | None = Field(default=None, ge=1, strict=True)


class OcrRequest(BaseModel):
    pages: list[int]
    options: dict[str, Any] | None = None
    pdf_settings: dict[str, Any] | None = None
    add_text_layer: bool = True  # 是否写回 PDF 文字层


class DetectTextLayersRequest(BaseModel):
    page: int


# ---- 响应体 ------------------------------------------------------------


class OpenResponse(BaseModel):
    session_id: str
    model: PdfDocumentMirror


class EmptyOk(BaseModel):
    ok: bool = True


class PdfReadCancelledOk(BaseModel):
    """读取消 ACK：cancelled 恒 true，客户端必须校验。"""

    cancelled: bool = True


class SaveResponse(BaseModel):
    path: str
    diff: ModelDiff


class MutateResponse(BaseModel):
    """通用变更操作响应(旋转/删除/插入/重排/加文字层/重写/摆正)。"""

    diff: ModelDiff
    extra: dict[str, Any] | None = None  # 操作特定附加(摆正 summary / 删除残留等)


class RenderBytesResponse(BaseModel):
    """渲染结果(缩略图/预览)的元信息;实际字节走 HTTP body。"""

    width: int
    height: int
    fmt: str = "png"  # png / rgb


class DetectTextLayersResponse(BaseModel):
    text_layers: list[TextLayerInfoMirror]


class HealthResponse(BaseModel):
    status: str = "ok"
    sessions: int = 0
    pid: int = 0


class ErrorResponse(BaseModel):
    detail: str
