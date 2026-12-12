# Paddle 保留模式的 ONNX Runtime 路径

`paddle_text` 保留原产品模式、OCRResult、置信度和几何映射。文字路径通过 PaddleOCR 3.8.0 / PaddleX 3.8.0 的官方 `engine="onnxruntime"` 编排，模型不在用户机器转换。ORT 环境同时声明 `paddle_text`、`paddle_table` 和 `paddle_structure`，不回落旧 Paddle worker。结构模式移除专用公式、图表转表格和印章推理；普通公式/图表区域仍保留。

## 环境与设备

| 配方 | 唯一 ORT namespace 分发包 | 附加运行库 |
| --- | --- | --- |
| `paddleocr-ort-directml` | `onnxruntime-directml==1.24.4` | Windows DirectML，无 CUDA/Paddle/Torch；MinerU 随同一闭包携带 |

统一推理闭包的生产依赖不含 PaddlePaddle、Torch/Transformers 或用户端转换工具，且全部经随包离线 pack 安装：在线依赖索引已退役，缺 pack 即 fail closed。历史分设备配方（cpu/cuda）与原生 Paddle 锁只按只读兼容保留。

统一闭包保持 CPython 3.13 / win-x64，使用 `paddleocr==3.8.0` 与 `paddlex[ocr]==3.8.0`。表格与结构识别使用完整的 `ocr` extra，其中 `sentencepiece<0.2.3` 在 Windows 上锁定为 0.2.2。`scripts/update_runtime_paddle_onnx_locks.py` 约束 ORT lock 中的版本，生成与下载源无关的锁文件。manifest 将锁绑定到产品候选，安装仍经 staging、探针、固定路径交换及失败回滚。

依赖体积以冻结资产清单和已缓存文件为准；模型档位和辅助模型会改变体积，不能沿用原生 Paddle/Torch 的旧估值。未知解析量继续显示未知，不承诺固定压缩比例。

Windows 的 `chardet` 原生扩展已在较长 Portable 路径下出现 DLL 导入失败；若提示文件名或扩展名太长，请缩短 Portable 目录后重新预览安装。

`device` 的省略/`auto` 按真实可用性解析：统一闭包默认 DirectML 时，存在
可启用 DirectML 的 DXGI 硬件适配器才选 DML。枚举时排除软件适配器和
明确不支持 Direct3D 12 的显示设备，保留原始序号。冻结任务前由独立进程运行
微型 ONNX 计算，按适配器序号和 LUID 缓存结果。若请求 DML 但实际仅启用
CPU，则此适配器不可用。没有可用设备时自动模式回退 CPU，
其他探测错误仍上报。回退写入请求快照
（`auto_device_fallback`）并在日志可见，不静默。显式 `directml` 缺硬件仍
明确失败。统一闭包内 `cpu`/`directml` 可直接切换（同一闭包同时携带两个
EP，无需重装）。DirectML 的 `target_device` 和任务 `provider` 独立表示图形
设备，不将 CPU profile 冒充实际 CPU 执行。DirectML 用 DXGI `EnumAdapters1`
硬件 ordinal；软件适配器排除。CUDA 支持已整体退役：DirectML 是唯一 GPU
后端，不要求 NVIDIA 驱动门槛。

PaddleX 的 `device="cpu"` 仅选择其编排入口，`engine_config.providers` 与 `provider_options` 才决定 ORT 执行设备。每个启用 runner 都检查实际首 EP 并关闭 ORT 的运行失败自动 fallback。日志区分请求 EP、available EP、各 session 的实际 EP/选项与模型目录。GPU 执行证据使用真实 profile 节点；shape/control 的必要 CPU 分区单独保留，不能据此宣称整图 GPU 或将整图 CPU 标为 GPU。

布局等价不表示浮点逐元素一致：同一六行张量与独立 CPU 比较，最大概率绝对差约 0.002355，原诊断 `rtol=1e-3, atol=1e-4` 的 allclose 未通过，CTC argmax 则全部一致。完整 PDF 两侧均为 17 行、方向 0；16 行文本一致，一行出现额外空格，最大归一化坐标差约 0.403（原图约 1px）、行置信度差约 0.0256。保留原 token、有效几何及 score 口径，不宣称输出完全相同或全文无误。

DirectML 禁用 memory pattern、使用 sequential execution，包装层持锁直到 predict generator 消费完毕。worker 的 stdio 请求继续串行。PaddleX 3.8.0 的 ONNX runner `close()` 为空，因此本地 owner 在 Worker 空闲退出、切档和程序退出时显式清除其全部 session 引用；不调用 Paddle allocator。原生崩溃、OOM 或 EP 失效终止当前任务，不进入通用 batch 重试；普通坏输入仍走既有隔离语义。已确认取消会停止自有 worker，下一新任务才可重建，绝不重放原任务。

## 同一 Paddle 环境的能力与维护

统一推理闭包内 DirectML 与 CPU 共享同一受管环境身份、固定目录与闭包。`recipe` / `recipe_lock` 记录实际安装的完整闭包；可选 `selected_device` 独立记录下一次任务的默认设备。设备切换（DirectML ↔ CPU）不改变闭包、不重装依赖。

同一 id 切换设备要启动新 Supervisor、验证并提交设备选择。选择提交推进 `active_revision`；新任务冻结实际 device/provider，旧 host 不能再准入新任务，原任务不重放。

修复与重装先预览并确认：仅在旧安装锁匹配且实际包版本可验证时折叠为新增/替换依赖；旧锁、缺包或探测不可用时列完整目标闭包。依赖全部来自随包离线 pack（在线索引已退役）。安装仍构造完整目标候选，再按既有 journal 换入/回滚。普通切换不安装依赖；旧环境、模型源偏好、下载缓存和共享模型缓存保留。退役槽位与缓存的物理释放量不能由逻辑文件大小推断。

活动环境维护按顺序执行：桌面产品维护 lease → Runtime stdin `prepare_maintenance` 冻结任务准入并验证零任务 → 停止服务 → 安装进程持 service-start/maintenance 门，确认无服务 lease，构建及验证候选 → 提交或回滚 → 释放 stdin reservation → 恢复选中设备的服务。嵌套锁顺序为任务准入、服务启动/维护、registry；服务 lease 与 job lease 复用 references 下的 OS 文件锁，不用 PID 判断崩溃存活。stdin 断开/取消自动释放 reservation，服务退出自动释放 lease；待恢复 journal 阻止新 host 启动。候选导入探针不启动 host，因此不会自锁。

停服失败不进入安装；候选失败保留旧 revision、旧设备选择与健康 CPU，同时把本次操作记录为失败。恢复服务也失败时保留两项错误，不把旧失败任务重放。目录交换失败继续沿既有 journal 收敛；缓存命中、网络下载与模型复用采用现有事件，未知物理占用/峰值保持未知。

## 模型、来源和完整性

新版产品保留预构建解释器与原生依赖，模型按需准备。无模型时 Supervisor 仍可就绪，首次提交按冻结快照准备模型。设置中的显式准备使用 OCR 默认档位。旧产品若声明模型归档，仍校验并复用已有资产。模型准备失败时检查来源、网络和磁盘空间后重试。

`document_models.py` 定义 Apache-2.0 的文档模型清单，沿用下述外部下载校验和同一个私有视图提交机制。layout 只取 V4，region 只取 VL 的 GGUF、视觉投影与模板，document 才合并两组。文档和区域模式显式传递同一版本的 `chat_template.jinja` 给本地服务，使用 `--jinja --chat-template-file`，避免与 GGUF 内嵌模板的差异。

| preset | det | rec |
| --- | --- | --- |
| `tiny` / 轻量 | PP-OCRv6_tiny_det | PP-OCRv6_tiny_rec |
| `small` / 均衡（默认） | PP-OCRv6_small_det | PP-OCRv6_small_rec |
| `medium` / 高精度 | PP-OCRv6_medium_det | PP-OCRv6_medium_rec |

模型名称用于官方 API；资源 repo 使用对应 `PaddlePaddle/<name>_onnx`。六主模型各包含 `inference.onnx`、`inference.yml`、`inference.json`。方向模型 PP-LCNet_x1_0_doc_ori、文本行方向 PP-LCNet_x0_25_textline_ori 和 UVDoc 各包含 ONNX/YAML，仅在该功能启用时准备。rec 字典内嵌各自 YAML；opset 为 det 14、rec 11、LCNet 7、UVDoc 16，文字与辅助模型的浮点 I/O 为 FP32。逐模型 IR/I/O 和外部权重声明保存在 `paddle_onnx_models.json`，当前清单十七个模型无外部权重文件。新增结构模型的实际头信息为：plus-L、DocBlockLayout 与两个 RT-DETR 使用 IR 8/opset 16；两个表格结构模型使用 IR 8/opset 17；两个新增 LCNet 使用 IR 3/opset 7。浮点张量为 FP32，检测输出另含 INT32 数量，图内含 INT32/INT64/BOOL 控制张量；不能把所有输出统称 FP32。新增模型同时检查 initializer 与 Constant 属性中的外部数据声明。

`src/runtime/vibeocr/runtime/environments/paddle_onnx_models.json` 是审阅冻结的外部来源清单：Hugging Face 固定 repo commit，LFS 文件的权威摘要为官方树中的 SHA-256，非 LFS 文件使用官方 Git blob SHA-1，不能称为上游 SHA-256。ModelScope 的权威摘要和每文件 revision 来自官方文件 API；下载逐文件固定 revision，不把 master 当不可变 commit。消费者是既有 `model_cache.prepare_models`：文件不符合权威长度/摘要就不提交私有视图，并保留旧视图。这里校验的是外部模型下载字节，未给本地派生配置另造 checksum。

冻结的 ONNX 模型继续使用 `paddlex-onnx-3.7.2` 缓存目录，升级 PaddleX 后可直接复用已下载的模型。两源独立缓存，显式源失败不偷换到另一站；BOS 未有已冻结 ONNX 资产，明确拒绝并提示选官方 Hugging Face 或 ModelScope。全文件就绪后原子提交 `current.json`；完整缓存可离线复用，损坏或缺文件不得成为 ready。切档只准备所需 det/rec 与启用辅助模型，不重新 uv 安装、不拉取全部档位。

## 设置和任务快照

C# `PaddleModeOptions` 是权威设置，TS 只展示 Runtime `supported_options` 并提交 preset id/provider。保存与重启复用既有设置存储；截图、文件、批量与 PDF 都在原有提交冻结点复制选项。Runtime 在任务准入时另外冻结环境 id/revision、provider/device、模型组合/revision/文件清单与来源，进入内部 worker 请求；后来的设置/环境变化不会重写在途记录。构造缓存签名包含该快照与辅助开关，切换真实权重会释放旧 session 后重建。

## 验证口径

在新结果产生前冻结：同硬件、相同合成输入和相同模型档位比较旧 Paddle 与 ORT；模型预下载后的新进程首个完整 OCR 为冷耗时，同进程五次暖耗时保留原始样本并取 median。记录首失败、依赖 wheel 下载体积、安装体积和进程峰值内存；可可靠获取时另列 GPU 显存。没有产品速度 SLO，不承诺固定加速比，不在看到结果后调整门槛。沿用 install 60 分钟、mode 40 分钟硬超时，超时即失败。

主无辅助合成文本须完整返回 `VibeOCR 12345 TEST`。公开 smoke 保留 `paddle_smoke_fixtures.py` 的 `GOAL103|1120|2244`（既有 `Any`/`some`：命中任一配置 token）/ `1120` token 与 score、bbox/polygon、方向合同；8 页 `document_orientation.pdf` 按既有 `expected_rotate` 判断。启用 UVDoc 的简单合成行已观察到首字偏差，不能据此声称全文无误，辅助路径必须用既有文档 token 和有效几何另行验收。

候选 UI 复用 `scripts/smoke_paddle_modes.ps1 -Provider cpu|directml -ModelPreset tiny|small|medium`，ORT 阶段支持三个保留模式；`-InputKinds @('file','batch','pdf','pdf_text_layer')` 分别覆盖表格文件/批量、结构 PDF 和文字层入口。smoke 优先复用当前兼容环境；公共后端按钮显式切换设备，并等待设备对应的就绪投影，不把同 id 当作切换已完成。默认 `-Provider cpu`。另可用 `-Modes paddle_region_vl` 显式验证区域 VL 的合成表格、预览与导出，Provider 参数只控制普通 ORT 路径。`-Modes paddle_vl_document -InputKinds @('batch','pdf')` 验证文档模式的合成图片、批量和 PDF 选页。最终仍须完整质量入口、真实候选 build/release_smoke、两源/离线/失败恢复与独立 R2 审阅，不以 import 或 provider 列表代替推理。

单次识别、批量和 PDF 的“本次模型档位”分别继承已保存默认，或临时选择 tiny/small/medium。临时选择不落盘，重启后恢复继承；PDF 沿每个文档已有 TaskEngine 范围隔离。截图与选字沿单次识别的有效设置。提交前冻结有效档位，批量整批沿同一快照；后续切换只影响新的提交。

仅当前有效模式为目录声明 `model_preset` 且 ready 的 `paddle_text` 时，自动选字才额外使用 ORT。它沿 recognition 的有效档位、设备和辅助开关提交独立 `local_models_only=true` 快照，不隐式安装或下载；本地组合不完整时显示 unavailable。选字缓存同时绑定这些选项、来源、服务实例与环境 id/revision；切换会取消旧准备并使旧层失效，迟到结果不能发布到新选择。其他高级模式与旧环境仍沿原轻量引擎限制。受管理 ORT 子进程禁用 PaddleX 导入时的多源连通性探测；实际下载仍由冻结清单的显式来源完成。


## 表格与文档结构的模型迁移

独立表格和文档结构识别使用官方 `PP-DocLayoutV4_onnx`。两者按提交时选择的模型源和固定 revision 复用同一份模型。普通文字模式无需下载版面模型。结构模式继续使用 `PP-DocBlockLayout` 划分逻辑区域。有线结构保持 `SLANeXt_wired`；两个模式的无线结构均使用官方 `SLANeXt_wireless`。PPStructure 从原 `SLANet_plus` 迁移权重，这是明确的模型变化，需要独立验证结构、文字关联和导出质量。表格分类、wired/wireless RT-DETR cell detector、表格方向和嵌套 OCR 均纳入完整准备与 session 验证；嵌套 OCR 的检测阈值为 .4，顶层 OCR 为 .6，不能共享实例。结构行方向使用 x1_0 模型，普通文字路径使用 x0_25。

默认无线结果采用官方 `use_wireless_table_cells_trans_to_html=False`、`use_e2e_wireless_table_rec_model=False`：结构模型生成 HTML，RT-DETR 单元格框与 OCR 经官方匹配流程形成可编辑网格。无线结构与单元格检测模型均实际消费，逐角色要求目标 EP 执行证据；条件触发的嵌套 OCR 需要旋转表格输入覆盖。E2E/cellHTML 是内部 PaddleX 参数，当前公开 wire/UI 不暴露；验收脚本的 `--wireless-e2e` 仅用于内部路线诊断。

独立 table_v2 未透传布局 NMS 配置，适配在该 layout 实例使用 V4 的 25 类合框策略。V4 中 `footer` 的编号是 8，`table` 是 21。按标签定位表格，避免误用旧清单编号。两模式均先运行原布局后处理；原结果已有 table 时整页保持。仅零 table 时从同一次模型预测提取 table 类，按 .1 阈值、官方 NMS 和仅 table 集合的 large 包含过滤补救，非 table 输出保持。若同一个 V4 查询有分数更高的非表格分类，补漏时排除该表格候选，避免将正文整段当作表格。

结构结果的 `v4_order_rank` 是官方后处理输出中的从零开始的位置，包含页眉、页脚等未编号块。只有连续的双栏正文出现来回交错时才按栏调整，保留各栏内部顺序并标记 `pp_doclayout_v4_column_guarded`。缺少顺序的块按所属区域的 XY-cut 位置插入，无法取得完整排列时按纵横坐标稳定排序。四边形和外接框共用纠正图坐标系，沿用现有角度和尺寸映射回原页。

结构管线的文档方向纠正对 0/90/180/270 度使用无损像素转置，避免上游仿射插值改变边缘、影响表头定位。适配仅绑定当前文档预处理实例，复用锁定 PaddleX 的原校验、批处理、来源字段与计时包装；方向分类和 UVDoc 各执行一次，其他角度沿用官方旋转。若上游调用边界不匹配则明确拒绝，不修改模块或其他实例。返回角度与纠正图尺寸继续用于真实坐标归一化，canonical 单元格像素坐标保持原值。

默认路径复用官方结构模型与单元格匹配，不再自行从边界距离推断网格或注入私有几何索引。实际检测框、OCR 匹配坐标与既有 canonical 校验保持原职责。先前自研几何适配及其专属测试已移除，独立 6×3、5×5 与所有冻结真实输入质量合同继续验收。模型目录移除无消费者的 `SLANet_plus` 条目；历史十八模型准备/诊断证据保持历史事实，不删除既有模型缓存或健康环境。

专用印章的构造、准备、预热和合法设置均退出结构模式。历史读取与直接导出在副本上过滤有明确 seal 类型/来源关联的结构块及专用裁图，并重建显示、复制、评分和导出投影；不删除数据库、原文件、混合记录或原始整页图片中的印章像素。无类型历史摘要不能可靠区分文字来源，保持原值；普通正文即使与印章同文也不按字符串猜测删除。

`verify_paddle_structure_native.py` 验证合并单元格、逐格关联、两栏/90°阅读序、混合区域及 HTML/XLSX/DOCX 的真实表格内容与合并语义；`wireless_dispatch.png` 的 5×5、25 格及数字位置合同来自独立预冻结样例。生成器、合同和模型版本随源码可复现，报告记录 source SHA、是否有 tracked diff、冷启动、五次 warm 原值/median、可靠峰值工作集和逐角色 profile。`--local-only` 同时阻断网络连接。质量或实际启用角色 EP 验证失败均不能作为通过。
