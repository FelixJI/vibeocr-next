# VibeOCR Next 源码阅读指南

本指南面向初次接触 WinUI、.NET Platform 与 WebView2 混合架构的贡献者。不要试图同时读完 C#、React
和 Backend；先沿一条桌面请求链建立稳定边界，再按兴趣深入。

## 五块心智地图

1. **Bootstrapper**：net472 入口处理随包运行库检查与启动转发（不联网修复）。
2. **WinUI App**：窗口、ViewModel、用户工作流与应用生命周期。
3. **VibeOCR.Platform**：Supervisor 进程、typed client 与平台 seam。
4. **WebAssets**：React 高级 workbench。
5. **Python Runtime 与内部契约**：本仓源码内的本地推理服务（Supervisor、OCR/PDF/MinerU
   worker）与唯一 wire v2 跨进程契约，随单产品同源构建。

## 功能职责与权威状态映射

单仓多语言不等于任意语言可做任意事。下表把主要功能映射到权威状态/实现语言、调用边界和保留理由，路径均可在当前仓库定位：

| 功能 | 权威状态 / 实现语言 | 调用边界 | 保留理由 |
|---|---|---|---|
| 宿主：窗口、单实例与跨产品互斥、热键、剪贴板/文件授权 | C#/WinUI（`VibeOCR.App`、`VibeOCR.Platform`） | WinUI/Win32 原生；剪贴板/文件命令经 `App/Workbench` 暴露给 Web | 系统级集成与权限仲裁只能在原生层 |
| 桌面工作流、应用权威状态与更新 | C#（`src/dotnet/VibeOCR.App/Features`、ViewModels） | ViewModel → Platform typed client；更新走 Velopack feed | 权威状态单点，UI 不复制协议/进程细节 |
| Workbench 展示与局部编辑 | React/TypeScript（`WebAssets/src` 的 `features`/`components`） | WebView2 消息桥：`WebAssets/src/bridge` ↔ `App/Web` codec ↔ `App/Workbench` handler | 富交互迭代快；浏览器内容无直接系统/Runtime 权限 |
| 批量识别 | C# `BatchViewModel` 持有文件、页级进度与结果，`WorkbenchBatchOwner` 管理操作与预览 | `BatchPage` 保留页码草稿，收到宿主保存回执后再启动任务 | 只与图像转换共享文件描述 `QueuedFile` 和队列控件 `QueueControls`，两者的授权与结果相互独立 |
| 图像转换（独立文件队列） | C# `WorkbenchImageConversionOwner` 持有输入授权与队列，WIC 定向解码、缩放并编码。React `useImageConversion` 结算回执，`ImageConversionExport` 展示进度和重试入口 | `imageConversion.start` 绑定队列修订、总数和输出预设，宿主冻结队列并按原序号提交文件 | 与批量 OCR 队列隔离，无需启动识别运行环境。原图和已有文件不覆盖 |
| 二维码/条码生成、本地解码与 PNG/JPEG 保存 | C#（`VibeOCR.App/Features/QrCode`、`VibeOCR.App/Inference/LocalQrCodeClient`） | WebView 命令 → 本地 ZXing.Net 与 Windows 图片编码/BitmapDecoder（≤4096 有界缩放，有界趟次）；不等待 Supervisor | 无需识别运行环境即可生成与解码，文件授权留在宿主 |
| OCR/MinerU 推理、PDF/表格/导出、二维码兼容生成/解码 route | Python/CPython（`runtime/recognition`、`documents`、`codes`） | Desktop↔Runtime 唯一 v2 内部 HTTP wire（`contracts/runtime` + `VibeOCR.Runtime.Client`）；桌面已不消费解码 route | 直接消费 OCR/PDF 生态；worker 隔离与引擎生命周期同源；保留的兼容 wire 面不构成桌面依赖；本地 MinerU 4 无 language 上行通道，OCR 恒用内置 ch 模型（覆盖中英） |
| 任务调度与共享子进程 | Python（`runtime/jobs`、`processes`） | 入口是 host 暴露的 v2 内部 HTTP 路由；Paddle/MinerU/PDF worker 是 Runtime 内部管理的子进程，不经桌面直接调用 | 跨 job 状态与进程复用集中在 Runtime |
| 产品 Runtime 与识别设备 | `Platform/Inference/ProductRuntimeSession`、`runtime/environments/product_runtime.py`、`runtime/jobs/module.py` | 桌面从产品 layout 定位解释器，Python 验证 manifest、迁入识别设置并冻结任务的设备与模型来源 | 设备探测通过且任务与 worker 租约允许时原子提交 |
| Windows 构建/打包/安装前置 | PowerShell（`scripts/build-release.ps1`、`build_internal_runtime.ps1`、`install_windows_app_runtime.ps1`） | 本地/CI 命令行 | Windows SDK、Velopack 与 App Runtime 适配 |
| 通用生成/验证/自动化 | Python（`scripts/check_quality.py`、`generate_runtime_protocol.py`、`automation.py`） | 本地/CI 命令行 | 锁定工具链与稳定 CLI，不为语言统一翻译脚本 |

两个跨边界协议不要混淆：WebView 消息桥（React ↔ `App/Web`/`App/Workbench`）与 Desktop↔Runtime 内部 HTTP
wire 都有 v2 命名，但编号相同不代表同一协议；前者是浏览器内容与桌面权限的边界，后者是进程间契约
（`contracts/runtime` 的 schema、golden 与生成物）。产品 Runtime 使用随包 CPython 和既有 HTTP wire，设备准备通过 settings 路由。

二维码公开入口只暴露文本 QR：300×300、UTF-8、纠错 M、四模块静区和 PNG 预览，保存支持真实 PNG/JPEG。
#97 的 C# 本地生成在 Runtime 未启动、启动失败、断开或维护时仍可使用；#213 起图片解码同样在本地完成
（Windows BitmapDecoder ≤4096 缩放 + 固定 ZXing.Net 有界趟次），桌面不再发起 /v2/qrcode/decode 请求。
公开解码结果保持原 Runtime pyzbar 基线（Codabar 起止符、DataBar 01 前缀、UPC-A/E 以 EAN-13 形式、
add-on 不单独上报）；RSS Expanded 例外：保持 ZXing 的 (AI)value 可读文本，不承诺保留原始 GS1 分隔符，
不适合依赖原始元素串的处理（后续如需 raw 兼容应换可保留原始数据的解码边界）。
Python 旧生成/解码路由仍有内部契约消费者，本次保留为兼容 wire 面，不据此宣称移除了 Pillow 等依赖。
#98 已移除无生产消费者的旧 JS 核心、薄 TS 包装及专属遗留测试；生产编辑器使用
`components/ImageCanvasEditor.tsx`、`annotationGeometry.ts` 与 `annotationHandoff.ts`，bridge 使用
`bridge/client.ts` 和 `bridge/runtime.ts`，并由编译期类型契约与运行时消息测试共同校验。
二者均不引入 Python.NET/IronPython、第二套 IPC 或全量原生 UI 重写，不移除 Python OCR/PDF 能力、
已证明的 worker 隔离、任务租约与内部 wire。

## 产品 Runtime 与设置

`ProductRuntimeSession` 从产品 layout 和 component lock 定位运行时，验证随包解释器与 DLL，再通过既有启动 envelope 和 HTTP 握手绑定服务实例。`prepare_product_runtime` 验证同一份产品 manifest，再读取识别设置。旧注册表只作为已选择配置的迁入来源。[旧设置与路径](managed-environment-paths.md)

文档模式 `paddle_vl_document` 需要 `ocr.vl-document.v1`。桌面按物理页渲染 PDF，以 `PaddleOCR-VL-Document` 提交图片。`recognition/vl_document_layout.py` 将分片还原到原图、合并跨片区域并修正阅读顺序。`vl_document.py` 复用 PaddleX 裁图和 OTSL 转换，图片交给任务资产存储，文字行保留空坐标。`vl_adapter.py` 对每页复用区域模式的受管服务。`documents/text_layer_policy.py` 在 PDF 改写前检查来源和内容标识。

区域模式 `paddle_region_vl` 由 `ocr.vl-region.v1` 和模式目录协商，沿用 RECOGNITION 提交、观察和取消。阅读 `recognition/vl_adapter.py` 可跟踪独立进程租约、模型准备与释放。VL 专用 Paddle worker 负责下载和调用 PaddleX 的 OTSL 转换，`vl_server.py` 负责随包 mineru-llama-cpp 的单实例推理、回环连接归属和 Job Object。后端只接受单个区域，按 1024 个视觉 token 和最多 2048 个生成 token 控制预算，截断时返回失败。设备选择与 ORT 分开，显式选择 Vulkan 时重新探测，未通过时提示改用 CPU。`vl_region.py` 输出既有 OCRResult 和可编辑表格，保留未知分数与空行框。

`jobs/module.py` 在提交任务时冻结设备与模型来源。设备更改先运行独立 ORT 探测，再在任务及 worker 空闲时提交。`product_job_leases.py` 在进程之间互斥设备变更与任务提交。模型由提供方按需准备，Paddle、MinerU、PDF 的进程取消和回收保持独立。

## 20 分钟启动链

1. 读 `global.json`，确认 SDK 锁定策略。
2. 找到 Bootstrapper 的 `.csproj` 与入口，理解它与 WinUI App 的职责分界；正式包的 .NET/Windows App Runtime 随包、Bootstrapper 与诊断检查随包载荷；WebView2 使用系统 Evergreen（注册表检测，缺失时报修引导安装）。
3. 从 `src/dotnet/VibeOCR.App/App.xaml.cs` 的 `OnLaunched` 跟到 `Web/WebView2ProductEnvironment.cs`。各窗口共用一个 WebView2 环境，用户数据默认写入 `state/webview2`。应用目录旁存在可用的旧版 `WebView2Runtime` 时优先使用该目录，否则使用系统 Evergreen。
4. 读 `Inference/RuntimeDemandCoordinator` 与 `ManagedRuntimeConnection`，查看首窗后台自动准备、按需共享等待、维护归属与唯一活动连接；再搜索 `InferenceSupervisorProcess` 的 ready envelope 与 shutdown。
5. 搜索 capability 的消费位置，确认功能如何协商。
6. 对照 `VibeOCR.Platform.Tests` 与 `VibeOCR.App.Tests` 的启动/失败测试。

```mermaid
flowchart TD
    A["Bootstrapper"] --> B["App.OnLaunched"]
    B --> C["单实例 / 前置检查"]
    C --> D["创建主窗口"]
    D --> S["首窗就绪：后台自动准备识别服务"]
    D --> P["本地工具 / 通用设置：不等待计算进程"]
    D --> Q["显式 OCR / batch / PDF / Runtime 配置需求"]
    S --> R["RuntimeDemandCoordinator：prepare + attach + catalog"]
    Q --> R
    R --> E["ManagedRuntimeConnection / InferenceSupervisorProcess"]
    E --> F["Backend ready envelope"]
    F --> G["Capabilities + typed client"]
    G --> H["ViewModels 可提交任务"]
```

主窗口可交互不依赖计算服务；首窗就绪后后台自动准备识别服务，首次显式计算与后台准备共享同一就绪结果。计算先取得就绪实例的权威目录和默认模式，随后构造任务；ready 仍不表示模型已经加载。恢复绑定产品服务实例，维护结束只恢复先前启用的连接。

## 第一条纵向链：提交识别

从 `RecognitionViewModel` 选择一个 command：

1. 看 ViewModel 如何读取/验证 UI 状态。
2. 找到 deferred client：启动完成前后，调用怎样获得真实 client？
3. 进入 Platform 的 `InferenceHttpClient`，查看 typed request、auth、timeout 与 Protocol route。
4. 追踪 Backend job id、observe 和结果如何返回。
5. 查看取消、错误与窗口关闭如何更新 ViewModel 状态。
6. 在 Platform/App tests 中搜索同名方法、状态或错误消息。

```mermaid
flowchart LR
    UI["WinUI View"] --> VM["RecognitionViewModel"]
    VM --> Deferred["Deferred client"]
    Deferred --> Client["Platform InferenceHttpClient"]
    Client -->|"Protocol v2"| Backend["Backend job"]
    Backend --> Client
    Client --> VM
```

重点确认 ViewModel 只依赖稳定接口，而不负责 HTTP、进程或模型细节。

## 第二条纵向链：Web workbench command

先阅读 `docs/web-workbench-architecture.md`，再选择一个现有 command：

1. 从 React bridge client 找到 command name 与 payload type。
2. 追踪 WebView2 host 的消息接收与 codec 校验。
3. 找到 Desktop command handler 如何调用 App/Platform 能力。
4. 沿 response/error 回到前端 Promise 与 UI state。
5. 对照 TypeScript 和 C# 两侧测试，确认字段、错误和取消一致。

WebAssets 不直接连接 Backend；bridge 是浏览器内容与桌面权限之间的边界。

`DesktopWorkbenchCommandHandler` 负责组合、统一错误映射和生命周期；功能状态、operation generation、取消源和回调由
`WorkbenchImageOwner`（两个独立图片通道）、`WorkbenchBatchOwner`、`WorkbenchPdfOwner`、`WorkbenchQrCodeOwner`、
`WorkbenchSettingsOwner`、`WorkbenchSystemOwner` 持有。PDF owner 同时持有文档绑定门和保存/恢复上下文；共享文件授权与
资源 lease 进入 `WorkbenchResourcesOwner`，模式选择进入 `WorkbenchSelectionOwner`。`WorkbenchOperations` 只共享
应用生命周期、状态发布和既有后台操作追踪。阅读某功能时沿它的 owner 进入 ViewModel，不经整个 facade 读取其他功能字段。

批量识别按宿主返回的 `windowStart`、`windowSize` 和 `previousWindowStart` 翻组。每组容纳 40 个普通文件或 20 份 PDF，混排时每份 PDF 占两个位置。追加文件不改变已有分组的起点。图像转换每组最多 50 项。

图像转换完成后可按队列序号定位失败项，跨组时先切到对应组，再把焦点移到文件行。修复原文件后，“仅重试失败项”使用已保存的预设和当前输出目录，沿用原序号展开 `{index}`。只有明确失败的项可补做。等待确认、结果未确认和停止时尚未处理的项均不参加重试，未确认时先核对输出目录。“开始转换”始终处理整个队列。

增删或重排文件会改变 `queueRevision`，旧结果随之失效，翻组不改变修订。桌面端在冻结新批次前校验修订，防止同样数量的文件重排后重试错项。旧宿主没有队列修订时保留整批转换，不开放按原序号重试。

切换工作台页面时，`ConversionReportContext` 保留已结算文件的序号和结果，不持久化或复制输入文件。已有部分结果时，离开页面会把该批次仍在等待回执的项标记为未确认，丢弃迟到的回执。新批次提交首张图片前保留原报告，启动被拒绝时可修复输出目录后继续补做。完整重新同步后按 `recoveryGeneration` 作废旧的重试范围，即使队列修订相同也不会沿用旧序号。

工作台只为批量队列的可见组保留结构化结果和长文本预览的资源引用。长文本首次读取时才写入，切换分组时释放移出视图的资源。重新读取可从已有结果恢复失败或过期的预览。
单次识别在首次查看原文时才编码并写入对应文本。支持 `recognition.renewText` 的宿主可从当前识别与校对结果恢复过期或被清理的文本预览，同时保留结构化结果的地址与校对历史。

PDF 的 `pdf.demand.v1` 路径由 `Workbench/PdfDemandCoordinator` 统一调度当前页、真实视口和有界邻近需求，
持有读取槽位、按页身份/内容代次/尺寸区分的缓存与资源回收。它不同于准备 Runtime 的 `Inference/RuntimeDemandCoordinator`。
`PdfViewModel` 保留 unknown/detecting/known/failed 文字层状态，并在实际写入与关闭调用点建立读写屏障；
当前页检查可先补齐几何，不将文字层未知当成已检测。Python `documents/pdf_native_gate.py` 保持 MuPDF 原生串行，
前台读取优先且后台有公平机会；取消先撤销过期需求，已进入原生调用的操作安全结束后丢弃旧结果。

状态订阅使用 `WorkbenchStateMailbox` 的每 scope 最新槽和受保护完成槽，每槽最多一项，信号 channel 容量为一。
`WorkbenchDispatcherDelivery` 在宿主层保持最多一个实际 dispatcher callback；取消旧 session 会等待其旧 callback
释放占位但不发布旧状态。主工作台订阅全部已知 scope，截图编辑和钉图编辑分别订阅 recognition 和 pinEdit，并共享 shell 与精简的 settings 投影。编辑设置包含主题、编辑偏好、已授权的图片输出目录和编辑偏好读取错误。
历史缺口以同 checkpoint 的 reset/replace/ready 恢复事务提交当前权威快照，客户端最多缓冲订阅 scope 数量的状态；
普通事件仍严格递增 revision，缺 ready 或非法恢复会显示错误并提供重新同步。这里的 ready 仅表示快照提交，不表示首帧像素或模型就绪。
基础 bootstrap 直接读取本地状态，Runtime 连接后的目录更新经 Settings 单飞门与状态订阅送达。显式识别仍等待提交门冻结权威选择。

完成/错误的长期真值仍由各 owner 的 typed ViewModel/Workspace 保存，普通进度不得替代它们；只有对应的新操作或关闭才替代。
订阅不承诺无限历史。命令 receipt/error response 与 PDF preview flush 不进入可合并状态邮箱，PDF flush 仍通过独立
会话/文档关联及十秒期限确认；reset 提交后按最终 PDF documents 清理 retiring drain。
React `App` 按需加载各 feature 页面，`Pages.tsx` 仅保留兼容导出；纯编辑入口不静态加载 PDF、环境设置、批处理或公式渲染。

## 各方向阅读入口

### WinUI 与 ViewModel

从 App.xaml.cs、主窗口和目标 ViewModel 进入。关注 dispatcher/thread affinity、async command、窗口关闭
和可观察状态。UI 可见改动需运行相关 App tests。

### Platform 与 Protocol

从 `InferenceSupervisorProcess`、`InferenceHttpClient` 和相邻 Platform tests 进入。关注 ready parsing、
capabilities、auth、timeout、取消与进程回收。

### React/TypeScript

先读 `WebAssets/package.json` 的 scripts，再读入口、bridge client 和目标 feature。修改后运行 lint、
typecheck、test、build；不要用 `any` 或跳过 codec 掩盖跨边界类型问题。

### WebView2 bridge

把 command catalog、payload codec、desktop handler 与前端 client 当成一个协议面。新增命令时同步更新
两侧类型和测试，不在字符串消息里偷偷增加未验证字段。

### 组件与发布

从 `.ci/project.json`、`scripts/build-release.ps1`、`scripts/build_internal_runtime.ps1` 与
`scripts/automation.py` 阅读。单产品候选全部由本仓当前源码构建：C# 以 ProjectReference 编译，
内部 Runtime 使用当前源码的 wheel 构建随包解释器树并绑定 runtime manifest。
Release 外部 `product-identity.json` 以 `project:{component,repository,version,source_sha}`
绑定候选；`runtime-manifest.json` 的 `product` 同为这四字段，预构建树清单、profile 与
capabilities 在 manifest 顶层；`app/metadata/component-lock.json` 的 `product` 追加
`runtime_manifest_sha256` 与 `accelerator`，`required_capabilities` 在 lock 顶层。默认不解析
旧仓 Backend/Protocol Release。

## 分层验证

### WebAssets 改动

```powershell
npm ci --prefix src/dotnet/VibeOCR.App/WebAssets
npm run lint --prefix src/dotnet/VibeOCR.App/WebAssets
npm run typecheck --prefix src/dotnet/VibeOCR.App/WebAssets
npm run test --prefix src/dotnet/VibeOCR.App/WebAssets
npm run build --prefix src/dotnet/VibeOCR.App/WebAssets
```

### Platform 改动

```powershell
dotnet restore tests/dotnet/VibeOCR.Platform.Tests/VibeOCR.Platform.Tests.csproj --locked-mode
dotnet test --project tests/dotnet/VibeOCR.Platform.Tests/VibeOCR.Platform.Tests.csproj -c Release --no-restore
```

### App/混合边界改动

```powershell
pwsh -File scripts/install_windows_app_runtime.ps1
dotnet restore tests/dotnet/VibeOCR.App.Tests/VibeOCR.App.Tests.csproj --locked-mode
pwsh -File scripts/test_app_ci.ps1
```

提交前运行 `uv run --frozen python scripts/check_quality.py`；完整 release
build/smoke 由 PR CI 权威执行。

### 本地联调（产品候选）

需要走完整应用链（真实 Supervisor、识别、WebView2 workbench）时：

```powershell
pwsh -File scripts/build-release.ps1 -Version <repository.json 版本>   # 首次/依赖变化后装配候选
pwsh -File scripts/dev_runtime.ps1                                     # 之后每次联调
```

`dev_runtime.ps1` 按需重建 WebAssets dist（源码新于 dist 才
`npm run build`）、增量 dotnet publish 到候选 `app\`（metadata/runtime
布局不动），随后以 `--profile production --install-root` 启动候选自带
的 `app\VibeOCR.WinUI.exe`（与 smoke 脚本同模式；`-ProductRoot` 可指定
其它已装配候选）。WebView2 与正式发布一致使用系统 Evergreen（旧候选自带 WebView2Runtime 目录仍优先，兼容）；TS/C#
改动重跑本入口即可，无需完整重装配。注意联调会在候选创建 `state`
目录，之后跑 `smoke_runtime_candidate.ps1` 前需先删除该目录。依赖/闭包
变更的分级验证清单见 `docs/dependency-change-verification.md`。

## 常见误区

- **把 Next 说成 WPF**：本项目桌面框架是 WinUI 3。
- **让 ViewModel 直接拼 HTTP**：Protocol 与进程细节属于 Platform client。
- **让 WebAssets 直连 Backend**：浏览器内容必须通过 WebView2 bridge。
- **把 ready 当模型已加载**：模型可按 job 延迟加载。
- **只改 C# 或 TypeScript 一侧的 bridge**：跨边界 command 必须同步更新。
- **用版本号替代 capability**：运行时功能按 capabilities 协商。
- **所有改动都跑完整打包**：先用相邻测试，只有资源、组件或打包边界变化才扩大验证。

## 读完后的自检

你应该能回答：

- `OnLaunched` 如何连接窗口与 Supervisor 生命周期？
- `RecognitionViewModel` 如何取得 typed client 并观察 job？
- ready、capability 与模型加载分别表示什么？
- 一个 Web command 怎样跨越 React、WebView2 codec 和 Desktop handler？
- 哪些改动需要 Platform tests、App tests 或完整 release smoke？

回答这些问题后，从一个 ViewModel 状态、Platform client 行为或现有 bridge command 的小改动开始最合适。
