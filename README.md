<div align="center">

# VibeOCR Next

**基于 .NET 10、WinUI 3 与 React 的现代 Windows OCR 桌面客户端**

[![CI](https://github.com/FelixJI/vibeocr-next/actions/workflows/ci.yml/badge.svg)](https://github.com/FelixJI/vibeocr-next/actions/workflows/ci.yml)
[![Latest Release](https://img.shields.io/github/v/release/FelixJI/vibeocr-next?display_name=tag)](https://github.com/FelixJI/vibeocr-next/releases/latest)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet)](global.json)
[![Node](https://img.shields.io/badge/Node.js-26-5FA04E?logo=nodedotjs&logoColor=white)](.node-version)
[![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078D4?logo=windows)](.ci/project.json)
[![License](https://img.shields.io/github/license/FelixJI/vibeocr-next)](LICENSE)

[下载](#下载与使用) · [架构](#架构) · [开发](#开发与验证) · [源码导读](docs/source-reading-guide.md) · [Workbench](docs/web-workbench-architecture.md)

</div>

VibeOCR Next 包含 WinUI 3 桌面客户端、Python Runtime 与跨进程内部契约。Platform 层管理窗口、
运行时与 typed HTTP client，WebView2 承载 React/TypeScript workbench。Supervisor、OCR/PDF
worker 仍在独立进程运行。

> [!IMPORTANT]
> Next 仅支持 Windows 10/11 x64，桌面技术栈是 WinUI 3，不是 WPF。Release 只发布由本仓当前
> 源码构建并绑定的单 Next 产品候选，不再消费独立 Backend/Protocol Release。
> 滚动截图需要 Windows 10 2004（build 19041）或更高版本，以排除控制窗及其阴影。

## 主要能力

- 原生 WinUI 3 桌面识别工作流；
- 随包 Runtime 定位、启动后台自动准备、ready 与 capability 协商；
- typed Protocol client 驱动的 job 提交、观察和控制；
- React/TypeScript WebAssets 与 WebView2 高级 workbench；
- 单实例、运行时前置检查和 Windows 打包交付。

## 下载与使用

1. 从 [Releases](https://github.com/FelixJI/vibeocr-next/releases/latest) 下载
   `VibeOCRNext-v<version>-win-x64.zip`。
2. （可选）校验完整性：同一次 Release 附带 `SHA256SUMS` 权威摘要。计算本地哈希并与其中
   对应文件条目的摘要比对（大小写不敏感）：

   ```powershell
   Get-FileHash .\VibeOCRNext-v*-win-x64.zip -Algorithm SHA256
   ```

3. 解压整个目录后运行根目录的 `VibeOCR.exe`；不要只复制 `current` 子目录。
4. 应用数据固定保存在解压根的 `state`；应用更新由 Velopack 在应用内检查、下载并应用。

正式发布包自带全部软件运行依赖：.NET 10 运行时、Windows App Runtime 2.7.2 与官方
运行库随包分发，模型包单独管理；系统需满足 Windows 10/11 x64 最低条件与
WebView2 (Evergreen) 运行库（未安装时启动器给出安装引导）。启动器与诊断检查随包载荷而非系统安装组件，损坏时明确报错并
引导使用应用内更新或重新获取完整包，首次使用不联网下载或安装运行库。未打包的
开发/测试树仍使用系统 Evergreen WebView2。完整闭包实现与实机验证范围见
[#321](https://github.com/FelixJI/vibeocr-next/issues/321)。

在“关于与诊断 → 更新”检查版本、下载并安装更新。更新由桌面宿主执行，
无需识别服务就绪；尚未检查时显示“尚未检查更新”，失败会显示原因。
“检测与下载来源”可选择官方直连，或填写自己的 URL 前缀／HTTP 代理，
页面展示当前检测地址和下载来源。保存来源后必须重新检查，检查和下载使用同一来源；
正在检查或下载时不能切换来源，可先取消当前操作。旧 `update.sources` 配置仍可读取，
未显式选择时使用其中首个有效项；显式选择后不跨来源自动回退。

“设置 → 应用”提供开机自启动与关闭时最小化到托盘开关。自启动状态从 Windows 启动项读取；
托盘开关默认关闭，启用后点击关闭按钮只隐藏主窗口到托盘，点击托盘图标可恢复原页面；
最小化按钮任何时候都只最小化到任务栏。未启用时关闭窗口执行退出确认；这两项设置不依赖识别服务启动。

### 截图、钉图和结果编辑

- 普通截图框选完成后，已就绪的本地文字引擎会自动准备文字层。沿一行文字拖选后按 `Ctrl+C` 复制。移动选区会重新取字，复制图片、保存和长截图无需等候。
- 长截图开始后有 3 分钟总时限。切换手动和自动滚动、暂停核对预览时，倒计时仍会继续。最后 30 秒会提示当前可做的操作。采集中已收到稳定画面且没有缺帧时，连续 30 秒没有新增内容会自动完成，提前 10 秒提醒。等待你核对时不会自动完成。请在总时限内完成采集或确认选段。
- 钉图打开后自动取字。拖动窗口边缘或四角调整大小。开启穿透时，窗口显示临时退出快捷键，从 `Ctrl+Shift+F1` 至 `Ctrl+Shift+F8` 中分配。按对应快捷键恢复点击。如果全部被占用，窗口会保持可点击。
- 在图片钉图上拖选文字，点击左上角“更多”里的“钉住所选”，即可在独立的文字钉图里继续编辑。原图和剪贴板保持不变。图片与文字钉图等合计最多同时打开四张。
- 在文字钉图上点击“另存为”，可将当前文字保存为 UTF-8 的 TXT 文件。目标文件已存在时，还须在钉图内确认替换。关闭尚未另存的文字时，可选“继续编辑”“另存并关闭”或“放弃并关闭”。取消选择文件或写入失败会保留草稿。退出整个应用时仍按原有方式恢复打开的钉图。
- 单次识别结果中，单击文字定位光标，移开焦点自动提交。表格双击或按 F2 编辑。结果上方的撤销和重做按钮可回退或恢复修改，切换识别结果会清空历史。
- 在单图纯文字结果里按 `Ctrl+F`，输入关键词或勾选“含数字行”。点击“复制匹配行”会按原顺序复制所有命中行，每行一条，保留重复项和已提交的校正。“复制文本”和导出仍使用完整结果。

### 图像转换

添加或拖入图片，展开“输出预设”选择目录。更改格式或文件名模板后，先点击“保存输出预设”，再点击“开始转换”输出整个队列。原图和已有文件不会被覆盖。

要把截图或扫描件合成一份文件，先排好队列顺序，点击“合并为 PDF”，核对页数后选择目录。每张静态图片一页，保存为“合并图片.pdf”，重名时自动编号。一次最多 512 张，图片和输出文件的大小上限见确认框。合并保留像素尺寸，透明处填白，JPEG 会重新编码。此操作不应用转换预设，也不自动识别文字。

如果部分图片转换失败，点击“定位失败项”可依次跳到对应的队列行。修复原路径下的图片或调整并保存输出设置后，点击“仅重试失败项”，只用已保存的预设和当前输出目录补做已确认失败的图片。文件名模板里的 `{index}` 仍取原队列序号。

停止后，请等待正在输出的图片返回结果。点击“定位未确认项”找到对应图片，先核对输出目录。“仅重试失败项”会跳过结果未确认和尚未处理的图片。

切到其他页面再返回，已经收到的成功和失败结果仍会保留。若还有图片正在写入，返回后请先核对标为“结果未确认”的文件。输出目录失效导致新批次无法启动时，重新选择目录后仍可补做上次的失败项。

增删或重排队列、重新同步工作台会清除旧的重试范围。再次点击“开始转换”会重新输出整个队列。

### 识别服务与计算设备

解压完整产品包后即可打开主窗口、截图、编辑和使用本地二维码工具。主窗口就绪后会在后台准备识别服务。打开 PDF 的文件选择器可直接使用，选定文件后才需要连接服务。并发请求共享同一次服务启动，每个请求可以独立取消。准备失败后可以用原输入重试。

在设置中选择自动、CPU 或 DirectML。服务用实际计算探测设备，再保存设置。识别任务或预热正在占用设备时，请在结束后重试。已提交任务使用提交时的设备与模型来源，后续任务使用新设置。CPU 和 DirectML 共用产品解释器和模型缓存。

Paddle 和 MinerU 可以分别选择模型来源。升级时读取旧配置中选中的设备、模型来源与缓存位置，保留原配置和用户文件。[旧设置与路径](docs/managed-environment-paths.md)

- PDF 工作台提供缩略图和文字层状态格两种文档总览。双击任一页进入详情，查看该页的预览与文字层，可前后翻页或输入页码跳转，再返回总览继续选页。
- 在总览点击“按页码选择”，输入 `1，60-69，r1` 可一次勾选第 1 页、第 60 至 69 页和最后一页。核对数量后按 Enter 替换原有勾选，按 Esc 放弃输入。中英文逗号均可，重叠页只算一次。每次最多选 512 页，页码限前 4096 页。需要选中整份文档时，点“全选页面”。
- 要把勾选页单独存为 PDF，点击“导出勾选页”，核对文件名和页码后选择目录。最多导出前 4096 页中的 512 页。副本按当前文档顺序保留选中页的旋转和文字修改，原件与保存目标不变。副本中的表单按当前外观固定，数字签名失效，分享前请核对内容。
- 批量识别支持图片、PDF、Word（docx）、Excel（xlsx）和 PowerPoint（pptx）。PDF 可使用文字、表格及文档识别管道，并为每个文件单独填写页码（如 `1,3-5`，`r1` 表示最后一页）；留空时 PDF 沿用 MinerU 默认范围，其他管道默认全部。Office 文档使用 MinerU Flash 档整篇解析，按页识别需先转换为 PDF。
  页码会在离开输入框时保存。保存失败时可重试或按 Esc 恢复原值。点击队列中的文件名可查看结果，长文本预览过期后点“重新读取”即可恢复。
  “导出全部”只导出已有结果的文件。按页识别的 PDF 若中途取消或部分失败，会保留成功页。在源文件、页码和识别设置不变时，再次开始只补识别未完成的页面。
- MinerU 识别参数可在设置中选择服务声明的档位、OCR 模式和 PDF 默认页码范围；每个文件的页码可覆盖默认值。本地模式支持语言配置；远程语言由服务启动参数决定，客户端不能覆盖。MinerU 4 接口尚无公式/表格独立开关，界面会明确说明由档位与服务端控制。
- 自部署 MinerU 4 服务可在“设置 → MinerU 连接”切换为远程模式，填写服务根地址及可选
  API Key 后保存；远程模式无需安装本地 MinerU、模型或 GPU。只有当前 Backend 声明
  `ocr.mineru-remote-api.v1` 时才能配置远程模式。保存不会验证连通性，可点“验证并准备远程服务”
  让 Backend 执行准备并刷新能力目录，再在单次或批量识别中选择 MinerU 文档模式。
  API Key 留空保存会保留已存值，勾选清除项后保存才会删除。远程模式不受本地模型预热、
  进程空闲退出或释放控制，是否可解析以实际识别任务为准。
- “设置 → 空闲后释放资源”分别控制 PaddleOCR 和本地 MinerU，默认 600 秒（10 分钟），
  0 秒表示持久运行。PaddleOCR 设为 0 后，服务下次启动会在后台尝试预载已缓存的通用文字和表格模型（small），不下载缺失的模型。常驻会持续占用内存或显存。计时从整个作业及必要清理完成后开始，排队/批次间隙、状态刷新不会触发或延长回收。
  到期退出自有 Worker，下次识别按需恢复；磁盘模型和环境保留。旧模型保留配置首次读取时备份为
  `supervisor-settings.json.worker-idle.bak` 后原子迁移，可在设置中恢复十分钟默认值。
### 模型准备与就绪状态

全新安装可离线启动、查看和编辑。首次文字识别会按所选档位和选项下载所需模型，也可在设置中点击“准备默认文字模型”提前准备 small 档。Paddle ONNX 模型按固定清单从选定的 ModelScope 或 Hugging Face 准备，完整缓存可离线复用。下载失败请检查模型来源、网络和磁盘空间后重试。取消会停止本次准备或识别。若已确认提交完整模型，缓存会保留供重试使用。MinerU 使用自身模型机制。实际推理还取决于所选设备的驱动、模型文件及任务类型。
- 识别模式在对应任务中选择，各模式的可用性（可用/需准备依赖/不可用）以任务中的实际显示为准。

### Paddle 模式与旧设置

Paddle 文字、表格和文档结构识别使用 CPU 或 DirectML 的 ONNX Runtime 环境，文字模型提供 tiny、small（默认）、medium 三档。
旧版 PaddleOCR-VL 文档模式、独立 Paddle 公式和结构内专用公式推理已退役。MinerU 能力继续保留。

在单次识别或截图的“识别模式”中选择“VL 区域识别”，将图片或选区作为一块文字、一张表格或一个公式处理。
此操作使用本地 PaddleOCR-VL-1.8，默认使用 CPU。设置中可独立选择已探测到的 Vulkan 设备，并在“模型来源”中选择 PaddleOCR 的 ModelScope 或 Hugging Face。
首次准备约需下载 1.82 GB。单个来源的共享缓存和当前私有副本合计约 3.64 GB，下载临时文件和保留的旧版本还会占用额外空间。完整缓存可离线复用。区域结果没有逐行坐标或识别分数，不用于写入 PDF 文字层。旧版 VL 设置不会自动启用这个操作。

整页图片、批量图片或 PDF 选页可选择“VL 文档解析”。它在同一来源的区域模型之外再准备约 137 MB 的 PP-DocLayoutV4 布局模型，按页面顺序组织文字、表格、公式和图像。布局使用 ONNX 的 CPU 或 DirectML，区域内容使用独立的 VL 设备设置。旧版 VL 选择不会自动迁移到新模式。

表格可以在工作台校对后导出。文档中的版面框只标记结构区域，不能用于写入 PDF 文字层。需要可搜索 PDF 时，请在原页使用带行定位的文字识别。

现有模型、工程、识别结果和环境目录保留在原处。需要调整设备时请在设置中选择 CPU、DirectML 或自动。
保存的上述退役默认模式、截图固定模式或快捷键选择保留原值，执行时提示已退役，请重新选择；未设置默认使用 PaddleOCR 文字识别。
旧识别选项在读取副本中仅移除已知退役字段，保留方向等合法选项；读取不会写回配置，正常保存才原子写入。
如需恢复旧设置，可使用原配置备份和旧版本；历史公式、VL、表格结果仍可查看和导出，原始数据不批量重写。

RapidOCR 与 RapidTable 已退出当前产品的执行路径及发布依赖。已有 Rapid 文字／表格选择迁移到 Paddle 对应模式；
旧 Rapid 环境和模型不会自动删除，也不会被当作可用的 Paddle 环境。表格与文档结构识别继续使用 Paddle，
首次使用这些能力可能需要下载额外模型；历史任务结果保持可查看和导出。

### 识别类型与结构化结果

在单次、批量或 PDF 工作台选择本次识别模式，展开“识别参数”调整当前模式支持的选项并保存。
参数按模式保留；任务使用提交时的环境和参数，切换界面不会修改正在执行的任务。

- 表格结果显示合并关系。有完整单元格坐标时，预览按原表列宽比例排版。按 Tab 进入表格后，用方向键移动到其他单元格。可编辑的表格支持按 F2 校对。
  单次识别结果中，可复制整表或选区到 Excel、Word，双击单元格也能校对。从 Excel 或 WPS 复制一块区域后，选中原表对应的左上格并按 Ctrl+V，即可一次回填修改。合并范围不匹配时会提示并保留原结果。复制和导出都使用更新后的值，XLSX 保留合并范围、单元格内换行和稀疏空列。
- 需要在 Excel 里求和时，单次识别出结构化表格后，选择 **导出 → Excel（原文＋数值）**。打开文件会先看到“数值 1”，可在“表格 1”核对原文。每张表都有对应的数值副表。普通 **Excel** 导出仍按文本保留所有单元格。
  副表将最多 15 位数字的整数和点号小数转为数值，支持负数及 `1,155.00` 这样的写法。表头、前导零编号、`1,234`、日期格式、百分号、公式样文字等仍是文本。求和前请核对小数点、纯数字编号和仍为文本的金额，Excel 对区域求和时会跳过文本。
- 公式结果提供多公式切换、离线渲染和原始 LaTeX 复制；渲染失败仍保留原文。
- 文档结果按阅读顺序展示区块及支持的图片、表格、公式；格式无法完整表达内容时，导出会提示限制。
  没有上游置信度的结果不显示虚构分数。

![真实 Windows 候选中的表格结构与合并预览](docs/paddle-table.png)

![真实 Windows 候选中的公式切换与离线渲染](docs/paddle-formula.png)

### 失败、取消与恢复

- 失败或取消会保留本次结果。按界面给出的原因与可用动作用原输入重试，或导出脱敏诊断后反馈。
- 运行环境与全部依赖随包分发，没有依赖包安装、预览或非活动环境安装流程；唯一按需准备的
  是模型：Paddle 模型按固定清单从选定的 ModelScope 或 Hugging Face 来源准备，MinerU 使用
  自身模型机制。需要调整模型来源时按上文说明在设置中选择后重试；请不要手工执行 pip、
  删除运行环境目录或模型缓存，也不要为识别失败更改显卡驱动。
- 随包载荷缺损时，启动器、诊断与 WebView 初始化会明确报修；系统 WebView2 (Evergreen) 未安装时启动器给出安装引导：
  按提示使用应用内更新或重新获取完整安装包修复；应用不回退系统运行库，也不联网安装组件。
- 上述修复与恢复路径的实机验证范围为常规开发与发布验证机；干净 Windows、标准
  （非管理员）用户与物理断网等组合未测试，这些环境下未验证。

## 架构

```mermaid
flowchart LR
    WinUI["WinUI App / ViewModels"] --> Platform["VibeOCR.Platform"]
    Platform --> Client["Typed InferenceHttpClient"]
    Client -->|"Protocol v2"| Backend["本仓 Python Runtime / Supervisor"]
    WinUI --> WebView["WebView2 Host"]
    WebView --> Bridge["Command codec / handler"]
    Bridge --> React["React Workbench"]
    Bootstrapper[".NET Framework Bootstrapper"] --> WinUI
```

WinUI App 负责用户体验与进程生命周期，Platform 层隔离协议、系统和运行时能力；WebAssets 通过明确的
bridge command 与桌面交互，不直接访问 Runtime。Runtime 的 host 负责启动、鉴权和 HTTP 适配；
jobs 管理任务状态与调度；recognition 管理 OCR/MinerU 引擎和 worker；documents 管理 PDF 子进程、
表格与导出；codes 管理二维码；environments 管理安装、选择、设置与恢复；processes 托管共享的
Windows 子进程能力。跨进程 wire DTO、schema、golden 与生成物位于 `contracts/runtime`。

## 仓库地图

```text
src/dotnet/
├── VibeOCR.App/                    # WinUI 3 应用
│   └── WebAssets/                  # React 19 / TypeScript / Vite workbench
├── VibeOCR.Platform/               # Protocol、进程与平台 seam
├── VibeOCR.Contracts/              # 内部 C# wire 契约源码
├── VibeOCR.Runtime.Client/         # 内部 C# loopback HTTP client 源码
├── VibeOCR.ProductLayout.Shared/   # 产品布局共享源码（编译进 Platform）
└── ...Bootstrapper.../             # .NET Framework 4.7.2 启动器
src/runtime/vibeocr/runtime/       # Python Runtime，内部按功能分组
contracts/runtime/python/          # Python wire 契约、schema 与生成物
tests/dotnet/
├── VibeOCR.Platform.Tests/         # 平台与 Protocol 测试
├── VibeOCR.App.Tests/              # WinUI app tests
├── VibeOCR.Contracts.Tests/        # 内部 C# wire 契约测试
└── VibeOCR.Runtime.Client.Tests/   # 内部 C# HTTP client 测试
tests/runtime/ 与 tests/python/     # Runtime、产品布局与契约行为测试
config/runtime/                     # 第三方 CPython 归档锁与运行环境 profile 锁
scripts/
├── check_quality.py                # Python/Node 质量入口
├── generate_runtime_protocol.py    # 从内部 schema 生成 Python/C# wire 绑定
├── install_windows_app_runtime.ps1 # 开发/CI 前置条件
├── build-release.ps1               # 单产品候选构建入口
├── build_internal_runtime.ps1      # 从当前源码构建内部 Runtime 发布闭包
└── automation.py                   # CI/发布稳定入口
docs/                               # 架构、截图与源码阅读文档
.ci/project.json                    # 构建、测试、资产与发布契约
```

#87 起桌面构建直接消费本仓源码：C# 侧通过 ProjectReference 编译 `VibeOCR.Contracts` 与
`VibeOCR.Runtime.Client`，不再引用独立 Protocol SDK NuGet 包，默认也不解析、下载旧
`vibeocr-backend`/`vibeocr-protocol` Release。Python 侧构建为单个内部 wheel
`vibeocr-next-runtime`，版本由 `repository.json` 派生，作为运行环境隔离安装的实现细节随产品
分发，不再有独立 Python 契约发行面。内部只保留一个 wire v2 契约，随本仓同源演进；跨仓
SDK/Backend/Protocol minor 产品矩阵退役，但 capability 协商、进程隔离、已安装运行环境的
manifest 绑定与回滚语义保留。

Runtime 源自 `FelixJI/vibeocr-backend@7dc0ddf446152ef854901760d5125ad64860975b`；
wire/C# 契约源自 `FelixJI/vibeocr-protocol@31609e19bee1d44562eb74aff2d74fc75bb93eda`。
二者与本仓同为 MIT，作者版权见根 `LICENSE`；两源仓及 `vibeocr-classic` 已归档为只读历史，
本仓的开发、构建与发布不依赖它们的未来提交或发版。仅旧 Python UI 使用的
`frontend.py`、无 Runtime/Next 入口的 application facades、`model_bridge`、
完整 Python runtime_client SDK、独立 SDK 发版/治理脚本未迁入。曾随内部 wheel 分发的旧 `ocr_sidecar` 已移除。保留了直接消费的 C#
`RuntimeHttpClient`/`RuntimeClientException`、PDF IPC schema、wire parser 与安装计划行为测试；
仅旧 Python 客户端发行面的测试和只测试旧仓 CI/CD 配置的用例没有作为产品接口继续维护。

## 两条核心链路

### 应用启动

`App.xaml.cs::OnLaunched` 依次处理单实例、前置条件、窗口创建与 Supervisor 生命周期；
`InferenceSupervisorProcess` 读取 ready envelope 和 capabilities，再把可用 client 交给应用层。

### 提交识别

`RecognitionViewModel` 通过 deferred/typed client 调用 Platform 的 `InferenceHttpClient`，由后者按
Protocol v2 与 Backend 通信。ViewModel 不应拼 HTTP 或依赖模型内部类型。

完整路线见 [源码阅读指南](docs/source-reading-guide.md)。Web workbench 的 bridge 设计见
[`docs/web-workbench-architecture.md`](docs/web-workbench-architecture.md)。

2026-09-07 的历史审阅与验证记录：[可维护性审阅](docs/maintainability-readiness-audit.md)、
[窗口布局验证](docs/e2e-layout-validation.md)。当前验证状态以对应 PR 为准。

## 开发与验证

需要 Windows、仓库锁定的 [.NET SDK](global.json)、[uv](https://docs.astral.sh/uv/) 与 WebAssets
声明的 Node/npm 版本：

```powershell
git clone https://github.com/FelixJI/vibeocr-next.git
cd vibeocr-next
uv sync --frozen
npm ci --prefix src/dotnet/VibeOCR.App/WebAssets
npm exec --prefix src/dotnet/VibeOCR.App/WebAssets -- playwright install chromium
$env:RUNNER_TEMP = (New-Item -ItemType Directory -Force build/runner-temp).FullName
pwsh -File scripts/install_windows_app_runtime.ps1
dotnet tool restore
dotnet restore tests/dotnet/VibeOCR.Platform.Tests/VibeOCR.Platform.Tests.csproj --locked-mode
dotnet restore tests/dotnet/VibeOCR.App.Tests/VibeOCR.App.Tests.csproj --locked-mode
dotnet restore tests/dotnet/VibeOCR.Contracts.Tests/VibeOCR.Contracts.Tests.csproj --locked-mode
dotnet restore tests/dotnet/VibeOCR.Runtime.Client.Tests/VibeOCR.Runtime.Client.Tests.csproj --locked-mode
uv run --frozen python scripts/check_quality.py
dotnet test --project tests/dotnet/VibeOCR.Platform.Tests/VibeOCR.Platform.Tests.csproj -c Release --no-restore
pwsh -File scripts/test_app_ci.ps1
dotnet test --project tests/dotnet/VibeOCR.Contracts.Tests/VibeOCR.Contracts.Tests.csproj -c Release --no-restore
dotnet test --project tests/dotnet/VibeOCR.Runtime.Client.Tests/VibeOCR.Runtime.Client.Tests.csproj -c Release --no-restore
```

这些命令与 [`.ci/project.json`](.ci/project.json) 对齐。完整 PR CI 还会执行 release build、smoke、
产品 identity 与正式资产检查。

## WebAssets

WebAssets 的 Node/npm 版本以 `.node-version` 与 WebAssets `package.json` 的
`engines`/`packageManager` 为准，React、TypeScript、Vite 等依赖版本以 `package-lock.json`
锁定为准，不在本文重复维护。修改后至少运行其 package scripts 中的 lint、typecheck、test 与
build。WebView2 bridge 变更必须同步更新桌面 handler/codec、前端 client 与两侧测试。

并行运行多个工作树的浏览器测试时，可为每个工作树设置不同的 `VIBEOCR_WEB_E2E_PORT`。未设置时使用本机端口 4174。

## 发布资产

发布 PR 只能在 `main` 上手动运行 CD、选择原有 bump 类型来创建或刷新。
`main` 前进后，不使用 GitHub 的更新分支或合并 `main` 来同步 `automation/release`；
必须重新运行同一准备流程，重新生成版本、changelog 和 `.release/plan.json`。
CI 通过 `scripts/automation.py ci` 的声明式 bootstrap 校验计划的 `prepared_from_sha`
与本次合并基线，不匹配时在安装依赖前失败；workflow 不另设发布校验入口。


正式 Release 精确包含 Velopack full nupkg、相邻版本可选 delta nupkg、Portable
（`VibeOCRNext-v{version}-win-x64.zip`）、feed（`releases.win.json`）、`product-identity.json`
和 SPDX SBOM，不再单独发布独立组件锁文件。`scripts/build-release.ps1` 以显式 MSBuild 发布属性
（.NET 与 Windows App SDK 双 self-contained）产出随包应用，调用
`scripts/build_internal_runtime.ps1` 从当前源码构建内部 wheel，按 `config/runtime/` 的 CPython 归档和锁将其装入随包 Runtime 树。
Runtime manifest 绑定解释器树清单和依赖锁，兼容校验旧包声明的模型归档。产品内部沿用 `runtime/backend/` 与
`app/metadata/component-lock.json`、`app/metadata/component-identities.json` 作为兼容稳定路径，
不是旧仓产品图：`component-identities.json` 与 Release 外部 `product-identity.json` 同为
`project:{component,repository,version,source_sha}`；`runtime-manifest.json` 的 `product`
同样只含这四字段，预构建树清单绑定、profile 与 capabilities 位于 manifest 顶层；
`component-lock.json` 的 `product` 在四字段之上追加 `runtime_manifest_sha256` 与
`accelerator`，`required_capabilities` 位于 lock 顶层。版本与派生文件只由自动化脚本更新。

### 消费面迁移对照（旧多仓组件 → 单产品）

- 独立 NuGet SDK：之前编译期从本地 feed 按 `Directory.Packages.props` 精确 pin
  `VibeOCR.Runtime.*`；现在 C# 直接 ProjectReference 本仓 `VibeOCR.Contracts`/
  `VibeOCR.Runtime.Client` 源码，NuGet 源只剩 nuget.org，不再存在独立 Protocol SDK 包。
- Python 契约发行：之前跨仓存在独立契约/SDK 发版面；现在只构建单个内部 wheel
  `vibeocr-next-runtime`（版本由 `repository.json` 派生），作为运行环境隔离安装的实现细节随
  产品分发，不对外独立发行。
- 跨仓 resolve/bind：之前 bootstrap 解析最新正式 Backend Release 及其绑定的 Protocol 并写
  组件 identity；现在默认不解析任何旧仓 Release，候选绑定由 Release 外部 `product-identity.json`
  （`project` 字段）与产品内 runtime manifest、component lock（`product` 字段）完成。
- Protocol 发行字段：之前候选 identity 含 `protocol`/`protocol_sdk` 版本与 release manifest
  摘要；现在 Release 外部 `product-identity.json` 只含
  `project:{component,repository,version,source_sha}`；`product` 字段只出现在产品内
  `runtime-manifest.json`（同四字段）与 `app/metadata/component-lock.json`（追加
  `runtime_manifest_sha256`/`accelerator`，`required_capabilities` 在 lock 顶层）。
- 外部 hash 边界：第三方 CPython 归档、offline pack 等外部下载字节仍保留 SHA-256 校验与
  manifest 绑定；本仓生成物交给 Git/构建/发布流水线约束，不叠加手工 hash。

## 参与贡献

请先阅读 [`CONTRIBUTING.md`](CONTRIBUTING.md)、[源码阅读指南](docs/source-reading-guide.md) 和
[Workbench 架构](docs/web-workbench-architecture.md)。提交使用 Conventional Commit。

## 许可证

本项目基于 [LICENSE](LICENSE) 中的条款发布。
